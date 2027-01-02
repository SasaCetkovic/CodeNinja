# Branch a conversation

Run `/fork` at the prompt to list turns in the current session, showing each turn's number, completion state, and a one-line preview. Enter a turn number to branch after that reply, or press Enter without a number (or send EOF) to cancel. Listing turns doesn't create a session or send a request.

If you know the number, run `/fork 3` directly. In a five-turn session, that saves turns 1–3 under a new session ID, switches to it, and prints both the new ID and `/resume <original-id>`. Your next prompt goes only to the branch, leaving the original session untouched. Reopen either session with `/resume <id>` or `codeninja --resume <id>` in the same project and trust context.

**Files are shared.** If turn 5 changed a file, both sessions see that change. Forking doesn't switch Git branches, change the Git index, run tools, invoke hooks, or ask the model for a summary. Both `/fork` and `/fork 3` wait for active child wake runs before branching, including runs started while you picked the turn. In a trusted Git project, `/diff` on the branch uses the resulting workspace as its baseline. A missing baseline won't block branching. Restricted sessions keep their restricted store, tool policy, and lack of a Git baseline.

| If you want… | Use |
| --- | --- |
| The full conversation up to a reply, without later messages | `/fork [turn]` |
| A shorter, fresh context with a written handoff | `/handoff` in a trusted project |
| Separate files and a Git checkout | `codeninja -w <name>` |

## Which replies are available?

A turn starts with a prompt you submit, including a skill or goal. Tool calls and results, steering instructions, Stop-hook and goal continuations, and default plan approval stay grouped with that prompt. A custom plan instruction entered as a new prompt counts separately. Chat wakes and handoff helper requests aren't selectable turns, though they stay in the context if they precede the selected prompt.

Only finished replies are selectable. A tool round alone doesn't count, even if it includes text, and neither do unanswered prompts, interrupted continuations, in-flight turns, ambiguous boundaries, or turns with unmatched tool results. If a steer releases main from a parallel delegation wait, an interim reply with outstanding child receipts isn't a branch point. The collected answers and final reply belong to the same turn. Resuming after an interruption preserves the existing transcript but never restarts those children. In older session files, `/fork` can still pick a first plain prompt with a clear end, but stops numbering at later unmarked user messages rather than guessing where the previous turn ended. `/fork` doesn't repair damaged transcripts; see [session recovery](session-recovery.md).

## What the branch keeps

- Saved messages and completed tool results through the chosen reply. Your active profile and mode apply, not the ones from that turn. Model, protocol, and provider reasoning compatibility checks match resume, and a compatible profile can still use the saved reasoning later.
- The current project and session restrictions. **No additional directory is activated** on the branch; use `/add-dir` again if needed. Any additional directory added before the cut still requires separate trust when branching and resuming, even if you removed it later, because its instructions may remain in the transcript.

The branch starts fresh usage tracking and doesn't inherit a running goal, pending inputs, child processes, chat wakeups, or [archive selections](context-archive.md). If branching fails because of a stale selection, missing trust, a write error, or a provider error, you stay in the original session and no branch is created.
