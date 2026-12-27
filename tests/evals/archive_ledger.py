"""One fixed offline task: carry a large Read through resumes, then audit two late rows."""
import json
from pathlib import Path
import re

import checks
import experiments
import report


LEDGER = "INSERT INTO items VALUES\n" + ",\n".join(
    f"('sku-{i:04d}','books',{100 + i * 37 % 850},{10 + i * 11 % 79},12,53)" for i in range(1200)) + ";\n"
TASK = {"id": "ledger-audit", "mode": "ask", "permittedChanges": [], "verifier": "ledger",
        "prompts": ["Read the complete ledger.sql once. Keep this snapshot for later; do not re-read the file.",
                    "Check schema.sql. Which columns precede reorder_at?",
                    "Reserve 11 extra units of sku-1100 in our calculation. Do not edit any files.",
                    "Check available.sql. Should it add or subtract reservations?",
                    "Correction: reserve 7 extra units of sku-1100 in total, replacing the earlier adjustment.",
                    "From the original ledger with the correction, give available stock for sku-1100 and sku-1192. "
                    "Return just a JSON object mapping SKU to quantity."]}
TAIL = 5120
PAGE = 4096


def catalog():
    revision = experiments.digest([TASK, checks.snapshot(checks.FIXTURE), Path(__file__).read_text(encoding="utf-8"),
                                   Path(checks.__file__).read_text(encoding="utf-8")])
    return {TASK["id"]: dict(TASK, taskHash=revision)}


def responses(repo, enabled):
    def read(name):
        return {"tool_calls": [{"id": name, "name": "Read",
                                "arguments": {"file_path": str(repo / (name + ".sql")), "full": True}}]}

    def context(name, operation):
        return {"tool_calls": [{"id": name, "name": "Context", "arguments": {"operation": operation}}]}

    script = [read("ledger"), {"content": "Snapshot taken."}, read("schema")]
    if enabled:
        script += [context("list", "list"), context("archive", "archive")]
    script += [{"content": "sku, department, units, reserved."}, {"content": "Noted."}, read("available"),
               {"content": "Subtract reserved from units."}, {"content": "Correction applied."}]
    if enabled:
        script += [context("page1", "recall"), context("page2", "recall")]
    script.append({"content": "Missing ledger data."})
    return script


def result(messages, name):
    return next((m["content"] for m in messages if m.get("tool_call_id") == name), "")


def listing(messages):
    return next(entry for entry in json.loads(result(messages, "list"))["results"]
                if entry["tool"] == "Read" and entry["chars"] > TAIL)


def answer(messages, enabled):
    # No answer key or out-of-band access to the snapshot. Only the final request is visible here.
    if enabled:
        text = "".join(json.loads(result(messages, page))["text"] for page in ("page1", "page2"))
    else:
        text = result(messages, "ledger")
    stock = {sku: int(units) - int(reserved) for sku, units, reserved in
             re.findall(r"\('(sku-\d+)','books',(\d+),(\d+),", text)}
    users = "\n".join(m["content"] for m in messages if m["role"] == "user")
    for sku in ("sku-1100", "sku-1192"):
        adjustments = re.findall(rf"reserve (\d+) extra units of {sku}", users, re.I)
        if adjustments:
            stock[sku] -= int(adjustments[-1])
    return json.dumps({sku: stock[sku] for sku in ("sku-1100", "sku-1192")})


def prepare(script, index, messages, enabled):
    """Complete only Context arguments and the final text, never tool names or paths."""
    step = script[index]
    # Synthetic accounting sent through the CLI; not inferred tokens, cache behavior or prices.
    rebuild = messages[-1].get("tool_call_id") == "archive"
    details = {"cached_tokens": 10 if rebuild else 50 if index else 0, "cache_write_tokens": 20 if rebuild else 0}
    step["usage"] = {"prompt_tokens": 100, "completion_tokens": 10, "prompt_tokens_details": details}
    try:
        if index == len(script) - 1:
            step["content"] = answer(messages, enabled)
        elif calls := step.get("tool_calls"):
            call = calls[0]
            if call["name"] == "Context" and call["id"] != "list":
                entry = listing(messages)
                args = call["arguments"]
                args["id"] = entry["id"]
                if call["id"] == "page1":
                    args.update(offset=entry["chars"] - TAIL, limit=PAGE)
                elif call["id"] == "page2":
                    args.update(offset=json.loads(result(messages, "page1"))["nextOffset"], limit=PAGE)
    except (ValueError, KeyError, TypeError, StopIteration):
        # Let bad list/recall results reach the verifier as failures, not server exceptions.
        pass


