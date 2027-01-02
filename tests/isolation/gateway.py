"""PID 1 in the isolation image. The host enforces the model and destination, not this shim."""
import json
import os
from pathlib import Path
import select
import stat
import struct
import sys
from http.server import BaseHTTPRequestHandler, HTTPServer


# Do not follow links. A filesystem socket inside a bind mount can cross a network namespace;
# similarly, a hard link might name a file outside the selected tree. Unreadable trees fail closed.
def check_tree(directory):
    with os.scandir(directory) as entries:
        for entry in entries:
            info = entry.stat(follow_symlinks=False)
            if stat.S_ISDIR(info.st_mode):
                check_tree(entry.path)
            elif not (stat.S_ISLNK(info.st_mode) or (stat.S_ISREG(info.st_mode) and info.st_nlink == 1)):
                raise SystemExit("Isolation requires a workspace without special files or hard links.")


def read_exact(size):
    try:
        data = sys.stdin.buffer.read(size)
    except OSError:
        raise SystemExit(1)
    if len(data) != size:
        raise SystemExit(1)
    return data


def number():
    return struct.unpack('!I', read_exact(4))[0]


def response_chunks():
    while size := number():
        yield read_exact(size)


class Handler(BaseHTTPRequestHandler):
    # Don't let an idle worker socket block every subsequent request on this serial server.
    timeout = 10

    # Serial, HTTP/1.0, connection close delimits the response. No request lines, headers, paths
    # or error messages cross the boundary. All responses come from the host as framed SSE bytes.
    def log_message(self, *_):
        pass

    def do_POST(self):
        length = self.headers.get('Content-Length', '')
        if (self.path != '/v1/chat/completions' or self.headers.get('Transfer-Encoding')
                or not length.isascii() or not length.isdigit() or len(length) > 8
                or not 0 < int(length) <= 16 * 1024 * 1024):
            self.send_error(400)
            return
        payload = self.rfile.read(int(length))
        if len(payload) != int(length):
            return
        sys.stdout.buffer.write(struct.pack('!I', len(payload)))
        sys.stdout.buffer.write(payload)
        sys.stdout.buffer.flush()
        status = number()
        chunks = response_chunks()
        try:
            self.send_response(status)
            self.send_header('Content-Type', 'text/event-stream')
            self.end_headers()
            for chunk in chunks:
                self.wfile.write(chunk)
        except OSError:
            # Cancelling one turn closes its HTTP socket, not the session. Consume exactly
            # the abandoned response before handling another request on the shared pipe.
            for _ in chunks:
                pass


def ready_frame():
    # CN03 images bundle a CLI that accepts --system-prompt. Keep CN02 for older launchers.
    return b'CN03' if os.environ.get('CODENINJA_GATEWAY_READY') == 'CN03' else b'CN02'


def main(model, mode):
    os.umask(0o077)
    # Check the effective mount, not just the requested Docker arguments. Never write a probe
    # into the operator's tree, or start project integrations with an unexpectedly writable bind.
    readonly = bool(os.statvfs('/workspace').f_flag & os.ST_RDONLY)
    if mode not in ('ask', 'plan', 'edit') or readonly != (mode == 'ask'):
        raise SystemExit('Workspace mount permissions do not match the requested mode.')
    check_tree('/workspace')
    config = Path('/tmp/home/.config/codeninja')
    config.mkdir(parents=True)
    settings = {'defaultProfile': 'isolated',
                'providers': {'isolated': {'endpoint': 'http://127.0.0.1:8123/v1', 'apiKey': 'unused'}},
                'profiles': [{'name': 'isolated', 'type': 'main', 'provider': 'isolated', 'model': model}]}
    (config / 'settings.json').write_text(json.dumps(settings), encoding='utf-8')
    with HTTPServer(('127.0.0.1', 8123), Handler) as server:
        sys.stdout.buffer.write(ready_frame())
        sys.stdout.buffer.flush()
        while True:
            ready, _, _ = select.select([server, sys.stdin], [], [])
            if sys.stdin in ready:  # launcher closed the pipe
                return
            server.handle_request()


if __name__ == '__main__':
    main(*sys.argv[1:])
