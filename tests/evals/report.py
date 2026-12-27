"""Reduce one-shot events and compare independent trials, without rendering free-form text."""
from collections import Counter, defaultdict
import math
import re
from statistics import median

import experiments

VARIANTS = ("baseline", "candidate")
GRADED = ("pass", "fail")
VERDICTS = (*GRADED, "canceled", "evaluator_error")
MATCH = ("taskHash", "source", "model", "effort")
COUNTERS = ("inputTokens", "cachedInputTokens", "cacheWriteTokens", "outputTokens", "reasoningTokens", "costUsd")
METRICS = ("elapsedMs", "requests", "retries", "toolFailures", "policyDenials", "unrelatedChanges",
           "inputTokens", "freshInputTokens", "cachedInputTokens", "cacheWriteTokens", "outputTokens", "costUsd")


def known(value):
    return type(value) in (float, int) and math.isfinite(value) and value >= 0


def fresh_input(call):
    # A provider may omit the separate cache-write class. Subtract reported writes
    # per request, so missing or inconsistent counters can't be masked by others.
    total, cached, writes = (call.get(k) for k in ("inputTokens", "cachedInputTokens", "cacheWriteTokens"))
    if writes is None:
        writes = 0
    if all(map(known, (total, cached, writes))) and cached + writes <= total:
        return total - cached - writes
    return None


def usage(calls, complete=True):
    # Reasoning is already included in output. Never price from a routing cost class.
    result = {"requests": len(calls) if complete else None}
    for key in (*COUNTERS, "freshInputTokens"):
        values = [fresh_input(call) if key == "freshInputTokens" else call.get(key) for call in calls]
        result[key] = sum(values) if complete and values and all(map(known, values)) else None
    return result


def metrics(events, diagnostics):
    """Use exactly one source per signal. Child events already appear in the root stream."""
    calls = [e for e in events if e["type"] == "usage"]
    # A wake reuses its child's ID. Several earlier requests do not cover a wake
    # that reported nothing (nor an external runner without accounting).
    pending = set()
    children_complete = True
    root = [e for e in calls if not e.get("agentId")]
    root_complete = bool(root)
    for event in events:
        agent = event.get("agentId")
        if event["type"] in ("start", "subagentStart"):
            pending.add(agent)
        elif event["type"] == "usage":
            pending.discard(agent)
        elif event["type"] == "subagentFinish" and agent in pending:
            children_complete = False
        elif event["type"] in ("result", "error") and None in pending:
            # A resumed root turn without usage cannot borrow the previous turn's coverage.
            root_complete = False
    root_complete = root_complete and None not in pending
    children_complete = children_complete and not (pending - {None})
    tools = Counter(e["outcome"] for e in events if e["type"] == "toolResult")
    return {
        "retries": sum(e["kind"] == "retry" or (e["kind"] == "recovery" and e.get("cause") == "emptyReply"
                                               and e.get("disposition") == "retry")
                       for e in diagnostics) if diagnostics else None,
        "toolFailures": tools["failed"],
        "policyDenials": tools["blockedByGate"] + tools["blockedByHook"],
        "usage": {
            "root": usage(root, root_complete),
            "children": usage([e for e in calls if e.get("agentId")], children_complete),
            "total": usage(calls, root_complete and children_complete),
        },
    }


def index(rows):
    groups = defaultdict(lambda: {variant: [] for variant in VARIANTS})
    for row in rows:
        key = (row["task"], row["repetition"])
        if (not re.fullmatch(r"[a-z0-9-]+", key[0]) or type(key[1]) is not int or key[1] < 1
                or row["verdict"] not in VERDICTS or row["variant"] not in VARIANTS
                or not all(isinstance(row.get(k), str) and row[k] for k in MATCH)):
            raise ValueError("invalid trial")
        groups[key][row["variant"]].append(row)
    return groups


def metric(row, field):
    return row.get(field, row.get("usage", {}).get("total", {}).get(field))


