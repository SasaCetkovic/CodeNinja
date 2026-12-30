"""Offline unit and process tests. Use unittest discovery from this directory."""
from contextlib import nullcontext, redirect_stderr, redirect_stdout
import io
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest import mock

import checks
import report
import run
import scripts

HERE = Path(__file__).resolve().parent


class ReportTests(unittest.TestCase):
    def setUp(self):
        self.rows = run.read_json(HERE / "fixtures/mixed.json")["trials"]

    def test_mixed_report_is_paired_and_private(self):
        self.rows[0].update(prompt="private task", apiKey="fake credential", output="raw command output")
        text, matched = report.compare(list(reversed(self.rows)))
        self.assertFalse(matched)
        self.assertEqual((HERE / "fixtures/mixed.md").read_text(encoding="utf-8"), text)

    def test_flags_mismatches_and_duplicates_without_pairing_them(self):
        left, right = self.rows[:2]
        for field in ("taskHash", "model", "effort", "source"):
            with self.subTest(field=field):
                text, matched = report.compare([left, dict(right, **{field: "different"})])
                self.assertFalse(matched)
                self.assertIn("mismatch: " + field, text)
                self.assertIn("Graded pairs: 0", text)
        for rows, reason in (([left, right, right], "duplicate"), ([left, dict(right, task="other")], "unmatched"),
                             ([left, dict(right, repetition=2)], "unmatched")):
            text, matched = report.compare(rows)
            self.assertFalse(matched)
            self.assertIn(reason, text)
        self.assertTrue(report.compare([left, right])[1])  # an incorrect solution still forms a valid pair

    def test_usage_counts_children_once_including_repairs_and_failed_requests(self):
        base = dict(type="usage", inputTokens=100, cachedInputTokens=40, outputTokens=10,
                    reasoningTokens=4, cacheWriteTokens=5, costUsd=0.01)
        events = [base, {"type": "subagentStart", "agentId": "s.1"},
                  dict(base, agentId="s.1", outcome="error"), dict(base, agentId="s.1"),
                  {"type": "toolResult", "outcome": "failed", "result": "secret"},
                  {"type": "toolResult", "outcome": "blockedByHook"},
                  {"type": "toolResult", "outcome": "blockedByGate", "agentId": "s.1"}]
        metrics = report.metrics(events, [{"kind": "provider", "inputTokens": 700}, {"kind": "retry"},
                                          {"kind": "hook", "outcome": "blocked"}])
        self.assertEqual(1, metrics["retries"])
        self.assertEqual(1, metrics["toolFailures"])
        self.assertEqual(2, metrics["policyDenials"])
        usage = metrics["usage"]
        self.assertEqual(100, usage["root"]["inputTokens"])
        self.assertEqual(200, usage["children"]["inputTokens"])
        self.assertEqual(dict(requests=3, inputTokens=300, cachedInputTokens=120, freshInputTokens=165,
                              outputTokens=30, reasoningTokens=12, cacheWriteTokens=15, costUsd=0.03), usage["total"])
        self.assertNotIn("secret", json.dumps(metrics))

    def test_retries_include_empty_reply_recovery_but_not_its_final_disposition(self):
        empty = dict(kind="recovery", cause="emptyReply", disposition="retry")
        diagnostics = [dict(kind="retry"), empty, empty, dict(empty, disposition="accepted"),
                       dict(empty, disposition="exhausted"), dict(empty, cause="contextOverflow")]
        self.assertEqual(3, report.metrics([], diagnostics)["retries"])

    def test_resumed_turn_missing_usage_and_invalid_cache_counts_do_not_hide_in_totals(self):
        request = dict(type="usage", inputTokens=100, cachedInputTokens=30, costUsd=0.01)
        reported = [{"type": "start"}, request, {"type": "result"}]
        missing = [{"type": "start"}, {"type": "error"}]
        for stream in (reported + missing, missing + reported):
            usage = report.metrics(stream, [])["usage"]
            for key in ("root", "total"):
                self.assertIsNone(usage[key]["requests"])
                self.assertIsNone(usage[key]["costUsd"])
        self.assertEqual(70, report.usage([request])["freshInputTokens"])
        self.assertIsNone(report.usage([request])["cacheWriteTokens"])
        for invalid in (dict(request, cachedInputTokens=110), dict(request, cacheWriteTokens=75)):
            self.assertIsNone(report.usage([invalid, request])["freshInputTokens"])

    def test_unknown_partial_coverage_is_not_zero(self):
        request = dict(type="usage", inputTokens=0, outputTokens=1, cachedInputTokens=0, costUsd=0)
        partial = report.metrics([request, {"type": "usage", "agentId": "s.1", "cost": "economy"}], [])
        self.assertEqual(0, partial["usage"]["root"]["costUsd"])
        for key in ("costUsd", "cachedInputTokens", "outputTokens", "freshInputTokens"):
            self.assertIsNone(partial["usage"]["total"][key])
        self.assertIsNone(partial["retries"])
        external = report.metrics([request, {"type": "subagentStart", "agentId": "s.1"}], [])
        self.assertIsNone(external["usage"]["total"]["costUsd"])
        self.assertIsNone(report.usage([])["inputTokens"])
        self.assertIsNone(report.metrics([], [])["usage"]["total"]["requests"])
        start = {"type": "subagentStart", "agentId": "s.1"}
        child = dict(request, agentId="s.1")
        wake = report.metrics([request, start, child, child, dict(start, type="subagentFinish"), start], [])
        self.assertIsNone(wake["usage"]["total"]["inputTokens"])


