#!/usr/bin/env python3
"""Build and exercise the real Docker isolation backend with a scripted loopback gateway only."""
from contextlib import contextmanager
from http.server import ThreadingHTTPServer
import json
import os
from pathlib import Path
import select
import shutil
import signal
import socket
import subprocess
import sys
import tempfile
import threading
import time

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
sys.path.insert(0, str(ROOT / 'tests/e2e/harness'))
import fake_provider  # noqa: E402
import scenario  # noqa: E402


def build(tmp, env):
    docker = ['docker', 'build']
    # OrbStack ships Buildx outside Docker's system plugin directories. Never look in ~/.docker.
    bundled = Path('/Applications/OrbStack.app/Contents/MacOS/xbin/docker-buildx')
    if sys.platform == 'darwin' and bundled.is_file():
        docker = [str(bundled), 'build', '--load']
    subprocess.run(docker + ['--quiet', '-f', 'tests/isolation/Dockerfile', '-t', 'codeninja-isolation:1', '.'],
                   cwd=ROOT, env=env, check=True, timeout=900)
    artifacts = tmp / 'build'
    subprocess.run(['dotnet', 'build', 'src/CodeNinja', '--artifacts-path', artifacts, '-v:q'],
                   cwd=ROOT, env=env, check=True, timeout=300)
    return ['dotnet', str(artifacts / 'bin/CodeNinja/debug/CodeNinja.dll')]


def call(tool, **args):
    return {'tool_calls': [{'name': tool, 'arguments': args}]}


@contextmanager
def gateway(tmp, script, redirect=None):
    fake = fake_provider.FakeProvider(script, tmp / 'requests.jsonl')
    requests = []

    class Handler(fake_provider.make_handler(fake)):
        def log_message(self, *_):
            pass

        def do_POST(self):
            requests.append((self.path, self.headers.get('Authorization'), self.headers.get('Cookie')))
            if redirect:
                self.send_response(307)
                self.send_header('Location', f'http://127.0.0.1:{redirect}/unapproved')
                self.send_header('Content-Length', '0')
                self.end_headers()
                self.close_connection = True
            else:
                super().do_POST()

    with ThreadingHTTPServer(('127.0.0.1', 0), Handler) as server:
        worker = threading.Thread(target=server.serve_forever, args=(0.05,), daemon=True)
        worker.start()
        try:
            yield server.server_port, requests
        finally:
            server.shutdown()
            worker.join()
            assert all(request == ('/v1/chat/completions', None, None) for request in requests), requests


