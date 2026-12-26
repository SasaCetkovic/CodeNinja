# Branch a conversation

Use `/fork` at the interactive prompt to list turns in the **current session**. It shows a number, completion state and one-line prompt preview. Type a positive number and press Enter to select it. Press Enter without a number, or send EOF, to cancel. Listing the turns does not create a session or send a request.

If you know the number, `/fork 3` confirms the choice directly. In a five-turn session this saves turns 1–3 under a fresh root ID, switches to that session, and prints both the new ID and the `/resume <original-id>` command. Your next prompt goes to the branch only. `/resume <id>` or `codeninja --resume <id>` in the same project and trust context can reopen either session.

**The files are shared.** If turn 5 changed a file, both sessions see that change. Forking doesn't switch Git branches, change the index, run a tool, invoke a hook, or ask the model for a summary. In a trusted Git project, `/diff` on the branch uses a new private baseline of the current workspace. A missing baseline doesn't prevent conversation branching. Restricted sessions keep their restricted store, tool policy and lack of a Git baseline.

| If you want… | Use |
| --- | --- |
| The full conversation up to a reply, without later messages | `/fork [turn]` |
| A shorter, fresh context with a written transfer of the work | `/handoff` in a trusted project |
| Separate files and a Git checkout | `codeninja -w <name>` |

## Which replies are available?

A turn starts with an operator prompt, including a submitted skill or goal. Tool calls and their results, steering instructions, Stop-hook and goal continuations, and default plan approval all stay with the prompt. A custom plan instruction entered as a new prompt counts separately. Chat wakes and handoff helper requests are not selectable turns. Like other recorded messages, they remain part of the earlier context if they precede the selected prompt.

A tool round alone is not a finished reply, even if it includes text. An unanswered prompt, interrupted continuation, ambiguous boundary or in-flight turn can't be selected. Each copied call must have exactly one matching result. The picker uses saved prompt provenance, not prompt wording or the recall list. In older files, a first plain prompt with a provable end can still be selected. A later unmarked user record might be a steer or an arbitrary hook reason, so the picker won't guess where the preceding turn ended or number turns past that point. A damaged transcript isn't repaired by `/fork`; see [session recovery](session-recovery.md).

## What the branch keeps

- The saved messages through the cut, including prompt provenance and completed tool results. The active profile and mode apply, not their historical values at the cut. Replay uses the same model, protocol and provider reasoning compatibility checks as resume. A compatible profile can still use the original saved reasoning later.
- The current project and harness restrictions. An additional directory mentioned by the saved directory history before the cut still requires separate trust when branching and resuming, even if subsequently removed: its instructions may remain in the transcript. **No additional directory is activated.** Use `/add-dir` again if needed.
- A `fork` event on the new session records `from` (source ID), `turn`, `before` and `units` (number of complete exchange units retained). `/fork` always cuts after the chosen reply. The source receives no event. The picker requires a root ID matching the file name. The new session remains private to the process until the file passes validation and the provider is bound. A stale selection, missing trust, write failure or failed bind leaves the original session active and publishes no branch.

Historical instructions and results are context, not actions. The branch does not inherit a running goal, pending inputs, child processes, chat wakeups, usage charges, or [archive selections](context-archive.md). It starts a new usage ledger. There is no branch setting or background copying; only an explicit selection creates a branch.
