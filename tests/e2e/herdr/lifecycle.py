"""Opt-in real Herdr test: CODENINJA_CMD=/path/to/codeninja python3 tests/e2e/herdr/lifecycle.py"""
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
from contextlib import contextmanager
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "harness"))
from test_scenario import FakeProvider, codeninja_cmd, read_jsonl  # noqa: E402


class HerdrLifecycle(unittest.TestCase):
    def setUp(self):
        herdr = shutil.which("herdr")
        command = codeninja_cmd()
        ninja = shutil.which(command)  # Accept raw paths with spaces as well as harness shell quoting.
        if not ninja:
            argv = shlex.split(command)
            if len(argv) == 1:
                ninja = shutil.which(argv[0])
        self.assertTrue(herdr, "herdr is required on PATH")
        self.assertTrue(ninja, "CODENINJA_CMD must be a single executable")
        tmp = tempfile.TemporaryDirectory(dir="/tmp", prefix="cn-")  # Keep Unix socket paths short.
        self.addCleanup(tmp.cleanup)
        root = Path(tmp.name).resolve()
        self.workspace = root / "repo"
        self.workspace.mkdir()
        self.sessions = root / "state" / "codeninja" / "sessions"
        # Automatic resume launches `codeninja` by name, even for an absolute Debug apphost.
        (root / "codeninja").symlink_to(Path(ninja).absolute())
        self.cmd = [os.path.abspath(herdr), "--session", "cn-" + uuid.uuid4().hex[:12]]
        self.env = {
            "HOME": str(root), "SHELL": "/bin/sh", "TERM": "xterm-256color",
            "PATH": str(root) + os.pathsep + os.environ["PATH"],
            "HERDR_CONFIG_PATH": str(root / "herdr.toml"),
            "CODENINJA_PROJECT_ROOT": str(self.workspace),
            "XDG_RUNTIME_DIR": str(root / "runtime"),
        }
        (root / "herdr.toml").write_text("[update]\nversion_check = false\nmanifest_check = false\n", encoding="utf-8")
        (root / "runtime").mkdir(mode=0o700)
        for name in ("config", "state", "data", "cache"):
            self.env[f"XDG_{name.upper()}_HOME"] = str(root / name)

    def configure(self, responses=None, interactive=None, **options):
        root = self.workspace.parent
        # Hold each ordinary turn open long enough to observe the real working report.
        responses = responses or [
            {"delay": 2, "content": "FIRST_REPLY", "usage": {"prompt_tokens": 123, "completion_tokens": 17, "total_tokens": 140}},
            {"delay": 2, "content": "SECOND_REPLY", "usage": {"prompt_tokens": 200, "completion_tokens": 13, "total_tokens": 213}},
        ]
        with patch.dict(os.environ, self.env, clear=True):
            self.provider = FakeProvider(root, responses)
        self.addCleanup(self.provider.stop)
        settings = root / "config" / "codeninja" / "settings.json"
        settings.parent.mkdir(parents=True)
        self.provider.settings(settings)
        if options or interactive:
            config = json.loads(settings.read_text(encoding="utf-8"))
            config["herdr"] = options
            if interactive:
                runner = root / interactive
                shutil.copyfile(Path(__file__).with_name("fake_runner.py"), runner)
                runner.chmod(0o700)
                config["tmux"] = {"enabled": False}
                config["agents"] = {interactive: {"interactive": True}}
                config["profiles"].append({"name": interactive, "type": "sub", "provider": interactive})
            settings.write_text(json.dumps(config), encoding="utf-8")

    def cli(self, *args):
        proc = subprocess.run([*self.cmd, *args], env=self.env, cwd=self.workspace, capture_output=True, text=True, timeout=5)
        if proc.returncode:
            raise RuntimeError(f"{args}: {proc.stderr} {proc.stdout}")
        if args[:2] in (("server", "stop"), ("pane", "read"), ("pane", "run")):
            return proc.stdout
        return json.loads(proc.stdout)["result"]

    def wait_for(self, label, read, ready):
        deadline = time.monotonic() + 20
        while time.monotonic() < deadline:
            try:
                value = read()
                if ready(value):
                    return value
            except RuntimeError as exc:  # The socket may not be ready yet.
                value = str(exc)
            time.sleep(0.1)
        self.fail(f"Timed out waiting for {label}; last result: {value}")

    @contextmanager
    def server(self):
        proc = subprocess.Popen([*self.cmd, "server"], env=self.env, cwd=self.workspace, stdin=subprocess.DEVNULL)
        try:
            self.wait_for("server", lambda: self.cli("workspace", "list"), lambda result: result is not None)
            yield
        finally:
            if proc.poll() is None:
                try:
                    self.cli("server", "stop")
                    proc.wait(10)
                finally:
                    if proc.poll() is None:
                        proc.kill()
                        proc.wait(5)
        self.assertEqual(proc.returncode, 0)

    def wait_text(self, text):
        return self.wait_for(text, lambda: self.cli("pane", "read", self.pane), lambda output: text in output)

    def wait_status(self, expected):
        def matches(result):
            agents = [a for a in result["agents"] if a["pane_id"] == self.pane]
            if expected is None:
                return not agents
            return any(a["agent"] == "codeninja" and a["agent_status"] == expected for a in agents)

        self.wait_for(expected or "agent release", lambda: self.cli("agent", "list"), matches)

    def turn(self, prompt, reply):
        self.cli("pane", "run", self.pane, prompt)
        self.wait_status("working")
        self.wait_status("idle")
        self.wait_text(reply)

    def launch(self):
        workspace = self.cli("workspace", "create", "--cwd", str(self.workspace))
        self.pane = workspace["root_pane"]["pane_id"]
        # A login shell can reorder PATH. Keep the isolated apphost and runner stand-ins first.
        self.cli("pane", "run", self.pane, 'PATH="$HOME:$PATH" codeninja --mode ask --profile fake')
        self.wait_text("to save trust")
        self.cli("pane", "run", self.pane, "trust")
        self.wait_text("ask>")
        self.wait_status("idle")

    def test_metadata(self):
        self.configure(metadata=True)

        def pane():
            return self.cli("pane", "get", self.pane)["pane"]

        def metadata(activity, **usage):
            expected = {"codeninja_activity": activity, "codeninja_model": "fake-model"}
            expected.update({f"codeninja_{key}": value for key, value in usage.items()})
            return self.wait_for(str(expected), pane, lambda p: expected.items() <= p.get("tokens", {}).items())

        with self.server():
            self.launch()
            ready = metadata("Ready")
            self.assertEqual(ready["agent"], "codeninja")
            self.assertEqual(ready["display_agent"], "fake")
            self.assertNotIn("codeninja_input_tokens_label", ready["tokens"])
            self.cli("pane", "run", self.pane, "private first prompt")
            working = metadata("Working")
            self.assertIn("Working", working["state_labels"]["working"])
            self.assertNotIn("private first prompt", str(working))
            self.wait_status("idle")
            metadata("Ready", input_tokens="123", output_tokens="17", context="123 tokens")
            self.turn("second turn", "SECOND_REPLY")
            # Session totals accumulate, but context reflects the latest request only.
            updated = metadata("Ready", input_tokens="323", output_tokens="30", context="200 tokens")
            for key, label in {"model": "Model", "activity": "Activity", "context": "Context",
                               "input_tokens": "Input", "output_tokens": "Output"}.items():
                self.assertEqual(updated["tokens"][f"codeninja_{key}_label"], label)
            self.cli("pane", "run", self.pane, "/exit")
            self.wait_status(None)
            released = pane()
            self.assertFalse(any(key.startswith("codeninja_") for key in released.get("tokens", {})))
            self.assertNotIn("display_agent", released)
            self.assertNotIn("state_labels", released)

    def panes(self):
        return {p["pane_id"]: p for p in self.cli("pane", "list")["panes"]}

    def test_interactive_claude(self):
        self.interactive_runner("claude")

    def test_interactive_agy(self):
        self.interactive_runner("agy")

    def interactive_runner(self, runner):
        task = "Echo this literally:\n'quoted' \"$HOME\"; $(printf unexpected) | `pwd` &"
        mention = "Check the second line"
        self.configure(panes=True, interactive=runner, responses=[
            {"tool_calls": [{"name": "Agent", "arguments": {"description": "Echo task", "prompt": task, "model": runner}}]},
            {"tool_calls": [{"name": "ChatPost", "arguments": {"text": mention, "mentions": ["agent-1"]}}]},
            {"content": "Main complete"},
        ])
        with self.server():
            self.launch()
            opened = self.wait_for("chat pane", self.panes, lambda ps: len(ps) == 2)
            self.cli("pane", "run", self.pane, "Delegate the task.")
            self.wait_text("Main complete")
            result = self.provider.bodies()[1]["messages"][-1]
            self.assertEqual(result["role"], "tool")
            # Agy receives the first prompt via -i; Claude receives it via bracketed paste.
            prompt = ("CodeNinja task:\n" if runner == "agy" else "") + task
            self.assertIn(f"{runner} task: {prompt}", result["content"])

            # Both runners must now receive a fresh paste and return a second Stop in the same pane.
            child, = self.panes().keys() - opened.keys()
            self.wait_for("interactive wake", lambda: self.cli("pane", "read", child), lambda text: f"{runner} ready" in text)
            transcript, = self.sessions.glob("*/*.1.jsonl")
            messages = [row["msg"]["contents"][0]["text"] for row in read_jsonl(transcript) if row["t"] == "msg"]
            self.assertEqual(len(messages), 4, messages)
            wake = messages[2]
            self.assertIn("\n\n", wake)
            self.assertIn(mention, wake)
            self.assertEqual(messages, [task, f"{runner} task: {prompt}", wake, f"{runner} wake: {wake}"])
            self.assertTrue(self.panes()[self.pane]["focused"])
            self.cli("pane", "run", self.pane, "/exit")
            self.wait_status(None)
            self.wait_for("interactive panes closed", self.panes, lambda ps: set(ps) == {self.pane})

    def test_native_chat_pane(self):
        self.configure(panes=True, responses=[
            {"tool_calls": [{"name": "Agent", "arguments": {"description": "Port selection", "prompt": "Select a port", "model": "fake"}}]},
            {"tool_calls": [{"name": "RequestInput", "arguments": {"question": "Which port?"}}]},
            {"content": "ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: 1"},
            {"content": "Child complete"},
            {"content": "Main complete"},
        ])

        panes = self.panes
        with self.server():
            self.launch()
            opened = self.wait_for("chat pane", panes, lambda ps: len(ps) == 2)
            chat, = opened.keys() - {self.pane}
            self.assertEqual(opened[self.pane]["tab_id"], opened[chat]["tab_id"])
            self.wait_for("chat viewer", lambda: self.cli("pane", "process-info", "--pane", chat)["process_info"],
                          lambda info: any("tmux-chat" in p["argv"] for p in info["foreground_processes"]))
            # Include scrollback: the shell can echo the launcher twice before the viewer takes over.
            self.wait_for("empty chat before the first post", lambda: self.cli("pane", "read", chat), lambda text: not text.strip())
            self.assertTrue(panes()[self.pane]["focused"])

            self.cli("pane", "run", self.pane, "Choose a port.")
            self.wait_status("blocked")

            def viewers():
                return {pid: self.cli("pane", "read", pid) for pid in panes().keys() - opened.keys()}

            output = self.wait_for("question options", viewers, lambda v: any("2. 9090" in text for text in v.values()))
            question, = [pid for pid, text in output.items() if "2. 9090" in text]
            child, = output.keys() - {question}
            self.wait_for("child request", lambda: self.cli("pane", "read", child), lambda text: "RequestInput" in text)
            for viewer in (chat, child, question):
                self.assertNotIn("$CN_", self.cli("pane", "read", viewer))
            self.assertTrue(panes()[self.pane]["focused"])
            self.cli("pane", "run", question, "2")
            self.wait_text("Main complete")
            self.wait_status("idle")
            answer = self.provider.bodies()[3]["messages"][-1]
            self.assertEqual(answer["role"], "tool")
            self.assertIn("9090", answer["content"])
            self.wait_for("question closed", panes, lambda ps: question not in ps)
            self.cli("pane", "run", self.pane, "/exit")
            self.wait_status(None)
            self.wait_for("viewers closed", panes, lambda ps: set(ps) == {self.pane})

    def only_transcript(self):
        transcripts = [p for p in self.sessions.glob("*/*.jsonl") if p.suffixes == [".jsonl"]]
        self.assertEqual(len(transcripts), 1, transcripts)
        return transcripts[0]

    def test_restart_during_first_turn(self):
        self.configure(responses=[{"delay": 60, "content": "UNFINISHED_REPLY"}])
        with self.server():
            self.launch()
            self.cli("pane", "run", self.pane, "interrupted first prompt")
            self.wait_for("first request", self.provider.bodies, bool)
            self.wait_status("working")
            transcript = self.only_transcript()
            self.assertIn("interrupted first prompt", transcript.read_text(encoding="utf-8"))
            time.sleep(1)  # Allow Herdr's debounced session snapshot to reach disk.

        with self.server():
            self.wait_status("idle")
            self.wait_text(f"Resumed session {transcript.stem}")
            self.assertEqual(len(self.provider.bodies()), 1)  # No automatic replay.
            self.cli("pane", "run", self.pane, "/exit")
            self.wait_status(None)

    def test_restart_after_clear_before_next_prompt(self):
        self.configure()
        with self.server():
            self.launch()
            self.turn("first turn", "FIRST_REPLY")
            previous = self.only_transcript()
            self.cli("pane", "run", self.pane, "/clear")
            self.wait_text("Cleared: started session")
            self.wait_status("idle")
            self.assertEqual(self.only_transcript(), previous)
            time.sleep(1)  # Allow Herdr's debounced session snapshot to reach disk.

        with self.server():
            self.wait_status("idle")
            self.turn("fresh turn", "SECOND_REPLY")
            messages = self.provider.bodies()[-1]["messages"]
            self.assertEqual([m["role"] for m in messages if m["role"] != "system"], ["user"])
            self.assertIn("fresh turn", messages[-1]["content"])
            self.assertNotIn("SECOND_REPLY", previous.read_text(encoding="utf-8"))
            self.cli("pane", "run", self.pane, "/exit")
            self.wait_status(None)

    def test_restart(self):
        self.configure()
        with self.server():
            self.launch()
            self.turn("first turn", "FIRST_REPLY")
            transcript = self.only_transcript()
            self.assertIn("FIRST_REPLY", transcript.read_text(encoding="utf-8"))
            time.sleep(1)  # Allow Herdr's debounced session snapshot to reach disk.

        with self.server():
            self.wait_status("idle")
            self.wait_text(f"Resumed session {transcript.stem}")
            self.turn("second turn", "SECOND_REPLY")
            messages = self.provider.bodies()[-1]["messages"]
            self.assertTrue(any(m["role"] == "assistant" and m["content"] == "FIRST_REPLY" for m in messages))
            self.assertIn("second turn", messages[-1]["content"])
            self.assertIn("SECOND_REPLY", transcript.read_text(encoding="utf-8"))
            self.cli("pane", "run", self.pane, "/exit")
            self.wait_status(None)


if __name__ == "__main__":
    unittest.main()
