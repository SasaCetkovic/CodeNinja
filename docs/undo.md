# Inspect and rewind a turn

| At the prompt | Effect |
| --- | --- |
| `/diff` | Existing Git diff from the start of this session to the current workspace, including edits made between prompts. |
| `/diff last` or `/diff 3` | Inspect only that turn's recorded interval. Later edits can appear as **conflicts**, not as part of its patch. No restore or confirmation. |
| `/undo` | Preview the latest turn, then choose what to rewind. Never skips an incomplete last turn. |
| `/rewind` or `/rewind 3` | Pick a turn or name one directly. Preview **all** intervals from that prompt through the latest one. For example, in a five-turn session, `3` means undo 3–5 and keep replies 1–2. |
| `/fork 3` | Keep replies 1–3 and share the current files, with no file restore. See [branching](branching.md). |

**Press Enter to cancel.** At the final question type one full word:

- `files` restores eligible files and leaves you in the original conversation. The model's history still describes the old state. Tell it what you reverted before asking it to continue.
- `conversation` branches **before** the selected prompt, without restoring any files. Turn 1 starts an empty conversation. This also works without Git, without checkpoints and under restricted startup.
- `both` restores the verified files first, then creates the conversation branch with a fresh `/diff` baseline. Failure to create or bind the branch triggers file rollback.
- EOF, `cancel`, abbreviations and other answers do nothing. An unavailable file choice never becomes a conversation-only rewind.

The original remains resumable by ID. Both sessions share the working directory. Branches don't inherit past file checkpoints. No choice replays a prompt, hook or tool, or sends the preview to a provider. The usual [turn boundaries](branching.md#which-replies-are-available) apply, including tool calls, steering, Stop and goal continuations, default plan acceptance and separate custom plan prompts. A continuation that switches sessions is not a complete file checkpoint.

## What can be restored?

A checkpoint records **an interval, not authorship**. In a trusted Git worktree, interactive and one-shot operator turns compare the primary workspace before submission and after the completed reply. A failed capture doesn't stop the prompt. Turn previews use saved raw bytes, not a reconstruction from the current Git index. They show additions, changes, deletions, exclusions and conflicts. A rename appears as removal and addition; binaries and large patches get summaries. Untracked files, pre-existing dirty edits, line endings and ordinary Unix permission bits (including execute) are covered. The index, Git refs, checkout and worktree registration are never restored or rewritten.

Automatic restore is narrower than preview:

