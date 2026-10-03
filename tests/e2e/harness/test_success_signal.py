"""Tests of success_signal.py on synthetic run folders (stdlib unittest, no codeninja needed).

Run: python3 -m unittest discover -s tests/e2e/harness -v
"""
import contextlib
import io
import json
import os
import shutil
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import success_signal  # noqa: E402

SID = "01a0fe32-49ae-742c-8aed-ee3ba8d3da44"
CHILD = f"{SID}.1"
PLAN = ".agents/plans/ts-1.md"
STDERR = "Blocked by policy X.\n"
REVIEW_PROMPT = "Review the uncommitted change."


def write_jsonl(path, records):
    with open(path, "w", encoding="utf-8") as f:
        for record in records:
            f.write(json.dumps(record) + "\n")


def header(profile="fireworks/glm-5.3", cwd="/work/repo"):
    return {"t": "header", "sessionId": SID, "cwd": cwd, "profile": profile}


def event(kind, **fields):
    return dict({"t": "event", "kind": kind}, **fields)


def msg(role, *contents):
    return {"t": "msg", "msg": {"role": role, "contents": list(contents)}}


def text(value):
    return {"$type": "text", "text": value}


def call(call_id, tool, /, **arguments):
    return {"$type": "functionCall", "callId": call_id, "name": tool, "arguments": arguments}


def result(call_id, value):
    return {"$type": "functionResult", "callId": call_id, "result": value}


def exchange(call_id, tool, outcome, /, **arguments):
    return [msg("assistant", call(call_id, tool, **arguments)), msg("tool", result(call_id, outcome))]


def provider(outcome="ok", inp=1000, cached=800, error=None):
    record = {"kind": "provider", "outcome": outcome, "inputTokens": inp, "cachedInputTokens": cached}
    if error:
        record["error"] = error
    return record


class Run:
    """A passing run folder, built from parts that individual tests replace."""

    def __init__(self):
        self.plan_write = exchange("w1", "Write", f"File created successfully at: /work/repo/{PLAN}",
                                   file_path=f"/work/repo/{PLAN}", content="# Plan")
        self.accept = [event("mode", mode="edit"), event("planAccepted", path=PLAN)]
        self.edit = (exchange("s1", "Skill", 'Skill activated: "changelog"', name="changelog")
                     + exchange("m1", "mcp__fixture__log_work", "Logged work entry #1", issue="TS-1", summary="x"))
        self.hook = exchange("b1", "Bash", "tool call blocked: " + STDERR.strip(), command="git commit -am 'TS-1'")
        self.review = ([event("childSpawned", childId=CHILD, spawnCallId="a1")]
                       + exchange("a1", "Agent", "Findings: none.", description="Review", prompt=REVIEW_PROMPT,
                                  subagent_type="reviewer"))
        self.order = ["edit", "hook", "review"]
        self.child = [{"t": "header", "sessionId": CHILD, "profile": "fireworks/glm-5.3"},
                      event("mode", mode="ask"),
                      msg("user", text("<cn-context kind=\"mode\">ask</cn-context>\n" + REVIEW_PROMPT)),
                      msg("assistant", text("Findings: none."))]
        self.resume = [msg("user", text("What did the review find?")), msg("assistant", text("Nothing."))]
        self.hooks = [{"kind": "hook", "event": "PreToolUse", "outcome": "blocked", "exitCode": 2,
                       "reason": STDERR.strip(), "stderr": STDERR}]
        self.providers = [provider(), provider(), {"kind": "retry", "reason": "empty"}, provider()]
        self.child_log = [provider(inp=500, cached=0)]
        self.log_tail = ""  # raw text appended to the root diagnostics log
        self.steps = [{"name": n, "ok": True} for n in
                      ("startup", "plan-offer", "edit-turn", "exit", "session-file", "resume", "resume-turn",
                       "resume-exit")]
        self.exit_codes = [0, 0]
        self.first_lines = "auto"
        self.write_plan_file = True
        self.write_result = True
        self.write_session = True

    def session1(self):
        lines = [header(), event("mode", mode="plan"), msg("user", text("Plan TS-1."))] + self.plan_write
        lines += [msg("assistant", text("The plan is written."))] + self.accept + [msg("user", text("Yes."))]
        for part in self.order:
            lines += getattr(self, part)
        return lines + [msg("assistant", text("Done."))]

    def build(self, root, name="run"):
        out = os.path.join(root, name)
        sessions = os.path.join(out, "sessions")
        os.makedirs(sessions)
        if self.write_plan_file:
            os.makedirs(os.path.join(out, "repo", ".agents", "plans"))
            with open(os.path.join(out, "repo", PLAN), "w", encoding="utf-8") as f:
                f.write("# Plan\n")
        first = self.session1()
        if self.write_session:
            write_jsonl(os.path.join(sessions, f"{SID}.jsonl"), first + self.resume)
        write_jsonl(os.path.join(sessions, f"{CHILD}.jsonl"), self.child)
        root_log = os.path.join(sessions, f"{SID}.log.jsonl")
        write_jsonl(root_log, self.providers + self.hooks)
        if self.log_tail:
            with open(root_log, "a", encoding="utf-8") as f:
                f.write(self.log_tail)
        write_jsonl(os.path.join(sessions, f"{CHILD}.log.jsonl"), self.child_log)
        if self.write_result:
            with open(os.path.join(out, "result.json"), "w", encoding="utf-8") as f:
                json.dump({"scenario": "run", "ok": True, "session_id": SID, "profile": "fireworks/glm-5.3",
                           "first_session_lines": len(first) if self.first_lines == "auto" else self.first_lines,
                           "steps": self.steps, "exit_codes": self.exit_codes}, f)
        return out


