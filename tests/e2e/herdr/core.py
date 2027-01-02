"""Offline Core/panel PTY tests: CODENINJA_CMD=/path/to/codeninja python3 -B tests/e2e/herdr/core.py -v"""
import base64
import hashlib
import json
import os
from pathlib import Path
import re
import shlex
import shutil
import subprocess
import sys
import time
import unittest
import uuid
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "harness"))
import scenario  # noqa: E402
from test_scenario import FakeProvider, TempDirTestCase, codeninja_cmd  # noqa: E402

WORKING = "state=working:app=codeninja"
IDLE = "state=idle:app=codeninja"
BLOCKED = "state=blocked:kind=question:app=codeninja"


@unittest.skipUnless(sys.platform in ("darwin", "linux"), "requires a Unix PTY")
class HerdrCore(TempDirTestCase):
    def start(self, responses, *, panel=False, trusted=True):
        command = codeninja_cmd()
        ninja = shutil.which(command)
        if ninja is None:
            argv = shlex.split(command)
            ninja = shutil.which(argv[0]) if len(argv) == 1 else None
        self.assertTrue(ninja, "CODENINJA_CMD must be a single executable")
        self.home = Path(self.make_dir("cn-e2e-core-"))
        self.project = self.home / "repo with spaces"
        self.project.mkdir()
        self.app = self.home / "herdr-app"
        self.app.mkdir(mode=0o700)
        self.label = self.home / "hc-label"
        hc = self.home / "hc"
        shutil.copyfile(Path(__file__).with_name("fake_hc.py"), hc)
        hc.chmod(0o700)
        # Resume is advertised only when codeninja itself can be found on PATH.
        (self.home / "codeninja").symlink_to(Path(ninja).absolute())
        env = {
            "HOME": str(self.home), "SHELL": "/bin/bash", "TERM": "xterm-256color",
            "PATH": str(self.home) + os.pathsep + os.environ["PATH"],
            "HERDR_APP_HOME": str(self.app), "CN_HC_LABEL": str(self.label),
            "HC_SESSION": "cn-" + uuid.uuid4().hex[:12], "HC_TERMINAL_ID": "t7",
            "XDG_RUNTIME_DIR": str(self.home / "runtime"),
        }
        (self.home / "runtime").mkdir(mode=0o700)
        for name in ("config", "state", "data", "cache"):
            env[f"XDG_{name.upper()}_HOME"] = str(self.home / name)
        for name in ("DOTNET_ROOT", "DOTNET_ROOT_ARM64", "DOTNET_ROOT_X64"):
            if name in os.environ:
                env[name] = os.environ[name]
        # Stop project discovery here even if the caller set TMPDIR inside another repository.
        subprocess.run(["git", "init", "-q"], env=env, cwd=self.project, check=True)
        with patch.dict(os.environ, env, clear=True):
            self.provider = FakeProvider(self.home, responses)
        self.addCleanup(self.provider.stop)
        settings = self.home / "config" / "codeninja" / "settings.json"
        settings.parent.mkdir(parents=True)
        self.provider.settings(settings)
        config = json.loads(settings.read_text(encoding="utf-8"))
        if panel:
            config["herdr"] = {"panel": True}
            config["profiles"][0]["contextWindow"] = 128000
            tracked = self.project / "tracked"
            tracked.write_text("before\n", encoding="utf-8")
            subprocess.run(["git", "add", "tracked"], env=env, cwd=self.project, check=True)
            subprocess.run(["git", "-c", "user.name=Test", "-c", "user.email=test@example.org", "commit", "-qm", "base"],
                           env=env, cwd=self.project, check=True)
            tracked.write_text("after\nextra\n", encoding="utf-8")
        hook = 'printf "%s|%s" "${OSC7577_TOKEN+set}" "${HC_TERMINAL_ID+set}" > "$HOME/hook-env"'
        config["hooks"] = {"sessionStart": [{"hooks": [{"type": "command", "command": hook}]}]}
        settings.write_text(json.dumps(config), encoding="utf-8")

        self.token = uuid.uuid4().hex
        env["OSC7577_TOKEN"] = self.token
        argv = [os.path.abspath(ninja), "--mode", "ask", "--profile", "fake"]
        if trusted:
            argv.append("--trust-project")
        self.began = int(time.time())
        self.pty = scenario.Session(1, argv, self.project, env, self.home)
        self.addCleanup(self.pty.close)
        self.prompt()

    def prompt(self):
        try:
            self.pty.expect(30, 0.2)
        except scenario.StepFailure as exc:
            self.fail(f"{exc.detail}; {self.pty.since_mark()[-500:]}{self.pty.stderr_tail()}")

    def exit_repl(self):
        self.pty.send("/exit")
        self.assertEqual(self.pty.wait_exit(15), 0, self.pty.stderr_tail())
        self.assertNotIn(self.token.encode(), self.pty.raw)
        self.assertNotIn(self.token, Path(self.pty.stderr_path).read_text(encoding="utf-8"))

    def frames(self, code):
        prefix = b"\x1b]" + str(code).encode() + b";"
        frames = re.findall(re.escape(prefix) + rb"([^\x1b\x07]*)\x1b\\", self.pty.raw)
        self.assertEqual(len(frames), self.pty.raw.count(prefix), "unterminated OSC frame")
        return [frame.decode("ascii") for frame in frames]

    def resume_actions(self):
        actions = []
        for frame in self.frames(7577):
            body, mac = frame.split(":mac=")
            self.assertEqual(mac, hashlib.sha256(f"{body}:{self.token}".encode()).hexdigest())
            pid, stamp, action = body.split(":", 2)
            self.assertEqual(pid, f"pid={self.pty.proc.pid}")
            self.assertRegex(stamp, r"^time=\d+$")
            self.assertIn(int(stamp[5:]), range(self.began, int(time.time()) + 1))
            actions.append(action)
        return actions

    def resume(self, session):
        def encode(arg):
            return base64.b64encode(arg.encode()).decode("ascii")

        argv = ",".join(map(encode, ["codeninja", "--resume", session]))
        return f"argv={argv}:cwd={encode(str(self.project))}"

    def test_default_reports_status_and_signed_resume_without_a_panel(self):
        self.start([{"content": "Ordinary reply"}])
        self.assertEqual((self.home / "hook-env").read_text(), "|")
        self.assertEqual(self.frames(7501), [WORKING, IDLE])
        self.assertEqual(self.resume_actions(), [])
        self.pty.send("Private prompt")
        self.prompt()
        self.assertIn("Ordinary reply", self.pty.since_mark())
        transcript, = [p for p in (self.home / "state" / "codeninja" / "sessions").glob("*/*.jsonl") if p.suffixes == [".jsonl"]]
        target = self.resume(transcript.stem)
        self.assertEqual(self.resume_actions(), [target])
        self.assertEqual(self.frames(7501), [WORKING, IDLE, WORKING, IDLE])
        self.exit_repl()
        self.assertEqual(self.resume_actions(), [target, "clear=1"])
        self.assertEqual(self.frames(7501)[-1], "state=clear")
        self.assertFalse(self.label.exists())
        self.assertFalse((self.app / "codeninja-live").exists())

    def test_restricted_session_does_not_report_even_with_panel_configured(self):
        # The harness redirects stderr, so no trust prompt is shown and an unknown project is restricted.
        self.start([], panel=True, trusted=False)
        self.exit_repl()
        self.assertEqual(self.frames(7501), [])
        self.assertEqual(self.frames(7577), [])
        self.assertFalse(self.label.exists())
        self.assertFalse((self.app / "codeninja-live").exists())
        self.assertFalse((self.home / "hook-env").exists())

    def heartbeat(self):
        pending = self.live / "ping.tmp"
        pending.write_text(str(time.time_ns() // 1_000_000), encoding="ascii")
        pending.replace(self.live / "ping")
        self.next_ping = time.monotonic() + 2

    def wait_json(self, filename, description, ready):
        # Keep draining the real console even while the child is blocked on an answer from another surface.
        deadline = time.monotonic() + 20
        data = None
        while time.monotonic() < deadline and not self.pty.eof:
            if time.monotonic() >= self.next_ping:
                self.heartbeat()
            try:
                data = json.loads((self.live / filename).read_text(encoding="utf-8"))
                if ready(data):
                    return data
            except FileNotFoundError:
                pass
            self.pty._read(0.1)
        self.fail(f"No {description}: {data}; {self.pty.since_mark()[-500:]}{self.pty.stderr_tail()}")

    def snapshot(self, description, ready):
        data = self.wait_json("snapshot.json", description, ready)
        self.assertEqual((data["version"], data["terminal"], data["channel"]), (1, "t7", self.live.name))
        self.assertEqual(data["project"], str(self.project))
        self.assertNotIn(self.token, str(data))
        self.assertNotIn("Private prompt", str(data))
        self.assertNotIn("Main complete", str(data))
        return data

    def action(self, session, action, text, **fields):
        self.heartbeat()
        request = {"version": 1, "channel": self.live.name, "id": uuid.uuid4().hex,
                   "session": session, "action": action, "text": text, **fields}
        with (self.live / "request.json").open("x", encoding="utf-8") as f:
            json.dump(request, f)
        response = self.wait_json("response.json", f"{action} response", lambda data: data["id"] == request["id"])
        return response["error"]

    def test_panel_chat_question_and_session_switch(self):
        self.start([
            {"content": "Side reply", "usage": {"prompt_tokens": 123, "completion_tokens": 17, "total_tokens": 140}},
            {"tool_calls": [{"name": "Agent", "arguments": {"description": "Port selection", "prompt": "Select a port", "model": "fake"}}]},
            {"tool_calls": [{"name": "RequestInput", "arguments": {"question": "Which port?"}}]},
            {"content": "ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: 1"},
            {"content": "Child complete"},
            {"content": "Main complete"},
        ], panel=True)
        self.assertTrue(self.label.exists(), self.pty.stderr_tail())
        self.live = self.app / "codeninja-live" / self.label.read_text(encoding="ascii")
        self.assertEqual(self.live.stat().st_mode & 0o077, 0)
        self.next_ping = float("inf")  # The bridge is published before any panel connects.
        idle = self.snapshot("initial prompt", lambda data: data["state"] == "idle" and "contextFill" in data)
        self.assertNotIn("git", idle)
        self.heartbeat()
        initial = self.snapshot("idle panel with Git status", lambda data: data["state"] == "idle" and "git" in data and "contextFill" in data)
        self.assertEqual((initial["profile"], initial["model"], initial["mode"]), ("fake", "fake-model", "ask"))
        self.assertEqual((initial["turns"], initial["activeAgents"]), (0, 0))
        self.assertIn(" / 128,000 tokens (", initial["contextFill"])
        self.assertGreaterEqual(initial["git"]["files"], 1)
        self.assertEqual((initial["git"]["added"], initial["git"]["deleted"]), (2, 1))
        self.assertTrue(initial["git"]["branch"])
        session = initial["session"]
        self.assertIsNone(self.action(session, "chat", "@main Side question"))
        chat = self.snapshot("side reply and usage", lambda data: len(data["messages"]) >= 2 and data["input"] != initial["input"])
        self.assertEqual((chat["input"], chat["output"]), ("123", "17"))
        self.assertEqual([(m["from"], m["text"]) for m in chat["messages"]], [("operator", "@main Side question"), ("main", "Side reply")])

        self.pty.send("Private prompt")
        blocked = self.snapshot("pending question", lambda data: data["state"] == "blocked" and data["questions"])
        self.assertEqual((blocked["turns"], blocked["activeAgents"]), (1, 1))
        self.assertGreater(blocked["elapsedMs"], initial["elapsedMs"])
        question, = blocked["questions"]
        self.assertEqual((question["agent"], question["text"], question["options"], question["default"]), ("agent-1", "Which port?", ["8080", "9090"], 1))
        self.assertIn("agent-1", [agent["id"] for agent in blocked["agents"]])
        self.assertEqual(self.frames(7501)[-1], BLOCKED)
        self.assertEqual(self.resume_actions(), [self.resume(session)])
        self.assertIsNone(self.action(session, "answer", "2", question=question["id"]))
        self.prompt()
        self.assertIn("Main complete", self.pty.since_mark())
        self.assertEqual(self.frames(7501)[-3:], [BLOCKED, WORKING, IDLE])
        answer = self.provider.bodies()[4]["messages"][-1]
        self.assertEqual(answer["role"], "tool")
        self.assertIn("9090", answer["content"])
        settled = self.snapshot("resolved question", lambda data: data["state"] == "idle" and not data["questions"])
        self.assertEqual(settled["activeAgents"], 0)
        self.assertTrue(any("Which port?" in message["text"] and "9090" in message["text"] for message in settled["messages"]))
        self.assertTrue(self.action(session, "answer", "1", question=question["id"]), "accepted an already settled answer")

        self.pty.send("/clear")
        self.prompt()
        fresh = self.snapshot("new session", lambda data: data["session"] != session and data["state"] == "idle")
        self.assertEqual(fresh["messages"], [])
        self.assertEqual(fresh["questions"], [])
        self.assertEqual((fresh["turns"], fresh["activeAgents"]), (0, 0))
        self.assertEqual([s["id"] for s in fresh["sessions"]], [session])  # Not the child transcript.
        self.assertTrue(self.action(session, "chat", "Wrong session"), "accepted a stale session")
        self.assertEqual(self.resume_actions(), [self.resume(session), "clear=1"])

        self.pty.send(f"/resume {session}")
        self.prompt()
        restored = self.snapshot("restored session", lambda data: data["session"] == session and data["state"] == "idle")
        self.assertIn("Side reply", [m["text"] for m in restored["messages"]])
        self.assertNotIn("Wrong session", str(restored))
        self.assertEqual(len(self.provider.bodies()), 6)
        self.exit_repl()
        self.assertEqual(self.resume_actions(), [self.resume(session), "clear=1"] * 2)
        self.assertFalse(self.live.exists())


if __name__ == "__main__":
    unittest.main()
