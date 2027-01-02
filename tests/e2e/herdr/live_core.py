"""Opt-in real Core PTYs: CODENINJA_CMD=/path/to/codeninja python3 -B tests/e2e/herdr/live_core.py -v"""
import json
import os
from pathlib import Path
import shlex
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
import uuid
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "harness"))
from test_scenario import FakeProvider, codeninja_cmd, read_jsonl  # noqa: E402


@unittest.skipUnless(sys.platform in ("darwin", "linux"), "Core interactive runners require macOS or Linux")
class LiveCore(unittest.TestCase):
    def setUp(self):
        cmd = codeninja_cmd()
        ninja = shutil.which(cmd)
        if ninja is None:
            args = shlex.split(cmd)
            ninja = shutil.which(args[0]) if len(args) == 1 else None
        self.assertTrue(ninja, "CODENINJA_CMD must be a single executable")

        tmp = tempfile.TemporaryDirectory(dir="/var/tmp", prefix="cn-hc-")
        self.addCleanup(tmp.cleanup)
        root = self.root = Path(tmp.name).resolve()
        self.project = root / "test repo"
        self.project.mkdir()
        tools = {name: shutil.which(name) for name in ("hc", "git", "bash", "rg")}
        tools.update(codeninja=ninja, python3=sys.executable)
        for name, tool in tools.items():
            self.assertTrue(tool, f"{name} required on PATH")
            (root / name).symlink_to(Path(tool).absolute())
        # Never pass the calling terminal's session, socket, shell startup files, credentials or runner PATH.
        self.env = {
            "HOME": str(root), "TMPDIR": str(root), "SHELL": "/bin/sh", "PATH": f"{root}:/usr/bin:/bin",
            "HC_SESSION": "cn-" + uuid.uuid4().hex[:12], "HC_SOCKET": str(root / "run" / "test.sock"),
            "XDG_RUNTIME_DIR": str(root / "run"), "HERDR_APP_HOME": str(root / "app"),
        }
        for name in ("config", "state", "cache", "data"):
            self.env[f"XDG_{name.upper()}_HOME"] = str(root / name)
        for name in ("DOTNET_ROOT", "DOTNET_ROOT_ARM64", "DOTNET_ROOT_X64"):
            if name in os.environ:
                self.env[name] = os.environ[name]
        (root / "run").mkdir(mode=0o700)
        subprocess.run(["git", "init", "-q"], env=self.env, cwd=self.project, check=True)

    def hc(self, *args):
        proc = subprocess.run([self.root / "hc", "--json", *args], cwd=self.project, env=self.env,
                              stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=20)
        self.assertEqual(proc.returncode, 0, f"hc {args}: {proc.stderr} {proc.stdout}")
        return json.loads(proc.stdout)

    def start(self, responses, *, runner=None, panel=None, window=False):
        with patch.dict(os.environ, self.env, clear=True):
            self.provider = FakeProvider(self.root, responses)
        self.addCleanup(self.provider.stop)
        settings = self.root / "config" / "codeninja" / "settings.json"
        settings.parent.mkdir(parents=True)
        self.provider.settings(settings)
        config = json.loads(settings.read_text(encoding="utf-8"))
        config["herdr"] = {"panes": window or runner is not None}
        config["tmux"] = {"enabled": False}
        if panel is not None:
            config["herdr"]["panel"] = panel
        if runner:
            fake = self.root / runner
            shutil.copyfile(Path(__file__).with_name("fake_runner.py"), fake)
            fake.chmod(0o700)
            config["agents"] = {runner: {"interactive": True}}
            config["profiles"].append({"name": runner, "type": "sub", "provider": runner})
        settings.write_text(json.dumps(config), encoding="utf-8")

        # Explicit start uses this environment, not Core's automatic login-shell capture.
        self.addCleanup(self.hc, "server", "stop")
        self.hc("server", "start")
        self.assertTrue(Path(self.env["HC_SOCKET"]).is_socket())
        self.assertEqual(self.addresses(), set())
        argv = [str(self.root / "codeninja"), "--trust-project", "--mode", "ask", "--profile", "fake"]
        if window:
            self.open_window(argv)
        else:
            self.parent = self.hc("run", "--bg", "--cwd", str(self.project), "--", *argv)["address"]
        return self.status("idle")

    def open_window(self, argv):
        from fake_app import FakeApp

        install = subprocess.run([self.root / "codeninja", "integration", "install", "herdr-app"], cwd=self.project,
                                 env=self.env, stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=20)
        self.assertEqual(install.returncode, 0, install.stderr)
        # Hold the shell until its actual Core address is in both the layout document and the window.
        self.parent = self.hc("run", "--bg", "--cwd", str(self.project), "--label", "herdr.space=sp", "--label", "herdr.tab=tb",
                              "--label", "herdr.launch=p7", "--", "/bin/sh", "-c", 'read -r go && exec "$@"', "sh", *argv)["address"]
        self.app = FakeApp(self.root / "app", self.project, self.parent)
        self.addCleanup(self.app.close)
        request = {"jsonrpc": "2.0", "id": 1, "method": "doc.set",
                   "params": {"name": "herdr-app", "version": 0, "value": self.app.document}}
        seeded = subprocess.run([self.root / "hc", "connect"], env=self.env, cwd=self.project, input=json.dumps(request) + "\n",
                                capture_output=True, text=True, timeout=20)
        self.assertEqual(seeded.returncode, 0, seeded.stderr)
        self.assertEqual(json.loads(seeded.stdout).get("result"), {"version": 1}, seeded.stdout)
        self.hc("keys", self.parent, "Enter")

    def exit_repl(self):
        self.hc("send", self.parent, "/exit")
        exited = self.wait_for("REPL exit", lambda: self.hc("get", self.parent), lambda t: t["state"] == "finished")
        self.assertEqual(exited["exit_code"], 0)
        self.assertIsNone(exited["status"])

    def addresses(self):
        return {t["address"] for t in self.hc("ls", "--all")["terminals"]}

    def wait_for(self, label, read, ready):
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            value = read()
            if ready(value):
                return value
            time.sleep(0.1)
        screen = self.hc("read", self.parent)["text"]
        self.fail(f"Timed out waiting for {label}; last result: {value}; parent: {screen[-1500:]}")

    def status(self, state):
        terminal = self.wait_for(state, lambda: self.hc("get", self.parent),
                                 lambda t: (t.get("status") or {}).get("state") == state or t["state"] == "finished")
        if terminal["state"] != "live":
            self.fail(f"REPL exited before {state}: {self.hc('read', self.parent)['text'][-1500:]}")
        self.assertEqual(terminal["status"]["app"], "codeninja")
        return terminal

    def test_panel_discovery_and_blocked_status(self):
        initial = self.start([{"delay": 2, "content": "Ordinary reply"}], panel=True)
        channel = initial["labels"]["codeninja.bridge"]
        self.assertRegex(channel, r"^[0-9a-f]{32}$")
        live = self.root / "app" / "codeninja-live" / channel
        snapshot = json.loads((live / "snapshot.json").read_text(encoding="utf-8"))
        self.assertEqual((snapshot["terminal"], snapshot["channel"]), (self.parent, channel))
        self.hc("send", self.parent, "Private prompt")
        working = self.status("working")
        self.assertGreater(self.status("idle")["turn"], working["turn"])
        self.hc("send", self.parent, "/fork")
        blocked = self.status("blocked")["status"]
        self.assertEqual(blocked["kind"], "question")
        self.assertNotIn("Private prompt", str(blocked))
        self.hc("keys", self.parent, "Enter")  # Cancel the turn picker.
        self.status("idle")
        self.exit_repl()
        self.assertFalse(live.exists())

    def panel_json(self, filename, label, ready):
        def read():
            if time.monotonic() >= self.next_ping:
                pending = self.live / "ping.tmp"
                pending.write_text(str(time.time_ns() // 1_000_000), encoding="ascii")
                pending.replace(self.live / "ping")
                self.next_ping = time.monotonic() + 2
            try:
                return json.loads((self.live / filename).read_text(encoding="utf-8"))
            except FileNotFoundError:
                return None

        return self.wait_for(label, read, lambda data: data is not None and ready(data))

    def panel_action(self, session, action, text, **fields):
        request = {"version": 1, "channel": self.live.name, "id": uuid.uuid4().hex,
                   "session": session, "action": action, "text": text, **fields}
        with (self.live / "request.json").open("x", encoding="utf-8") as f:
            json.dump(request, f)
        response = self.panel_json("response.json", f"{action} response", lambda data: data["id"] == request["id"])
        self.assertIsNone(response["error"])

    def test_panes_open_chat_and_answer_in_process_child(self):
        initial = self.start([
            {"content": "Side reply"},
            {"tool_calls": [{"name": "Agent", "arguments": {"description": "Port selection", "prompt": "Select a port", "model": "fake"}}]},
            {"tool_calls": [{"name": "RequestInput", "arguments": {"question": "Which port?"}}]},
            {"content": "ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: 1"},
            {"content": "Child complete"},
            {"content": "Main complete"},
        ], window=True)
        commands = [{"do": "pane.split", "args": {"pane": "p7", "direction": "down", "mod": "codeninja", "props": {"chatFor": self.parent}}},
                    {"do": "pane.focus", "args": {"pane": "p7"}}]
        self.wait_for("chat split and focus restoration", lambda: self.app.commands, lambda calls: len(calls) >= 2)
        self.assertEqual(self.app.commands, commands)
        self.assertEqual(self.app.focus, "p7")
        self.live = self.root / "app" / "codeninja-live" / initial["labels"]["codeninja.bridge"]
        self.next_ping = 0
        panel = self.panel_json("snapshot.json", "idle chat", lambda data: data["state"] == "idle")
        self.assertEqual((panel["terminal"], panel["channel"]), (self.parent, self.live.name))
        self.assertTrue(panel["autoChat"])
        session = panel["session"]
        self.panel_action(session, "chat", "@main Side question")
        chat = self.panel_json("snapshot.json", "chat reply", lambda data: len(data["messages"]) >= 2)
        self.assertEqual([(m["from"], m["text"]) for m in chat["messages"]], [("operator", "@main Side question"), ("main", "Side reply")])

        self.hc("send", self.parent, "Delegate the task.")
        pending = self.panel_json("snapshot.json", "pending question", lambda data: data["state"] == "blocked" and data["questions"])
        question, = pending["questions"]
        self.assertEqual((question["agent"], question["text"], question["options"]), ("agent-1", "Which port?", ["8080", "9090"]))
        self.assertEqual(self.status("blocked")["status"]["kind"], "question")
        # The app's sidebar lists live children by Core parent, not by the panel's member list.
        child, = self.addresses() - {self.parent}
        helper = self.hc("get", child)
        self.assertEqual((helper["parent"], helper["state"]), (self.parent, "live"))
        self.assertRegex(helper["name"], r"^agent-1-")
        self.assertRegex(pending["agentGroup"], r"^[0-9a-f]{32}$")
        self.assertEqual(helper["labels"]["codeninja.agent"], pending["agentGroup"] + ":agent-1")
        self.assertNotIn(session, str(helper["labels"]))
        self.assertNotIn("Select a port", str(helper))
        self.wait_for("child feed", lambda: self.hc("read", child)["text"], lambda text: "Select a port" in text)
        self.panel_action(session, "answer", "2", question=question["id"])
        self.wait_for("delegation", lambda: self.hc("read", self.parent)["text"], lambda text: "Main complete" in text)
        self.status("idle")
        answer = self.provider.bodies()[4]["messages"][-1]
        self.assertEqual(answer["role"], "tool")
        self.assertIn("9090", answer["content"])

        self.hc("send", self.parent, "/clear")
        self.wait_for("helper removed", self.addresses, lambda ids: ids == {self.parent})
        fresh = self.panel_json("snapshot.json", "new session", lambda data: data["session"] != session and data["state"] == "idle")
        self.assertEqual(fresh["questions"], [])
        self.assertNotEqual(fresh["agentGroup"], pending["agentGroup"])
        self.status("idle")
        self.exit_repl()
        self.assertEqual(self.app.commands, commands)  # No second split on a session change.
        self.assertFalse(self.live.exists())

    def test_first_question_waits_for_chat_to_connect(self):
        initial = self.start([
            {"tool_calls": [{"name": "Agent", "arguments": {"description": "Port selection", "prompt": "Select a port", "model": "fake"}}]},
            {"tool_calls": [{"name": "RequestInput", "arguments": {"question": "Which port?"}}]},
            {"content": "ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: 1"},
            {"content": "Child complete"},
            {"content": "Main complete"},
        ], window=True)
        self.live = self.root / "app" / "codeninja-live" / initial["labels"]["codeninja.bridge"]
        self.hc("send", self.parent, "Delegate the task.")
        # Don't send a heartbeat until the question fork has already run.
        self.wait_for("question fork", self.provider.bodies, lambda requests: len(requests) >= 3)
        self.next_ping = 0
        pending = self.panel_json("snapshot.json", "first question", lambda data: data["questions"])
        question, = pending["questions"]
        self.panel_action(pending["session"], "answer", "2", question=question["id"])
        self.status("idle")
        self.assertIn("9090", self.provider.bodies()[3]["messages"][-1]["content"])
        self.exit_repl()

    def test_explicit_panel_false_suppresses_automatic_chat(self):
        initial = self.start([], window=True, panel=False)
        self.assertNotIn("codeninja.bridge", initial["labels"])
        self.exit_repl()
        self.assertEqual(self.app.commands, [])
        self.assertFalse((self.root / "app" / "codeninja-live").exists())

    def test_cancel_submitted_turn_without_osc_sends_escape_not_ctrl_c(self):
        self.start([{"tool_calls": [{"name": "Agent", "arguments": {
            "description": "Cancellation", "prompt": "wait for cancellation", "model": "claude"}}]}], runner="claude")
        self.hc("send", self.parent, "Delegate the task.")
        self.wait_for("matching submission hook", (self.root / "submitted").exists, bool)
        child, = self.addresses() - {self.parent}
        self.assertIsNone(self.hc("get", child)["status"])
        self.hc("keys", self.parent, "ctrl+c")
        key = self.root / "cancel-key"
        self.wait_for("runner cancellation", lambda: key.read_bytes() if key.exists() else None, bool)
        self.assertEqual(key.read_bytes(), b"\x1b")
        self.status("idle")
        self.exit_repl()

    def test_interactive_claude(self):
        self.interactive_runner("claude")

    def test_interactive_agy(self):
        self.interactive_runner("agy")

    def interactive_runner(self, runner):
        task = "Echo this literally:\n'quoted' \"$HOME\"; $(printf unexpected) | `pwd` &"
        mention = "Check the second line"
        window = runner == "claude"  # Exercise the same runner path with and without the App.
        initial = self.start([
            {"tool_calls": [{"name": "Agent", "arguments": {"description": "Echo task", "prompt": task, "model": runner}}]},
            {"content": "Delegation complete"},
            {"tool_calls": [{"name": "ChatPost", "arguments": {"text": mention, "mentions": ["agent-1"]}}]},
            {"content": "Mention complete"},
        ], runner=runner, window=window)
        self.hc("send", self.parent, "Delegate the task.")
        self.wait_for("delegation", lambda: self.hc("read", self.parent)["text"], lambda text: "Delegation complete" in text)
        self.status("idle")
        result = self.provider.bodies()[1]["messages"][-1]
        self.assertEqual(result["role"], "tool")
        prompt = ("CodeNinja task:\n" if runner == "agy" else "") + task
        self.assertIn(f"{runner} task: {prompt}", result["content"])

        # No shell feed/chat viewers; this is the terminal.run child opened over hc connect.
        child, = self.addresses() - {self.parent}
        terminal = self.hc("get", child)
        self.assertEqual(terminal["parent"], self.parent)
        self.assertEqual(terminal["cwd"], str(self.project))
        self.assertRegex(terminal["labels"]["codeninja.runner"], r"^[0-9a-f]{32}$")
        if window:
            live = self.root / "app" / "codeninja-live" / initial["labels"]["codeninja.bridge"]
            snapshot = json.loads((live / "snapshot.json").read_text(encoding="utf-8"))
            self.assertEqual(terminal["labels"]["codeninja.agent"], snapshot["agentGroup"] + ":agent-1")
        else:
            self.assertNotIn("codeninja.agent", terminal["labels"])
        for key in ("keep", "notify", "die_with_parent", "rm"):
            self.assertEqual(terminal[key], key in ("die_with_parent", "rm"), key)
        self.assertNotIn("Echo this literally", str(terminal))
        self.assertNotIn("--settings", str(terminal))

        self.hc("send", self.parent, "Mention the reviewer.")
        self.wait_for("chat wake", lambda: self.hc("read", child)["text"], lambda text: f"{runner} ready" in text)
        self.status("idle")
        self.assertEqual(self.hc("get", child)["pid"], terminal["pid"])
        transcript, = (self.root / "state" / "codeninja" / "sessions").glob("*/*.1.jsonl")

        def replies():
            return [row["msg"]["contents"][0]["text"] for row in read_jsonl(transcript) if row["t"] == "msg"]

        # The runner can print 'ready' just before CodeNinja persists the second Stop.
        messages = self.wait_for("wake transcript", replies, lambda rows: len(rows) >= 4)
        wake = messages[2]
        self.assertIn(mention, wake)
        self.assertEqual(messages, [task, f"{runner} task: {prompt}", wake, f"{runner} wake: {wake}"])

        # Clear while the parent remains alive, so Core's die_with_parent cannot mask missing cleanup.
        self.hc("send", self.parent, "/clear")
        self.wait_for("runner removed", self.addresses, lambda ids: ids == {self.parent})
        self.status("idle")
        self.exit_repl()


if __name__ == "__main__":
    unittest.main()
