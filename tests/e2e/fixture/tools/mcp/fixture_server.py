#!/usr/bin/env python3
"""Stdio MCP test server for the TextStats fixture (newline-delimited JSON-RPC 2.0, stdlib only).

Tools:
  get_issue {id}               read-only: returns an issue from issues.json
  log_work  {issue, summary}   not read-only: records a work-log entry for an issue (kept in memory)
An unknown issue id yields a tool result with isError: true.
"""
import json
import os
import sys

PROTOCOL_VERSION = "2025-11-25"
HERE = os.path.dirname(os.path.abspath(__file__))

with open(os.path.join(HERE, "issues.json"), encoding="utf-8") as f:
    ISSUES = json.load(f)

WORK_LOG = []

TOOLS = [
    {
        "name": "get_issue",
        "description": "Get a TextStats issue (title, status, description) by its id, e.g. TS-1.",
        "inputSchema": {
            "type": "object",
            "properties": {"id": {"type": "string", "description": "Issue id, e.g. TS-1"}},
            "required": ["id"],
        },
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "log_work",
        "description": "Record a short work-log entry against a TextStats issue after working on it.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "issue": {"type": "string", "description": "Issue id, e.g. TS-1"},
                "summary": {"type": "string", "description": "One-sentence summary of the work done"},
            },
            "required": ["issue", "summary"],
        },
        "annotations": {"readOnlyHint": False},
    },
]


def send(message):
    sys.stdout.write(json.dumps(dict(jsonrpc="2.0", **message)) + "\n")
    sys.stdout.flush()


def text_result(text, is_error=False):
    result = {"content": [{"type": "text", "text": text}]}
    if is_error:
        result["isError"] = True
    return result


def call_tool(name, arguments):
    arguments = arguments or {}
    if name == "get_issue":
        issue_id = str(arguments.get("id", ""))
        issue = ISSUES.get(issue_id)
        if issue is None:
            return text_result(f"Unknown issue id '{issue_id}'. Known ids: {', '.join(sorted(ISSUES))}.", True)
        return text_result(json.dumps(dict(id=issue_id, **issue), indent=2))
    if name == "log_work":
        issue_id = str(arguments.get("issue", ""))
        summary = str(arguments.get("summary", "")).strip()
        if issue_id not in ISSUES:
            return text_result(f"Unknown issue id '{issue_id}'. Known ids: {', '.join(sorted(ISSUES))}.", True)
        if not summary:
            return text_result("summary must not be empty.", True)
        WORK_LOG.append(dict(issue=issue_id, summary=summary))
        return text_result(f"Logged work entry #{len(WORK_LOG)} on {issue_id}: {summary}")
    return None


def handle(message):
    method = message.get("method")
    if method is None or "id" not in message:
        return  # responses and notifications (e.g. notifications/initialized) need no answer
    rid = message["id"]
    params = message.get("params") or {}
    if method == "initialize":
        send(dict(id=rid, result=dict(
            protocolVersion=PROTOCOL_VERSION,
            capabilities=dict(tools=dict(listChanged=False)),
            serverInfo=dict(name="fixture", version="1.0.0"))))
    elif method == "tools/list":
        send(dict(id=rid, result=dict(tools=TOOLS)))
    elif method == "tools/call":
        result = call_tool(params.get("name"), params.get("arguments"))
        if result is None:
            send(dict(id=rid, error=dict(code=-32602, message=f"Unknown tool: {params.get('name')}")))
        else:
            send(dict(id=rid, result=result))
    elif method == "ping":
        send(dict(id=rid, result={}))
    else:
        send(dict(id=rid, error=dict(code=-32601, message=f"Method not found: {method}")))


def main():
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            message = json.loads(line)
        except json.JSONDecodeError:
            send(dict(id=None, error=dict(code=-32700, message="Parse error")))
            continue
        if isinstance(message, list):
            for item in message:
                handle(item)
        else:
            handle(message)


if __name__ == "__main__":
    main()
