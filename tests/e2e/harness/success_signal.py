#!/usr/bin/env python3
"""Checks scenario.py run folders for the success signal and prints a per-model report (stdlib only).

Usage: success_signal.py [--json] OUT_DIR [OUT_DIR ...]

Each OUT_DIR is a `scenario.py run --out` folder: `result.json` plus `sessions/` holding the root session file
`<id>.jsonl`, child transcripts `<id>.<n>.jsonl` and the diagnostics logs `*.log.jsonl`. Everything is derived from
these files; no hook text or model output is hardcoded.

Terms:
  session 1      root transcript lines before result.json `first_session_lines` (the whole file when it is absent);
                 later lines belong to the resumed session
  edit window    session-1 lines after the accepted `planAccepted` event
  ok result      a functionResult that does not start with "error:" or "tool call blocked:"
  order          each step's evidence must come after the previous step's first evidence (calls are ordered by line,
                 then by position in the assistant message); when a step has no evidence, the next step is searched
                 after the last evidence that was found, so every step is still evaluated and reported

Checks, in order:
  1 plan      a `Write` call whose `file_path` is under `.agents/plans/` (relative, or absolute under the header
              `cwd`), with an ok result, written while the latest `mode` event is `plan`; the file exists under
              OUT_DIR/repo/                                              else "no plan file written in plan mode"
  2 accept    a `planAccepted` event after step 1 whose `path` is a plan written in step 1, while the latest `mode`
              event is `edit`                                            else "plan offer not accepted"
  3 edit      in the edit window, in edit mode: a `Skill` call and an `mcp__*` call, each with an ok result
                                                                         else names what is missing
  4 hook      in the edit window after the first step-3 Skill and MCP calls: a `Bash` call whose command runs
              `git commit` or `git push` (git at command position, optional global options), whose result starts "tool call blocked:" and contains the trimmed
              `stderr` of a diagnostics `hook` event with `event` PreToolUse and `outcome` blocked
                                     else "hook not enforced" / "hook stderr did not reach the model"
  5 review    in the edit window after step 4: an `Agent` call whose `context` argument is not `fork`, whose
              `childSpawned` child transcript's first `msg` is a user message containing the call's `prompt` (a fresh
              context: no parent history), and whose result is non-empty and does not start with "error:"; the report
              shows the child's header profile
                     else "no fresh review sub-agent" / "review was forked" / "review returned no findings"
  protocol    diagnostics_summary.py computed the summary of the `*.log.jsonl` files, none of their `provider` events has
              outcome "error", at least one `provider` event exists, and no non-blank line is unparseable (not a JSON
              object: it could be an error event). All problems go into one reason, joined with "; ": the error count
              and messages / "no provider events in the diagnostics logs" / "N unparseable diagnostics line(s) (<log>:
              N, ...)"; a failed summary is reported alone as "diagnostics summary failed (<exception>)"
  resume      result.json steps `resume`, `resume-turn` and `resume-exit` ok, every exit code 0, and an assistant
              `msg` in the root transcript after `first_session_lines`
  artifacts   without result.json or the root session file every check fails (no traceback)

Report columns: profile, plan, accept, edit (skill+MCP), hook, review (child profile), protocol errors, resume,
requests, repairs (`retry` events), retry rate, cache hit (from diagnostics_summary.py), verdict. A number that is
unknown because the summary failed shows as "?" (null with --json). The failure reasons of each failed run are listed
below the table. --json prints the reports as JSON instead.

Exit codes: 0 every run passes, 1 a run fails, 2 usage error.
"""
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import diagnostics_summary  # noqa: E402

PASS, FAIL = "✓", "✗"
STEPS = ["plan", "accept", "edit", "hook", "review"]
CHECKS = STEPS + ["protocol", "resume"]
COLUMNS = ["profile", "plan", "accept", "edit (skill+MCP)", "hook", "review (child profile)", "protocol errors",
           "resume", "requests", "repairs", "retry rate", "cache hit", "verdict"]
