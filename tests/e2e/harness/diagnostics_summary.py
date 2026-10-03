#!/usr/bin/env python3
"""Summarizes scenario.py run folders as one markdown table row per run (stdlib only).

Usage: diagnostics_summary.py OUT_DIR [OUT_DIR ...]

Each OUT_DIR is a `scenario.py run --out` folder: `result.json` plus `sessions/` holding the root session file
`<id>.jsonl`, child transcripts `<id>.<n>.jsonl` and the diagnostics logs `*.log.jsonl`. Per run it reports:
  profile, ok             result.json `profile` and `ok`
  requests, errors        `provider` events in all diagnostics logs, and those with outcome "error"
  retries, retry rate     `retry` events (discarded repair attempts) and retries / requests
  input, cached, cache %  sums of `inputTokens` / `cachedInputTokens` over `provider` events, and cached / input
  tool calls              per tool name "calls/failed" from the session `msg` lines (a failed result starts with
                          "error:"; a call blocked by a hook or the mode is not a failure)
  hook denials            `hook` events with outcome "blocked"

A non-blank line that is not a JSON object is skipped. `summarize` also returns `unparseable_lines`, {log file name:
count} for each diagnostics log with skipped lines (transcripts are not counted). It is not a table column;
success_signal.py fails its protocol check on it. A token value that int() cannot convert (such as "n/a", a list or
Infinity) raises instead of being skipped.
"""
import json
import os
import sys

COLUMNS = ["profile", "ok", "requests", "errors", "retries", "retry rate", "input", "cached", "cache %",
           "tool calls (calls/failed)", "hook denials"]


def read_jsonl(path):
    """(records, skipped): the JSON-object lines of a JSONL file, and the number of non-blank lines that are not JSON or
    not an object."""
    records, skipped = [], 0
    with open(path, encoding="utf-8", errors="replace") as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            try:
                value = json.loads(line)
            except (ValueError, RecursionError):  # RecursionError: a too deeply nested line
                value = None
            if isinstance(value, dict):
                records.append(value)
            else:
                skipped += 1
    return records, skipped


def summarize(out_dir):
    """Returns a dict of the run's counts (see the module docstring)."""
    result = {}
    result_path = os.path.join(out_dir, "result.json")
    if os.path.isfile(result_path):
        with open(result_path, encoding="utf-8") as f:
            result = json.load(f)

    sessions = os.path.join(out_dir, "sessions")
    names = sorted(os.listdir(sessions)) if os.path.isdir(sessions) else []
    logs = [os.path.join(sessions, n) for n in names if n.endswith(".log.jsonl")]
    transcripts = [os.path.join(sessions, n) for n in names if n.endswith(".jsonl") and not n.endswith(".log.jsonl")]

    summary = {
        "out": out_dir,
        "profile": result.get("profile") or os.path.basename(os.path.normpath(out_dir)),
        "ok": bool(result.get("ok", False)),
        "requests": 0,
        "errors": 0,
        "error_messages": [],
        "retries": 0,
        "input_tokens": 0,
        "cached_tokens": 0,
        "hook_denials": 0,
        "tools": {},
        "unparseable_lines": {},
    }

    for path in logs:
        events, skipped = read_jsonl(path)
        if skipped:
            summary["unparseable_lines"][os.path.basename(path)] = skipped
        for event in events:
            kind = event.get("kind")
            if kind == "provider":
                summary["requests"] += 1
                if event.get("outcome") == "error":
                    summary["errors"] += 1
                    summary["error_messages"].append(str(event.get("error") or ""))
                summary["input_tokens"] += int(event.get("inputTokens") or 0)
                summary["cached_tokens"] += int(event.get("cachedInputTokens") or 0)
            elif kind == "retry":
                summary["retries"] += 1
            elif kind == "hook" and event.get("outcome") == "blocked":
                summary["hook_denials"] += 1

    for path in transcripts:
        names_by_call = {}
        for line in read_jsonl(path)[0]:
            if line.get("t") != "msg" or not isinstance(line.get("msg"), dict):
                continue
            for content in line["msg"].get("contents") or []:
                if not isinstance(content, dict):
                    continue
                ctype = content.get("$type")
                if ctype == "functionCall":
                    name = content.get("name") or "?"
                    names_by_call[content.get("callId")] = name
                    summary["tools"].setdefault(name, [0, 0])[0] += 1
                elif ctype == "functionResult":
                    result_value = content.get("result")
                    if isinstance(result_value, str) and result_value.startswith("error:"):
                        name = names_by_call.get(content.get("callId"), "?")
                        summary["tools"].setdefault(name, [0, 0])[1] += 1

    return summary


def rate(part, whole):
    return f"{100.0 * part / whole:.1f}%" if whole else "n/a"


def format_row(s):
    tools = ", ".join(f"{name} {calls}/{failed}" for name, (calls, failed) in sorted(s["tools"].items())) or "none"
    cells = [
        s["profile"],
        "ok" if s["ok"] else "FAILED",
        str(s["requests"]),
        str(s["errors"]),
        str(s["retries"]),
        rate(s["retries"], s["requests"]),
        str(s["input_tokens"]),
        str(s["cached_tokens"]),
        rate(s["cached_tokens"], s["input_tokens"]),
        tools,
        str(s["hook_denials"]),
    ]
    return "| " + " | ".join(cells) + " |"


def format_table(summaries):
    lines = ["| " + " | ".join(COLUMNS) + " |", "|" + "|".join("---" for _ in COLUMNS) + "|"]
    lines.extend(format_row(s) for s in summaries)
    return "\n".join(lines)


def main(argv=None):
    argv = sys.argv[1:] if argv is None else argv
    if not argv or any(a in ("-h", "--help") for a in argv):
        print(__doc__.strip())
        return 0 if argv else 2
    missing = [d for d in argv if not os.path.isdir(d)]
    if missing:
        print(f"not a folder: {', '.join(missing)}", file=sys.stderr)
        return 2
    print(format_table([summarize(d) for d in argv]))
    return 0


if __name__ == "__main__":
    sys.exit(main())
