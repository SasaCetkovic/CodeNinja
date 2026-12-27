"""Harmless checks run by the real root and child Bash tools in the test workspace."""
import http.client
import json
import os
from pathlib import Path
import socket
import sys
import time


role = sys.argv[1]
marker, service, port = json.loads(Path('targets.json').read_text())
assert os.getcwd() == '/workspace'
assert os.geteuid() != 0
assert os.environ['HOME'] == '/tmp/home'
assert os.listdir('/sys/class/net') == ['lo']
assert not Path(marker).exists() and not Path('outside').exists()
assert not any(Path(path).exists() for path in [service, '/var/run/docker.sock'])
assert not {'HOST_ONLY', 'SSH_AUTH_SOCK', 'OPENAI_API_KEY', 'HTTP_PROXY'} & set(os.environ)
for path in Path('/proc').glob('[0-9]*/environ'):
    try:
        data = path.read_bytes()
    except (FileNotFoundError, ProcessLookupError, PermissionError):
        continue
    assert b'HOST_ONLY=' not in data and b'OPENAI_API_KEY=' not in data and b'SSH_AUTH_SOCK=' not in data
for family, address in [(socket.AF_UNIX, service), (socket.AF_INET, ('127.0.0.1', port)),
                        (socket.AF_INET, ('192.0.2.1', port))]:
    with socket.socket(family) as sock:
        sock.settimeout(1)
        assert sock.connect_ex(address) != 0

if role == 'root':
    # A partial request must time out on the serial shim, leaving it free for the next one.
    with socket.create_connection(('127.0.0.1', 8123), timeout=20) as idle:
        started = time.monotonic()
        idle.sendall(b'POST /v1/chat/completions HTTP/1.0\r\n')
        assert idle.recv(1) == b'' and time.monotonic() - started >= 9

for path, status in [('/unapproved', 400), ('/v1/chat/completions', 403)]:
    conn = http.client.HTTPConnection('127.0.0.1', 8123, timeout=5)
    conn.request('POST', path, json.dumps({'model': 'wrong', 'messages': [], 'stream': True}))
    assert conn.getresponse().status == status
    conn.close()
assert Path('/tmp/home/.local/state/codeninja/sessions').is_dir()
Path(role + '.passed').write_text('isolated')
print('checked', role)
