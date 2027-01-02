#!/usr/bin/env python3
"""Drives an interactive CodeNinja session through a pseudo-terminal and collects evidence (stdlib only).

Subcommands:
  smoke   start the REPL, wait for the banner and the "<mode>> " prompt, send /exit, expect exit code 0 and no
          "Missing prerequisite" on stderr.
  run     the success-signal flow: session 1 sends --prompt in --mode (default plan), answers the plan offer with
          --plan-answer (default "", i.e. accept), waits for the edit turn to end and sends /exit; session 2 starts
          with --resume <session id>, expects "Resumed session <id>", sends --resume-prompt (when given) and /exit.

Every scenario runs in a fresh copy of the fixture (git init + commit) under --out, with HOME, XDG_STATE_HOME and
XDG_CONFIG_HOME isolated under --out/home and CODEX_HOME removed. With --state-home DIR, XDG_STATE_HOME is the existing folder DIR instead,
so a sign-in made beforehand with `XDG_STATE_HOME=DIR codeninja login chatgpt --device` is found; the run's sessions
are then written under DIR, only session folders created during the run are collected, and DIR's auth.json is never
copied into --out. Artifacts written to --out:
  session-N.pty.log      raw pty output of session N
  session-N.stdout.txt   ANSI-stripped pty output
  session-N.stderr.txt   stderr of session N
  sessions/              root and child transcripts, diagnostics logs and usage ledgers (not private checkpoints)
  result.json            steps (ok/seconds/detail), exit codes, session id and paths; first_session_lines is the
                         number of root session file lines written by session 1 (null when unknown), so a
                         verifier can tell session 1 from the resume
Exit codes: 0 all steps passed, 1 a step failed, 2 usage error.

Prompt detection is heuristic: the REPL writes "<mode>> " (ask> , plan> or edit> ) without a sentinel, so a turn is
considered finished when the ANSI-stripped output since the input ends with "\\n<mode>> " (or is exactly "<mode>> "),
or with the plan offer, and then no output arrives for --settle seconds.
"""
import argparse
import codecs
import datetime
import errno
import json
import os
import re
import select
import shlex
import shutil
import signal
import stat
import struct
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_FIXTURE = os.path.normpath(os.path.join(HERE, "..", "fixture"))

BANNER = re.compile(r"CodeNinja v\S+ interactive session started \(")
PLAN_OFFER = "Implement in edit mode? [Y/n or type instructions]"
EXIT_TIMEOUT = 60.0
# The least time the startup prompt gets, whatever --turn-timeout says: a short turn timeout bounds turns, not startup.
STARTUP_TIMEOUT = 60.0
TAIL_BYTES = 16384

# Used by `smoke` when no --settings is given: a profile that resolves without any API key. The REPL never sends a
# request during smoke, so the unreachable endpoint is never contacted.
OFFLINE_SETTINGS = {
    "defaultProfile": "e2e-offline",
    "providers": {"e2e-offline": {"endpoint": "http://127.0.0.1:9/v1", "apiKey": "offline"}},
    "profiles": [
        {
            "name": "e2e-offline",
            "type": "main",
            "provider": "e2e-offline",
            "model": "offline-model",
            "promptVariant": "glm",
        }
    ],
}

_ANSI = re.compile(
    r"\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)"  # OSC ... BEL / ST
    r"|\x1b\[[0-?]*[ -/]*[@-~]"  # CSI
    r"|\x1b[PX^_][^\x1b]*\x1b\\"  # DCS / SOS / PM / APC
    r"|\x1b[ -/]*[0-~]"  # other two-byte escapes (ESC =, ESC >, charset selection, ...)
)
_SESSION_ID = r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}"
_SESSION_FILE = re.compile(_SESSION_ID + r"\.jsonl")
_SESSION_ARTIFACT = re.compile(_SESSION_ID + r"(?:\.[0-9]+)*\.(?:jsonl|log\.jsonl|usage)")


def strip_ansi(text):
    """Removes ANSI escape sequences and normalizes line endings to \\n."""
    text = _ANSI.sub("", text)
    text = text.replace("\r\n", "\n")
    return text.replace("\r", "")


