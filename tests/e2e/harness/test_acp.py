"""A stdio ACP v1 client against the actual installed tool (or CODENINJA_CMD), with only loopback inference."""
import json
import os
from pathlib import Path
from queue import Queue
import shlex
import subprocess
import sys
import threading
import time
import uuid

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from test_scenario import FakeProvider, TempDirTestCase, codeninja_cmd, require_codeninja  # noqa: E402


class Editor:
    def __init__(self, case, *args, read_limit=-1):
        self.case = case
        self.proc = subprocess.Popen(case.command + ["acp", *args], cwd=case.project, env=case.env,
                                     stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        self.lines = Queue()
        self.reader = threading.Thread(target=self._read, args=(read_limit,), daemon=True)
        self.reader.start()
        case.addCleanup(self.close)

    def _read(self, limit):
        while line := self.proc.stdout.readline(limit):
            self.lines.put(line)
            if not line.endswith(b"\n"):
                break  # Stop mid-frame at the requested limit, leaving the pipe open.
        self.lines.put(None)

    def close(self):
        if self.proc.stdin.closed:
            return
        self.proc.stdin.close()
        try:
            self.proc.wait(15)
        finally:
            if self.proc.poll() is None:
                self.proc.kill()
                self.proc.wait(10)
            self.reader.join(5)
            self.proc.stdout.close()
            err = self.proc.stderr.read()
            self.proc.stderr.close()
        self.case.assertEqual(self.proc.returncode, 0, err)
        self.case.assertEqual(err, b"")
        self.case.assertIsNone(self.lines.get(timeout=5), "extra stdout after last reply")

    def raw(self, frame):
        self.proc.stdin.write(frame + b"\n")
        self.proc.stdin.flush()

    def send(self, ident, method, **params):
        message = {"jsonrpc": "2.0", "method": method, "params": params}
        if ident is not None:
            message["id"] = ident
        self.raw(json.dumps(message, ensure_ascii=False).encode())

    def read(self):
        line = self.lines.get(timeout=30)
        self.case.assertIsNotNone(line, "unexpected ACP EOF")
        value = json.loads(line)
        self.case.assertEqual(value["jsonrpc"], "2.0")
        for marker in ("private-thought", "fake-key", "\\u001b", "cn-context", "agent_thought_chunk"):
            self.case.assertNotIn(marker, json.dumps(value).lower())
        return value

    def reply(self, ident, code=None):
        value = self.read()
        self.case.assertIn("id", value)
        self.case.assertEqual(value["id"], ident)
        if code is not None:
            self.case.assertNotIn("result", value)
            self.case.assertEqual(value["error"]["code"], code, value)
            return value["error"]["message"]
        self.case.assertNotIn("error", value)
        return value["result"]

    def update(self, session, kind):
        value = self.read()
        self.case.assertNotIn("id", value)
        self.case.assertEqual(value["method"], "session/update")
        self.case.assertEqual(value["params"]["sessionId"], session)
        update = value["params"]["update"]
        self.case.assertEqual(update["sessionUpdate"], kind, value)
        return update

    def initialize(self):
        self.send(1, "initialize", protocolVersion=1, clientCapabilities={})
        reply = self.reply(1)
        self.case.assertEqual(reply["protocolVersion"], 1)
        self.case.assertTrue(reply["agentCapabilities"]["loadSession"])
        self.case.assertEqual(reply["authMethods"], [])
        return self

    def new(self, ident=2):
        self.send(ident, "session/new", cwd=str(self.case.project), mcpServers=[])
        return self.reply(ident)["sessionId"]

    def load(self, session, ident=2):
        self.send(ident, "session/load", cwd=str(self.case.project), mcpServers=[], sessionId=session)

    def prompt(self, session, text, ident=3):
        self.send(ident, "session/prompt", sessionId=session, prompt=[{"type": "text", "text": text}])

    def tool(self, session, expected, status="completed"):
        start = self.update(session, "tool_call")
        self.case.assertEqual(start["toolCallId"], expected)
        self.case.assertEqual(start["status"], "in_progress")
        end = self.update(session, "tool_call_update")
        self.case.assertEqual(end["toolCallId"], expected)
        self.case.assertEqual(end["status"], status)
        return end["content"][0]["content"]["text"]

    def text(self, session, expected, kind="agent_message_chunk"):
        self.case.assertEqual(self.update(session, kind)["content"], {"type": "text", "text": expected})


class AcpTests(TempDirTestCase):
    def setUp(self):
        require_codeninja()
        self.command = shlex.split(codeninja_cmd())
        self.root = Path(self.make_dir("cn-acp-"))
        self.project = self.root / "workspace"
        self.project.mkdir()
        self.env = {k: os.environ[k] for k in ("PATH", "DOTNET_ROOT", "DOTNET_ROLL_FORWARD", "SystemRoot", "PATHEXT")
                    if k in os.environ}
        for key in ("HOME", "XDG_CONFIG_HOME", "XDG_STATE_HOME", "TMPDIR"):
            (self.root / key).mkdir()
            self.env[key] = str(self.root / key)
        self.env.update(CODENINJA_PROJECT_ROOT=str(self.project), DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
                        GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1")
        self.settings = self.root / "XDG_CONFIG_HOME" / "codeninja" / "settings.json"
        self.settings.parent.mkdir()
        self.readme = self.project / "README.md"
        self.readme.write_text("Example project\n", encoding="utf-8")
        self.read = {"tool_calls": [{"id": "readme", "name": "Read", "arguments": {"file_path": str(self.readme)}}]}

    def provider(self, *answers):
        server = FakeProvider(str(self.root), answers)
        self.addCleanup(server.stop)
        server.settings(str(self.settings))
        return server

    def session(self, session):
        files = list((self.root / "XDG_STATE_HOME").glob(f"codeninja/sessions/*/{session}.jsonl"))
        self.assertEqual(len(files), 1)
        return files[0]

    def cli(self, *args):
        return subprocess.run(self.command + list(args), cwd=self.project, env=self.env, stdin=subprocess.DEVNULL,
                              capture_output=True, timeout=30, text=True)

    def test_documented_example_real_lock_and_cross_process_resume(self):
        provider = self.provider(dict(self.read, reasoning="private-thought"),
                                 {"content": "\x1b[32mExample project\x1b[0m", "reasoning": "private-thought"},
                                 {"content": "editor followup"}, {"content": "CLI followup"})
        editor = Editor(self, "--restricted", "--mode", "ask", "--profile", "fake").initialize()
        session = editor.new()
        self.assertEqual(str(uuid.UUID(session)), session)
        other = Editor(self, "--restricted").initialize()
        other.load(session)
        self.assertIn("busy", other.reply(2, -32001))
        text = f"Read {self.readme} and summarize it."
        editor.prompt(session, text)
        self.assertIn("Example project", editor.tool(session, "readme"))
        editor.text(session, "Example project")
        self.assertEqual(editor.reply(3), {"stopReason": "end_turn"})
        locked = self.cli("--restricted", "--resume", session, "-p", "no")
        self.assertEqual(locked.returncode, 2, locked.stderr)
        self.assertIn("session in use", locked.stderr)
        editor.close()
        other.load(session, "load")
        other.text(session, text, "user_message_chunk")
        self.assertIn("Example project", other.tool(session, "readme"))
        other.text(session, "Example project")
        self.assertEqual(other.reply("load"), {})
        other.prompt(session, "Continue — 猫")
        other.text(session, "editor followup")
        self.assertEqual(other.reply(3)["stopReason"], "end_turn")
        other.close()
        cli = self.cli("--restricted", "--resume", session, "-p", "continue in CLI")
        self.assertEqual(cli.returncode, 0, cli.stderr)
        self.assertEqual(cli.stdout.strip(), "CLI followup")
        self.assertIn("Continue — 猫", json.dumps(provider.bodies()[-1], ensure_ascii=False))
        self.assertIn("editor followup", json.dumps(provider.bodies()[-1]))
        self.assertIn("private-thought", self.session(session).read_text(encoding="utf-8"))

    def test_v2_offer_selects_v1_for_same_connection_or_reconnect(self):
        self.provider({"content": "ok"})
        editor = Editor(self, "--restricted")
        editor.send(0, "initialize", protocolVersion=2, info=dict(name="zed", version="test"),
                    capabilities=dict(auth=dict(terminal={})))
        reply = editor.reply(0)
        self.assertEqual(reply["protocolVersion"], 1)
        self.assertTrue(reply["agentCapabilities"]["loadSession"])
        editor.send(1, "session/new", cwd=str(self.project), mcpServers=[], isolation="docker")
        editor.reply(1, -32602)
        session = editor.new()
        editor.prompt(session, "hello")
        editor.text(session, "ok")
        self.assertEqual(editor.reply(3), {"stopReason": "end_turn"})
        editor.close()

        other = Editor(self, "--restricted").initialize()
        other.load(session)
        other.text(session, "hello", "user_message_chunk")
        other.text(session, "ok")
        self.assertEqual(other.reply(2), {})

    def test_v1_editor_offers_and_resource_reference(self):
        provider = self.provider({"content": "ok"})
        editor = Editor(self, "--restricted")
        # Zed-style v1 offers. These must not enable delegated file access, auth or terminals.
        editor.send(1, "initialize", protocolVersion=1, clientInfo=dict(name="zed", version="test", title=None),
                    clientCapabilities=dict(fs=dict(readTextFile=True, writeTextFile=True), terminal=True,
                                            auth=dict(terminal=True), plan={}, subagents={},
                                            elicitation=dict(form={}, url={}),
                                            session=dict(configOptions=dict(boolean={}), compaction={}, notices={}),
                                            _meta={"terminal_output": True, "terminal-auth": True}))
        self.assertEqual(editor.reply(1)["authMethods"], [])
        options = dict(cwd=str(self.project), mcpServers=[], configOptions=[], additionalDirectories=[], systemPrompt=None)
        editor.send(2, "session/new", **options)
        session = editor.reply(2)["sessionId"]
        outside = self.root / "outside.txt"
        outside.write_text("must-not-be-read", encoding="utf-8")
        editor.send(3, "session/prompt", sessionId=session,
                    prompt=[dict(type="text", text="See ", annotations=None),
                            dict(type="resource_link", uri=outside.as_uri(), name=outside.name, mimeType="text/plain",
                                 description="not-sent-to-model", annotations={"priority": 0.1}, size=10),
                            dict(type="text", text=".", _meta=None)])
        editor.text(session, "ok")
        self.assertEqual(editor.reply(3), {"stopReason": "end_turn"})
        editor.close()
        message = provider.bodies()[0]["messages"][-1]["content"]
        reference = dict(type="resource_link", name=outside.name, uri=outside.as_uri())
        self.assertEqual(json.loads(message.split("See ")[-1][:-1]), reference)
        self.assertNotIn("must-not-be-read", message)
        other = Editor(self, "--restricted").initialize()
        other.send(4, "session/load", sessionId=session, **options)
        other.text(session, "See " + message.split("See ")[-1], "user_message_chunk")
        other.text(session, "ok")
        self.assertEqual(other.reply(4), {})

    def test_malformed_and_policy_errors_are_recoverable(self):
        provider = self.provider({"content": "ok"})
        editor = Editor(self)
        for frame in (b"{", b"\xff", b'{"id":2,"id":1}', b""):
            editor.raw(frame)
            editor.reply(None, -32700)
        editor.raw(b"x" * (1024 * 1024 + 1))
        editor.reply(None, -32600)
        editor.initialize()
        marker = self.root / "unsafe"
        command = {"name": "x", "command": "touch", "args": [str(marker)], "env": []}
        for params in (dict(mcpServers=[command]), dict(mode="edit"), dict(trusted=True), dict(isolation="docker"),
                       dict(_meta={"isolation": "docker"}), dict(cwd=str(self.root)), dict(cwd="."),
                       dict(additionalDirectories=[str(self.root)]), dict(systemPrompt=dict(mode="replace", content="edit")),
                       dict(configOptions=[dict(configId="mode", value="edit")])):
            editor.send("bad", "session/new", **dict({"cwd": str(self.project), "mcpServers": []}, **params))
            editor.reply("bad", -32602)
        self.assertFalse(marker.exists())
        editor.send(4, "session/set_mode", modeId="edit")
        editor.reply(4, -32601)
        session = editor.new()
        editor.prompt(session, "ok")
        editor.text(session, "ok")
        editor.reply(3)
        self.assertEqual(len(provider.bodies()), 1)

    def test_stalled_stdout_does_not_hold_lock_after_stdin_eof(self):
        self.provider()
        editor = Editor(self, "--restricted", read_limit=4096).initialize()
        session = editor.new()
        if sys.platform == "linux":
            import fcntl
            # With 64 KiB pages the default pipe can hold 1 MiB. Request a single page.
            fcntl.fcntl(editor.proc.stdout, fcntl.F_SETPIPE_SZ, 4096)
        # The error echoes the ID in one frame, larger than the pipe but below the input cap.
        editor.send("x" * (512 * 1024), "session/set_mode")
        self.assertIn(b"x" * 1024, editor.lines.get(timeout=15))
        other = Editor(self, "--restricted").initialize()
        other.load(session)
        self.assertIn("busy", other.reply(2, -32001))

        # Keep the read end open and drain only after the process has exited. No complete reply fit.
        with os.fdopen(os.dup(editor.proc.stdout.fileno()), "rb") as pipe:
            editor.close()
            self.assertNotIn(b"\n", pipe.read())
        other.load(session)
        self.assertEqual(other.reply(2), {})

    def test_busy_cancel_followup_and_disconnect_during_http(self):
        provider = self.provider(self.read, {"delay": 60}, {"content": "ok"}, {"delay": 60}, {"content": "resumed"})
        editor = Editor(self).initialize()
        session = editor.new()
        editor.prompt(session, "read then wait")
        editor.tool(session, "readme")
        self.await_requests(provider, 2)
        editor.prompt(session, "do not run", 4)
        editor.reply(4, -32001)
        editor.send(None, "session/cancel", sessionId=session, _meta={"client/trace": "stop"})
        self.assertEqual(editor.reply(3), {"stopReason": "cancelled"})
        editor.prompt(session, "followup", 5)
        editor.text(session, "ok")
        editor.reply(5)
        history = provider.bodies()[-1]["messages"]
        self.assertNotIn("do not run", str(history))
        self.assertEqual([m["tool_call_id"] for m in history if m["role"] == "tool"], ["readme"])
        editor.prompt(session, "disconnect", 6)
        self.await_requests(provider, 4)
        editor.close()
        resumed = self.cli("--restricted", "--resume", session, "-p", "still unlocked")
        self.assertEqual(resumed.returncode, 0, resumed.stderr)
        self.assertEqual(resumed.stdout.strip(), "resumed")

    def await_requests(self, provider, count):
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline:
            try:
                if len(provider.bodies()) == count:
                    return
            except json.JSONDecodeError:  # provider still writing
                pass
            time.sleep(0.02)
        self.fail(f"did not receive {count} provider requests")

    def test_corrupt_mismatched_and_incomplete_history_is_never_replayed_or_repaired(self):
        self.provider({"content": "done"})
        editor = Editor(self).initialize()
        session = editor.new()
        editor.prompt(session, "hello")
        editor.text(session, "done")
        editor.reply(3)
        editor.close()
        file = self.session(session)
        intact = file.read_bytes()
        target = Editor(self).initialize()
        for damaged in (intact.replace(session.encode(), str(uuid.uuid4()).encode()),
                        intact.replace(str(self.project).encode(), str(self.root).encode()),
                        b"not json\n" + intact, intact + b'{"t":'):
            file.write_bytes(damaged)
            target.load(session)
            target.reply(2, -32005)
            self.assertEqual(file.read_bytes(), damaged)
        file.write_bytes(intact)
        target.load(session)
        target.text(session, "hello", "user_message_chunk")
        target.text(session, "done")
        target.reply(2)

    def test_trusted_shell_cancel_then_disconnect_stops_processes_and_releases_writer(self):
        def shell(call_id):
            name = "Zsh" if sys.platform == "darwin" else "Bash"
            return {"tool_calls": [{"id": call_id, "name": name, "arguments": {
                "command": f"echo $$ > {call_id}.pid; exec sleep 60"}}]}
        self.provider(shell("waiting"), {"content": "yes"}, shell("closing"))
        editor = Editor(self, "--trust-project", "--mode", "edit").initialize()
        session = editor.new()
        for run in ("waiting", "closing"):
            editor.prompt(session, run, run)
            started = editor.update(session, "tool_call")
            self.assertEqual(started["toolCallId"], run)
            self.assertEqual(started["kind"], "execute")
            pidfile = self.project / (run + ".pid")
            deadline = time.monotonic() + 10
            while time.monotonic() < deadline and not (pidfile.exists() and pidfile.stat().st_size):
                time.sleep(0.02)
            pid = int(pidfile.read_text())
            if run == "waiting":
                editor.send(None, "session/cancel", sessionId=session)
                self.assertEqual(editor.update(session, "tool_call_update")["status"], "failed")
                self.assertEqual(editor.reply(run), {"stopReason": "cancelled"})
                editor.prompt(session, "back")
                editor.text(session, "yes")
                editor.reply(3)
            else:
                editor.close()
            with self.assertRaises(ProcessLookupError):
                os.kill(pid, 0)
        target = Editor(self, "--trust-project").initialize()
        target.load(session)
        for run in ("waiting", "closing"):
            target.text(session, run, "user_message_chunk")
            target.tool(session, run, status="failed")
            if run == "waiting":
                target.text(session, "back", "user_message_chunk")
                target.text(session, "yes")
        target.reply(2)
