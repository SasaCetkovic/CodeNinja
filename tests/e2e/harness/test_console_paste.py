"""Real-console bracketed paste: a codeninja REPL in a pseudo-terminal against fake_provider.py (stdlib unittest).

Unit tests build ConsoleTerminal with seams, so its real-console wiring never runs there (DW-202). These tests pin it:
the Console.KeyAvailable fallback (without it, the \\r inside a paste submits a partial line), the ProcessExit
handler (the only code that switches bracketed paste off when SIGINT ends the process during a read) and the SIGTERM
and SIGHUP registrations (the only code that switches it off when those signals end the process during a read, which
they still do by the signal; DW-236). The mid-turn listener keeps paste mode on even before the first steer, and a
terminal that goes away at the prompt still lets the process end. The line editor's readline keys (Ctrl+W/H/T/K/U/D/A/E, the ESC b/f/DEL/d Alt keys,
Alt and Ctrl with the arrows and Delete) are pinned as they arrive through Console.ReadKey, one key at a time, and an
Esc with no key ready after it stays an Esc.

Run: CODENINJA_CMD=/path/to/codeninja python3 -m unittest discover -s tests/e2e/harness -p test_console_paste.py -v
Set E2E_KEEP_OUT=1 to keep the temporary output folders for inspection.
Set E2E_SKIP_CODENINJA=1 to skip (rather than fail) these tests.
"""
import os
import re
import signal
import subprocess
import sys
import time
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import scenario  # noqa: E402
from test_scenario import FakeProvider, TempDirTestCase, require_codeninja  # noqa: E402

PASTE_ON = b"\x1b[?2004h"
PASTE_OFF = b"\x1b[?2004l"
TURN_TIMEOUT = 120.0
SETTLE = 0.5
# ESC[?2004h follows the prompt at once; a short bound makes a build without paste mode fail fast.
PASTE_ON_TIMEOUT = 10.0
# Long enough that .NET parses each written key sequence on its own.
KEY_GAP = 0.05
# Longer than a test runs: the turn is still waiting for its answer when the signal arrives.
SLOW_ANSWER_DELAY = 60.0