def compare(rows):
    groups = index(rows)
    experiment = rows[0].get("experiment") if rows else None
    if any(row.get("experiment") != experiment for row in rows):
        raise ValueError("compare each experiment separately")
    if experiment:
        settings = experiments.pair(experiment)
        hashes = {v: experiments.digest(experiments.settings(settings, v, "offline")) for v in VARIANTS}
        startup = "restricted" if experiment == "meter" else "trusted-fixture"
        for row in rows:
            side = settings[row["variant"]]
            if (row["model"] != settings["model"] or row["effort"] != settings["effort"] or row["source"] != "offline"
                    or row["startup"] != startup or row["configurationHash"] != hashes[row["variant"]]
                    or row["harnessPreset"] != side.get("harness", {}).get("preset", "standard")
                    or row["promptVariant"] != side["promptVariant"]
                    or row["modelMeter"] is not side.get("context", {}).get("modelMeter", False)):
                raise ValueError("wrong experiment settings")
    pairs, detail = [], []
    for (task, repetition), group in sorted(groups.items()):
        left, right = (group[v] for v in VARIANTS)
        if not left or not right:
            status = "unmatched"
        elif len(left) != 1 or len(right) != 1:
            status = "duplicate"
        elif differences := [k for k in MATCH if left[0][k] != right[0][k]]:
            status = "mismatch: " + ", ".join(differences)
        elif any(r["verdict"] not in GRADED for r in left + right):
            status = "not graded"
        elif experiment and any(not left[0].get(k) or left[0][k] != right[0].get(k)
                                for k in ("binaryRevision", "controlHash")):
            status = "mismatch: experiment controls"
        else:
            status = "paired"
            pairs.append((left[0], right[0]))
        outcomes = [", ".join(r["verdict"] for r in side) or "—" for side in (left, right)]
        detail.append(f"| {task} | {repetition} | {outcomes[0]} | {outcomes[1]} | {status} |")

    lines = ["# Outcome comparison", ""]
    if any(r["source"] == "offline" for r in rows):
        lines += ["Scripted offline trials check the evaluator. Model quality: **not evaluated**.", ""]
    if experiment:
        lines += [f"Experiment `{experiment}` · `{settings['model']}` · {settings['effort']} effort.", "",
                  "| Variant | Prompt | Harness | Model meter |", "|---|---|---|---|"]
        for variant in VARIANTS:
            side = settings[variant]
            preset = side.get("harness", {}).get("preset", "standard")
            meter = "on" if side.get("context", {}).get("modelMeter") else "off"
            lines.append(f"| {variant} | {side['promptVariant']} | {preset} | {meter} |")
        if experiment == "archive":
            lines += ["", "Archive: **off → on**. Baseline keeps the ledger; candidate retrieves two pages.", "",
                      "Measured request bytes include the extra calls. The checkpoint is the schema answer request "
                      "(candidate: first request after replacing the ledger). Checkpoint cost is for the entire "
                      "request, not a separate charge for rebuilding a cache. Token and cache counters are scripted.", ""]
        else:
            lines += ["", "Request bytes are measured. Token and cache counters are scripted; cost is unknown.", ""]
    lines += [f"Graded pairs: {len(pairs)} of {len(groups)} task/repetition slots.", "",
              "| Variant | Trials | Pass | Fail | Canceled | Evaluator error | Paired pass rate |",
              "|---|---:|---:|---:|---:|---:|---:|"]
    for i, variant in enumerate(VARIANTS):
        counts = Counter(r["verdict"] for r in rows if r["variant"] == variant)
        passed = sum(pair[i]["verdict"] == "pass" for pair in pairs)
        rate = f"{passed}/{len(pairs)} ({passed / len(pairs):.1%})" if pairs else "unknown"
        values = " | ".join(str(counts[v]) for v in VERDICTS)
        lines.append(f"| {variant} | {sum(counts.values())} | {values} | {rate} |")
    lines += ["", "| Median | Pairs with both known | Baseline | Candidate |", "|---|---:|---:|---:|"]
    extra = ("toolCount", "requestBytes", "prefixReuses", "meterAppearances") if experiment else ()
    if experiment == "archive":
        extra = ("toolCount", "requestBytes", "beforeArchiveBytes", "checkpointBytes", "finalRequestBytes",
                 "archiveFailures", "recallAttempts", "recallFailures", "prefixReuses", "prefixBreaks",
                 "checkpointCachedInputTokens", "checkpointFreshInputTokens", "checkpointCacheWriteTokens",
                 "checkpointCostUsd")
    for field in METRICS + extra:
        samples = [[metric(row, field) for row in pair] for pair in pairs]
        samples = [sample for sample in samples if all(map(known, sample))]
        values = [f"{median(side):.9g}" for side in zip(*samples)] if samples else ["unknown", "unknown"]
        lines.append(f"| {field} | {len(samples)} | {values[0]} | {values[1]} |")
    lines += ["", "| Task | Repetition | Baseline | Candidate | Status |", "|---|---:|---|---|---|", *detail]
    return "\n".join(lines) + "\n", bool(pairs) and len(pairs) == len(groups)