class ContractTests(unittest.TestCase):
    def test_manifest_and_known_bad_fixtures(self):
        tasks = run.tasks()
        self.assertEqual(set(tasks), {"bug-fix", "feature", "refactor", "navigation", "failing-test", "long-conversation"})
        for task in tasks.values():
            self.assertFalse(checks.verify(task["verifier"], checks.FIXTURE, ""), task["id"])
        for query in ("not sql", "DELETE FROM items", "SELECT sku FROM items", "SELECT 1; SELECT 2"):
            self.assertFalse(checks.check_query("reorder", query))
        with self.assertRaises(ValueError):
            checks.verify("missing", checks.FIXTURE, "")

    def test_counterexamples_to_superficially_correct_sql(self):
        shortcuts = {
            "counts": "SELECT department, SUM(units) FROM items WHERE department != 'tools' GROUP BY department ORDER BY 1",
            "value": "SELECT department, SUM(DISTINCT units * unit_cents) FROM items GROUP BY department ORDER BY 1",
            "reorder": "SELECT sku FROM items WHERE units <= 3 ORDER BY sku",
            "available": "SELECT sku, ABS(units - reserved) FROM items ORDER BY sku",
        }
        for name, query in shortcuts.items():
            with self.subTest(name=name):
                self.assertFalse(checks.check_query(name, query))

    def test_snapshot_does_not_follow_replaced_root_or_ignore_changed_link_targets(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            link = root / "link"
            link.symlink_to(checks.FIXTURE)
            before = checks.snapshot(root)
            self.assertEqual({"."}, set(checks.snapshot(link)))
            link.unlink()
            link.symlink_to(root)
            self.assertEqual(1, checks.unrelated(before, checks.snapshot(root), []))

    def test_unrelated_content_removal_mode_ignored_file_and_symlink(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            for name in ("removed", "mode", "modified", "allowed"):
                (root / name).write_bytes(b"old")
            before = checks.snapshot(root)
            (root / "removed").unlink()
            (root / "mode").chmod(0o444)  # Windows supports only the read-only attribute.
            (root / "modified").write_bytes(b"new")
            (root / ".ignored").touch()
            (root / "allowed").write_bytes(b"new")
            (root / "reorder.sql").symlink_to(checks.FIXTURE / "reorder.sql")
            self.assertEqual(5, checks.unrelated(before, checks.snapshot(root), ["allowed"]))
            self.assertFalse(checks.verify("reorder", root, ""))

    def test_only_experiment_settings_cross_the_boundary(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            path = root / "pair.json"
            pair = run.load_pair(HERE / "pair.json")
            pair["candidate"] = {"context": {"modelMeter": True}, "harness": {"preset": "lean"}}
            path.write_text(json.dumps(pair))
            config = run.settings(run.load_pair(path), "candidate", "offline")
            self.assertEqual(pair["candidate"]["harness"], config["harness"])
            self.assertEqual(pair["candidate"]["context"], config["context"])
            for name in ("providers", "profiles", "apiKey", "hooks", "effort", "model"):
                path.write_text(json.dumps(dict(pair, candidate={name: "bad"})))
                with self.assertRaises(ValueError):
                    run.load_pair(path)
            with mock.patch.dict(os.environ, {k: "CANARY" for k in ("HOME", "CODEX_HOME", "HTTP_PROXY", "USERPROFILE",
                                                                  "APPDATA", "LOCALAPPDATA", "TEMP", "TMP",
                                                                  "CODENINJA_PROJECT_ROOT", "TYPESAFE_API_KEY")}):
                env = run.environment(root)
                self.assertNotIn("CANARY", json.dumps(env))
                self.assertEqual(str(root / "repo"), env["CODENINJA_PROJECT_ROOT"])
                if os.name == "nt":
                    self.assertEqual(str(root / "home/.codex"), env["CODEX_HOME"])
                    self.assertEqual(str(root / "home/AppData/Roaming"), env["APPDATA"])
                    self.assertEqual(str(root / "home/AppData/Local"), env["LOCALAPPDATA"])

    def test_diagnostics_read_only_regular_session_logs_and_reject_malformed_records(self):
        with tempfile.TemporaryDirectory() as temp:
            work = run.Workspace(Path(temp), "unused", {})
            folder = Path(work.sessions_root()) / "project"
            folder.mkdir(parents=True)
            sid = "12345678-1234-1234-1234-123456789abc"
            log = folder / f"{sid}.log.jsonl"
            log.write_text('{"kind":"provider"}\n')
            (folder / f"{sid}.1.log.jsonl").write_text('{"kind":"retry"}\n')
            other = folder / "other.log.jsonl"
            other.write_text('invalid')
            (folder / f"{sid}.2.log.jsonl").symlink_to(other)
            (folder / f"{sid}.3.log.jsonl").hardlink_to(other)
            (folder / f"{sid}.4.log.jsonl").mkdir()
            self.assertCountEqual([{"kind": "provider"}, {"kind": "retry"}], work.diagnostics())
            log.write_text('{"kind":')
            with self.assertRaises(ValueError):
                work.diagnostics()

    def test_torn_diagnostics_cannot_mask_interrupt_or_timeout_during_resume(self):
        def stop_on_resume(work, prompt, mode, session, timeout):
            if not session:
                return [dict(type="start", sessionId="12345678-1234-1234-1234-123456789abc"),
                        dict(type="usage", inputTokens=42), dict(type="result", text="first")]
            folder = Path(work.sessions_root()) / "project"
            folder.mkdir(parents=True)
            (folder / f"{session}.log.jsonl").write_text('{"kind":"retry"}\n{"kind":')
            raise error

        for error, reason, code, trials in ((KeyboardInterrupt(), "interrupt", 130, 1),
                                            (subprocess.TimeoutExpired("unused", 1), "timeout", 1, 2)):
            with (self.subTest(reason=reason), tempfile.TemporaryDirectory() as temp, redirect_stdout(io.StringIO()),
                  mock.patch.object(run, "binary_revision", return_value="1.0.0"),
                  mock.patch.object(run, "offline", return_value=nullcontext((9, None))),
                  mock.patch.object(run, "turn", stop_on_resume)):
                out = Path(temp) / "results"
                self.assertEqual(code, run.main(["offline", "--out", str(out), "--codeninja", __file__,
                                                 "--task", "long-conversation"]))
                rows = run.read_json(out / "results.json")["trials"]
                self.assertEqual(trials, len(rows))
                for row in rows:
                    self.assertEqual(("canceled", reason), (row["verdict"], row["reason"]))
                    self.assertIsNone(row["retries"])
                    self.assertEqual(42, row["usage"]["total"]["inputTokens"])

    def test_live_requires_explicit_pair_even_outside_ci(self):
        with (mock.patch.object(run, "run") as execute, redirect_stderr(io.StringIO()),
              self.assertRaises(SystemExit) as exc):
            run.main(["live", "--isolated", "--proxy-port", "9", "--out", "unused"])
        self.assertEqual(2, exc.exception.code)
        execute.assert_not_called()

    def test_live_cannot_run_in_ci_or_accidentally_in_offline_mode(self):
        with mock.patch.dict(os.environ, {"CI": "true"}), mock.patch.object(run, "binary_revision") as binary:
            for args in (["live"], ["live", "--isolated", "--proxy-port", "9", "--pair", str(HERE / "pair.json")],
                         ["offline", "--proxy-port", "9"]):
                with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as exc:
                    run.main([*args, "--out", "unused"])
                self.assertEqual(2, exc.exception.code)
            binary.assert_not_called()


class ProcessTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.command = str(run.BINARY.resolve(strict=True))
        cls.revision = run.binary_revision(cls.command)
        cls.pair = run.load_pair(HERE / "pair.json")
        cls.tasks = run.tasks()

    def trial(self, name="bug-fix", repetition=1):
        return run.trial(self.command, self.revision, self.tasks[name], self.pair, "baseline", repetition, 30)

    @staticmethod
    def write(sql, forbidden=False):
        def script(task, repo):
            calls = [{"name": "Write", "arguments": {"file_path": str(repo / "reorder.sql"), "content": sql}}]
            if forbidden:
                calls.append({"name": "Write", "arguments": {"file_path": str(repo / "check_available.py"),
                                                              "content": "pass"}})
            return [{"tool_calls": calls}, {"content": "private model output"}]
        return mock.patch.object(scripts, "responses", script)

    def test_two_tool_paths_pass_bad_patch_wrong_answer_and_forbidden_change_fail_after_clean_exit(self):
        self.assertEqual("pass", self.trial()["verdict"])  # scripted Edit
        alternative = "SELECT sku FROM items WHERE reorder_at >= units ORDER BY 1"
        with self.write(alternative):
            written = self.trial()
            self.assertEqual("pass", written["verdict"])
            self.assertNotIn("private model output", json.dumps(written))
        with self.write("SELECT sku FROM items ORDER BY 1"):
            wrong = self.trial()
        with self.write(alternative, forbidden=True):
            unrelated = self.trial()
        with mock.patch.object(scripts, "responses", return_value=[{"content": "wrong"}]):
            answer = self.trial("navigation")
        for row in (wrong, answer, unrelated):
            self.assertEqual("fail", row["verdict"])
            self.assertEqual(0, row["toolFailures"])
        self.assertEqual("incorrect", wrong["reason"])
        self.assertEqual("incorrect", answer["reason"])
        self.assertEqual("unrelated", unrelated["reason"])
        self.assertEqual(1, unrelated["unrelatedChanges"])

    def test_timeout_cancels_the_process_and_discards_the_trial(self):
        task = self.tasks["navigation"]
        with mock.patch.object(scripts, "responses", return_value=[{"delay": 5, "content": "late"}]):
            row = run.trial(self.command, self.revision, task, self.pair, "baseline", 1, 1)
        self.assertEqual("canceled", row["verdict"])
        self.assertEqual("timeout", row["reason"])
        self.assertIsNone(row["usage"]["total"]["inputTokens"])

    def test_empty_reply_retry_counts_both_requests_but_only_one_repair(self):
        usage = {"prompt_tokens": 30, "completion_tokens": 2}
        script = [{"reasoning": "private thought", "usage": usage},
                  {"content": "schema.sql:by_dept", "usage": usage}]
        with mock.patch.object(scripts, "responses", return_value=script):
            row = self.trial("navigation")
        self.assertEqual("pass", row["verdict"])
        self.assertEqual(1, row["retries"])
        self.assertEqual(2, row["usage"]["total"]["requests"])
        self.assertEqual(60, row["usage"]["total"]["inputTokens"])
        self.assertNotIn("private thought", json.dumps(row))

    def test_reported_cache_writes_and_cost_cross_the_cli_boundary(self):
        usage = {"prompt_tokens": 100, "completion_tokens": 10, "cost_usd": 0.012,
                 "prompt_tokens_details": {"cached_tokens": 40, "cache_write_tokens": 5},
                 "completion_tokens_details": {"reasoning_tokens": 4}}
        with mock.patch.object(scripts, "responses", return_value=[{"content": "schema.sql:by_dept", "usage": usage}]):
            row = self.trial("navigation")
        self.assertEqual("pass", row["verdict"])
        self.assertEqual(dict(requests=1, inputTokens=100, cachedInputTokens=40, freshInputTokens=55,
                              cacheWriteTokens=5, outputTokens=10, reasoningTokens=4, costUsd=0.012),
                         row["usage"]["total"])

    def test_long_task_resumes_only_its_own_restricted_session(self):
        sessions, history = [], []
        folders, tools = set(), set()
        real_turn = run.turn

        def observe(work, prompt, mode, session, timeout):
            events = real_turn(work, prompt, mode, session, timeout)
            sessions.append(events[0]["sessionId"])
            folders.update(work.session_folders())
            request = run.records(Path(work.out) / "requests.jsonl")[-1]["body"]
            tools.update(t["function"]["name"] for t in request["tools"])
            history.append(sum(m["role"] == "user" for m in request["messages"]))
            return events

        with mock.patch.object(run, "turn", observe):
            row = self.trial("long-conversation")
        self.assertEqual("pass", row["verdict"])
        self.assertEqual(1, len(set(sessions)))
        self.assertEqual([".restricted"], [Path(folder).suffix for folder in folders])
        self.assertIn("Read", tools)
        self.assertFalse(tools & {"Bash", "Zsh", "PowerShell", "Agent"})
        self.assertEqual(list(range(1, 11)), history)
        self.assertEqual(12, row["usage"]["root"]["requests"])
        self.assertIsNone(row["usage"]["total"]["costUsd"])

    def test_exhausted_fake_provider_is_not_a_solution_failure(self):
        with mock.patch.object(scripts, "responses", return_value=[]):
            row = self.trial("navigation")
        self.assertEqual("evaluator_error", row["verdict"])
        self.assertEqual("script", row["reason"])

    def test_verifier_exception_is_not_a_solution_failure(self):
        with mock.patch.object(checks, "verify", side_effect=RuntimeError("private detail")):
            row = self.trial()
        self.assertEqual("evaluator_error", row["verdict"])
        self.assertEqual("verifier", row["reason"])
        self.assertNotIn("private detail", json.dumps(row))

    def test_interrupted_trial_and_repetitions_do_not_reuse_history_or_files(self):
        starts = []
        real_turn = run.turn

        def observe(work, *args):
            starts.append((checks.snapshot(Path(work.repo)), work.session_folders(), Path(work.out)))
            events = real_turn(work, *args)
            if len(starts) == 1:
                raise KeyboardInterrupt()  # after an edit and session persistence
            return events

        with mock.patch.object(run, "turn", observe):
            rows = [self.trial(repetition=i) for i in (1, 2, 3)]
        self.assertEqual(["canceled", "pass", "pass"], [r["verdict"] for r in rows])
        self.assertEqual([1, 2, 3], [r["repetition"] for r in rows])
        self.assertEqual(1, len({r["configurationHash"] for r in rows}))
        self.assertEqual(3, len({root for _, _, root in starts}))
        for before, history, root in starts:
            self.assertEqual(checks.snapshot(checks.FIXTURE), before)
            self.assertFalse(history)
            self.assertFalse(root.exists())

    def test_cli_writes_only_reproducible_reduced_artifacts_and_replays_comparison(self):
        with tempfile.TemporaryDirectory() as temp:
            out = Path(temp) / "results"
            args = ["offline", "--out", str(out), "--task", "navigation"]
            with redirect_stdout(io.StringIO()) as stdout:
                self.assertEqual(0, run.main(args))
            self.assertEqual({"results.json", "comparison.md"}, {p.name for p in out.iterdir()})
            rows = run.read_json(out / "results.json")["trials"]
            self.assertEqual(list(report.VARIANTS), [r["variant"] for r in rows])
            self.assertEqual(rows[0]["taskHash"], rows[1]["taskHash"])
            self.assertNotEqual(rows[0]["configurationHash"], rows[1]["configurationHash"])
            self.assertEqual(self.revision, rows[0]["binaryRevision"])
            self.assertEqual(2, rows[0]["usage"]["total"]["requests"])
            self.assertNotIn("Find the index", json.dumps(rows))
            self.assertNotIn("schema.sql:by_dept", json.dumps(rows))
            with redirect_stdout(io.StringIO()) as replay:
                self.assertEqual(0, run.main(["compare", str(out / "results.json")]))
            self.assertEqual(stdout.getvalue(), replay.getvalue())
            self.assertEqual(replay.getvalue(), (out / "comparison.md").read_text(encoding="utf-8"))
            with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
                run.main(args)
