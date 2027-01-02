# Inspect and rewind a turn

| At the prompt | Effect |
| --- | --- |
| `/diff` | Git diff from the start of the session to the current workspace, including edits made between prompts. |
| `/diff last` or `/diff 3` | Show only that turn's recorded changes. Later edits can appear as **conflicts**, not part of its patch. Read-only. |
| `/undo` | Preview the latest turn and pick what to rewind. Never skips an incomplete last turn. |
| `/rewind` or `/rewind 3` | Pick a turn (or name one) and preview **all** turns from there through the latest. For example, in a five-turn session, `3` undoes 3–5 and keeps replies 1–2. |
| `/fork 3` | Keep replies 1–3 and share the current files, with no file restore. See [branching](branching.md). |

**Press Enter to cancel.** At the final prompt, type one full word:

- `files`: restore eligible files and stay in the current conversation. The model's history still describes the old state, so tell it what you reverted before continuing.
- `conversation`: branch **before** the selected prompt without restoring files. Turn 1 starts an empty conversation. Works without Git, without checkpoints, and under restricted startup.
- `both`: restore files first, then branch with a fresh `/diff` baseline. If branching fails, file changes roll back.

EOF, `cancel`, abbreviations, and other answers do nothing. An unavailable file choice never falls back to a conversation-only rewind.

The original stays resumable by ID, both sessions share the working directory, and branches don't inherit past file checkpoints. No choice replays prompts, hooks, or tools, or sends the preview to a provider. Standard [turn boundaries](branching.md#which-replies-are-available) apply (tool calls, steering, Stop and goal continuations, default plan acceptance, and separate custom plan prompts). A continuation that switches sessions isn't a complete file checkpoint.

## What can be restored?

Checkpoints record **what changed during a turn, not who changed it**. In a trusted Git worktree, interactive, one-shot and ACP turns snapshot the primary workspace before your prompt and after the reply finishes. ACP clients can create checkpoints but cannot issue rewind commands; close the adapter and resume the session in the CLI to use them. A failed capture doesn't stop the prompt. Previews compare those saved snapshots rather than the Git index, showing additions, edits, deletions, exclusions, and conflicts (renames appear as a delete and an add; binaries and large patches get summaries). Untracked files, pre-existing dirty edits, line endings, and ordinary Unix permission bits (including execute) are covered. The Git index, refs, checkout, and worktree registration are never modified.

CodeNinja waits for active child wake runs before finishing the checkpoint and defers new ones while taking snapshots or restoring files. If a steer lets main respond while delegated agents are still working, the interim response doesn't finish a checkpoint: the children's edits remain part of the original turn. Cancellation or failure stops and joins the workers, but doesn't roll back their edits or make an incomplete turn restorable. While you consider plan and overflow offers, no project lock is held. Default plan approval tries to reacquire the lock and extend the same turn; if that fails, execution can continue without file coverage. A custom answer starts a new turn.

Automatic restore is narrower than preview:

