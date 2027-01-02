#!/usr/bin/env python3
"""Installed as claude or agy in a test HOME. Echo two interactive turns through CodeNinja's real hooks."""
import json
import os
from pathlib import Path
import shlex
import subprocess
import sys
import tty
import uuid


def option(name):
    return sys.argv[sys.argv.index(name) + 1]


def hook(handler, **payload):
    subprocess.run(shlex.split(handler["command"]), input=json.dumps(payload), text=True,
                   stdout=subprocess.PIPE, check=True, timeout=15)


def read_prompt():
    # A multiline paste is one prompt. Only Enter *after* the closing marker submits it.
    start, end = b"\x1b[200~", b"\x1b[201~\r"
    data = bytearray()
    while b"\r" not in data:
        chunk = os.read(0, 4096)
        if not chunk:
            raise EOFError("pane closed before Enter")
        data.extend(chunk)
    if not data.startswith(start) or not data.endswith(end) or data.count(b"\x1b") != 2 or data.count(b"\r") != 1:
        raise ValueError("expected one bracketed paste followed by one Enter")
    return data[len(start):-len(end)].decode("utf-8")


def claude():
    hooks = json.loads(option("--settings"))["hooks"]

    def send(event, **fields):
        hook(hooks[event][0]["hooks"][0], hook_event_name=event, session_id=option("--session-id"), **fields)

    send("SessionStart", source="startup")
    for turn in ("task", "wake"):
        prompt = read_prompt()
        send("UserPromptSubmit", prompt=prompt)
        if prompt == "wait for cancellation":
            # Never report OSC 7501. Record the actual key, not the Core RPC name.
            (Path.home() / "submitted").touch()
            (Path.home() / "cancel-key").write_bytes(os.read(0, 1))
            return
        send("Stop", stop_hook_active=False, last_assistant_message=f"claude {turn}: {prompt}")


def agy():
    settings = Path(option("--add-dir")) / ".agents" / "hooks.json"
    hooks, = json.loads(settings.read_text(encoding="utf-8")).values()
    conversation = str(uuid.uuid4())
    transcript = Path.home() / conversation / ".system_generated" / "logs" / "transcript.jsonl"
    transcript.parent.mkdir(parents=True)

    def send(event, **fields):
        hook(hooks[event][0], hookEventName=event, conversationId=conversation, rootConversationId=conversation, **fields)

    for step, turn in enumerate(("task", "wake")):
        prompt = option("-i") if step == 0 else read_prompt()
        send("PreInvocation", lastUserInput=prompt, invocationNum=0, initialNumSteps=step)
        with transcript.open("a", encoding="utf-8") as log:
            print(json.dumps({"type": "PLANNER_RESPONSE", "source": "MODEL", "status": "DONE",
                              "step_index": step, "content": f"agy {turn}: {prompt}"}), file=log)
        send("Stop", terminationReason="NO_TOOL_CALL", transcriptPath=str(transcript))
        print("\r? for shortcuts", flush=True)  # Agy only accepts a wake at its idle prompt.


if __name__ == "__main__":
    tty.setraw(0)  # Fails on print-mode pipes; suppress echo and preserve the actual input bytes.
    print("\x1b[?2004h", end="", flush=True)
    runner = Path(sys.argv[0]).name
    {"claude": claude, "agy": agy}[runner]()
    print(f"\r{runner} ready", flush=True)
    # Remain in the pane until CodeNinja closes it, gracefully for Claude and directly for Agy.
    while os.read(0, 1) not in (b"", b"\r"):
        pass