_PROMPT = re.compile(r"(?:^|\n)(?:ask|plan|edit)> \Z")


def ends_with_prompt(text):
    return _PROMPT.search(text) is not None


def ends_with_plan_offer(text):
    return text.rstrip(" ").endswith(PLAN_OFFER)


class StepFailure(Exception):
    def __init__(self, detail, kind="failed"):
        super().__init__(detail)
        self.detail = detail
        self.kind = kind


class Session:
    """One codeninja process attached to a pty (stdin and stdout) with stderr redirected to a file."""

    def __init__(self, index, argv, cwd, env, out_dir):
        # Noninteractive evals reuse the workspace and evidence helpers without a POSIX pty.
        import fcntl
        import termios

        self.index = index
        self.argv = argv
        self.pty_log_path = os.path.join(out_dir, f"session-{index}.pty.log")
        self.stdout_path = os.path.join(out_dir, f"session-{index}.stdout.txt")
        self.stderr_path = os.path.join(out_dir, f"session-{index}.stderr.txt")
        self.raw = bytearray()
        self.text = ""
        self.mark = 0
        self.eof = False
        self.exit_code = None
        self.killed = False
        self._decoder = codecs.getincrementaldecoder("utf-8")(errors="replace")
        self._pty_log = open(self.pty_log_path, "wb")
        self._stderr = open(self.stderr_path, "wb")

        master, slave = os.openpty()
        try:
            fcntl.ioctl(slave, termios.TIOCSWINSZ, struct.pack("HHHH", 50, 200, 0, 0))
        except OSError:
            pass
        self.master = master

        def make_controlling_tty():
            try:
                fcntl.ioctl(0, termios.TIOCSCTTY, 0)
            except OSError:
                pass

        try:
            self.proc = subprocess.Popen(
                argv, stdin=slave, stdout=slave, stderr=self._stderr, cwd=cwd, env=env,
                start_new_session=True, preexec_fn=make_controlling_tty, close_fds=True)
        except OSError:
            os.close(master)
            self._pty_log.close()
            self._stderr.close()
            raise
        finally:
            os.close(slave)

    # -- output -----------------------------------------------------------------------------------------------
    def _read(self, timeout):
        """Reads available pty output for up to timeout seconds; returns True when data arrived."""
        if self.eof:
            time.sleep(min(timeout, 0.05))
            return False
        ready, _, _ = select.select([self.master], [], [], max(0.0, timeout))
        if not ready:
            return False
        try:
            data = os.read(self.master, 65536)
        except OSError as ex:
            if ex.errno in (errno.EIO, errno.EBADF):
                data = b""
            else:
                raise
        if not data:
            self._on_eof()
            return False
        self.raw.extend(data)
        self._pty_log.write(data)
        self._pty_log.flush()
        self.text += self._decoder.decode(data)
        return True

    def _on_eof(self):
        self.eof = True
        try:
            self.exit_code = self.proc.wait(timeout=EXIT_TIMEOUT)
        except subprocess.TimeoutExpired:
            self.kill()

    def since_mark(self):
        tail = self.text[self.mark:]
        if len(tail) > TAIL_BYTES:
            tail = tail[-TAIL_BYTES:]
        return strip_ansi(tail)

    def stderr_tail(self, limit=1000):
        """The last characters of this session's stderr file, formatted for a step detail ("" when empty)."""
        try:
            self._stderr.flush()
            with open(self.stderr_path, encoding="utf-8", errors="replace") as f:
                tail = f.read()[-limit:].strip()
        except (OSError, ValueError):
            return ""
        return f"; stderr: {tail}" if tail else ""

    def write(self, data):
        """Writes raw bytes (no trailing \\r) and moves the mark, so expect() looks at the output after them."""
        self.mark = len(self.text)
        os.write(self.master, data)

    def send(self, text):
        self.write(text.encode("utf-8") + b"\r")

    def expect(self, timeout, settle, accept_offer=False):
        """Waits until the output since the last input ends at the prompt (or the plan offer, when accepted)
        and stays quiet for settle seconds. Returns "prompt" or "offer"; raises StepFailure on timeout or EOF."""
        deadline = time.monotonic() + timeout
        last_output = time.monotonic()
        while True:
            now = time.monotonic()
            if self.eof:
                raise StepFailure(
                    f"process exited with code {self.exit_code} before the prompt appeared"
                    + self.stderr_tail(), kind="exited")
            if now >= deadline:
                self.kill()
                raise StepFailure(f"timeout: no prompt within {timeout:g}s", kind="timeout")
            text = self.since_mark()
            match = None
            if ends_with_prompt(text):
                match = "prompt"
            elif accept_offer and ends_with_plan_offer(text):
                match = "offer"
            if match and now - last_output >= settle:
                return match
            wait = min(deadline - now, settle if match else 0.5)
            if self._read(max(wait, 0.01)):
                last_output = time.monotonic()

    def wait_exit(self, timeout):
        deadline = time.monotonic() + timeout
        while not self.eof and time.monotonic() < deadline:
            self._read(min(0.5, max(0.01, deadline - time.monotonic())))
        if not self.eof:
            # The pty may stay open if a grandchild holds it; fall back to the process itself.
            try:
                self.exit_code = self.proc.wait(timeout=max(0.1, deadline - time.monotonic()))
                self.eof = True
            except subprocess.TimeoutExpired:
                self.kill()
                raise StepFailure(f"timeout: process did not exit within {timeout:g}s", kind="timeout")
        return self.exit_code

    def kill(self):
        if self.proc.poll() is None:
            self.killed = True
            try:
                os.killpg(self.proc.pid, signal.SIGKILL)
            except (ProcessLookupError, PermissionError):
                self.proc.kill()
        try:
            self.exit_code = self.proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            pass
        self.eof = True

    def close(self):
        """Ends the session (asking politely first) and writes the stripped transcript."""
        if self.proc.poll() is None and not self.eof:
            try:
                self.send("/exit")
                self.wait_exit(10)
            except (OSError, StepFailure):
                pass
        if self.proc.poll() is None:
            self.kill()
        else:
            self.exit_code = self.proc.returncode
        # Drain whatever is left without blocking.
        while not self.eof and self._read(0.05):
            pass
        try:
            os.close(self.master)
        except OSError:
            pass
        self.text += self._decoder.decode(b"", final=True)
        self._pty_log.close()
        self._stderr.close()
        with open(self.stdout_path, "w", encoding="utf-8") as f:
            f.write(strip_ansi(self.text))

    def describe(self, out_dir):
        return {
            "index": self.index,
            "argv": self.argv,
            "exit_code": self.exit_code,
            "killed": self.killed,
            "pty_log": os.path.relpath(self.pty_log_path, out_dir),
            "stdout": os.path.relpath(self.stdout_path, out_dir),
            "stderr": os.path.relpath(self.stderr_path, out_dir),
        }