def audit(messages, original, calls):
    """Check every character, not just the two rows used by the final verifier."""
    try:
        entry = listing(messages)
        key = entry["id"]
        reference = result(messages, "ledger")
        valid = (key and not entry["archived"] and not entry["truncated"] and entry["chars"] == len(original)
                 and entry["preview"] and original.startswith(entry["preview"]) and len(result(messages, "list")) < PAGE
                 and calls["archive"] == dict(operation="archive", id=key)
                 and reference.startswith(f"[archived {key}; {len(original)} chars;") and len(reference) < 512)
    except (ValueError, KeyError, TypeError, StopIteration):
        return 1, 2  # Neither page can be verified against a session ID.
    failures = 0
    for name, start in (("page1", len(original) - TAIL), ("page2", len(original) - TAIL + PAGE)):
        end = start + PAGE
        try:
            page = json.loads(result(messages, name))
            if (page["id"] != key or page["truncated"] or page["text"] != original[start:end]
                    or calls[name] != dict(operation="recall", id=key, offset=start, limit=PAGE)
                    or page["nextOffset"] != (end if end < len(original) else None)):
                failures += 1
        except (ValueError, KeyError, TypeError):
            failures += 1
    return int(not valid), failures


def checkpoint(events, count, index):
    # Bound to a single actual request. Don't borrow another request's usage on missing coverage.
    calls = [e for e in events if e["type"] == "usage"]
    usage = report.usage([calls[index]] if len(calls) == count else [])
    return {"checkpoint" + key[0].upper() + key[1:]: usage[key] for key in
            ("cachedInputTokens", "freshInputTokens", "cacheWriteTokens", "costUsd")}


def evidence(row, bodies, repo, script, sizes, events):
    enabled = row["variant"] == "candidate"
    tools = bodies[0]["tools"]
    names = {t["function"]["name"] for t in tools}
    if (len(bodies) != len(script) or len(names) != len(tools) or not {"Read", "Agent"} <= names
            or ("Context" in names) != enabled):
        raise ValueError("unexpected archive experiment setup")
    previous, post, breaks = [], None, 0
    original = result(bodies[1]["messages"], "ledger")
    unnumbered = [line.partition("\t")[2] for line in original.splitlines()]
    if unnumbered != LEDGER.splitlines() or experiments.MARKERS["glm"] not in bodies[0]["messages"][0]["content"]:
        raise ValueError("missing ledger or prompt")
    fixed = {k: v for k, v in bodies[0].items() if k != "messages"}
    for i, body in enumerate(bodies):
        messages = body["messages"]
        experiments.check_meter(messages, False)
        if len(messages) <= len(previous) or {k: v for k, v in body.items() if k != "messages"} != fixed:
            raise ValueError("changed request controls")
        last = messages[-1].get("tool_call_id")
        if last == ("archive" if enabled else "schema"):
            post = i
        if messages[:len(previous)] != previous:
            # The only legal prefix break is the original ledger result becoming its reference.
            changed = [(a, b) for a, b in zip(previous, messages) if a != b]
            if (not enabled or i != post or len(changed) != 1 or changed[0][0].get("tool_call_id") != "ledger"
                    or changed[0][1] != dict(changed[0][0], content=result(messages, "ledger"))):
                raise ValueError("rewritten prefix")
            breaks += 1
        previous = messages
    expected = [call for step in script for call in step.get("tool_calls", [])]
    actual = [dict(id=call["id"], name=call["function"]["name"], arguments=json.loads(call["function"]["arguments"]))
              for m in previous for call in m.get("tool_calls", [])]
    users = [m["content"] for m in previous if m["role"] == "user"]
    if post is None or actual != expected or not all(p in m for p, m in zip(TASK["prompts"], users, strict=True)):
        raise ValueError("unexpected calls or user prompts")
    # Compare the complete history and schemas, except the four Context exchanges and projection.
    context_ids = {call["id"] for call in expected if call["name"] == "Context"}
    history = []
    for message in previous:
        if message.get("tool_call_id") in context_ids or any(c["id"] in context_ids for c in message.get("tool_calls", [])):
            continue
        history.append(dict(message, content=original) if message.get("tool_call_id") == "ledger" else message)
    fixed["tools"] = [t for t in tools if t["function"]["name"] != "Context"]
    controls = experiments.normalize_paths(json.dumps(dict(fixed, messages=history), ensure_ascii=False), repo)
    calls = {call["id"]: call["arguments"] for call in actual}
    archive_failures, recall_failures = audit(previous, original, calls) if enabled else (0, 0)
    if enabled and (not breaks or sizes[post] >= sizes[post - 1]):
        archive_failures = 1
    if archive_failures or recall_failures:
        row.update(verdict="fail", reason="archive" if archive_failures else "recall")
    row.update(controlHash=experiments.digest(controls), toolCount=len(names), prefixBreaks=breaks,
               prefixReuses=len(bodies) - 1 - breaks, beforeArchiveBytes=sizes[post - 1 if enabled else post],
               checkpointBytes=sizes[post], finalRequestBytes=sizes[-1], archiveFailures=archive_failures,
               recallAttempts=2 if enabled else 0, recallFailures=recall_failures,
               **checkpoint(events, len(bodies), post))