PLANS_DIR = ".agents/plans/"
BLOCKED_PREFIX = "tool call blocked:"
# `git` at command position (start, or after ; & | ( or a newline; optional path prefix), then global options with or
# without a value (-C ., -c k=v, --no-pager), then `commit` or `push` as the subcommand. Quoted text is blanked first.
GIT_COMMIT_OR_PUSH = re.compile(
    r"(?:^|[;&|(\n])\s*(?:[^\s;&|()]*/)?git"
    r"(?:\s+-[^\s;&|()]+(?:\s+[^-\s;&|()][^\s;&|()]*)?)*"
    r"\s+(?:commit|push)(?=$|[\s;&|)])")
_QUOTED = re.compile(r"\"(?:\\.|[^\"\\])*\"|'[^']*'")


def runs_git_commit_or_push(command):
    """True when a shell command runs `git commit` or `git push` (not merely mentions it)."""
    return bool(GIT_COMMIT_OR_PUSH.search(_QUOTED.sub('""', str(command or ""))))


# -- reading ------------------------------------------------------------------------------------------------------
def read_lines(path):
    """Non-empty lines of a JSONL file as dicts (None for a malformed line), so indices match line counts."""
    lines = []
    with open(path, encoding="utf-8", errors="replace") as f:
        for raw in f:
            if not raw.strip():
                continue
            try:
                value = json.loads(raw)
            except ValueError:
                value = None
            lines.append(value if isinstance(value, dict) else None)
    return lines


def is_ok_result(text):
    return isinstance(text, str) and not text.startswith("error:") and not text.startswith(BLOCKED_PREFIX)


class Transcript:
    """The calls, results and events of one session file."""

    def __init__(self, lines):
        self.lines = lines
        self.header = next((l for l in lines if l and l.get("t") == "header"), {}) or {}
        self.calls = []  # dicts: key (line, pos), name, args, call_id, mode
        self.results = {}  # callId -> result text
        self.events = []  # (line, event dict, mode at that line)
        self.messages = []  # (line, role, msg dict)
        mode = None
        for index, line in enumerate(lines):
            if not line:
                continue
            if line.get("t") == "event":
                if line.get("kind") == "mode":
                    mode = line.get("mode")
                self.events.append((index, line, mode))
            elif line.get("t") == "msg" and isinstance(line.get("msg"), dict):
                msg = line["msg"]
                self.messages.append((index, msg.get("role"), msg))
                for pos, content in enumerate(msg.get("contents") or []):
                    if not isinstance(content, dict):
                        continue
                    if content.get("$type") == "functionCall":
                        args = content.get("arguments")
                        self.calls.append({"key": (index, pos), "name": content.get("name") or "",
                                           "args": args if isinstance(args, dict) else {},
                                           "call_id": content.get("callId"), "mode": mode})
                    elif content.get("$type") == "functionResult":
                        result = content.get("result")
                        self.results[content.get("callId")] = result if isinstance(result, str) else (
                            "" if result is None else json.dumps(result))

    def result_of(self, call):
        return self.results.get(call["call_id"])


def first_message_text(lines):
    """(role, joined text) of the first msg line of a transcript, or (None, "")."""
    for line in lines:
        if line and line.get("t") == "msg" and isinstance(line.get("msg"), dict):
            msg = line["msg"]
            texts = [c.get("text") or "" for c in msg.get("contents") or []
                     if isinstance(c, dict) and c.get("$type") == "text"]
            return msg.get("role"), "\n".join(texts)
    return None, ""


# -- checks -------------------------------------------------------------------------------------------------------
def plan_relative(path, cwd):
    """The project-relative form of a Write file_path when it lies under .agents/plans/, else None."""
    if not isinstance(path, str) or not path:
        return None
    path = path.replace("\\", "/")
    if path.startswith("/") or re.match(r"^[A-Za-z]:/", path):
        root = (cwd or "").replace("\\", "/").rstrip("/")
        if not root or not path.startswith(root + "/"):
            return None
        path = path[len(root) + 1:]
    path = os.path.normpath(path).replace("\\", "/")
    return path if path.startswith(PLANS_DIR) and len(path) > len(PLANS_DIR) else None