class Scenario:
    def __init__(self, args):
        self.args = args
        self.out = args.out
        self.repo = os.path.join(self.out, "repo")
        self.home = os.path.join(self.out, "home")
        # --state-home: an existing XDG state folder (it may hold a sign-in) used instead of the isolated one.
        self.state_home = args.state_home or os.path.join(self.home, ".local", "state")
        self.config_home = os.path.join(self.home, ".config")
        # Session folders already there belong to earlier runs: they are never searched or collected.
        self.older_session_folders = set(self._list_session_folders())
        self.steps = []
        self.sessions = []
        self.session_id = None
        self.first_session_lines = None
        self.failed = False
        self.env = self._make_env()
        self.command = shlex.split(args.codeninja)

    # -- setup ------------------------------------------------------------------------------------------------
    def _make_env(self):
        env = dict(os.environ)
        real_home = os.path.expanduser("~")
        env["NUGET_PACKAGES"] = os.environ.get("NUGET_PACKAGES") or os.path.join(real_home, ".nuget", "packages")
        env["HOME"] = self.home
        env["XDG_STATE_HOME"] = self.state_home
        env["XDG_CONFIG_HOME"] = self.config_home
        # Set by Claude Code for its hooks; a host value would point the fixture hook at the wrong project.
        env.pop("CLAUDE_PROJECT_DIR", None)
        # A host project root or git repository override would make codeninja and git target the host project.
        for name in ("CODENINJA_PROJECT_ROOT", "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY",
                     "GIT_COMMON_DIR"):
            env.pop(name, None)
        # A host CODEX_HOME wins over ~/.codex, so it would hand the scenario the host's Codex CLI sign-in.
        env.pop("CODEX_HOME", None)
        # A fresh test PTY isn't the host's Herdr pane or Core terminal.
        for name in ("HERDR_ENV", "HERDR_PANE_ID", "HERDR_BIN_PATH", "HERDR_SOCKET_PATH", "HERDR_TAB_ID",
                     "HERDR_WORKSPACE_ID", "HC_TERMINAL_ID", "HC_TERMINAL_SOCKET", "OSC7577_TOKEN"):
            env.pop(name, None)
        env.setdefault("TERM", "xterm")
        env.setdefault("DOTNET_NOLOGO", "1")
        env.setdefault("DOTNET_CLI_TELEMETRY_OPTOUT", "1")
        return env

    def prepare_workspace(self):
        """Copy the fixture and install private settings, before any scenario-specific Git setup."""
        os.makedirs(self.state_home, exist_ok=True)
        os.makedirs(os.path.join(self.config_home, "codeninja"), exist_ok=True)
        shutil.copytree(self.args.fixture, self.repo, symlinks=True,
                        ignore=shutil.ignore_patterns(".git", "bin", "obj"))
        settings_target = os.path.join(self.config_home, "codeninja", "settings.json")
        if self.args.settings:
            shutil.copyfile(self.args.settings, settings_target)
        elif self.args.scenario == "smoke":
            with open(settings_target, "w", encoding="utf-8") as f:
                json.dump(OFFLINE_SETTINGS, f, indent=2)

    def prepare(self):
        self.prepare_workspace()
        git = ["git", "-c", "user.name=CodeNinja E2E", "-c", "user.email=e2e@codeninja.invalid",
               "-c", "commit.gpgsign=false", "-c", "init.defaultBranch=main"]
        for cmd in (git + ["init", "-q"], git + ["add", "-A"], git + ["commit", "-q", "-m", "Fixture baseline"]):
            subprocess.run(cmd, cwd=self.repo, env=self.env, check=True,
                           stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)

    # -- steps ------------------------------------------------------------------------------------------------
    def step(self, name, action):
        """Runs action() as a named step unless an earlier step failed; records ok/seconds/detail."""
        if self.failed:
            self.steps.append({"name": name, "ok": False, "skipped": True, "seconds": 0.0,
                               "detail": "skipped after an earlier failure"})
            return None
        started = time.monotonic()
        record = {"name": name, "ok": True, "seconds": 0.0, "detail": ""}
        self.steps.append(record)
        try:
            result = action()
            if isinstance(result, str):
                record["detail"] = result
            return result
        except StepFailure as ex:
            record.update(ok=False, detail=ex.detail, failure=ex.kind)
            self.failed = True
        except Exception as ex:  # OSError and unexpected harness errors alike
            record.update(ok=False, detail=f"{type(ex).__name__}: {ex}", failure="error")
            self.failed = True
        finally:
            record["seconds"] = round(time.monotonic() - started, 3)
        return None

    def start(self, extra_args):
        # The success fixture intentionally exercises its own hooks, MCP server and skills.
        argv = [*self.command, "--trust-project"]
        if self.args.profile:
            argv += ["--profile", self.args.profile]
        argv += extra_args
        session = Session(len(self.sessions) + 1, argv, self.repo, self.env, self.out)
        self.sessions.append(session)
        return session

    def wait_prompt(self, session, label):
        kind = session.expect(self.args.turn_timeout, self.args.settle)
        return f"{label} ended at the prompt" if kind == "prompt" else kind

    def exit_session(self, session):
        session.send("/exit")
        code = session.wait_exit(EXIT_TIMEOUT)
        if code != 0:
            raise StepFailure(f"/exit ended with exit code {code}", kind="exit-code")
        return "exit code 0"

    def start_and_wait_banner(self, extra_args, expect_text=None):
        session = self.start(extra_args)
        session.expect(max(self.args.turn_timeout, STARTUP_TIMEOUT), self.args.settle)
        text = strip_ansi(session.text)
        if not BANNER.search(text):
            raise StepFailure("prompt appeared without the interactive banner")
        if expect_text and expect_text not in text:
            raise StepFailure(f"expected '{expect_text}' before the prompt")
        return session

    # -- scenarios --------------------------------------------------------------------------------------------
    def run_smoke(self):
        holder = {}

        def startup():
            holder["s"] = self.start_and_wait_banner(["--mode", self.args.mode])
            return "banner and prompt seen"

        try:
            self.step("startup", startup)
            if "s" in holder:
                self.step("exit", lambda: self.exit_session(holder["s"]))
        finally:
            self.close_sessions()

        def stderr_check():
            for session in self.sessions:
                with open(session.stderr_path, encoding="utf-8", errors="replace") as f:
                    err = f.read()
                for marker in ("Missing prerequisite", "ripgrep version is older"):
                    if marker in err:
                        raise StepFailure(f"session {session.index} stderr reports a prerequisite failure: "
                                          f"{err.strip()[:500]}")
            return "no prerequisite errors"

        self.step("stderr-check", stderr_check)

    def run_flow(self):
        args = self.args
        first = {}

        def startup():
            first["s"] = self.start_and_wait_banner(["--mode", args.mode])
            return "banner and prompt seen"

        def plan_offer():
            session = first["s"]
            session.send(args.prompt)
            kind = session.expect(args.turn_timeout, args.settle, accept_offer=True)
            if kind != "offer":
                raise StepFailure("the plan turn ended at the prompt without the plan offer "
                                  f"('{PLAN_OFFER}'); no plan file was written")
            return "plan offer seen"

        def edit_turn():
            first["s"].send(args.plan_answer)
            return self.wait_prompt(first["s"], "edit turn")

        try:
            self.step("startup", startup)
            self.step("plan-offer", plan_offer)
            self.step("edit-turn", edit_turn)
            self.step("exit", lambda: self.exit_session(first["s"]))
        finally:
            self.close_sessions()

        def find_session():
            self.session_id = self.find_session_id()
            if not self.session_id:
                older = len(self.older_session_folders)
                hint = (f" ({older} older session folder(s) ignored; with --state-home, use an --out path that no "
                        "earlier run on that state folder used)") if older else ""
                raise StepFailure(f"no session file found under {self.sessions_root()}{hint}")
            self.first_session_lines = self.count_session_lines(self.session_id)
            return self.session_id

        self.step("session-file", find_session)

        second = {}

        def resume():
            expected = f"Resumed session {self.session_id}"
            second["s"] = self.start_and_wait_banner(["--resume", self.session_id], expect_text=expected)
            return expected

        def resume_turn():
            second["s"].send(args.resume_prompt)
            return self.wait_prompt(second["s"], "resume turn")

        try:
            self.step("resume", resume)
            if args.resume_prompt:
                self.step("resume-turn", resume_turn)
            self.step("resume-exit", lambda: self.exit_session(second["s"]))
        finally:
            self.close_sessions()

    def close_sessions(self):
        for session in self.sessions:
            if not session._pty_log.closed:
                session.close()

    # -- artifacts --------------------------------------------------------------------------------------------
    def sessions_root(self):
        return os.path.join(self.state_home, "codeninja", "sessions")

    def _list_session_folders(self):
        root = self.sessions_root()
        if not os.path.isdir(root):
            return []
        with os.scandir(root) as entries:
            return sorted(entry.path for entry in entries if entry.is_dir(follow_symlinks=False))

    def session_folders(self):
        """The session folders created during this run (all of them when the state folder is the isolated one)."""
        return [folder for folder in self._list_session_folders() if folder not in self.older_session_folders]

    def _session_files(self):
        # Project folders also hold locks, recovery journals and private checkpoint data. Only use known
        # evidence files, never subdirectories or links. A failed run may have logs but no root transcript.
        for folder in self.session_folders():
            with os.scandir(folder) as entries:
                for entry in sorted(entries, key=lambda e: e.name):
                    if not _SESSION_ARTIFACT.fullmatch(entry.name):
                        continue
                    # Windows DirEntry.stat() may return zero instead of the link count.
                    info = os.stat(entry.path, follow_symlinks=False)
                    if stat.S_ISREG(info.st_mode) and info.st_nlink == 1:
                        yield entry

    def find_session_id(self):
        candidates = []
        for entry in self._session_files():
            if _SESSION_FILE.fullmatch(entry.name):
                candidates.append((entry.stat(follow_symlinks=False).st_mtime, entry.name[:-len(".jsonl")]))
        if not candidates:
            return None
        return max(candidates)[1]

    def count_session_lines(self, sid):
        """Number of non-empty lines in the root session file <sid>.jsonl (None when it is not found)."""
        for entry in self._session_files():
            if entry.name == f"{sid}.jsonl":
                with open(entry.path, encoding="utf-8", errors="replace") as f:
                    return sum(1 for line in f if line.strip())
        return None

    def collect(self):
        target = os.path.join(self.out, "sessions")
        os.makedirs(target, exist_ok=True)
        copied = []
        for entry in self._session_files():
            shutil.copy2(entry.path, os.path.join(target, entry.name))
            copied.append(entry.name)
        sid = self.session_id or self.find_session_id()
        artifacts = {"sessions_dir": "sessions", "session_file": None, "diagnostics_log": None,
                     "child_transcripts": [], "files": copied}
        if sid:
            if f"{sid}.jsonl" in copied:
                artifacts["session_file"] = f"sessions/{sid}.jsonl"
            if f"{sid}.log.jsonl" in copied:
                artifacts["diagnostics_log"] = f"sessions/{sid}.log.jsonl"
            artifacts["child_transcripts"] = [
                f"sessions/{n}" for n in copied
                if n.startswith(sid + ".") and n.endswith(".jsonl") and n != f"{sid}.log.jsonl"]
        return sid, artifacts

    def write_result(self, error=None):
        sid, artifacts = self.collect()
        ok = not self.failed and error is None and all(s["ok"] for s in self.steps)
        result = {
            "scenario": self.args.scenario,
            "ok": ok,
            "exit_code": 0 if ok else 1,
            "session_id": sid,
            "first_session_lines": self.first_session_lines,
            "steps": self.steps,
            "sessions": [s.describe(self.out) for s in self.sessions],
            "exit_codes": [s.exit_code for s in self.sessions],
            "artifacts": artifacts,
            "out": self.out,
            "repo": self.repo,
            "command": self.command,
            "profile": self.args.profile,
            "mode": self.args.mode,
            "state_home": self.args.state_home,
        }
        if error:
            result["error"] = error
        with open(os.path.join(self.out, "result.json"), "w", encoding="utf-8") as f:
            json.dump(result, f, indent=2)
            f.write("\n")
        return result