- Use **edit** mode. Current trust, tool availability and write scopes must permit the operation. Ask and plan sessions can inspect changes and rewind conversation only. No passive Git operations in restricted sessions.
- Only paths with a continuous chain of **successful built-in `Write`, `Edit` or `Delete` operations** qualify. Checks surround the effective invocation after argument rewrites, not the model's proposed arguments. Local child tools can contribute. A shell, integration, hook, external runner or concurrent human edit has no such receipt. An ambiguous change blocks the file operation for the entire range; review it manually. A clean file preview doesn't mean there were no side effects.
- Ignore rules apply even to tracked files. The private Git view uses `.gitignore` and the common `info/exclude`, not user or repository Git configuration, custom `core.excludesFile`, clean filters, text conversions or diff drivers. The Git view can differ from `git status`. See [passive Git inspection](security.md#passive-git-inspection).
- Exclusions cover metadata, nested repositories, ignored files, symlinks, reparse points, hard-linked or special files, unsafe names, files over 8 MiB and sensitive paths. Excluded directories can be listed once rather than per child. Paths are shown; contents are not checkpointed. `search.sensitiveFiles` adds patterns. Additional exclusions include `.env*` (including templates), key and credential names, `.ssh`, `.aws`, `.gnupg`, `.mcp.json` and local CodeNinja/Claude settings. **This is a filename filter, not secret detection.** Configure sensitive patterns before starting. This policy applies to turn checkpoints; it doesn't redact the transcript, model tool access or the separate bare `/diff` baseline.
- Limits per tree: 100,000 entries, 128 MiB of eligible files and 128 path components; metadata over 64 MiB per interval is refused. Unsupported file metadata, unsafe ignore sources, ambiguous boundaries, in-flight work, interrupted checkpoints or missing private data prevent automatic restore. Legacy sessions can only have checkpoints for newly recorded, identifiable turns.

After confirmation CodeNinja rechecks the session, exact selected manifests, worktree identity, branch marker, path components, exclusions, permissions and every target's expected post-image. It checks all neighboring checkpoints for gaps touching a target, including gaps before a later turn's first change. New files are removed only if they still match. Unrelated later edits stay put. Even for a deleted file, the original parent directories must still be in place: replacing one with an empty directory of the same name blocks restore. CodeNinja checks the worktree and ignore rules again after staging the recovery journal. Another restore, an active checkpoint lock, a changed target, a newly ignored path, a linked or missing parent or an unresolved journal also blocks restore. Even a rewrite with identical bytes can have a different file identity. Rewind doesn't restore directory structure, timestamps, ACLs, ownership, extended attributes or hard-link relationships. It can leave newly created empty directories behind.

**Stop other writers first.** File locks on Unix are advisory. Like the rest of the [local security model](security.md#migration-and-limits), these checks assume a stable filesystem and private, trusted state. They aren't OS isolation or a multi-file atomic filesystem transaction. A process ignoring locks or racing individual filesystem operations can still interfere. External services, commands outside the workspace, additional directories and unrecorded side effects are outside undo.

## Storage, recovery and cleanup

Turn checkpoints live beside `<id>.jsonl` under `$XDG_STATE_HOME/codeninja/sessions/<project-key>/` (default state root `~/.local/state`). The private `<id>.undo/` directory contains checksummed `turn-<number>-<end>-<hash>.json` manifests and deduplicated `<sha256>.blob` files for changed bytes. Manifests include paths, file identities and a fingerprint of the corresponding saved transcript prefix. Publication is atomic; a loose object without a manifest is not a usable checkpoint. Directories and files are owner-only on Unix. Keep this unencrypted data private and outside the checkout. The project-level `undo.lock` coordinates active operations; the existence of the lock file alone does not mean it's busy.

Before mutation, CodeNinja publishes `undo-recovery.json` in the same project session folder. It identifies the source session and the exact objects and modes for all affected files. A write failure attempts rollback in reverse order, without overwriting an intervening edit. An incomplete rollback reports the unresolved paths and journal location. An interruption can also leave a journal. **There is no automatic replay on restart.**

1. Stop other writers and close CodeNinja sessions in the project. Preserve the journal, the referenced `<Session>.undo/` directory and a separate backup of the current workspace.
2. Verify the journal's `Identity` against the intended checkout. Review each `Targets[].Path` under that root, rejecting links and unexpected destinations. `After` is the state **just before the attempted restore**; `Before` is the desired historical state. A null image means absent. For a non-null image, verify the SHA-256 of `<Session>.undo/<Hash>.blob` and review `Mode` (decimal Unix permission bits). Compare with the live file. Keep any unrelated edits. To recover the pre-operation state, restore only confirmed `After` images manually; never blindly remove a file because a journal says it should be absent.
3. Once reconciled, move the journal to private backup storage outside the session folder. Until then further file restores are blocked. A crash can also leave a temporary sibling `.filename.<random>.tmp`; inspect it before removing it.

There is no automatic expiry. To reclaim space after recovery, with sessions closed, remove only the relevant unlinked `<id>.undo/` directory. Objects are not shared across sessions. Don't delete individual blobs, the shared baseline store, the lock during use or an unresolved journal. Removing the turn archive disables its file previews and restores but leaves the conversation resumable. `--restricted` opts out of passive snapshots and other trusted integrations.

## Verification

`dotnet test CodeNinja.slnx -warnaserror --filter 'FullyQualifiedName~ReplUndoTests|FullyQualifiedName~ReplDiffTests|FullyQualifiedName~ReplBranchTests|FullyQualifiedName~WorkingTreeSnapshotsTests'` uses isolated temporary repositories, local fixtures and scripted responses, including injected capture, write, rollback and branch failures.