- Requires **edit** mode, with current trust, tool availability, and write scopes permitting it. Ask and plan sessions can inspect changes and rewind the conversation only. Restricted sessions run no passive Git operations.
- Only files with a continuous chain of **successful built-in `Write`, `Edit`, or `Delete` operations** (including local child tools) qualify. A verified identical rewrite keeps the chain intact without adding a patch. An actual removal requires `Delete`; a file created and removed within the range still needs write permission and integrity checks, but not `Delete`. Shell commands, integrations, hooks, external runners, and concurrent manual edits don't. Any ambiguous change blocks file restore for the entire range so you can review it manually. A clean preview doesn't mean there were no side effects.
- Ignore rules apply even to tracked files. Checkpoints read only `.gitignore` and the common `info/exclude` (not user or repo Git config, custom `core.excludesFile`, clean filters, text conversions, or diff drivers), so results can differ from `git status`. See [passive Git inspection](security.md#passive-git-inspection).
- Exclusions cover metadata, `.codeninja/chats` (even when unignored), nested repos, ignored files, symlinks, reparse points, hard-linked or special files, unsafe names, files over 8 MiB, and sensitive paths. On Windows, Hidden and NotContentIndexed are preserved. Read-only, compressed, encrypted and other unsupported files are excluded. Excluded directories may be listed once. Previews show excluded paths without saving their contents. Sensitive patterns include `.env*` (including templates), key and credential names, `.ssh`, `.aws`, `.gnupg`, `.mcp.json`, local CodeNinja/Claude settings, and `search.sensitiveFiles` (set before starting). Checkpoints match custom patterns case-insensitively against both original and Unicode NFC spellings. On macOS they also check full Unicode case folds, so a `STRASSE.*` pattern excludes `Straße.txt`. This can exclude extra files on case-sensitive volumes. Matching names alone never establishes file ownership. **This is a filename filter, not secret detection.** It applies only to turn checkpoints, not transcripts, model tool access, or the bare `/diff` baseline.
- Limits per tree: 100,000 entries, 128 MiB of eligible files, and 128 path components; metadata over 64 MiB per checkpoint is refused. Unsupported file metadata, unsafe ignore sources, ambiguous boundaries, in-flight work, interrupted checkpoints, or missing checkpoint data block restore. Legacy sessions only checkpoint new, identifiable turns.

Before writing, CodeNinja re-verifies the workspace, permissions and target files. Under the project lock, it checks files one at a time, closes each handle before replacement, and rechecks identity and bytes immediately before each change or rollback. Unrelated later edits stay put, and new files are removed only if they still match. Restore blocks if another restore, an active lock, or an unresolved journal is present, or if any target changed (even rewriting identical bytes can change file identity), became ignored, or has a checkpoint gap. Parent directories must stay intact and unlinked. Even replacing a deleted file's parent with an empty directory of the same name blocks restore. Rewind doesn't restore directory structure, timestamps, ACLs, ownership, extended attributes, or hard-link relationships, and can leave newly created empty directories behind.

File restore waits briefly for active native `Edit`, `Write` and `Delete` calls in the same CodeNinja process, then reports a busy workspace if they haven't stopped. It excludes new native mutations while applying the restore and invalidates their saved read baselines. This doesn't stop a shell command, a [live Verify](verification.md) run, or an external writer.

**Stop other writers first.** Unix locks are advisory. Like the rest of the [local security model](security.md#migration-and-limits), these checks assume a stable filesystem and private, trusted state, not OS isolation or an atomic multi-file transaction. A process ignoring locks or writing concurrently can still interfere. External services, commands outside the workspace, additional directories, and unrecorded side effects can't be undone.

## Storage, recovery and cleanup

Checkpoints live beside `<id>.jsonl` under `$XDG_STATE_HOME/codeninja/sessions/<project-key>/` (default `~/.local/state`) inside `<id>.undo/`. They are unencrypted and owner-only on Unix, so keep them private and outside your checkout. A linked external state directory is pinned to its physical path. Links through the checkout, a linked checkpoint folder, or redirecting state during the session can disable checkpoints. The project-level `undo.lock` coordinates active operations. Its presence alone doesn't mean one is running.

Before changing files, CodeNinja writes `undo-recovery.json` in that folder. On a write failure, it tries to roll back in reverse order without overwriting intervening edits, and reports any unresolved paths and the journal location. An interruption can also leave a journal behind. **There is no automatic replay on restart.**

1. Stop other writers and close CodeNinja sessions in the project. Keep the journal, the referenced `<Session>.undo/` directory, and a separate backup of the workspace.
2. Check `Identity` against your checkout and review every `Targets[].Path` under that root, rejecting links and unexpected paths. `After` is the state **just before the attempted restore**, `Before` is the target historical state, and `null` means absent. For non-null entries, verify the SHA-256 of `<Session>.undo/<Hash>.blob`, check `Mode` (decimal Unix permission bits, or the sum of Windows flags Hidden = 2 and NotContentIndexed = 8192; zero means neither flag), and compare with the live file, keeping unrelated edits. To recover the pre-restore state, restore only confirmed `After` files manually. Never blindly delete a file because the journal says it's absent.
3. Once reconciled, move `undo-recovery.json` to private backup storage outside the session folder. Until then, further file restores stay blocked. A crash can also leave an `.undo.<random>.tmp` file beside a target. Inspect it before deleting it.

Checkpoints don't expire, and objects aren't shared across sessions. To free space after recovery, close sessions and remove only the relevant unlinked `<id>.undo/` directory. Don't delete individual blobs, the shared baseline store, `undo.lock` while in use, or an unresolved journal. Deleting `<id>.undo/` disables file previews and restores, but the conversation stays resumable. Use `--restricted` to opt out of passive snapshots and other trusted integrations.

## Verification

`dotnet test CodeNinja.slnx -warnaserror --filter 'FullyQualifiedName~ReplUndoTests|FullyQualifiedName~ReplDiffTests|FullyQualifiedName~ReplBranchTests|FullyQualifiedName~WorkingTreeSnapshotsTests'` uses isolated temporary repos, local fixtures, and scripted responses, including injected capture, write, rollback, and branch failures.
