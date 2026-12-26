# Recover a damaged session

If `--resume` reports corruption inside a session, run this from the same project or worktree:

```text
codeninja session recover <id> [--restricted | --trust-project]
```

Use the full root session ID, not a path or a child ID. Close any process using that session first. Ordinary `--resume` still repairs an interrupted write at the end of the file in place. `session recover` opens the source **read-only**, including for a torn tail. It never replaces it.

1. Review the last complete exchange, how many conversation units can be kept and the range of lines and bytes that would be omitted. The preview may include private assistant text. It does not show reasoning or tool result bodies.
2. Type `yes` in the terminal to create the copy. Enter, EOF, a different answer or redirected input/output cannot confirm. There is no unattended overwrite option.
3. Run the printed `codeninja … --resume <new-id>` command when ready. Check the workspace first: actions in the omitted part may already have run. Recovery does not undo changes or rerun commands.

[ACP `session/load`](acp.md) never repairs a tail. It validates the complete session, including the root ID, workspace and call/result pairs, under the exclusive lock before showing any history. Close the writer before previewing recovery or using ordinary `--resume`.

## What survives

The reader stops at the first unreadable record. It never searches for plausible records after the damage. At least one user message and a complete assistant exchange are required. A complete tool round counts: each call must have exactly one matching result with a recorded payload. A broken round is omitted starting at its assistant message, even if some results are intact. An empty prompt or a second final reply without a prompt also ends the recoverable prefix. An intact user message before that round stays in history, not in an execution queue. The original still contains the omitted bytes.

The new root contains the validated messages, prompt metadata, last valid profile name and prefix hashes. Normal resume applies reasoning compatibility rules; use `--profile` on **resume** if the old profile is unavailable. The copy starts in ask mode with no active goals, children, extra directory access, pending actions or inherited diff baseline. It has no copied usage sidecar. Missing historical costs are unknown, not zero.

Recovery uses the project's saved trust decision. With no grant it looks **only** in restricted storage. `--restricted` forces that store even for trusted projects. `--trust-project` selects trusted storage once, without saving a grant. Put these flags **after** `session recover`. There is no fallback between stores. Previously added directories can have instructions embedded in the transcript. Each must still have separate trust, even if removed later. The copy keeps that requirement on future resumes, not the directory permissions.

Recovery starts no model, project configuration, hooks, MCP servers or Git commands. It stages a private file beside the destination, flushes and revalidates the complete copy, then publishes under a fresh ID without overwriting an existing file. Cancellation before publication or a read, validation or write failure leaves no partial session. No provider JSONL events are generated.

| Exit | Meaning |
| --- | --- |
| `0` | New session published. |
| `1` | Canceled or no interactive confirmation. |
| `2` | Invalid arguments, intact or unusable source, session in use, missing trust, or storage failure. |
