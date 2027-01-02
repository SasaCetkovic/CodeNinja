"""Fixed offline comparisons. No user-supplied settings, endpoints or fixture paths."""
import hashlib
import json
from pathlib import Path
import re
import stat
import sys

import checks

NAMES = ("harness", "glm-standard", "glm-lean", "kimi-standard", "kimi-lean", "meter", "archive")
MARKERS = {"glm": "never drift into Chinese on your own.", "kimi": "never inside reasoning or text.",
           "descriptive": "A reply without tool calls ends the turn."}
DEFAULT_SHELL = {"darwin": "Zsh", "win32": "PowerShell"}.get(sys.platform, "Bash")
LEAN = {DEFAULT_SHELL, "Read", "Grep", "Edit", "Write"}
# Exact bytes from the standard root harness; review changes before updating this allowance.
ROOT_REVIEW_WORKFLOW = '''<cn-context kind="review-workflow">
Before wrapping substantive delegated, implementation or review work, check ChatRead {"issues":"open"}. Check existing issues to avoid duplicate reports.
Use ChatPost issue_action=open: Open each actionable defect, blocker or missing check that needs a decision once. Include location/evidence, impact and next action. Use the existing issue ID when known. Don't open issues for progress, speculation, declined suggestions or a clean review.
Assign, reassign/unassign or close with an explicit disposition; leave gaps that still need action open. At meaningful checkpoints or task completion, post one integration (passed, failed, partial or not_run) with checks, results and gaps. Don't claim unrun checks or report on greetings/read-only Q&A. Integration never closes an issue.
Use file_action for advisory claims. Claim/release contested paths for edit coordination only; transfer explicitly. Claims do not grant permission and aren't needed for read-only work or every write.
If a post is refused or unavailable, include the evidence and reporting gap in your concise final answer. Mention only someone who needs to act.
</cn-context>
'''
MODE_BLOCK = re.compile(r'^(<cn-context kind="mode">(?:ask|edit):).*?</cn-context>\n')
# Names and contents of the reviewed inventory-v1 copy. Do not refresh without reviewing the new fixture.
FIXTURE_HASH = "c00d0ec7ca54bfd0699d6ff9b7f2d90545bbc310ae39efb173c19baea5ee563b"


def pair(name):
    if name not in NAMES:
        raise ValueError("unknown experiment")
    kimi = name.startswith("kimi-")
    prompt = "kimi" if kimi else "glm"
    preset = "lean" if name.endswith("-lean") else "standard"
    # Mirror the shipped GLM 5.4 and Kimi K3.1 Pro profile controls, not their providers.
    profile = {"editFormat": "searchReplace", "loopLimit": 3, "extras": {"preserve_thinking": True},
               "sampling": {"temperature": 1, **({"topP": 0.95} if kimi else {})},
               "contextWindow": 1048576 if kimi else 1000000}

    def options(candidate):
        if name in ("meter", "archive"):
            setting = "modelMeter" if name == "meter" else "archive"
            return {"promptVariant": prompt, "context": {setting: candidate}}
        return {"promptVariant": "descriptive" if candidate or name == "harness" else prompt,
                "harness": {"preset": "lean" if candidate and name == "harness" else preset}}

    return {"model": "kimi-k3.1-pro" if kimi else "glm-5.4", "effort": "high", "profile": profile,
            "baseline": options(False), "candidate": options(True)}


def settings(pair, variant, endpoint):
    options = pair[variant]
    return {
        "defaultProfile": "eval",
        "providers": {"eval": {"endpoint": endpoint, "apiKey": "unused"}},
        "profiles": [{**pair.get("profile", {}), "name": "eval", "type": "main", "provider": "eval", "model": pair["model"],
                      "effort": pair["effort"], "promptVariant": options.get("promptVariant", "default")}],
        **{key: options[key] for key in ("context", "harness") if key in options},
    }


def digest(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, separators=(",", ":")).encode()).hexdigest()


def review_fixture(repo, *, ledger=False):
    snapshot = checks.snapshot(repo)
    if any(not stat.S_ISREG(mode) for k, (mode, _) in snapshot.items() if k != "."):
        raise ValueError("unreviewed fixture")
    if ledger:
        expected = "ad768e258eff3853a4b9f0491a47afdf53e6a4426af336424e32afd0cdd8a175"
        if snapshot.pop("ledger.sql", (0, None))[1] != expected:
            raise ValueError("unreviewed fixture")
    if digest({k: content for k, (_, content) in snapshot.items()}) != FIXTURE_HASH:
        raise ValueError("unreviewed fixture")


def review_script(script, repo, *, ledger=False):
    # Never trust a free-form provider, raw SSE chunks, delegated actions or shell responses.
    for step in script:
        if set(step) - {"content", "tool_calls", "usage"}:
            raise ValueError("unreviewed response")
        for call in step.get("tool_calls", []):
            if ledger and call["name"] == "Context":
                if call["arguments"]["operation"] not in ("list", "archive", "recall"):
                    raise ValueError("unreviewed operation")
                continue
            allowed = ("Read",) if ledger else ("Read", "Edit", "Write")
            path = Path(call["arguments"]["file_path"])
            if call["name"] not in allowed or path.parent != repo or path.suffix != ".sql":
                raise ValueError("unreviewed tool call")


