# Steering, follow-ups and draft recovery

These controls work in the interactive console while the main agent is running. They need no configuration. One-shot runs (`-p`), redirected input and plain terminals without the line editor do not capture mid-turn keys or offer drafts.

## While the agent works

| Action | Result |
| --- | --- |
| Start typing | Open `steer>` to redirect the current turn. |
| Tab | Open `queue>` for a follow-up, or switch between `steer>` and `queue>` while composing. |
| Shift+Enter or Ctrl+J | Insert a line break without submitting. |
| Enter | Submit the message. The queue notice shows the recall key. |
| Ctrl+R with no text in the editor | Withdraw the **newest still-pending** message, across both kinds. Its original prompt, spaces and line breaks return for editing. |
| Esc | Discard the text being composed, including a withdrawn message. |
| Ctrl+C | Cancel the running turn. |

You can press Ctrl+R directly while output is streaming. If you have started typing, clear the editor first; recall does not overwrite your text or move the cursor. Withdrawal sends nothing and runs no hook. Enter submits the revision as a **new** message at the back of the queue. Identical messages count separately.

A **steer** joins the next root tool result. If the last tool already finished, the agent receives the pending steers in an immediate continuation after a successful response. Steers are instructions, not slash commands or separate `UserPromptSubmit` events. A **follow-up** waits for the turn and its continuations to succeed. Follow-ups then run in submission order, like ordinary prompts or slash commands, through the same command and hook handling.

Delivery and withdrawal are mutually exclusive. Even if several tools finish together, only one result can claim a given steer. Once claimed for delivery, a message cannot be recalled or recovered as unsent. Ctrl+C cannot undo a delivered instruction or a tool's effects.

## After cancellation or failure

Undelivered messages become drafts instead of running automatically. This also applies when a `/goal` check pauses, including after Ctrl+C. The next main prompt shows the count and a preview of the **oldest** draft, labeled `steer` or `follow-up`. Drafts keep their submission order across both kinds.

- **Ctrl+R** on an empty prompt moves that draft into the editor. It is now an ordinary prompt: edit it, submit it with Enter, or clear the line with Ctrl+C. Even a queued `/edit` cannot change mode until you explicitly submit it again.
- **Ctrl+X** on an empty prompt discards the next draft without submitting it and shows what remains. Repeat to discard more.
- Ignore the notice to do other work. Remaining drafts stay available in this session. A line still being typed when the turn ends returns separately at the prompt with its cursor intact; finish or clear it before recovering another draft.

Up/Down still browse prompt history. Pending, withdrawn and discarded messages are not history. Only delivered messages can enter the session transcript. Drafts are held in memory, never sent to child agents or restored by `/resume`. Switching sessions (including `/clear` and handoff) or exiting clears them. Queue and draft previews can still be visible in terminal scrollback or captured terminal output.