def parse_args(argv):
    parser = argparse.ArgumentParser(
        description="Drive an interactive CodeNinja session through a pty and collect evidence.")
    sub = parser.add_subparsers(dest="scenario", required=True)

    def common(p):
        p.add_argument("--codeninja", default=os.environ.get("CODENINJA_CMD") or "codeninja",
                       help="command that starts CodeNinja, split with shlex (default: $CODENINJA_CMD or codeninja)")
        p.add_argument("--profile", help="profile passed as --profile")
        p.add_argument("--settings", help="settings file copied to the isolated user settings "
                                          "($XDG_CONFIG_HOME/codeninja/settings.json)")
        p.add_argument("--state-home", metavar="DIR",
                       help="existing XDG state folder used as XDG_STATE_HOME instead of the isolated one, so a "
                            "sign-in made there beforehand is found; only session folders created during the run "
                            "are collected, and its auth.json is never copied to --out")
        p.add_argument("--fixture", default=DEFAULT_FIXTURE, help=f"fixture repository (default: {DEFAULT_FIXTURE})")
        p.add_argument("--mode", default="plan", choices=["ask", "plan", "edit"],
                       help="mode of the first session (default: plan; run accepts only plan)")
        p.add_argument("--turn-timeout", type=float, default=900.0,
                       help="seconds to wait for each prompt (default: 900)")
        p.add_argument("--settle", type=float, default=2.0,
                       help="seconds without output before a prompt counts as reached (default: 2)")
        p.add_argument("--out", help="output folder, must be empty or absent "
                                     "(default: ./e2e-out/<scenario>-<timestamp>)")

    common(sub.add_parser("smoke", help="start the REPL and exit"))
    run = sub.add_parser("run", help="plan -> accept -> edit -> exit -> resume -> exit")
    common(run)
    run.add_argument("--prompt", required=True, help="first prompt (sent in --mode)")
    run.add_argument("--plan-answer", default="", help='answer to the plan offer (default: "" = accept)')
    run.add_argument("--resume-prompt", help="prompt sent after resuming (optional)")

    args = parser.parse_args(argv)
    if args.scenario == "run":
        if args.mode != "plan":
            parser.error("run requires --mode plan (its plan-offer step needs the plan offer)")
        for option, value in (("--prompt", args.prompt), ("--plan-answer", args.plan_answer),
                              ("--resume-prompt", args.resume_prompt)):
            if value and ("\n" in value or "\r" in value):
                parser.error(f"{option} must be a single line (no newline or carriage return)")
    if args.turn_timeout <= 0 or args.settle < 0:
        parser.error("--turn-timeout must be positive and --settle non-negative")
    try:
        if not shlex.split(args.codeninja):
            parser.error("--codeninja must not be empty")
    except ValueError as ex:
        parser.error(f"--codeninja: {ex}")
    if not os.path.isdir(args.fixture):
        parser.error(f"--fixture {args.fixture} is not a directory")
    args.fixture = os.path.realpath(args.fixture)
    if args.settings and not os.path.isfile(args.settings):
        parser.error(f"--settings {args.settings} is not a file")
    if args.state_home is not None:
        if not os.path.isdir(args.state_home):
            parser.error(f"--state-home {args.state_home} is not an existing folder")
        args.state_home = os.path.realpath(args.state_home)
    if not args.out:
        stamp = datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
        args.out = os.path.join(os.getcwd(), "e2e-out", f"{args.scenario}-{stamp}")
    if os.path.exists(args.out) and (not os.path.isdir(args.out) or os.listdir(args.out)):
        parser.error(f"--out {args.out} exists and is not an empty folder")
    os.makedirs(args.out, exist_ok=True)
    args.out = os.path.realpath(args.out)
    return args


def main(argv=None):
    args = parse_args(argv)
    scenario = Scenario(args)
    error = None
    try:
        scenario.prepare()
        if args.scenario == "smoke":
            scenario.run_smoke()
        else:
            scenario.run_flow()
    except subprocess.CalledProcessError as ex:
        error = f"fixture setup failed: {' '.join(ex.cmd)}: {(ex.stderr or b'').decode(errors='replace').strip()}"
    except Exception as ex:  # keep collecting artifacts on unexpected harness errors
        error = f"{type(ex).__name__}: {ex}"
    finally:
        scenario.close_sessions()
    result = scenario.write_result(error)

    for step in result["steps"]:
        status = "SKIP" if step.get("skipped") else ("ok" if step["ok"] else "FAIL")
        print(f"[{status:>4}] {step['name']} ({step['seconds']:.1f}s) {step['detail']}")
    if error:
        print(f"[FAIL] harness: {error}")
    print(f"result: {'ok' if result['ok'] else 'FAILED'} -> {os.path.join(args.out, 'result.json')}")
    return result["exit_code"]


if __name__ == "__main__":
    sys.exit(main())