def is_meter(message):
    return message["role"] == "user" and message["content"].startswith("<runtime-usage ")


# The fixed meter script always supplies input and cache counters, a configured window and no pricing.
METER_BLOCK = re.compile(r'<runtime-usage round="[1-9][0-9]*" last_input_tokens="[0-9]+" window_tokens="[0-9]+" '
                         r'cache_read_pct="[0-9]+(?:\.[0-9])?" estimated_api_usd="\?"/>')


def check_meter(messages, enabled):
    """Derive batch boundaries from the calls, not from groups of results split up by a misplaced meter."""
    results, expected, actual = {}, [], []
    for i, message in enumerate(messages):
        if message["role"] == "assistant" and (calls := message.get("tool_calls")):
            for offset, call in enumerate(calls, start=1):
                results[i + offset] = call["id"]
            if enabled:
                expected.append(i + len(calls) + 1)
        elif is_meter(message):
            block = message["content"]
            if len(block.encode()) > 256 or not METER_BLOCK.fullmatch(block):
                raise ValueError("meter contents or size")
            actual.append(i)
    if results != {i: m["tool_call_id"] for i, m in enumerate(messages) if m["role"] == "tool"} or actual != expected:
        raise ValueError("tool result or meter placement")
    return len(actual)


def normalize_paths(text, repo):
    # The prompt contains the literal path; fake tool arguments contain JSON inside JSON.
    for path in (str(repo), json.dumps(str(repo))[1:-1]):
        text = text.replace(json.dumps(path, ensure_ascii=False)[1:-1], "{fixture}")
    return text


def evidence(row, bodies, repo, first_prompt=None):
    """Keep a digest of paired controls, never the requests. Ignore only the intended variable."""
    name = row["experiment"]
    tools = bodies[0]["tools"]
    names = {t["function"]["name"] for t in tools}
    if name == "meter":
        valid = names == {"Read", "Edit", "Write", "Delete"}
    elif row["harnessPreset"] == "lean":
        valid = names == LEAN
    else:
        valid = LEAN | {"Delete", "Agent"} <= names
    if not valid or len(names) != len(tools):
        raise ValueError("unexpected tool set")

    controls, previous, blocks = [], [], 0
    for body in bodies:
        messages = body["messages"]
        # Check prefix stability *before* removing the variable, including resumed turns and old meters.
        if body["tools"] != tools or messages[:len(previous)] != previous or len(messages) <= len(previous):
            raise ValueError("rewritten prefix")
        previous = messages
        blocks += check_meter(messages, row["modelMeter"])
        system = messages[0]["content"]
        prompt, marker, suffix = system.partition(f"\n\nThe project root is `{repo}`")
        if messages[0]["role"] != "system" or not marker or MARKERS[row["promptVariant"]] not in prompt:
            raise ValueError("unexpected prompt")
        if name != "meter" and "Repository files:" not in suffix:
            raise ValueError("missing repository map")

        control = dict(body)
        history = [dict(m) for m in messages if not is_meter(m)]
        if name == "harness":
            # Tool descriptions, the file-tool enumeration and the mode hint can narrow together.
            # Keep the descriptive prompt, mode name, shared path rules, instructions and map.
            control.pop("tools")
            path_rule = re.sub(r'^\. [^;\n]+ absolute `file_path`;', '. absolute `file_path`;', suffix)
            history[0]["content"] = prompt + marker + path_rule
            first_user = next((message for message in history if message["role"] == "user"), None)
            mode = MODE_BLOCK.match(first_user["content"]) if first_user else None
            if row["harnessPreset"] == "standard" and not {"ChatPost", "ChatRead"} <= names:
                raise ValueError("unexpected tool set for review workflow")
            workflow = ROOT_REVIEW_WORKFLOW if row["harnessPreset"] == "standard" else ""
            if first_prompt is None or mode is None or first_user["content"][mode.end():] != workflow + first_prompt:
                raise ValueError("unexpected first task or review workflow")
            first_user["content"] = first_user["content"][:mode.end()] + first_prompt
            for message in history:
                if message["role"] == "user":
                    message["content"] = MODE_BLOCK.sub(r'\1</cn-context>\n', message["content"])
        elif name != "meter":
            history[0]["content"] = marker + suffix
        controls.append(dict(control, messages=history))
    if not any(m["role"] == "tool" for m in previous):
        raise ValueError("script did not exercise tools")
    normalized = normalize_paths(json.dumps(controls, ensure_ascii=False, separators=(",", ":")), repo)
    return {"controlHash": digest(normalized), "toolCount": len(names), "meterAppearances": blocks,
            "prefixReuses": len(bodies) - 1}