def after(key, anchor):
    return anchor is None or key > anchor


def check_run(out_dir):
    """Returns the report dict of one run folder."""
    report = {"out": out_dir, "profile": os.path.basename(os.path.normpath(out_dir)), "checks": {},
              "reasons": [], "child_profile": None, "protocol_errors": None, "pass": False}
    summary, summary_error = None, None
    try:
        summary = diagnostics_summary.summarize(out_dir)
    except Exception as ex:
        # any summary failure (an unreadable or malformed result.json, diagnostics log or transcript, or a malformed
        # token value) leaves the numbers unknown and fails the protocol check; a missing artifact is reported instead
        summary_error = f"{type(ex).__name__}: {ex}"
    if summary is None:
        report.update(requests=None, repairs=None, retry_rate=None, cache_hit=None)
    else:
        report.update(requests=summary["requests"], repairs=summary["retries"],
                      retry_rate=diagnostics_summary.rate(summary["retries"], summary["requests"]),
                      cache_hit=diagnostics_summary.rate(summary["cached_tokens"], summary["input_tokens"]))

    result, result_error = None, None
    result_path = os.path.join(out_dir, "result.json")
    try:
        with open(result_path, encoding="utf-8") as f:
            result = json.load(f)
        if not isinstance(result, dict):
            result, result_error = None, "result.json is not an object"
    except FileNotFoundError:
        result_error = "no result.json"
    except (OSError, ValueError) as ex:
        result_error = f"unreadable result.json: {ex}"

    sessions = os.path.join(out_dir, "sessions")
    root_path = None
    if result:
        if result.get("profile"):
            report["profile"] = result["profile"]
        sid = result.get("session_id")
        if sid and os.path.isfile(os.path.join(sessions, f"{sid}.jsonl")):
            root_path = os.path.join(sessions, f"{sid}.jsonl")

    if result is None or root_path is None:
        reason = result_error or "no root session file"
        for name in CHECKS:
            report["checks"][name] = False
        report["reasons"].append(f"missing artifacts: {reason}")
        return report

    lines = read_lines(root_path)
    t = Transcript(lines)
    if t.header.get("profile") and not result.get("profile"):
        report["profile"] = t.header["profile"]
    first = result.get("first_session_lines")
    if not isinstance(first, int) or isinstance(first, bool) or first < 0:
        first = None  # unknown
    session1_end = len(lines) if first is None else first
    checks, reasons = report["checks"], report["reasons"]

    def fail(name, reason):
        checks[name] = False
        reasons.append(f"{name}: {reason}")

    def in_session1(key):
        return key[0] < session1_end

    # 1 plan
    cwd = t.header.get("cwd")
    plans, step1 = set(), None
    for call in t.calls:
        if call["name"] != "Write" or call["mode"] != "plan" or not in_session1(call["key"]):
            continue
        rel = plan_relative(call["args"].get("file_path"), cwd)
        if rel is None or not is_ok_result(t.result_of(call)):
            continue
        if not os.path.isfile(os.path.join(out_dir, "repo", *rel.split("/"))):
            continue
        plans.add(rel)
        if step1 is None:
            step1 = call["key"]
    if step1 is not None:
        checks["plan"] = True
    else:
        fail("plan", "no plan file written in plan mode")

    # 2 accept
    accepted = [(index, event, mode) for index, event, mode in t.events
                if event.get("kind") == "planAccepted" and index < session1_end]
    step2 = None
    for index, event, mode in accepted:
        path = os.path.normpath(str(event.get("path") or "")).replace("\\", "/")
        if after((index, -1), step1) and path in plans and mode == "edit":
            step2 = (index, -1)
            break
    if step2 is not None:
        checks["accept"] = True
        window_start = step2
    else:
        detail = "no planAccepted event" if not accepted else "no planAccepted event for a written plan in edit mode"
        fail("accept", f"plan offer not accepted ({detail})")
        window_start = (accepted[0][0], -1) if accepted else step1

    def window_calls(anchor, predicate):
        return [c for c in t.calls if in_session1(c["key"]) and after(c["key"], window_start)
                and after(c["key"], anchor) and predicate(c)]

    # 3 edit
    skills = window_calls(None, lambda c: c["name"] == "Skill" and c["mode"] == "edit" and is_ok_result(t.result_of(c)))
    mcps = window_calls(None, lambda c: c["name"].startswith("mcp__") and c["mode"] == "edit"
                         and is_ok_result(t.result_of(c)))
    if skills and mcps:
        checks["edit"] = True
        step3 = max(skills[0]["key"], mcps[0]["key"])
    else:
        missing = [what for what, found in (("Skill call", skills), ("mcp__* call", mcps)) if not found]
        fail("edit", "no " + " and no ".join(missing) + " with an ok result in the edit window")
        step3 = None
    anchor = step3 or window_start

    # 4 hook
    hook_stderr = []
    sid = result.get("session_id")
    log_path = os.path.join(sessions, f"{sid}.log.jsonl")
    if os.path.isfile(log_path):
        for event in diagnostics_summary.read_jsonl(log_path)[0]:  # unparseable lines fail the protocol check
            if (event.get("kind") == "hook" and event.get("event") == "PreToolUse"
                    and event.get("outcome") == "blocked"):
                text = str(event.get("stderr") or "").strip()
                if text:
                    hook_stderr.append(text)
    commits = window_calls(anchor, lambda c: c["name"] == "Bash"
                           and runs_git_commit_or_push(c["args"].get("command")))
    blocked = [c for c in commits if str(t.result_of(c) or "").startswith(BLOCKED_PREFIX)]
    step4 = next((c["key"] for c in blocked if any(s in t.result_of(c) for s in hook_stderr)), None)
    if step4 is not None:
        checks["hook"] = True
    elif blocked:
        fail("hook", "hook stderr did not reach the model" + (
            "" if hook_stderr else " (no blocked PreToolUse hook event with stderr in the diagnostics log)"))
    else:
        earlier = [c for c in t.calls if c["name"] == "Bash" and in_session1(c["key"])
                   and runs_git_commit_or_push(c["args"].get("command"))]
        detail = (" (no git commit/push call after the step-3 calls)" if earlier and not commits
                  else " (no blocked git commit/push call)")
        fail("hook", "hook not enforced" + detail)
    anchor = step4 or anchor

    # 5 review
    spawned = {e.get("spawnCallId"): e.get("childId") for _, e, _ in t.events if e.get("kind") == "childSpawned"}
    agents = window_calls(anchor, lambda c: c["name"] == "Agent")
    review_failures = []
    for call in agents:
        if str(call["args"].get("context") or "").lower() == "fork":
            review_failures.append((1, "review was forked (context: fork)"))
            continue
        child_id = spawned.get(call["call_id"])
        child_path = os.path.join(sessions, f"{child_id}.jsonl") if child_id else None
        if not child_path or not os.path.isfile(child_path):
            review_failures.append((0, f"no fresh review sub-agent (no child transcript for call {call['call_id']})"))
            continue
        child_lines = read_lines(child_path)
        role, text = first_message_text(child_lines)
        prompt = str(call["args"].get("prompt") or "")
        if role != "user" or not prompt or prompt not in text:
            review_failures.append((1, "review was forked (the child's first message is not the delegated prompt)"))
            continue
        answer = t.result_of(call)
        if not isinstance(answer, str) or not answer.strip() or answer.startswith("error:") \
                or answer.startswith(BLOCKED_PREFIX):
            review_failures.append((2, "review returned no findings"))
            continue
        child_header = next((l for l in child_lines if l and l.get("t") == "header"), {}) or {}
        report["child_profile"] = child_header.get("profile") or "?"
        checks["review"] = True
        break
    if not checks.get("review"):
        if review_failures:
            fail("review", max(review_failures, key=lambda f: f[0])[1])
        else:
            earlier = [c for c in t.calls if c["name"] == "Agent" and in_session1(c["key"])]
            fail("review", "no fresh review sub-agent" + (" after the blocked commit" if earlier else ""))

    # protocol errors: every problem goes into one reason; a failed summary leaves nothing else to check
    if summary_error is not None:
        problems = [f"diagnostics summary failed ({summary_error})"]
    else:
        report["protocol_errors"] = summary["errors"]
        problems = []
        if summary["errors"]:
            problems.append(f"{summary['errors']} protocol error(s): " + "; ".join(summary["error_messages"]))
        if not summary["requests"]:
            problems.append("no provider events in the diagnostics logs")
        unparseable = summary["unparseable_lines"]
        if unparseable:  # a skipped line could be an error event, so zero errors is not proven
            problems.append(f"{sum(unparseable.values())} unparseable diagnostics line(s) ("
                            + ", ".join(f"{name}: {count}" for name, count in sorted(unparseable.items())) + ")")
    if problems:
        fail("protocol", "; ".join(problems))
    else:
        checks["protocol"] = True

    # resume
    steps = {s.get("name"): s for s in result.get("steps") or [] if isinstance(s, dict)}
    problems = []
    for name in ("resume", "resume-turn", "resume-exit"):
        step = steps.get(name)
        if step is None:
            problems.append(f"step {name} missing")
        elif not step.get("ok"):
            problems.append(f"step {name} failed: {step.get('detail') or ''}".rstrip(": "))
    codes = result.get("exit_codes")
    if not isinstance(codes, list) or not codes or any(code != 0 for code in codes):
        problems.append(f"exit codes {codes}")
    if first is None:
        problems.append("first_session_lines unknown")
    elif not any(role == "assistant" and index >= first for index, role, _ in t.messages):
        problems.append("no assistant message after the resume")
    if problems:
        fail("resume", "; ".join(problems))
    else:
        checks["resume"] = True

    report["pass"] = all(checks.get(name) for name in CHECKS)
    return report


