"""Tests of diagnostics_summary.py on synthetic run folders (stdlib unittest, no codeninja needed).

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
import diagnostics_summary  # noqa: E402

SID = "01a0fe32-49ae-742c-8aed-ee3ba8d3da44"


def write_jsonl(path, records):
    with open(path, "w", encoding="utf-8") as f:
        for record in records:
            f.write(json.dumps(record) + "\n")


def msg(role, *contents):
    return {"t": "msg", "ts": "2026-10-02T00:00:00Z", "msg": {"role": role, "contents": list(contents)}}


def call(call_id, name):
    return {"$type": "functionCall", "name": name, "arguments": {}, "callId": call_id}


def result(call_id, text):
    return {"$type": "functionResult", "result": text, "callId": call_id}


def provider(outcome="ok", inp=None, cached=None, error=None):
    event = {"kind": "provider", "model": "m", "outcome": outcome, "finishReason": "stop",
             "inputTokens": inp, "cachedInputTokens": cached, "outputTokens": 5, "reasoningTokens": None}
    if error:
        event["error"] = error
    return event


class DiagnosticsSummaryTests(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.mkdtemp(prefix="diag-summary-")
        self.addCleanup(shutil.rmtree, self.root, ignore_errors=True)

    def make_run(self, name, ok=True, profile="fireworks/glm-5.3", logs=None, transcripts=None):
        out = os.path.join(self.root, name)
        os.makedirs(os.path.join(out, "sessions"))
        with open(os.path.join(out, "result.json"), "w", encoding="utf-8") as f:
            json.dump({"scenario": "run", "ok": ok, "profile": profile}, f)
        for file_name, records in (logs or {}).items():
            write_jsonl(os.path.join(out, "sessions", file_name), records)
        for file_name, records in (transcripts or {}).items():
            write_jsonl(os.path.join(out, "sessions", file_name), records)
        return out

    def test_counts_requests_errors_retries_tokens_tools_and_hook_denials_across_all_logs(self):
        out = self.make_run(
            "glm",
            logs={
                f"{SID}.log.jsonl": [
                    provider(inp=1000, cached=0),
                    provider(inp=1200, cached=900),
                    {"kind": "retry", "reason": "unknown tool 'Foo'"},
                    provider(outcome="error", error="Provider returned HTTP 400 (Bad Request): bad"),
                    {"kind": "hook", "event": "PreToolUse", "outcome": "blocked"},
                    {"kind": "hook", "event": "PreToolUse", "outcome": "success"},
                    {"kind": "jev"},
                ],
                f"{SID}.1.log.jsonl": [provider(inp=800, cached=700)],
            },
            transcripts={
                f"{SID}.jsonl": [
                    {"t": "header", "sessionId": SID},
                    {"t": "event", "kind": "mode", "mode": "plan"},
                    msg("user", {"$type": "text", "text": "go"}),
                    msg("assistant", call("c1", "Edit"), call("c2", "Edit"), call("c3", "Read")),
                    msg("tool", result("c1", "error: old_string not found"), result("c2", "updated"),
                        result("c3", "error: file_path must be an absolute path")),
                    msg("assistant", call("c4", "Bash")),
                    msg("tool", result("c4", "tool call blocked: Blocked by project policy")),
                ],
                f"{SID}.1.jsonl": [
                    msg("assistant", call("k1", "Edit")),
                    msg("tool", result("k1", "error: old_string is not unique")),
                ],
            })

        s = diagnostics_summary.summarize(out)

        self.assertEqual("fireworks/glm-5.3", s["profile"])
        self.assertTrue(s["ok"])
        self.assertEqual(4, s["requests"])
        self.assertEqual(1, s["errors"])
        self.assertEqual(1, s["retries"])
        self.assertEqual(3000, s["input_tokens"])
        self.assertEqual(1600, s["cached_tokens"])
        self.assertEqual(1, s["hook_denials"])
        self.assertEqual({"Edit": [3, 2], "Read": [1, 1], "Bash": [1, 0]}, s["tools"])
        self.assertEqual({}, s["unparseable_lines"])

        row = diagnostics_summary.format_row(s)
        self.assertEqual(
            "| fireworks/glm-5.3 | ok | 4 | 1 | 1 | 25.0% | 3000 | 1600 | 53.3% | Bash 1/0, Edit 3/2, Read 1/1 | 1 |",
            row)

    def test_missing_logs_and_usage_give_zero_counts_and_na_rates(self):
        out = self.make_run("empty", ok=False, profile="fireworks/kimi-k3",
                            logs={f"{SID}.log.jsonl": [provider()]})
        s = diagnostics_summary.summarize(out)
        row = diagnostics_summary.format_row(s)
        self.assertEqual("| fireworks/kimi-k3 | FAILED | 1 | 0 | 0 | 0.0% | 0 | 0 | n/a | none | 0 |", row)

        bare = os.path.join(self.root, "bare")
        os.makedirs(bare)
        self.assertEqual("| bare | FAILED | 0 | 0 | 0 | n/a | 0 | 0 | n/a | none | 0 |",
                         diagnostics_summary.format_row(diagnostics_summary.summarize(bare)))

    def test_main_prints_header_and_one_row_per_run(self):
        first = self.make_run("a", profile="p1", logs={f"{SID}.log.jsonl": [provider(inp=10, cached=5)]})
        second = self.make_run("b", profile="p2")
        buffer = io.StringIO()
        with contextlib.redirect_stdout(buffer):
            code = diagnostics_summary.main([first, second])
        self.assertEqual(0, code)
        lines = buffer.getvalue().strip().splitlines()
        self.assertEqual(4, len(lines))
        self.assertTrue(lines[0].startswith("| profile | ok | requests |"))
        self.assertTrue(lines[2].startswith("| p1 | ok | 1 | 0 | 0 | 0.0% | 10 | 5 | 50.0% |"))
        self.assertTrue(lines[3].startswith("| p2 | ok | 0 |"))

    def test_main_rejects_missing_folders(self):
        with contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(2, diagnostics_summary.main([os.path.join(self.root, "nope")]))
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(2, diagnostics_summary.main([]))

    def test_malformed_lines_are_skipped_and_counted_per_log(self):
        out = self.make_run("bad", logs={f"{SID}.1.log.jsonl": [provider()]})
        with open(os.path.join(out, "sessions", f"{SID}.log.jsonl"), "w", encoding="utf-8") as f:
            f.write("not json\n" + json.dumps(provider(inp=3, cached=3)) + "\n[1,2]\n\n" + "[" * 200000 + "\n")
        with open(os.path.join(out, "sessions", f"{SID}.jsonl"), "w", encoding="utf-8") as f:
            f.write("not json\n")  # transcripts are not counted
        s = diagnostics_summary.summarize(out)
        self.assertEqual(2, s["requests"])
        self.assertEqual(3, s["cached_tokens"])
        self.assertEqual({f"{SID}.log.jsonl": 3}, s["unparseable_lines"])  # the blank line is not counted
        self.assertEqual(([], 1), diagnostics_summary.read_jsonl(os.path.join(out, "sessions", f"{SID}.jsonl")))


if __name__ == "__main__":
    unittest.main()
