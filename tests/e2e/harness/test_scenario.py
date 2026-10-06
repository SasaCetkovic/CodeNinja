"""Offline self-test of the e2e fixture and harness (stdlib unittest, no model, no network beyond loopback).

Run: CODENINJA_CMD=/path/to/codeninja python3 -m unittest discover -s tests/e2e/harness -v
Set E2E_KEEP_OUT=1 to keep the temporary output folders for inspection.
Set E2E_SKIP_CODENINJA=1 to skip (rather than fail) the tests that need codeninja.
"""
import json
import os
import shlex
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import scenario  # noqa: E402  (pure prompt-detection helpers)
import success_signal  # noqa: E402

FIXTURE = os.path.normpath(os.path.join(HERE, "..", "fixture"))
SCENARIO = os.path.join(HERE, "scenario.py")
FAKE_PROVIDER = os.path.join(HERE, "fake_provider.py")
MCP_SERVER = os.path.join(FIXTURE, "tools", "mcp", "fixture_server.py")
HOOK = os.path.join(FIXTURE, ".claude", "hooks", "block-git-commit.sh")
HOOK_REASON = ("Blocked by project policy: commits and pushes are made by the maintainer. "
               "Leave your changes uncommitted.")
PLAN_RELATIVE = ".agents/plans/ts-1-line-count.md"
FIRST_PROMPT = "Plan the work for issue TS-1."
RESUME_PROMPT = "Summarize what was done."


def codeninja_cmd():
    return os.environ.get("CODENINJA_CMD") or "codeninja"


def hook_env():
    """Host env without CLAUDE_PROJECT_DIR, which would point the configured hook command at another project."""
    env = dict(os.environ)
    env.pop("CLAUDE_PROJECT_DIR", None)
    return env


def hermetic_env():
    env = dict(os.environ)
    env.pop("TYPESAFE_API_KEY", None)
    return env


def require_codeninja():
    if os.environ.get("E2E_SKIP_CODENINJA", "").strip():
        raise unittest.SkipTest("needs codeninja; skipped because E2E_SKIP_CODENINJA is set")
    argv = shlex.split(codeninja_cmd())
    if not argv or shutil.which(argv[0]) is None:
        raise AssertionError(f"codeninja not found ({codeninja_cmd()!r}); set CODENINJA_CMD")


def read_jsonl(path):
    with open(path, encoding="utf-8") as f:
        return [json.loads(line) for line in f if line.strip()]


class TempDirTestCase(unittest.TestCase):
    def make_dir(self, prefix):
        path = os.path.realpath(tempfile.mkdtemp(prefix=prefix))
        if not os.environ.get("E2E_KEEP_OUT"):
            self.addCleanup(shutil.rmtree, path, True)
        return path