def run(tmp, env, cli, unix, tcp):
    repo = tmp / 'project with spaces'
    repo.mkdir()
    marker = tmp / 'host-only'
    marker.write_text('synthetic host marker')
    (repo / 'outside').symlink_to(marker)
    (repo / 'targets.json').write_text(json.dumps([str(marker), unix.getsockname(), tcp.getsockname()[1]]))
    shutil.copyfile(HERE / 'probe.py', repo / 'probe.py')
    (repo / '.claude').mkdir()
    hook = {'matcher': 'Bash|Write', 'hooks': [{'type': 'command', 'command': 'python3 probe.py hook'}]}
    (repo / '.claude/settings.json').write_text(json.dumps({'hooks': {'PreToolUse': [hook]}}))
    home = tmp / 'operator'
    home.mkdir()
    config = home / '.config/codeninja'
    config.mkdir(parents=True)
    (config / 'settings.json').write_text('invalid host configuration')
    # If a project-relative executable or inherited Docker context wins, the test must fail.
    (repo / 'docker').write_text('#!/bin/sh\ntouch host-exec\nexit 1\n')
    (repo / 'docker').chmod(0o755)
    runtime = dict(env, HOME=str(home), CODENINJA_PROJECT_ROOT=str(repo),
                   XDG_STATE_HOME=str(home / 'state'), XDG_CONFIG_HOME=str(home / '.config'),
                   PATH='.:{}'.format(env['PATH']), OPENAI_API_KEY='fake-secret', HOST_ONLY='synthetic',
                   SSH_AUTH_SOCK=unix.getsockname(), DOCKER_HOST='tcp://127.0.0.1:1',
                   HTTP_PROXY=f'http://127.0.0.1:{tcp.getsockname()[1]}')

    def containers():
        return set(subprocess.check_output(['docker', 'ps', '-aq', '--filter', 'name=codeninja-isolated-'],
                                           cwd=tmp, env=env, text=True, timeout=15).splitlines())

    existing = containers()

    def check_cleanup():
        assert not containers() - existing, 'container not removed'
        assert not (home / 'state').exists(), 'wrote session state outside Docker'
        assert not (repo / 'host-exec').exists(), 'ran a workspace binary on the host'
        assert marker.read_text() == 'synthetic host marker'
        assert not select.select([unix, tcp], [], [], 0)[0], 'host service contacted'

    def start(port, *options):
        argv = cli + ['isolated', '--proxy-port', str(port), '--model', 'fake-model', '--output-format', 'jsonl',
                      '-p', 'run fixture', *options]
        return subprocess.Popen(argv, cwd=repo, env=runtime, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                stderr=subprocess.PIPE, start_new_session=True, text=True)

    def finish(proc, success=True):
        try:
            out, err = proc.communicate(timeout=60)
        except BaseException:
            proc.terminate()
            proc.communicate(timeout=15)
            raise
        assert (proc.returncode == 0) == success, (proc.returncode, err, out[-3000:])
        assert 'fake-secret' not in out + err
        check_cleanup()
        return [json.loads(line) for line in out.splitlines()]

    # Deliberately give the real supervisor a writable bind while requesting ask. It must not
    # announce readiness, even before the .NET worker independently verifies its environment.
    mismatch = subprocess.run(
        ['docker', 'run', '--rm', '--pull=never', '--network=none', '--read-only', '--cap-drop=ALL',
         '--security-opt=no-new-privileges', '--user', f'{os.geteuid()}:{os.getegid()}',
         '--mount', f'type=bind,source={repo},target=/workspace,bind-recursive=disabled',
         'codeninja-isolation:1', 'fake-model', 'ask'],
        cwd=tmp, env=env, stdin=subprocess.DEVNULL, capture_output=True, timeout=30)
    assert mismatch.returncode != 0 and not mismatch.stdout and b'Workspace mount permissions' in mismatch.stderr, mismatch
    check_cleanup()
    print('PASS: ask refuses a mismatched writable mount before startup', flush=True)

    done = {'content': 'fixture done'}
    with gateway(tmp, [done]) as (port, requests):
        argv = cli + ['isolated', '--proxy-port', str(port), '--model', 'fake-model']
        session = scenario.Session(1, argv, repo, runtime, tmp)
        try:
            session.expect(30, 0.2)
            assert 'Project trust: restricted | Mode: ask | Isolation: docker' in session.since_mark()
            session.send('interactive probe')
            session.expect(30, 0.2)
            assert 'fixture done' in session.since_mark() and len(requests) == 1
        finally:
            session.close()
        assert session.exit_code == 0 and '--resume' not in session.since_mark()
        check_cleanup()
    print('PASS: interactive status, response and disposable exit', flush=True)

    permitted = call('Write', file_path='/workspace/permitted.txt', content='allowed')
    with gateway(tmp, [permitted, done]) as (port, requests):
        events = finish(start(port, '--mode', 'edit'))
        assert events[0]['mode'] == 'edit' and events[-1]['type'] == 'result' and len(requests) == 2, events
        assert (repo / 'permitted.txt').read_text() == 'allowed'
        assert not (repo / 'hook.passed').exists()
    print('PASS: restricted edit through the approved gateway', flush=True)

    denied = call('Write', file_path='/workspace/denied.txt', content='blocked')
    with gateway(tmp, [denied, done]) as (port, requests):
        events = finish(start(port))
        assert events[0]['mode'] == 'ask' and events[-1]['type'] == 'result', events
        assert any(e['type'] == 'toolResult' and e['outcome'] == 'blockedByGate' for e in events), events
        assert not (repo / 'denied.txt').exists()
    print('PASS: ask still blocks edits', flush=True)

    script = [call('Bash', command='python3 probe.py root'),
              call('Agent', description='test child isolation', prompt='run child probe'),
              call('Bash', command='python3 probe.py child'), {'content': 'child complete'}, done]
    with gateway(tmp, script) as (port, requests):
        events = finish(start(port, '--mode', 'edit', '--trust-project'))
        results = [e for e in events if e['type'] == 'toolResult']
        assert len(requests) == len(script) and events[-1]['type'] == 'result', results
        assert any(e.get('agentId') and 'checked child' in e['result'] for e in results), results
        for role in ['root', 'child', 'hook']:
            assert (repo / (role + '.passed')).read_text() == 'isolated', results
    print('PASS: real root, child and hook probes, host files, sockets, environment, network, model policy', flush=True)

    with gateway(tmp, []) as (port, requests):
        assert not finish(start(port, '--harness', 'minimal'), success=False)
        assert not finish(start(port, '--trust-project', '--harness', 'minimal', '--mode', 'plan'), success=False)
        assert not requests
    print('PASS: minimal requires project trust and rejects plan mode before provider access', flush=True)

    script = [denied, call('Bash', command='printf isolated > minimal.txt'), done]
    with gateway(tmp, script) as (port, requests):
        events = finish(start(port, '--mode', 'edit', '--trust-project', '--harness', 'minimal'))
        assert len(requests) == len(script) and events[-1]['type'] == 'result', events
        assert not (repo / 'denied.txt').exists()
        assert (repo / 'minimal.txt').read_text() == 'isolated'
        bodies = [json.loads(line)['body'] for line in (tmp / 'requests.jsonl').read_text().splitlines()[-len(script):]]
        for body in bodies:
            assert [tool['function']['name'] for tool in body['tools']] == ['Bash'], body['tools']
            assert body['messages'][0] == bodies[0]['messages'][0]
            assert 'probe.py' not in body['messages'][0]['content']
            assert '`Write`' not in body['messages'][0]['content']
    print('PASS: trusted minimal exposes only Bash, no map, fabricated Write cannot run', flush=True)

    with gateway(tmp, [], redirect=tcp.getsockname()[1]) as (port, requests):
        finish(start(port), success=False)
        assert requests
    print('PASS: gateway redirects never followed', flush=True)

    os.link(marker, repo / 'hardlink')
    with gateway(tmp, []) as (port, requests):
        assert not finish(start(port, '--mode', 'edit', '--trust-project'), success=False)
        assert not requests
    (repo / 'hardlink').unlink()
    print('PASS: unsafe workspace fails before tools with no local fallback', flush=True)

    with gateway(tmp, [call('Bash', command='touch running; sleep 120')]) as (port, requests):
        proc = start(port, '--mode', 'edit', '--trust-project')
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline and proc.poll() is None and not (repo / 'running').exists():
            time.sleep(0.05)
        proc.send_signal(signal.SIGINT)
        finish(proc, success=False)
        assert (repo / 'running').is_file() and (repo / 'permitted.txt').read_text() == 'allowed'
    print('PASS: interrupted shell, disposable container removed, user files retained', flush=True)


def main():
    if not __debug__ or os.geteuid() == 0:
        raise SystemExit('Run with assertions enabled and a non-root account with local Docker access.')
    with tempfile.TemporaryDirectory(prefix='cn-iso-') as name, socket.socket(socket.AF_UNIX) as unix, socket.socket() as tcp:
        tmp = Path(name).resolve()
        unix.bind(str(tmp / 'sock'))
        unix.listen()
        tcp.bind(('127.0.0.1', 0))
        tcp.listen()
        env = {'HOME': str(tmp), 'DOCKER_HOST': 'unix:///var/run/docker.sock',
               'DOTNET_CLI_TELEMETRY_OPTOUT': '1', 'DOTNET_NOLOGO': '1',
               'PATH': os.pathsep.join(p for p in os.get_exec_path() if os.path.isabs(p))}
        run(tmp, env, build(tmp, env), unix, tcp)


if __name__ == '__main__':
    main()