class RealConsolePasteTests(TempDirTestCase):
    def start_repl(self, responses):
        """Starts the REPL in --mode ask against a FakeProvider and waits for the banner and the prompt."""
        require_codeninja()
        work = self.make_dir("cn-e2e-paste-")
        provider = FakeProvider(work, responses)
        self.addCleanup(provider.stop)
        args = scenario.parse_args([
            "smoke", "--out", os.path.join(work, "out"), "--mode", "ask",
            "--settings", provider.settings(os.path.join(work, "settings.json")),
            "--turn-timeout", str(TURN_TIMEOUT), "--settle", str(SETTLE)])
        run = scenario.Scenario(args)
        run.env.pop("TYPESAFE_API_KEY", None)
        # A host TERM=dumb would make the REPL use the plain reader, which never takes bracketed paste.
        run.env["TERM"] = "xterm"
        run.prepare()
        self.addCleanup(run.close_sessions)
        try:
            session = run.start_and_wait_banner(["--mode", "ask"])
        except scenario.StepFailure as ex:
            self.fail(f"startup: {ex.detail}; {self.tail(run.sessions[-1])}")
        self.wait_paste_on(session, 0)
        return session, provider

    def wait_paste_on(self, session, since):
        """Reads the pty until ESC[?2004h appears after byte offset since: the read has begun with paste mode on."""
        deadline = time.monotonic() + PASTE_ON_TIMEOUT
        while PASTE_ON not in session.raw[since:]:
            if session.eof or time.monotonic() >= deadline:
                self.fail(f"bracketed paste was never switched on; {self.tail(session)}")
            session._read(0.1)

    @staticmethod
    def read_for(session, seconds):
        """Reads the pty for seconds. A pty nobody reads fills up and blocks the REPL's redraw, and the keys written
        meanwhile queue up and arrive together, as one read."""
        deadline = time.monotonic() + seconds
        while (left := deadline - time.monotonic()) > 0:
            session._read(left)

    @staticmethod
    def tail(session):
        return f"raw output tail: {bytes(session.raw)[-200:]!r}"

    def wait_exit(self, session):
        try:
            return session.wait_exit(scenario.EXIT_TIMEOUT)
        except scenario.StepFailure as ex:
            self.fail(f"{ex.detail}; {self.tail(session)}")

    def assert_paste_switched_off_at_end(self, session):
        self.assertTrue(bytes(session.raw).endswith(PASTE_OFF),
                        f"the raw output must end with ESC[?2004l; {self.tail(session)}")

    def assert_paste_switched_off_before_hint(self, session):
        raw = bytes(session.raw)
        last_on = raw.rfind(PASTE_ON)
        last_off = raw.rfind(PASTE_OFF)
        hint = raw.rfind(b". Resume with:")
        self.assertTrue(0 <= last_on < last_off < hint,
                        f"ESC[?2004l must follow ESC[?2004h and precede the resume hint; {self.tail(session)}")

    def test_paste_reaches_the_model_as_one_prompt(self):
        session, provider = self.start_repl([{"content": "Got both lines."}])
        session.write(b"\x1b[200~line one\rline two\x1b[201~")
        session.send("")
        try:
            session.expect(TURN_TIMEOUT, SETTLE)
        except scenario.StepFailure as ex:
            self.fail(f"turn after the paste: {ex.detail}; stdout tail: {session.since_mark()[-500:]!r}; "
                      f"{self.tail(session)}")

        bodies = provider.bodies()
        # Without the KeyAvailable fallback the paste markers are not recognized: the \r inside the paste submits
        # "line one" alone and "line two" follows as a second prompt (the script then has no answer for it).
        self.assertEqual(len(bodies), 1, f"expected one chat request, got {len(bodies)}; {self.tail(session)}")
        users = [m for m in bodies[0]["messages"] if m.get("role") == "user"]
        self.assertTrue(users, f"the chat request has no user message; {self.tail(session)}")
        content = users[-1]["content"]
        if isinstance(content, list):
            content = "".join(part.get("text", "") for part in content)
        self.assertTrue(content.endswith("line one\nline two") and "\x1b" not in content,
                        f"the last user message must end with the pasted block and hold no paste marker, got "
                        f"{content[-200:]!r}; {self.tail(session)}")

        session.send("/exit")
        self.assertEqual(self.wait_exit(session), 0, self.tail(session))
        self.assert_paste_switched_off_before_hint(session)
        plain = scenario.strip_ansi(session.text)
        self.assertRegex(plain, r"Session [0-9a-f-]{36}\. Resume with: codeninja --resume [0-9a-f-]{36}")

    def test_resume_loads_last_output_and_up_arrow_history_and_outputs_session_id_on_exit(self):
        require_codeninja()
        work = self.make_dir("cn-e2e-resume-pty-")
        provider = FakeProvider(work, [
            {"content": "First reply."},
            {"content": "Final answer from session 1."},
            {"content": "Replayed first prompt."},
        ])
        self.addCleanup(provider.stop)
        args = scenario.parse_args([
            "smoke", "--out", os.path.join(work, "out"), "--mode", "ask",
            "--settings", provider.settings(os.path.join(work, "settings.json")),
            "--turn-timeout", str(TURN_TIMEOUT), "--settle", str(SETTLE)])
        run = scenario.Scenario(args)
        run.env.pop("TYPESAFE_API_KEY", None)
        run.env["TERM"] = "xterm"
        run.prepare()
        self.addCleanup(run.close_sessions)

        first = run.start_and_wait_banner(["--mode", "ask"])
        first.send("first task")
        first.expect(TURN_TIMEOUT, SETTLE)
        first.send("second task")
        first.expect(TURN_TIMEOUT, SETTLE)
        first.send("/exit")
        self.assertEqual(self.wait_exit(first), 0, self.tail(first))

        first_text = scenario.strip_ansi(first.text)
        match = re.search(r"Session ([0-9a-f-]{36})\. Resume with: codeninja --resume \1", first_text)
        self.assertIsNotNone(match, f"expected session id on exit; {first_text[-300:]!r}")
        sid = match.group(1)

        resumed = run.start_and_wait_banner(["--resume", sid], expect_text=f"Resumed session {sid}")
        resumed_text = scenario.strip_ansi(resumed.text)
        markers = ("___/", "> second task", "Final answer from session 1.",
                   "interactive session started", f"Resumed session {sid}", "ask> ")
        positions = [resumed_text.find(marker) for marker in markers]
        self.assertTrue(all(0 <= before < after for before, after in zip(positions, positions[1:])), resumed_text)

        # Two Up-Arrow presses recall "first task" from the resumed session's prompt history.
        resumed.write(b"\x1b[A")
        self.read_for(resumed, KEY_GAP)
        resumed.write(b"\x1b[A")
        self.read_for(resumed, KEY_GAP)
        resumed.send("")
        resumed.expect(TURN_TIMEOUT, SETTLE)

        bodies = provider.bodies()
        self.assertEqual(len(bodies), 3, f"expected 3 requests, got {len(bodies)}")
        last_user = [m for m in bodies[2]["messages"] if m.get("role") == "user"][-1]["content"]
        if isinstance(last_user, list):
            last_user = "".join(part.get("text", "") for part in last_user)
        self.assertEqual(last_user, "first task")

        resumed.send("/exit")
        self.assertEqual(self.wait_exit(resumed), 0, self.tail(resumed))
        self.assert_paste_switched_off_before_hint(resumed)
        self.assertIn(f"Session {sid}. Resume with: codeninja --resume {sid}", scenario.strip_ansi(resumed.text))

    def test_shift_enter_and_ctrl_j_insert_line_breaks_without_submitting(self):
        session, provider = self.start_repl([{"content": "Got all four lines."}])
        for key in [b"one", b"\x1b[13;2u", b"two", b"\x1b[27;2;13~", b"three", b"\x0a", b"four"]:
            session.write(key)
            self.read_for(session, KEY_GAP)
        self.assertNotIn(PASTE_OFF, session.raw, self.tail(session))
        self.assertRegex(scenario.strip_ansi(session.text), r"one\r*\n     two\r*\n     three\r*\n     four")
        session.send("")
        session.expect(TURN_TIMEOUT, SETTLE)
        bodies = provider.bodies()
        self.assertEqual(len(bodies), 1, self.tail(session))
        content = [m["content"] for m in bodies[0]["messages"] if m.get("role") == "user"][-1]
        if isinstance(content, list):
            content = "".join(part.get("text", "") for part in content)
        self.assertTrue(content.endswith("one\ntwo\nthree\nfour"), content[-200:])
        session.send("/exit")
        self.assertEqual(self.wait_exit(session), 0, self.tail(session))

    def test_editing_keys_reach_the_model_as_the_edited_line(self):
        session, provider = self.start_repl([{"content": "Got the line."}])
        # Each key with the line it leaves, the cursor shown as |.
        keys = [
            b"one two three",  # one two three|
            b"\x17",  # Ctrl+W: one two |
            b"fours",  # one two fours|
            b"\x08",  # Ctrl+H: one two four|
            b"\x14",  # Ctrl+T: one two foru|
            b"\x1bb",  # Alt+B: one two |foru
            b"\x1bb",  # Alt+B: one |two foru
            b"\x1bf",  # Alt+F: one two| foru
            b"\x1b\x7f",  # Alt+Backspace: one | foru
            b"23",  # one 23| foru
            b"\x1bb",  # Alt+B: one |23 foru
            b"\x15",  # Ctrl+U: |23 foru
            b"xw",  # xw|23 foru
            b"\x1bd",  # Alt+D: xw| foru
            b"\x05",  # Ctrl+E: xw foru|
            b"\x1b[1;3D",  # Alt+Left: xw |foru
            b"\x04",  # Ctrl+D: xw |oru
            b"\x1b[1;5C",  # Ctrl+Right: xw oru|
            b" end tail",  # xw oru end tail|
            b"\x1b[1;5D",  # Ctrl+Left: xw oru end |tail
            b"\x0b",  # Ctrl+K: xw oru end |
            b"\x1b[1;5D",  # Ctrl+Left: xw oru |end
            b"\x1b[3;5~",  # Ctrl+Delete: xw oru |  (two spaces)
            b"\x01",  # Ctrl+A: |xw oru
            b"y",  # y|xw oru
            b"\x1b[3;3~",  # Alt+Delete: y| oru
            b"\x1b[1;3C",  # Alt+Right: y oru|
            b"k",  # y oruk|
            b"\x05",  # Ctrl+E: y oruk  |
            b"ok",  # y oruk  ok|
        ]
        for key in keys:
            session.write(key)
            self.read_for(session, KEY_GAP)
        # An Esc with no key after it for a while stays an Esc (Console.KeyAvailable is false), so the b is typed.
        session.write(b"\x1b")
        self.read_for(session, SETTLE)
        session.write(b"b")  # y oruk  okb|
        self.read_for(session, KEY_GAP)
        session.send("")
        try:
            session.expect(TURN_TIMEOUT, SETTLE)
        except scenario.StepFailure as ex:
            self.fail(f"turn after the editing keys: {ex.detail}; stdout tail: {session.since_mark()[-500:]!r}; "
                      f"{self.tail(session)}")

        bodies = provider.bodies()
        self.assertEqual(len(bodies), 1, f"expected one chat request, got {len(bodies)}; {self.tail(session)}")
        users = [m for m in bodies[0]["messages"] if m.get("role") == "user"]
        self.assertTrue(users, f"the chat request has no user message; {self.tail(session)}")
        content = users[-1]["content"]
        if isinstance(content, list):
            content = "".join(part.get("text", "") for part in content)
        # The edited line is the whole prompt: whatever the REPL puts before it ends a line of its own.
        self.assertTrue(content == "y oruk  okb" or content.endswith("\ny oruk  okb"),
                        f"the last user message must end with the edited line, got {content[-200:]!r}; "
                        f"{self.tail(session)}")

        session.send("/exit")
        self.assertEqual(self.wait_exit(session), 0, self.tail(session))

    def test_mid_turn_recall_and_cancel_recover_drafts_without_running_a_stale_command(self):
        session, provider = self.start_repl([
            {"content": "Canceled.", "delay": SLOW_ANSWER_DELAY}, {"content": "Got the revision."}])

        def wait_until(ready):
            deadline = time.monotonic() + PASTE_ON_TIMEOUT
            while not ready():
                if session.eof or time.monotonic() >= deadline:
                    self.fail(f"turn did not reach expected boundary; {self.tail(session)}{session.stderr_tail()}")
                session._read(0.1)

        session.send("hold")
        wait_until(provider.bodies)
        session.write(b"\t/edit\r")
        wait_until(lambda: "follow-up queued (Ctrl+R to recall): /edit" in session.stderr_tail())
        session.write(b"one\x0atwo\r")
        wait_until(lambda: "steer queued (Ctrl+R to recall)" in session.stderr_tail())
        session.write(b"\x12")  # Ctrl+R withdraws the steer, not the earlier follow-up.
        wait_until(lambda: "steer> one" in session.since_mark() and "two" in session.since_mark())
        session.send("!")
        wait_until(lambda: "two!" in session.stderr_tail())
        since = len(session.raw)
        session.write(b"\x03")  # Ctrl+C during the outstanding provider request.
        self.wait_paste_on(session, since)
        self.assertIn("2 unsent drafts. Ctrl+R edit, Ctrl+X discard next [follow-up]: /edit", session.stderr_tail())
        self.assertIn("ask> ", scenario.strip_ansi(bytes(session.raw[since:]).decode()))
        self.assertEqual(len(provider.bodies()), 1)

        session.write(b"\x18")  # Discard only /edit.
        wait_until(lambda: "1 unsent draft." in session.since_mark() and "[steer]" in session.since_mark())
        session.write(b"\x12")
        wait_until(lambda: "ask> one" in session.since_mark() and "two!" in session.since_mark())
        session.send(" revised")
        session.expect(TURN_TIMEOUT, SETTLE)
        bodies = provider.bodies()
        self.assertEqual(len(bodies), 2)
        content = [m["content"] for m in bodies[-1]["messages"] if m["role"] == "user"][-1]
        if isinstance(content, list):
            content = "".join(part.get("text", "") for part in content)
        self.assertTrue(content.endswith("one\ntwo! revised"), content[-200:])
        self.assertNotIn('kind="mode">edit:', content)
        session.send("/exit")
        self.assertEqual(self.wait_exit(session), 0, self.tail(session))

    def test_ctrl_c_key_at_the_prompt_switches_paste_off(self):
        session, provider = self.start_repl([])
        # Ctrl+C read as a key clears the typed line and the REPL goes on (as SIGINT it would exit): Enter then
        # submits an empty line, so no request is sent and the next read begins.
        session.write(b"abc\x03")
        since = len(session.raw)
        session.send("")
        try:
            session.expect(TURN_TIMEOUT, SETTLE)
        except scenario.StepFailure as ex:
            self.fail(f"Ctrl+C on a typed line: {ex.detail}; {self.tail(session)}")
        self.assertEqual(provider.bodies(), [], f"the cleared line was sent; {self.tail(session)}")
        self.wait_paste_on(session, since)

        session.write(b"\x03")
        self.assertEqual(self.wait_exit(session), 1, self.tail(session))
        self.assert_paste_switched_off_at_end(session)
        self.assertEqual(provider.bodies(), [], self.tail(session))

    def test_sigint_during_a_read_switches_paste_off(self):
        # The main thread stays blocked in Console.ReadKey while the cancel handler exits the process, so only the
        # ProcessExit handler can write ESC[?2004l here.
        session, provider = self.start_repl([])
        # Session starts a new session, so its pid is the group a terminal's Ctrl+C would reach.
        os.killpg(session.proc.pid, signal.SIGINT)
        self.assertEqual(self.wait_exit(session), 1, self.tail(session))
        self.assert_paste_switched_off_at_end(session)
        self.assertEqual(provider.bodies(), [], self.tail(session))

    def assert_signal_during_a_read_switches_paste_off(self, sig):
        # .NET runs no ProcessExit handler on SIGTERM or SIGHUP, so only their PosixSignalRegistration handlers can
        # write ESC[?2004l here; they leave the signal's default action, so the process still ends by the signal.
        session, provider = self.start_repl([])
        os.killpg(session.proc.pid, sig)
        self.assertEqual(self.wait_exit(session), -sig, self.tail(session))
        self.assert_paste_switched_off_at_end(session)
        self.assertEqual(provider.bodies(), [], self.tail(session))

    def test_sigterm_during_a_read_switches_paste_off(self):
        self.assert_signal_during_a_read_switches_paste_off(signal.SIGTERM)

    def test_sighup_during_a_read_switches_paste_off(self):
        self.assert_signal_during_a_read_switches_paste_off(signal.SIGHUP)

    def test_first_steer_paste_waits_for_enter_and_sigterm_restores_the_terminal(self):
        session, provider = self.start_repl([{"content": "Too late.", "delay": SLOW_ANSWER_DELAY}])
        since = len(session.raw)
        session.send("hello")
        self.wait_paste_on(session, since)
        deadline = time.monotonic() + PASTE_ON_TIMEOUT
        while not provider.bodies():
            if session.eof or time.monotonic() >= deadline:
                self.fail(f"the turn never sent its request; {self.tail(session)}")
            session._read(0.1)

        since = len(session.raw)
        session.write(b"\x1b[200~line one\rline two\r\x1b[201~")
        self.read_for(session, SETTLE)
        self.assertRegex(scenario.strip_ansi(session.since_mark()), r"steer> line one\r*\n +line two")
        self.assertNotIn("steer queued", session.stderr_tail())
        session.send("")
        deadline = time.monotonic() + PASTE_ON_TIMEOUT
        while "steer queued" not in session.stderr_tail():
            if session.eof or time.monotonic() >= deadline:
                self.fail(f"the steer was not queued; {self.tail(session)}")
            session._read(0.1)
        self.assertEqual(session.stderr_tail().count("steer queued"), 1)
        self.assertNotIn(PASTE_OFF, session.raw[since:], self.tail(session))
        os.killpg(session.proc.pid, signal.SIGTERM)
        self.assertEqual(self.wait_exit(session), -signal.SIGTERM, self.tail(session))
        self.assert_paste_switched_off_at_end(session)

    def test_paste_split_across_turn_cancellation_waits_for_enter_at_the_next_prompt(self):
        session, provider = self.start_repl([
            {"content": "Canceled.", "delay": SLOW_ANSWER_DELAY}, {"content": "Got the whole block."}])
        since = len(session.raw)
        session.send("hold")
        self.wait_paste_on(session, since)
        session.write(b"\x1b[200~first")
        deadline = time.monotonic() + PASTE_ON_TIMEOUT
        while not provider.bodies() or "steer> " not in session.since_mark():
            if session.eof or time.monotonic() >= deadline:
                self.fail(f"the turn never started composing; {self.tail(session)}")
            session._read(0.1)

        since = len(session.raw)
        os.killpg(session.proc.pid, signal.SIGINT)
        self.wait_paste_on(session, since)  # The mid-turn reader is gone and the main prompt has taken over.
        self.read_for(session, KEY_GAP)
        session.write(b" second\rthird")
        self.read_for(session, KEY_GAP)
        session.write(b"\x1b[201~")
        self.read_for(session, SETTLE)
        self.assertEqual(len(provider.bodies()), 1, self.tail(session))
        self.assertRegex(scenario.strip_ansi(session.since_mark()), r"ask> first second\r*\n +third")
        session.send("!")
        session.expect(TURN_TIMEOUT, SETTLE)
        bodies = provider.bodies()
        self.assertEqual(len(bodies), 2)
        content = [m["content"] for m in bodies[-1]["messages"] if m["role"] == "user"][-1]
        if isinstance(content, list):
            content = "".join(part.get("text", "") for part in content)
        self.assertTrue(content.endswith("first second\nthird!"), content[-200:])
        session.send("/exit")
        self.assertEqual(self.wait_exit(session), 0, self.tail(session))

    def test_terminal_gone_at_the_prompt_ends_the_process(self):
        session, provider = self.start_repl([])
        # The hang-up sends SIGHUP, whose handler cannot write to the gone terminal, and the read fails with EIO;
        # either may end the process first, so its exit status is not pinned.
        os.close(session.master)
        # Session.close must neither close the fd again (its number may be reused) nor select on it.
        session.master = -1
        session.eof = True
        try:
            session.exit_code = session.proc.wait(timeout=scenario.EXIT_TIMEOUT)
        except subprocess.TimeoutExpired:
            self.fail(f"the process did not end within {scenario.EXIT_TIMEOUT:g}s after the terminal went away; "
                      f"{self.tail(session)}")
        self.assertEqual(provider.bodies(), [], self.tail(session))


if __name__ == "__main__":
    unittest.main()