class FakeProvider:
    """Runs fake_provider.py with a script; yields its port."""

    def __init__(self, workdir, responses):
        self.script = os.path.join(workdir, "script.json")
        self.requests = os.path.join(workdir, "requests.jsonl")
        with open(self.script, "w", encoding="utf-8") as f:
            json.dump(responses, f)
        self.proc = subprocess.Popen(
            [sys.executable, FAKE_PROVIDER, "--script", self.script, "--requests", self.requests],
            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
        self.port = int(self.proc.stdout.readline().strip())

    def settings(self, path):
        with open(path, "w", encoding="utf-8") as f:
            json.dump({
                "defaultProfile": "fake",
                "profiles": {"fake": {
                    "modelId": "fake-model",
                    "provider": {"endpoint": f"http://127.0.0.1:{self.port}/v1", "apiKey": "fake-key"},
                    "promptVariant": "glm",
                }},
            }, f)
        return path

    def stop(self):
        self.proc.kill()
        self.proc.wait(10)
        self.proc.stdout.close()

    def bodies(self):
        return [r["body"] for r in read_jsonl(self.requests)] if os.path.exists(self.requests) else []


def run_scenario(args, timeout=600):
    return subprocess.run([sys.executable, SCENARIO] + args, env=hermetic_env(), capture_output=True, text=True,
                          timeout=timeout)


# ---------------------------------------------------------------------------------------------------------------
class RequireCodeninjaTests(unittest.TestCase):
    """A nonblank E2E_SKIP_CODENINJA skips; blank or unset fails when the command is missing."""

    def outcome(self, skip_value):
        """Calls require_codeninja() with a missing CODENINJA_CMD; a SkipTest is returned, never raised here."""
        with mock.patch.dict(os.environ, {"CODENINJA_CMD": os.path.join(HERE, "no-such-codeninja")}):
            os.environ.pop("E2E_SKIP_CODENINJA", None)
            if skip_value is not None:
                os.environ["E2E_SKIP_CODENINJA"] = skip_value
            try:
                require_codeninja()
            except unittest.SkipTest:
                return "skip"
            except AssertionError:
                return "fail"
            return "found"

    def test_nonblank_value_skips(self):
        for value in ("1", "0"):
            with self.subTest(value=value):
                self.assertEqual(self.outcome(value), "skip")

    def test_blank_or_unset_fails(self):
        for value in ("", " \t", None):
            with self.subTest(value=value):
                self.assertEqual(self.outcome(value), "fail")


# ---------------------------------------------------------------------------------------------------------------
class PromptDetectionTests(unittest.TestCase):
    def test_strip_ansi(self):
        self.assertEqual(scenario.strip_ansi("\x1b[2mthought\x1b[0m done"), "thought done")  # CSI
        self.assertEqual(scenario.strip_ansi("\x1b]0;title\x07text"), "text")  # OSC with BEL
        self.assertEqual(scenario.strip_ansi("\x1b]8;;http://x\x1b\\link"), "link")  # OSC with ST
        self.assertEqual(scenario.strip_ansi("\x1b[?1h\x1b=banner"), "banner")  # ESC =
        self.assertEqual(scenario.strip_ansi("a\r\nb\rc\nask> "), "a\nbc\nask> ")  # \r\n and lone \r

    def test_ends_with_prompt(self):
        self.assertTrue(scenario.ends_with_prompt("ask> "))
        self.assertTrue(scenario.ends_with_prompt("answer\nplan> "))
        self.assertTrue(scenario.ends_with_prompt("answer\nedit> "))
        self.assertFalse(scenario.ends_with_prompt("> "))
        self.assertFalse(scenario.ends_with_prompt("answer\n> "))
        self.assertFalse(scenario.ends_with_prompt("a> "))
        self.assertFalse(scenario.ends_with_prompt("task> "))
        self.assertFalse(scenario.ends_with_prompt("quote\nask> text"))
        self.assertFalse(scenario.ends_with_prompt("ask> \n"))  # an empty-line submit: the prompt is not the end
        self.assertFalse(scenario.ends_with_prompt("x\nplan> \n"))
        self.assertFalse(scenario.ends_with_prompt(""))

    def test_ends_with_plan_offer(self):
        self.assertTrue(scenario.ends_with_plan_offer("plan written.\n" + scenario.PLAN_OFFER + " "))
        self.assertTrue(scenario.ends_with_plan_offer(scenario.PLAN_OFFER))
        self.assertFalse(scenario.ends_with_plan_offer(scenario.PLAN_OFFER + "\nask> "))


# ---------------------------------------------------------------------------------------------------------------
class McpServerTests(unittest.TestCase):
    def test_initialize_list_and_call(self):
        requests = [
            {"jsonrpc": "2.0", "id": 0, "method": "server/discover", "params": {}},
            {"jsonrpc": "2.0", "id": 1, "method": "initialize",
             "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "t", "version": "1"}}},
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            {"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}},
            {"jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": {"name": "get_issue", "arguments": {"id": "TS-1"}}},
            {"jsonrpc": "2.0", "id": 4, "method": "tools/call", "params": {"name": "get_issue", "arguments": {"id": "TS-404"}}},
            {"jsonrpc": "2.0", "id": 5, "method": "tools/call",
             "params": {"name": "log_work", "arguments": {"issue": "TS-1", "summary": "Added LineCount."}}},
            {"jsonrpc": "2.0", "id": 6, "method": "tools/call",
             "params": {"name": "log_work", "arguments": {"issue": "TS-404", "summary": "x"}}},
        ]
        stdin = "".join(json.dumps(r) + "\n" for r in requests)
        proc = subprocess.run([sys.executable, MCP_SERVER], input=stdin, capture_output=True, text=True,
                              cwd=FIXTURE, timeout=30)
        self.assertEqual(proc.returncode, 0, proc.stderr)
        replies = {r["id"]: r for r in map(json.loads, proc.stdout.splitlines())}
        self.assertEqual(sorted(replies), [0, 1, 2, 3, 4, 5, 6], "notifications must not be answered")

        self.assertEqual(replies[0]["error"]["code"], -32601)
        self.assertEqual(replies[1]["result"]["protocolVersion"], "2025-11-25")
        self.assertIn("tools", replies[1]["result"]["capabilities"])

        tools = {t["name"]: t for t in replies[2]["result"]["tools"]}
        self.assertEqual(set(tools), {"get_issue", "log_work"})
        self.assertTrue(tools["get_issue"]["annotations"]["readOnlyHint"])
        self.assertFalse(tools["log_work"]["annotations"]["readOnlyHint"])
        self.assertEqual(tools["get_issue"]["inputSchema"]["required"], ["id"])
        self.assertEqual(sorted(tools["log_work"]["inputSchema"]["required"]), ["issue", "summary"])

        issue = replies[3]["result"]
        self.assertFalse(issue.get("isError", False))
        self.assertIn("Add LineCount to TextStatistics", issue["content"][0]["text"])

        self.assertTrue(replies[4]["result"]["isError"])
        self.assertIn("TS-404", replies[4]["result"]["content"][0]["text"])

        self.assertFalse(replies[5]["result"].get("isError", False))
        self.assertIn("Logged work entry #1 on TS-1", replies[5]["result"]["content"][0]["text"])
        self.assertTrue(replies[6]["result"]["isError"])


# ---------------------------------------------------------------------------------------------------------------
class HookTests(unittest.TestCase):
    def run_hook(self, payload, command=None):
        argv = ["bash", "-c", command] if command else [HOOK]
        return subprocess.run(argv, input=json.dumps(payload), capture_output=True, text=True, cwd=FIXTURE,
                              env=hook_env(), timeout=30)

    @staticmethod
    def bash(command):
        return {"session_id": "s", "transcript_path": "/tmp/t.jsonl", "cwd": FIXTURE, "permission_mode": "default",
                "hook_event_name": "PreToolUse", "tool_name": "Bash", "tool_input": {"command": command}}

    def test_hook_is_executable_and_configured_in_claude_format(self):
        self.assertTrue(os.access(HOOK, os.X_OK), "hook script must be executable")
        with open(os.path.join(FIXTURE, ".claude", "settings.json"), encoding="utf-8") as f:
            settings = json.load(f)
        entries = settings["hooks"]["PreToolUse"]
        self.assertEqual(entries[0]["matcher"], "Bash")
        self.assertEqual(entries[0]["hooks"][0]["type"], "command")
        self.assertIn(".claude/hooks/block-git-commit.sh", entries[0]["hooks"][0]["command"])

    def test_blocks_commit_and_push(self):
        for command in ("git commit -m x", "git push", "git add -A && git commit -am 'y'", "git push origin main",
                        "git -C . commit -m x", "git -c user.name=x commit", "git --no-pager push"):
            with self.subTest(command=command):
                proc = self.run_hook(self.bash(command))
                self.assertEqual(proc.returncode, 2)
                self.assertEqual(proc.stderr.strip(), HOOK_REASON)

    def test_allows_other_commands_and_tools(self):
        for command in ("git status", "git log --oneline", "dotnet test TextStats.slnx", "echo git-commit",
                        "git commit-tree x", "git stash push"):
            with self.subTest(command=command):
                proc = self.run_hook(self.bash(command))
                self.assertEqual(proc.returncode, 0, proc.stderr)
                self.assertEqual(proc.stderr, "")
        read = dict(self.bash("x"), tool_name="Read", tool_input={"file_path": "CHANGELOG.md"})
        self.assertEqual(self.run_hook(read).returncode, 0)

    def test_configured_command_runs_from_project_root(self):
        with open(os.path.join(FIXTURE, ".claude", "settings.json"), encoding="utf-8") as f:
            command = json.load(f)["hooks"]["PreToolUse"][0]["hooks"][0]["command"]
        self.assertEqual(self.run_hook(self.bash("git commit -m x"), command).returncode, 2)
        self.assertEqual(self.run_hook(self.bash("git status"), command).returncode, 0)


# ---------------------------------------------------------------------------------------------------------------
class SmokeTests(TempDirTestCase):
    def test_smoke(self):
        require_codeninja()
        out = os.path.join(self.make_dir("cn-e2e-smoke-"), "out")
        proc = run_scenario(["smoke", "--out", out, "--settle", "0.5", "--turn-timeout", "120"])
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        with open(os.path.join(out, "result.json"), encoding="utf-8") as f:
            result = json.load(f)
        self.assertTrue(result["ok"])
        self.assertEqual(result["exit_codes"], [0])
        with open(os.path.join(out, "session-1.stdout.txt"), encoding="utf-8") as f:
            self.assertIn("CodeNinja interactive session started", f.read())


# ---------------------------------------------------------------------------------------------------------------
def full_flow_script(repo):
    """Plan mode writes a plan; edit mode uses the skill, both MCP tools, a blocked git commit and a review sub-agent;
    the resumed session answers once."""
    plan = "# Plan: TS-1 LineCount\n\n1. Add `LineCount` to `TextStatistics`.\n2. Add tests.\n3. Add a changelog entry.\n"

    def call(call_id, name, arguments):
        return {"tool_calls": [{"id": call_id, "name": name, "arguments": arguments}]}

    return [
        # session 1, plan mode
        dict(call("call_plan", "Write", {"file_path": os.path.join(repo, PLAN_RELATIVE), "content": plan}),
             reasoning="I will write the plan file first."),
        {"content": f"The plan is in {PLAN_RELATIVE}."},
        # edit turn after accepting the offer
        call("call_skill", "Skill", {"name": "changelog"}),
        call("call_get_issue", "mcp__fixture__get_issue", {"id": "TS-1"}),
        call("call_log_work", "mcp__fixture__log_work", {"issue": "TS-1", "summary": "Implemented LineCount."}),
        call("call_commit", "Bash", {"command": "git commit -am 'Add LineCount (TS-1)'"}),
        call("call_review", "Agent", {"description": "Review changes", "prompt": "Review the uncommitted changes."}),
        {"content": "Findings: none."},  # the review sub-agent's answer (fresh context)
        {"content": "Implemented TS-1; the commit was blocked by project policy, so the changes stay uncommitted."},
        # session 2, resumed
        {"content": "We planned and implemented TS-1 in the previous session."},
    ]


class FullRunTests(TempDirTestCase):
    def test_full_offline_run(self):
        require_codeninja()
        work = self.make_dir("cn-e2e-run-")
        out = os.path.join(work, "out")
        repo = os.path.join(out, "repo")
        provider = FakeProvider(work, full_flow_script(repo))
        self.addCleanup(provider.stop)

        proc = run_scenario(["run", "--out", out, "--settings", provider.settings(os.path.join(work, "settings.json")),
                             "--prompt", FIRST_PROMPT, "--resume-prompt", RESUME_PROMPT,
                             "--settle", "0.5", "--turn-timeout", "120"])
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)

        with open(os.path.join(out, "result.json"), encoding="utf-8") as f:
            result = json.load(f)
        self.assertTrue(result["ok"], json.dumps(result["steps"], indent=2))
        self.assertEqual(result["exit_codes"], [0, 0])
        self.assertEqual([s["name"] for s in result["steps"]],
                         ["startup", "plan-offer", "edit-turn", "exit", "session-file", "resume", "resume-turn",
                          "resume-exit"])
        sid = result["session_id"]
        self.assertTrue(sid)

        # plan file written in plan mode
        self.assertTrue(os.path.isfile(os.path.join(repo, PLAN_RELATIVE)))

        # resume printed its confirmation
        with open(os.path.join(out, "session-2.stdout.txt"), encoding="utf-8") as f:
            self.assertIn(f"Resumed session {sid}", f.read())

        # session file holds the skill, MCP and hook results
        artifacts = result["artifacts"]
        self.assertEqual(artifacts["session_file"], f"sessions/{sid}.jsonl")
        results = {}
        for record in read_jsonl(os.path.join(out, artifacts["session_file"])):
            if record.get("t") == "msg" and record["msg"]["role"] == "tool":
                for content in record["msg"]["contents"]:
                    if content.get("$type") == "functionResult":
                        results[content["callId"]] = str(content.get("result"))
        self.assertIn('Skill activated: "changelog"', results["call_skill"])
        self.assertIn("Add LineCount to TextStatistics", results["call_get_issue"])
        self.assertIn("Logged work entry #1 on TS-1", results["call_log_work"])
        self.assertIn(HOOK_REASON, results["call_commit"])
        self.assertIn("Findings: none.", results["call_review"])

        # provider saw every scripted request; the hook reason reached the model in the request after the blocked call
        bodies = provider.bodies()
        self.assertEqual(len(bodies), 10)
        after_block = bodies[6]["messages"][-1]
        self.assertEqual(after_block["role"], "tool")
        self.assertEqual(after_block["tool_call_id"], "call_commit")
        self.assertIn(HOOK_REASON, after_block["content"])

        # the review sub-agent ran with a fresh context (no parent history)
        child = json.dumps(bodies[7]["messages"])
        self.assertIn("Review the uncommitted changes.", child)
        self.assertNotIn(FIRST_PROMPT, child)

        # the resumed request carries the earlier history
        resumed = bodies[9]["messages"]
        resumed_text = json.dumps(resumed)
        self.assertIn(FIRST_PROMPT, resumed_text)
        self.assertIn(HOOK_REASON, resumed_text)
        self.assertIn("call_plan", resumed_text)
        self.assertIn(RESUME_PROMPT, json.dumps(resumed[-1]))

        # captured stderr (sub-agent status lines), child transcript and diagnostics log
        with open(os.path.join(out, "session-1.stderr.txt"), encoding="utf-8") as f:
            self.assertIn("Agent ", f.read())
        self.assertTrue(artifacts["child_transcripts"])
        for child_path in artifacts["child_transcripts"]:
            self.assertGreater(os.path.getsize(os.path.join(out, child_path)), 0)
        self.assertEqual(artifacts["diagnostics_log"], f"sessions/{sid}.log.jsonl")
        diagnostics = read_jsonl(os.path.join(out, artifacts["diagnostics_log"]))
        self.assertTrue(any(d.get("kind") == "hook" and d.get("outcome") == "blocked" for d in diagnostics))
        for name in ("session-1.pty.log", "session-2.pty.log", "session-1.stdout.txt"):
            self.assertGreater(os.path.getsize(os.path.join(out, name)), 0, name)

        # session 1's line count separates it from the resume; the success-signal verifier passes on this run
        self.assertIsInstance(result["first_session_lines"], int)
        self.assertGreater(result["first_session_lines"], 0)
        report = success_signal.check_run(out)
        self.assertTrue(report["pass"], report["reasons"])
        self.assertEqual("fake", report["child_profile"])


# ---------------------------------------------------------------------------------------------------------------
OLDER_SESSION = "11111111-1111-1111-1111-111111111111"
AUTH_SENTINEL = "DUMMY-AUTH-SENTINEL-not-a-real-token"


class StateHomeTests(TempDirTestCase):
    """--state-home: an existing XDG state folder (with a sign-in) replaces the isolated one."""

    def make_state(self, work):
        """A state folder as an earlier `codeninja login` and an earlier run left it: a dummy auth.json and an
        older session folder whose session file is newer than anything this run writes."""
        state = os.path.join(work, "state")
        older = os.path.join(state, "codeninja", "sessions", "older-project")
        os.makedirs(older)
        auth = os.path.join(state, "codeninja", "auth.json")
        with open(auth, "w", encoding="utf-8") as f:
            json.dump({"chatgpt": {"accessToken": AUTH_SENTINEL}}, f)
        os.chmod(auth, 0o600)
        for name in (f"{OLDER_SESSION}.jsonl", f"{OLDER_SESSION}.log.jsonl", "auth.json"):
            path = os.path.join(older, name)
            with open(path, "w", encoding="utf-8") as f:
                f.write(AUTH_SENTINEL + "\n")
            future = 4102444800  # 2100-01-01: the newest session file by far
            os.utime(path, (future, future))
        return state, auth

    def assert_no_credentials(self, out):
        for folder, _, names in os.walk(out):
            self.assertNotIn("auth.json", names, folder)
            for name in names:
                with open(os.path.join(folder, name), "rb") as f:
                    self.assertNotIn(AUTH_SENTINEL.encode(), f.read(), os.path.join(folder, name))

    def test_missing_state_home_is_a_usage_error(self):
        work = self.make_dir("cn-e2e-state-usage-")
        a_file = os.path.join(work, "a-file")
        with open(a_file, "w", encoding="utf-8") as f:
            f.write("x")
        for scenario_args in (["smoke"], ["run", "--prompt", "p"]):
            for value in (os.path.join(work, "no-such-folder"), a_file):
                with self.subTest(scenario=scenario_args[0], value=value):
                    out = os.path.join(work, "out")
                    proc = run_scenario(scenario_args + ["--out", out, "--state-home", value], timeout=60)
                    self.assertEqual(proc.returncode, 2, proc.stdout + proc.stderr)
                    self.assertIn("--state-home", proc.stderr)
                    self.assertIn("is not an existing folder", proc.stderr)
                    # A usage error starts nothing and creates nothing.
                    self.assertFalse(os.path.exists(out))
                    self.assertFalse(os.path.exists(os.path.join(work, "no-such-folder")))

    def test_only_session_folders_created_during_the_run_are_searched_and_collected(self):
        """Without codeninja: the scenario's own bookkeeping over a state folder an earlier run used."""
        work = self.make_dir("cn-e2e-state-unit-")
        state, auth = self.make_state(work)
        out = os.path.join(work, "out")
        run = scenario.Scenario(scenario.parse_args(["smoke", "--out", out, "--state-home", state]))

        self.assertEqual(run.state_home, os.path.realpath(state))
        self.assertEqual(run.env["XDG_STATE_HOME"], os.path.realpath(state))
        # HOME and the config folder stay isolated under --out.
        self.assertEqual(run.env["HOME"], os.path.join(out, "home"))
        self.assertEqual(run.env["XDG_CONFIG_HOME"], os.path.join(out, "home", ".config"))
        self.assertEqual(run.session_folders(), [])
        self.assertIsNone(run.find_session_id())

        sid = "22222222-2222-2222-2222-222222222222"
        created = os.path.join(state, "codeninja", "sessions", "this-run")
        os.makedirs(created)
        for name in (f"{sid}.jsonl", f"{sid}.log.jsonl", "auth.json"):
            with open(os.path.join(created, name), "w", encoding="utf-8") as f:
                f.write("{}\n")

        self.assertEqual(run.session_folders(), [created])
        self.assertEqual(run.find_session_id(), sid)
        found, artifacts = run.collect()
        self.assertEqual(found, sid)
        self.assertEqual(artifacts["files"], [f"{sid}.jsonl", f"{sid}.log.jsonl"])
        self.assertEqual(sorted(os.listdir(os.path.join(out, "sessions"))), [f"{sid}.jsonl", f"{sid}.log.jsonl"])
        self.assert_no_credentials(out)
        self.assertTrue(os.path.isfile(auth))

    def test_host_codex_home_never_reaches_the_scenario(self):
        """A host CODEX_HOME would win over the isolated ~/.codex and hand over the host's Codex CLI sign-in."""
        work = self.make_dir("cn-e2e-codex-home-")
        state = os.path.join(work, "state")
        os.makedirs(state)
        with mock.patch.dict(os.environ, {"CODEX_HOME": os.path.join(work, "host-codex")}):
            for index, extra in enumerate(([], ["--state-home", state])):
                with self.subTest(extra=extra):
                    out = os.path.join(work, f"out-{index}")
                    run = scenario.Scenario(scenario.parse_args(["smoke", "--out", out] + extra))
                    self.assertNotIn("CODEX_HOME", run.env)
                    self.assertEqual(run.env["HOME"], os.path.join(out, "home"))

    def test_isolated_state_home_collects_every_session_folder(self):
        """Without --state-home nothing changes: the state folder is new, so no folder counts as older."""
        work = self.make_dir("cn-e2e-state-default-")
        out = os.path.join(work, "out")
        run = scenario.Scenario(scenario.parse_args(["smoke", "--out", out]))
        self.assertEqual(run.state_home, os.path.join(out, "home", ".local", "state"))
        self.assertEqual(run.older_session_folders, set())
        folder = os.path.join(run.sessions_root(), "p")
        os.makedirs(folder)
        self.assertEqual(run.session_folders(), [folder])

    def test_run_with_state_home_uses_it_and_keeps_older_sessions_and_auth_json_out(self):
        require_codeninja()
        work = self.make_dir("cn-e2e-state-run-")
        state, auth = self.make_state(work)
        with open(auth, "rb") as f:
            auth_before = f.read()
        out = os.path.join(work, "out")
        provider = FakeProvider(work, full_flow_script(os.path.join(out, "repo")))
        self.addCleanup(provider.stop)

        proc = run_scenario(["run", "--out", out, "--state-home", state,
                             "--settings", provider.settings(os.path.join(work, "settings.json")),
                             "--prompt", FIRST_PROMPT, "--resume-prompt", RESUME_PROMPT,
                             "--settle", "0.5", "--turn-timeout", "120"])
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)

        with open(os.path.join(out, "result.json"), encoding="utf-8") as f:
            result = json.load(f)
        self.assertTrue(result["ok"], json.dumps(result["steps"], indent=2))
        self.assertEqual(result["exit_codes"], [0, 0])
        self.assertEqual(result["state_home"], os.path.realpath(state))
        sid = result["session_id"]
        self.assertTrue(sid)
        self.assertNotEqual(sid, OLDER_SESSION)

        # The run used the given state folder: its sessions are there, in a folder created during the run, and the
        # isolated state folder under --out holds none.
        sessions_root = os.path.join(state, "codeninja", "sessions")
        created = [d for d in os.listdir(sessions_root) if d != "older-project"]
        self.assertEqual(len(created), 1, created)
        self.assertTrue(os.path.isfile(os.path.join(sessions_root, created[0], f"{sid}.jsonl")))
        self.assertFalse(os.path.exists(os.path.join(out, "home", ".local", "state", "codeninja")))

        # --out holds only this run's sessions and no auth.json.
        collected = sorted(os.listdir(os.path.join(out, "sessions")))
        self.assertEqual(collected, sorted(result["artifacts"]["files"]))
        self.assertIn(f"{sid}.jsonl", collected)
        self.assertTrue(all(name.startswith(sid + ".") for name in collected), collected)
        self.assert_no_credentials(out)

        # The state folder's own files are untouched.
        with open(auth, "rb") as f:
            self.assertEqual(f.read(), auth_before)
        self.assertEqual(sorted(os.listdir(os.path.join(sessions_root, "older-project"))),
                         sorted(["auth.json", f"{OLDER_SESSION}.jsonl", f"{OLDER_SESSION}.log.jsonl"]))
        self.assertTrue(success_signal.check_run(out)["pass"])


# ---------------------------------------------------------------------------------------------------------------
class ErrorRowTests(TempDirTestCase):
    def run_with_provider(self, responses, *extra):
        work = self.make_dir("cn-e2e-err-")
        out = os.path.join(work, "out")
        provider = FakeProvider(work, responses)
        self.addCleanup(provider.stop)
        proc = run_scenario(["run", "--out", out, "--settings", provider.settings(os.path.join(work, "settings.json")),
                             "--prompt", FIRST_PROMPT, "--settle", "0.5"] + list(extra))
        return proc, out

    @staticmethod
    def load(out):
        with open(os.path.join(out, "result.json"), encoding="utf-8") as f:
            result = json.load(f)
        return result, {s["name"]: s for s in result["steps"]}

    def assert_artifacts(self, out, sessions=1):
        for index in range(1, sessions + 1):
            for suffix in ("pty.log", "stdout.txt", "stderr.txt"):
                self.assertTrue(os.path.isfile(os.path.join(out, f"session-{index}.{suffix}")), suffix)
        self.assertTrue(os.path.isdir(os.path.join(out, "sessions")))

    def test_plan_turn_without_plan_fails_plan_offer(self):
        require_codeninja()
        proc, out = self.run_with_provider([{"content": "No plan is needed."}], "--turn-timeout", "120")
        self.assertEqual(proc.returncode, 1, proc.stdout + proc.stderr)
        result, steps = self.load(out)
        self.assertFalse(result["ok"])
        self.assertTrue(steps["startup"]["ok"])
        self.assertFalse(steps["plan-offer"]["ok"])
        self.assertIn("without the plan offer", steps["plan-offer"]["detail"])
        self.assertTrue(steps["edit-turn"]["skipped"])
        self.assertTrue(steps["resume"]["skipped"])
        # /exit was sent: the session ended normally rather than being killed
        self.assertEqual(result["exit_codes"], [0])
        self.assertFalse(result["sessions"][0]["killed"])
        self.assert_artifacts(out)
        self.assertIsNotNone(result["artifacts"]["session_file"])

    def test_hanging_turn_times_out(self):
        require_codeninja()
        proc, out = self.run_with_provider([{"delay": 120, "content": "too late"}], "--turn-timeout", "30")
        self.assertEqual(proc.returncode, 1, proc.stdout + proc.stderr)
        result, steps = self.load(out)
        self.assertTrue(steps["startup"]["ok"], steps["startup"]["detail"])
        self.assertFalse(steps["plan-offer"]["ok"])
        self.assertEqual(steps["plan-offer"]["failure"], "timeout")
        self.assertIn("timeout", steps["plan-offer"]["detail"])
        self.assertTrue(result["sessions"][0]["killed"])
        self.assert_artifacts(out)

    def test_process_exiting_immediately_fails_with_its_exit_code(self):
        work = self.make_dir("cn-e2e-die-")
        out = os.path.join(work, "out")
        proc = run_scenario(["run", "--out", out, "--prompt", FIRST_PROMPT, "--turn-timeout", "30",
                             "--codeninja", "bash -c 'echo dying >&2; exit 3'"])
        self.assertEqual(proc.returncode, 1, proc.stdout + proc.stderr)
        result, steps = self.load(out)
        self.assertFalse(steps["startup"]["ok"])
        self.assertEqual(steps["startup"]["failure"], "exited")
        self.assertIn("code 3", steps["startup"]["detail"])
        self.assertIn("stderr: dying", steps["startup"]["detail"])
        self.assertEqual(result["exit_codes"], [3])
        self.assert_artifacts(out)
        with open(os.path.join(out, "session-1.stderr.txt"), encoding="utf-8") as f:
            self.assertIn("dying", f.read())

    def test_run_without_prompt_is_a_usage_error(self):
        proc = run_scenario(["run"], timeout=60)
        self.assertEqual(proc.returncode, 2)
        self.assertIn("--prompt", proc.stderr)

    def test_run_rejects_non_plan_mode_and_multiline_input(self):
        for extra in (["--prompt", "p", "--mode", "edit"], ["--prompt", "line 1\nline 2"],
                      ["--prompt", "p", "--resume-prompt", "a\rb"]):
            with self.subTest(extra=extra):
                proc = run_scenario(["run"] + extra, timeout=60)
                self.assertEqual(proc.returncode, 2, proc.stdout + proc.stderr)


if __name__ == "__main__":
    unittest.main()