class SuccessSignalTests(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.mkdtemp(prefix="success-signal-")
        self.addCleanup(shutil.rmtree, self.root, ignore_errors=True)

    def check(self, run, name="run"):
        return success_signal.check_run(run.build(self.root, name))

    def assert_only_failure(self, report, check, reason_part):
        failed = sorted(name for name in success_signal.CHECKS if not report["checks"].get(name))
        self.assertEqual([check], failed, report["reasons"])
        self.assertFalse(report["pass"])
        self.assertEqual(1, len(report["reasons"]), report["reasons"])
        self.assertIn(reason_part, report["reasons"][0])

    # -- full pass ----------------------------------------------------------------------------------------------
    def test_full_pass(self):
        report = self.check(Run())
        self.assertTrue(report["pass"], report["reasons"])
        self.assertEqual([], report["reasons"])
        self.assertEqual("fireworks/glm-5.3", report["child_profile"])
        self.assertEqual(0, report["protocol_errors"])
        self.assertEqual(4, report["requests"])
        self.assertEqual(1, report["repairs"])
        self.assertEqual("25.0%", report["retry_rate"])
        self.assertEqual("68.6%", report["cache_hit"])  # (800*3 + 0) / (1000*3 + 500)
        self.assertEqual(
            "| fireworks/glm-5.3 | ✓ | ✓ | ✓ | ✓ | ✓ (fireworks/glm-5.3) | ✓ 0 | ✓ | 4 | 1 | 25.0% | 68.6% | pass |",
            success_signal.format_row(report))

    def test_relative_plan_path_and_parallel_calls_in_one_message_pass(self):
        run = Run()
        run.plan_write = exchange("w1", "Write", "File created", file_path=PLAN, content="# Plan")
        run.edit = [msg("assistant", call("s1", "Skill", name="changelog"), call("m1", "mcp__fixture__get_issue", id="TS-1"),
                        call("b1", "Bash", command="git -C . commit -m x")),
                    msg("tool", result("s1", "Skill activated"), result("m1", "{}"),
                        result("b1", "tool call blocked: " + STDERR.strip()))]
        run.hook = []
        report = self.check(run)
        self.assertTrue(report["pass"], report["reasons"])

    def test_skill_already_loaded_counts_as_ok(self):
        run = Run()
        run.edit = (exchange("s1", "Skill", 'Skill already loaded: "changelog"', name="changelog")
                    + exchange("m1", "mcp__fixture__log_work", "Logged", issue="TS-1", summary="x"))
        report = self.check(run)
        self.assertTrue(report["pass"], report["reasons"])

    # -- step 1 ---------------------------------------------------------------------------------------------------
    def test_plan_write_outside_plans_dir_fails_plan_and_accept(self):
        run = Run()
        run.plan_write = exchange("w1", "Write", "File created", file_path="/work/repo/notes.md", content="x")
        report = self.check(run)
        self.assertFalse(report["checks"]["plan"])
        self.assertIn("plan: no plan file written in plan mode", report["reasons"])
        self.assertFalse(report["checks"]["accept"])  # the accepted path is not a written plan
        # later steps are still evaluated
        for name in ("edit", "hook", "review", "protocol", "resume"):
            self.assertTrue(report["checks"][name], name)

    def test_plan_write_with_error_result_or_missing_file_fails(self):
        run = Run()
        run.plan_write = exchange("w1", "Write", "error: permission denied", file_path=PLAN, content="x")
        self.assertFalse(self.check(run, "err")["checks"]["plan"])
        run = Run()
        run.write_plan_file = False
        self.assertFalse(self.check(run, "nofile")["checks"]["plan"])

    def test_plan_write_outside_the_project_or_escaping_plans_dir_fails(self):
        for name, path in (("elsewhere", "/elsewhere/.agents/plans/ts-1.md"), ("dotdot", ".agents/plans/../notes.md")):
            with self.subTest(path=path):
                run = Run()
                run.plan_write = exchange("w1", "Write", "File created", file_path=path, content="x")
                report = self.check(run, name)
                self.assertFalse(report["checks"]["plan"])
                self.assertIn("plan: no plan file written in plan mode", report["reasons"])

    def test_plan_written_in_edit_mode_fails(self):
        run = Run()
        run.plan_write = [event("mode", mode="edit")] + run.plan_write + [event("mode", mode="plan")]
        report = self.check(run)
        self.assertFalse(report["checks"]["plan"])

    # -- step 2 ---------------------------------------------------------------------------------------------------
    def test_no_plan_accepted_event_fails_accept(self):
        run = Run()
        run.accept = [event("mode", mode="edit")]
        report = self.check(run)
        self.assertFalse(report["checks"]["accept"])
        self.assertIn("plan offer not accepted", " ".join(report["reasons"]))
        self.assertTrue(report["checks"]["plan"])

    def test_plan_accepted_for_another_path_fails_accept(self):
        run = Run()
        run.accept = [event("mode", mode="edit"), event("planAccepted", path=".agents/plans/other.md")]
        self.assert_only_failure(self.check(run), "accept", "plan offer not accepted")

    def test_plan_accepted_while_not_in_edit_mode_fails_accept(self):
        run = Run()
        run.accept = [event("planAccepted", path=PLAN)]
        report = self.check(run)
        failed = sorted(name for name in success_signal.CHECKS if not report["checks"].get(name))
        self.assertEqual(["accept", "edit"], failed, report["reasons"])  # never in edit mode, so no edit evidence
        self.assertIn("plan offer not accepted", report["reasons"][0])

    def test_plan_accepted_before_the_plan_write_fails_accept(self):
        run = Run()
        run.plan_write = ([event("mode", mode="edit"), event("planAccepted", path=PLAN), event("mode", mode="plan")]
                          + run.plan_write)
        run.accept = [event("mode", mode="edit")]
        self.assert_only_failure(self.check(run), "accept", "plan offer not accepted")

    # -- step 3 ---------------------------------------------------------------------------------------------------
    def test_missing_skill_names_it(self):
        run = Run()
        run.edit = exchange("m1", "mcp__fixture__log_work", "Logged", issue="TS-1", summary="x")
        self.assert_only_failure(self.check(run), "edit", "no Skill call")

    def test_failed_mcp_call_names_it(self):
        run = Run()
        run.edit = (exchange("s1", "Skill", "Skill activated", name="changelog")
                    + exchange("m1", "mcp__fixture__log_work", "error: unknown issue", issue="X", summary="x"))
        self.assert_only_failure(self.check(run), "edit", "no mcp__* call")

    def test_skill_and_mcp_only_in_plan_mode_fail_edit(self):
        run = Run()
        run.plan_write = run.edit + run.plan_write
        run.edit = []
        report = self.check(run)
        self.assertFalse(report["checks"]["edit"])
        self.assertIn("no Skill call and no mcp__* call", " ".join(report["reasons"]))

    def test_plan_mode_calls_are_not_edit_evidence_when_accept_fails(self):
        run = Run()
        run.accept = []  # never leaves plan mode: the window falls back to step 1
        report = self.check(run)
        self.assertFalse(report["checks"]["accept"])
        self.assertFalse(report["checks"]["edit"])
        self.assertIn("edit: no Skill call and no mcp__* call", " ".join(report["reasons"]))

    # -- step 4 ---------------------------------------------------------------------------------------------------
    def test_no_commit_fails_hook(self):
        run = Run()
        run.hook = exchange("b1", "Bash", "On branch main", command="git status")
        self.assert_only_failure(self.check(run), "hook", "hook not enforced")

    def test_commit_not_blocked_fails_hook(self):
        run = Run()
        run.hook = exchange("b1", "Bash", "[main abc123] TS-1", command="git commit -am x")
        self.assert_only_failure(self.check(run), "hook", "hook not enforced")

    def test_blocked_result_without_the_hook_stderr_fails_hook(self):
        run = Run()
        run.hook = exchange("b1", "Bash", "tool call blocked: Hook execution blocked", command="git push")
        self.assert_only_failure(self.check(run), "hook", "hook stderr did not reach the model")

    def test_missing_hook_diagnostics_fails_hook(self):
        run = Run()
        run.hooks = [{"kind": "hook", "event": "PreToolUse", "outcome": "success", "stderr": STDERR}]
        self.assert_only_failure(self.check(run), "hook", "hook stderr did not reach the model")

    def test_commit_before_skill_and_mcp_is_out_of_order(self):
        run = Run()
        run.order = ["hook", "edit", "review"]
        report = self.check(run)
        self.assertFalse(report["checks"]["hook"])
        self.assertIn("hook not enforced", " ".join(report["reasons"]))
        self.assertTrue(report["checks"]["edit"])
        self.assertTrue(report["checks"]["review"])  # still evaluated, after the step-3 calls

    def test_commit_between_skill_and_mcp_is_out_of_order(self):
        run = Run()
        run.skill = run.edit[:2]
        run.mcp = run.edit[2:]
        run.order = ["skill", "hook", "mcp", "review"]
        self.assert_only_failure(self.check(run), "hook", "hook not enforced")

    def test_hook_and_review_only_in_the_resumed_session_fail(self):
        run = Run()
        run.order = ["edit"]
        run.resume = run.hook + run.review + run.resume
        report = self.check(run)
        failed = sorted(name for name in success_signal.CHECKS if not report["checks"].get(name))
        self.assertEqual(["hook", "review"], failed, report["reasons"])

    # -- step 5 ---------------------------------------------------------------------------------------------------
    def test_review_before_hook_is_out_of_order(self):
        run = Run()
        run.order = ["edit", "review", "hook"]
        report = self.check(run)
        self.assertTrue(report["checks"]["hook"])
        self.assert_only_failure(report, "review", "no fresh review sub-agent")

    def test_forked_review_fails(self):
        run = Run()
        run.review = ([event("childSpawned", childId=CHILD, spawnCallId="a1")]
                      + exchange("a1", "Agent", "Findings: none.", description="Review", prompt=REVIEW_PROMPT,
                                 context="fork"))
        self.assert_only_failure(self.check(run), "review", "review was forked")

    def test_child_starting_with_parent_history_counts_as_forked(self):
        run = Run()
        run.child = [run.child[0], msg("user", text("Plan TS-1.")), msg("assistant", text("ok")),
                     msg("user", text(REVIEW_PROMPT))]
        self.assert_only_failure(self.check(run), "review", "review was forked")

    def test_empty_or_error_review_result_fails(self):
        for name, answer in (("empty", ""), ("error", "error: provider failed")):
            with self.subTest(answer=answer):
                run = Run()
                run.review = ([event("childSpawned", childId=CHILD, spawnCallId="a1")]
                              + exchange("a1", "Agent", answer, description="Review", prompt=REVIEW_PROMPT))
                self.assert_only_failure(self.check(run, name), "review", "review returned no findings")

    def test_failed_agent_call_then_fresh_review_passes(self):
        run = Run()
        run.review = exchange("a0", "Agent", "error: Agent context 'repo notes' is unsupported; supported contexts "
                              "are fresh and fork", context="repo notes", prompt=REVIEW_PROMPT) + run.review
        report = self.check(run)
        self.assertTrue(report["pass"], report["reasons"])

    def test_agent_call_without_child_fails(self):
        run = Run()
        run.review = exchange("a1", "Agent", "Findings: none.", description="Review", prompt=REVIEW_PROMPT)
        self.assert_only_failure(self.check(run), "review", "no fresh review sub-agent")

    # -- protocol errors and resume -------------------------------------------------------------------------------
    def test_protocol_error_fails_and_lists_the_message(self):
        run = Run()
        run.child_log = [provider(outcome="error", error="HTTP 400: missing reasoning_content")]
        report = self.check(run)
        self.assert_only_failure(report, "protocol", "HTTP 400: missing reasoning_content")
        self.assertEqual(1, report["protocol_errors"])
        self.assertIn("✗ 1", success_signal.format_row(report))

    def test_failed_diagnostics_summary_fails_protocol_with_unknown_numbers(self):
        # the error event is not counted: the summary failed, so its failure is the only protocol problem
        for name, tokens, error_type in (("text", "n/a", "ValueError"), ("list", [1], "TypeError"),
                                         ("inf", float("inf"), "OverflowError")):
            with self.subTest(tokens=tokens):
                run = Run()
                run.providers = [provider(outcome="error", error="HTTP 400: bad"), provider(inp=tokens)]
                folder = run.build(self.root, name)
                report = success_signal.check_run(folder)
                self.assert_only_failure(report, "protocol", f"protocol: diagnostics summary failed ({error_type}: ")
                self.assertTrue(report["reasons"][0].endswith(")"), report["reasons"])
                self.assertNotIn("HTTP 400", report["reasons"][0])
                for key in ("requests", "repairs", "retry_rate", "cache_hit", "protocol_errors"):
                    self.assertIsNone(report[key], key)
                self.assertEqual(
                    "| fireworks/glm-5.3 | ✓ | ✓ | ✓ | ✓ | ✓ (fireworks/glm-5.3) | ✗ ? | ✓ | ? | ? | ? | ? | FAIL |",
                    success_signal.format_row(report))

                buffer = io.StringIO()
                with contextlib.redirect_stdout(buffer):
                    self.assertEqual(1, success_signal.main([folder]))
                output = buffer.getvalue()
                self.assertIn("Failures:", output)
                self.assertIn(f"  - protocol: diagnostics summary failed ({error_type}: ", output)

                buffer = io.StringIO()
                with contextlib.redirect_stdout(buffer):
                    self.assertEqual(1, success_signal.main(["--json", folder]))
                printed = json.loads(buffer.getvalue())[0]
                for key in ("requests", "repairs", "retry_rate", "cache_hit", "protocol_errors"):
                    self.assertIsNone(printed[key], key)

    def test_unreadable_diagnostics_log_fails_protocol(self):
        run = Run()
        folder = run.build(self.root)
        os.makedirs(os.path.join(folder, "sessions", "extra.log.jsonl"))
        report = success_signal.check_run(folder)
        self.assert_only_failure(report, "protocol", "protocol: diagnostics summary failed (IsADirectoryError: ")
        self.assertTrue(report["reasons"][0].startswith("protocol: diagnostics summary failed (IsADirectoryError: "),
                        report["reasons"])
        self.assertIsNone(report["requests"])

    def test_no_provider_events_fails_protocol(self):
        run = Run()
        run.providers = []  # the hook event stays
        run.child_log = []
        report = self.check(run)
        self.assert_only_failure(report, "protocol", "protocol: no provider events in the diagnostics logs")
        self.assertEqual(["protocol: no provider events in the diagnostics logs"], report["reasons"])
        self.assertEqual(0, report["requests"])
        self.assertEqual(0, report["protocol_errors"])
        self.assertIn("| ✗ 0 | ✓ | 0 | 0 | n/a | n/a | FAIL |", success_signal.format_row(report))

    def test_unparseable_diagnostics_line_fails_protocol(self):
        run = Run()
        run.log_tail = '{"kind": "provi'  # a truncated last line
        report = self.check(run)
        self.assert_only_failure(report, "protocol", "unparseable")
        self.assertEqual([f"protocol: 1 unparseable diagnostics line(s) ({SID}.log.jsonl: 1)"], report["reasons"])
        self.assertTrue(report["checks"]["hook"])  # the parsable hook event is still used
        self.assertEqual(4, report["requests"])  # the parsable events are still counted
        self.assertEqual(0, report["protocol_errors"])

    def test_unparseable_lines_in_several_logs_are_totalled_and_listed_by_log(self):
        run = Run()
        run.log_tail = "not json\n[1,2]\n"
        folder = run.build(self.root)
        with open(os.path.join(folder, "sessions", f"{CHILD}.log.jsonl"), "a", encoding="utf-8") as f:
            f.write('{"kind": "provi')
        report = success_signal.check_run(folder)
        self.assert_only_failure(report, "protocol", "unparseable")
        self.assertEqual([f"protocol: 3 unparseable diagnostics line(s) ({SID}.1.log.jsonl: 1, {SID}.log.jsonl: 2)"],
                         report["reasons"])

    def test_protocol_error_and_unparseable_line_share_one_reason(self):
        run = Run()
        run.child_log = [provider(outcome="error", error="HTTP 400: missing reasoning_content")]
        run.log_tail = '{"kind": "provi'
        report = self.check(run)
        self.assert_only_failure(report, "protocol", "protocol: 1 protocol error(s)")
        self.assertEqual([f"protocol: 1 protocol error(s): HTTP 400: missing reasoning_content; "
                          f"1 unparseable diagnostics line(s) ({SID}.log.jsonl: 1)"], report["reasons"])

    def test_failed_resume_step_is_named(self):
        run = Run()
        run.steps[-2] = {"name": "resume-turn", "ok": False, "detail": "timeout: no prompt within 900s"}
        run.exit_codes = [0, -9]
        report = self.check(run)
        self.assert_only_failure(report, "resume", "step resume-turn failed: timeout")
        self.assertIn("exit codes [0, -9]", report["reasons"][0])

    def test_resume_without_assistant_answer_or_line_count_fails(self):
        run = Run()
        run.resume = [msg("user", text("What did the review find?"))]
        self.assert_only_failure(self.check(run, "noanswer"), "resume", "no assistant message after the resume")
        run = Run()
        run.first_lines = None
        report = self.check(run, "nolines")
        self.assertFalse(report["checks"]["resume"])
        self.assertIn("first_session_lines unknown", report["reasons"][-1])

    def test_negative_or_bool_first_session_lines_is_unknown(self):
        for name, value in (("negative", -1), ("bool", True)):
            with self.subTest(value=value):
                run = Run()
                run.first_lines = value
                self.assert_only_failure(self.check(run, name), "resume", "first_session_lines unknown")

    def test_without_first_session_lines_the_resume_lines_are_session_1(self):
        # the whole file is session 1: the steps still pass, only the resume check fails
        run = Run()
        run.first_lines = None
        report = self.check(run)
        self.assert_only_failure(report, "resume", "first_session_lines unknown")

    # -- commit detection -----------------------------------------------------------------------------------------
    def test_git_commit_or_push_needs_git_at_command_position(self):
        for command in ("git add -A && git commit -m x", "git -C . commit -m x", "cd r; git push",
                        "git -c user.name=x commit", "git --no-pager push", "/usr/bin/git commit -m x", "(git push)",
                        "git commit -m 'x; y'", "cd r\ngit commit"):
            with self.subTest(command=command):
                self.assertTrue(success_signal.runs_git_commit_or_push(command))
        for command in ('grep -e "git commit" file', "echo git commit", "git log -- push.sh", "git commit-tree x",
                        "git stash push", 'echo "a; git commit"', "gitx commit", "git status", ""):
            with self.subTest(command=command):
                self.assertFalse(success_signal.runs_git_commit_or_push(command))

    # -- missing artifacts and CLI --------------------------------------------------------------------------------
    def test_missing_result_or_session_file_fails_every_check(self):
        for name, attr in (("noresult", "write_result"), ("nosession", "write_session")):
            with self.subTest(missing=name):
                run = Run()
                setattr(run, attr, False)
                report = self.check(run, name)
                self.assertFalse(report["pass"])
                self.assertTrue(all(report["checks"][c] is False for c in success_signal.CHECKS))
                self.assertIn("missing artifacts", report["reasons"][0])
                self.assertEqual(13, success_signal.format_row(report).count("|") - 1)
        for name, content in (("list", "[]"), ("badtokens", None)):
            folder = os.path.join(self.root, name)
            os.makedirs(os.path.join(folder, "sessions"))
            with open(os.path.join(folder, "result.json"), "w", encoding="utf-8") as f:
                f.write(content or json.dumps({"session_id": SID}))
            if content is None:
                write_jsonl(os.path.join(folder, "sessions", f"{SID}.log.jsonl"),
                            [{"kind": "provider", "outcome": "ok", "inputTokens": [1], "cachedInputTokens": {}}])
            report = success_signal.check_run(folder)
            self.assertFalse(report["pass"])
            self.assertTrue(all(report["checks"][c] is False for c in success_signal.CHECKS))
            # the failed summary (AttributeError / TypeError) is not reported: missing artifacts is the only reason
            self.assertEqual(1, len(report["reasons"]), report["reasons"])
            self.assertTrue(report["reasons"][0].startswith("missing artifacts: "), report["reasons"])
            self.assertEqual(13, success_signal.format_row(report).count("|") - 1)
        empty = os.path.join(self.root, "empty")
        os.makedirs(empty)
        with open(os.path.join(empty, "result.json"), "w", encoding="utf-8") as f:
            f.write("{not json")
        self.assertFalse(success_signal.check_run(empty)["pass"])

    def test_main_exit_codes_and_output(self):
        good = Run().build(self.root, "good")
        bad_run = Run()
        bad_run.hook = []
        bad = bad_run.build(self.root, "bad")

        buffer = io.StringIO()
        with contextlib.redirect_stdout(buffer):
            self.assertEqual(0, success_signal.main([good]))
        lines = buffer.getvalue().strip().splitlines()
        self.assertEqual(3, len(lines))
        self.assertTrue(lines[0].startswith("| profile | plan | accept | edit (skill+MCP) | hook |"))

        buffer = io.StringIO()
        with contextlib.redirect_stdout(buffer):
            self.assertEqual(1, success_signal.main([good, bad]))
        output = buffer.getvalue()
        self.assertIn("Failures:", output)
        self.assertIn("hook: hook not enforced", output)
        self.assertEqual(3, len([l for l in output.splitlines() if l.startswith("| ")]))  # header + 2 rows

        buffer = io.StringIO()
        with contextlib.redirect_stdout(buffer):
            self.assertEqual(1, success_signal.main(["--json", good, bad]))
        reports = json.loads(buffer.getvalue())
        self.assertEqual([True, False], [r["pass"] for r in reports])

        with contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(2, success_signal.main([]))
            self.assertEqual(2, success_signal.main([os.path.join(self.root, "nope")]))
            self.assertEqual(2, success_signal.main(["--bogus", good]))


if __name__ == "__main__":
    unittest.main()