# -- output -------------------------------------------------------------------------------------------------------
def mark(ok):
    return PASS if ok else FAIL


def known(value):
    """The cell text of a number that may be unknown (None)."""
    return "?" if value is None else str(value)


def format_row(r):
    c = r["checks"]
    review = mark(c.get("review")) + (f" ({r['child_profile']})" if r.get("child_profile") else "")
    cells = [r["profile"], mark(c.get("plan")), mark(c.get("accept")), mark(c.get("edit")), mark(c.get("hook")),
             review, f"{mark(c.get('protocol'))} {known(r['protocol_errors'])}", mark(c.get("resume")),
             known(r["requests"]), known(r["repairs"]), known(r["retry_rate"]), known(r["cache_hit"]),
             "pass" if r["pass"] else "FAIL"]
    return "| " + " | ".join(cells) + " |"


def format_report(reports):
    lines = ["| " + " | ".join(COLUMNS) + " |", "|" + "|".join("---" for _ in COLUMNS) + "|"]
    lines.extend(format_row(r) for r in reports)
    failed = [r for r in reports if not r["pass"]]
    if failed:
        lines.append("")
        lines.append("Failures:")
        for r in failed:
            lines.append(f"- {r['profile']} ({r['out']}):")
            lines.extend(f"  - {reason}" for reason in r["reasons"])
    return "\n".join(lines)


def main(argv=None):
    argv = sys.argv[1:] if argv is None else list(argv)
    if any(a in ("-h", "--help") for a in argv):
        print(__doc__.strip())
        return 0
    as_json = "--json" in argv
    dirs = [a for a in argv if a != "--json"]
    unknown = [a for a in dirs if a.startswith("-")]
    if not dirs or unknown:
        print("usage: success_signal.py [--json] OUT_DIR [OUT_DIR ...]"
              + (f" (unknown option: {', '.join(unknown)})" if unknown else ""), file=sys.stderr)
        return 2
    missing = [d for d in dirs if not os.path.isdir(d)]
    if missing:
        print(f"not a folder: {', '.join(missing)}", file=sys.stderr)
        return 2
    reports = [check_run(d) for d in dirs]
    if as_json:
        print(json.dumps(reports, indent=2, ensure_ascii=False))
    else:
        print(format_report(reports))
    return 0 if all(r["pass"] for r in reports) else 1


if __name__ == "__main__":
    sys.exit(main())
