# Recover a damaged session

If `--resume` reports session corruption, run this from the same project or worktree:

```text
codeninja session recover <id> [--restricted | --trust-project]
```

Use the full root session ID, not a path or child ID. Close any process using the session before previewing recovery or running `--resume`. Normal `--resume` repairs an interrupted write at the end of the file in place; `session recover` always opens the source **read-only** and never replaces it.

1. Check the preview: the last complete exchange, how many conversation units can be kept, and the line and byte range to omit. It may include private assistant text, but not reasoning or tool result bodies.
2. Type `yes` in the terminal to create the copy. Enter, EOF, any other answer, or redirected I/O will not confirm, and there is no unattended overwrite option.
3. Check the workspace before running the printed `codeninja … --resume <new-id>` command. Actions in the omitted part may already have run, and recovery does not undo changes or rerun commands.

To resume the latest session, omit the ID after `--resume`. Passing an empty or whitespace-only ID instead makes CodeNinja exit `2`.

Resume hints include `--restricted` for restricted history, even if the project has a saved trust grant. One-time grants appear in a separate reminder, not in the command. If you still trust the checkout and haven't saved a grant, add `--trust-project` again (or answer `once` at the interactive prompt). When resuming with `-w`, the target also needs its own grant or `--trust-worktree`.

[ACP `session/load`](acp.md) never repairs a torn tail. It validates the full session (root ID, workspace, and call/result pairs) before showing any history.

## What survives

Recovery stops at the first unreadable record and never scans past the damage. You need a valid session header with a nonblank profile name, at least one user message, and a complete assistant exchange. Tool rounds count only if each call has exactly one matching result with a recorded payload; a broken round is dropped starting at its assistant message, even if some results survived. An empty prompt or a second final reply without a prompt also ends recovery there. An intact user message before a dropped round stays in history without being queued to run.

The copy keeps validated messages, prompt metadata, and the last valid profile name. Normal resume applies reasoning compatibility rules; use `--profile` on **resume** if the old profile is unavailable. The new session starts in ask mode with no active goals, child sessions, extra directory access, pending actions, or inherited diff baseline. Usage starts at zero for the new session. Costs from the original session are not copied.

Recovery uses the project's saved trust decision, with no fallback between stores. Without a grant, it checks **only** restricted storage; `--restricted` forces it even for trusted projects, and `--trust-project` uses trusted storage once without saving a grant. Put these flags **after** `session recover`. Previously added directories may have left instructions in the transcript, so each still needs separate trust on future resumes even if removed later. The copy keeps that requirement, not the directory permissions.

Recovery runs without project config, models, hooks, MCP servers, Git commands, or provider JSONL events. It writes the copy under a fresh ID without overwriting existing sessions, and leaves no partial session if you cancel or if reading, validation, or writing fails.

| Exit | Meaning |
| --- | --- |
| `0` | New session created. |
| `1` | Canceled or no interactive confirmation. |
| `2` | Invalid arguments, intact or unusable source, session in use, missing trust, or storage failure. |

## Resume after moving a project

If you renamed or moved the folder, run this **once from the new project or worktree**:

```text
codeninja --resume <old-id> --moved-from /absolute/old/project
```

Use the full root session ID and the original physical project root, including its old spelling and case. The directory need not exist. Use the same user state directory (`$XDG_STATE_HOME`, normally `~/.local/state`) as before. Don't pass `--worktree`; start inside the moved checkout. Ordinary `--resume`, `/resume`, and editor discovery never search other projects.

This opens a **copy under a fresh ID**. Use `codeninja --resume <new-id>` here next time; repeating `--moved-from` makes another independent copy of the old history. For one-shot runs the new ID is on stderr. The original transcript and sidecars stay where they were. Close any process using the old session first. A busy, linked, damaged, incomplete or mismatched source is refused, not repaired. The copy appears in session listings only after validation, including the new workspace's mode and profile checks and provider setup.

- Choose the **same trust level** as before. The new project's own [trust decision](security.md#opening-a-project) selects both stores. Use `--restricted` for restricted history, or `--trust-project` for a one-time trusted run after reviewing the new location. Repeat any needed flag on later resumes. No trust grant is copied or revoked.
- The copy keeps validated messages, completed tool results, interruptions and the last profile, including sessions saved before this option existed. Use `--profile` if necessary. It starts in ask mode unless you pass `--mode`. Saved additional directories still require separate trust, even if later removed. None becomes active unless you add it again.
- Goals, usage, child sessions, chat state, archives, undo data and the old Git baseline don't follow the conversation. No files are moved or restored. Paths inside historical messages and tool output remain as recorded. Check them before asking the model to continue.

Only use this option if the conversation belongs in the new location: CodeNinja checks the source ID and saved root, not whether the new checkout contains the same files. The new project's normal resume behavior applies, including its provider, tools and hooks.
