"""The archive comparison must exercise actual projection, resumes and page contents."""
from contextlib import redirect_stdout
import io
import json
from pathlib import Path
import shutil
import tempfile
import unittest

import archive_ledger as ledger
import checks
import experiments
import run


class ArchiveLedgerTests(unittest.TestCase):
    def test_pinned_extension_only_for_the_fixed_ledger_script(self):
        with tempfile.TemporaryDirectory() as temp:
            repo = Path(temp) / "repo"
            shutil.copytree(checks.FIXTURE, repo)
            path = repo / "ledger.sql"
            path.write_text(ledger.LEDGER, encoding="utf-8", newline="\n")
            experiments.review_fixture(repo, ledger=True)
            with self.assertRaises(ValueError):
                experiments.review_fixture(repo)
            path.write_text("unreviewed")
            with self.assertRaises(ValueError):
                experiments.review_fixture(repo, ledger=True)
            script = ledger.responses(repo, True)
            experiments.review_script(script, repo, ledger=True)
            call = script[0]["tool_calls"][0]
            for name in ("Write", "Bash"):
                call["name"] = name
                with self.assertRaises(ValueError):
                    experiments.review_script(script, repo, ledger=True)

    def test_checkpoint_counts_only_the_changed_request_and_keeps_unknowns(self):
        priced = dict(type="usage", inputTokens=333, cachedInputTokens=100, cacheWriteTokens=20, costUsd=0.005)
        other = dict(priced, costUsd=1)
        events = [other, {"type": "toolResult"}, priced, other]
        self.assertEqual(dict(checkpointCachedInputTokens=100, checkpointFreshInputTokens=213,
                              checkpointCacheWriteTokens=20, checkpointCostUsd=0.005), ledger.checkpoint(events, 3, 1))
        self.assertTrue(all(v is None for v in ledger.checkpoint(events, 4, 1).values()))
        del priced["costUsd"]
        del priced["cachedInputTokens"]
        checkpoint = ledger.checkpoint(events, 3, 1)
        self.assertIsNone(checkpoint["checkpointFreshInputTokens"])
        self.assertIsNone(checkpoint["checkpointCostUsd"])

    def test_only_exact_pages_pass_even_if_the_final_rows_are_still_correct(self):
        original = ledger.LEDGER
        start = len(original) - ledger.TAIL
        second = start + ledger.PAGE
        entry = dict(id="r", tool="Read", chars=len(original), preview=original[:96], archived=False, truncated=False)
        page1 = dict(id="r", text=original[start:second], nextOffset=second, truncated=False)
        page2 = dict(id="r", text=original[second:], nextOffset=None, truncated=False)
        messages = [dict(role="user", content=p) for p in ledger.TASK["prompts"]]
        for name, value in (("list", json.dumps({"results": [entry]})),
                            ("ledger", f"[archived r; {len(original)} chars; use Context recall]"),
                            ("page1", json.dumps(page1)), ("page2", json.dumps(page2))):
            messages.append(dict(role="tool", tool_call_id=name, content=value))
        calls = {"archive": dict(operation="archive", id="r"),
                 "page1": dict(operation="recall", id="r", offset=start, limit=ledger.PAGE),
                 "page2": dict(operation="recall", id="r", offset=second, limit=ledger.PAGE)}
        self.assertEqual((0, 0), ledger.audit(messages, original, calls))
        self.assertTrue(checks.verify("ledger", None, ledger.answer(messages, True)))
        for error in (dict(id="other"), dict(text="!" + page2["text"][1:]), dict(truncated=True), dict(nextOffset=9)):
            messages[-1]["content"] = json.dumps(dict(page2, **error))
            self.assertTrue(checks.verify("ledger", None, ledger.answer(messages, True)))
            self.assertEqual((0, 1), ledger.audit(messages, original, calls))
        messages[-1]["content"] = "error: no such ID"
        self.assertEqual((0, 1), ledger.audit(messages, original, calls))
        messages[-3]["content"] = original
        self.assertEqual((1, 1), ledger.audit(messages, original, calls))
        self.assertFalse(checks.verify("ledger", None, '{"sku-1100":816,"sku-1192":767}'))

    @unittest.skipIf(run.os.name == "nt", run.TRUSTED_POSIX_ONLY)
    def test_cli_measures_both_paths_and_replays_without_ledger_content(self):
        with tempfile.TemporaryDirectory() as temp:
            out = Path(temp) / "archive"
            with redirect_stdout(io.StringIO()) as original:
                code = run.main(["offline", "--experiment", "archive", "--out", str(out)])
            path = out / "results.json"
            rows = run.read_json(path)["trials"]
            self.assertEqual(0, code, [r["reason"] for r in rows])
            self.assertEqual(["pass", "pass"], [r["verdict"] for r in rows])
            self.assertEqual([9, 13], [r["usage"]["root"]["requests"] for r in rows])
            self.assertEqual([0, 2], [r["recallAttempts"] for r in rows])
            self.assertEqual([0, 0], [r["recallFailures"] for r in rows])
            self.assertEqual([0, 1], [r["prefixBreaks"] for r in rows])
            self.assertEqual([0, 20], [r["checkpointCacheWriteTokens"] for r in rows])
            self.assertEqual([50, 70], [r["checkpointFreshInputTokens"] for r in rows])
            self.assertEqual([None, None], [r["checkpointCostUsd"] for r in rows])
            left, right = rows
            self.assertEqual(left["controlHash"], right["controlHash"])
            self.assertGreater(right["beforeArchiveBytes"] - right["checkpointBytes"], 40000)
            self.assertGreater(left["finalRequestBytes"], right["finalRequestBytes"])
            self.assertGreater(right["requestBytes"], right["beforeArchiveBytes"] + right["finalRequestBytes"])
            with redirect_stdout(io.StringIO()) as replay:
                self.assertEqual(0, run.main(["compare", str(path)]))
            self.assertEqual(original.getvalue(), replay.getvalue())
            self.assertEqual(replay.getvalue(), (out / "comparison.md").read_text(encoding="utf-8"))
            self.assertIn("| checkpointCostUsd | 0 | unknown | unknown |", replay.getvalue())
            self.assertNotIn("sku-1100", path.read_text() + replay.getvalue())
            self.assertNotIn("INSERT INTO", path.read_text() + replay.getvalue())
