# Steering, follow-ups and draft recovery

You can steer the main agent or queue follow-ups while it runs in the interactive console, with no setup. One-shot runs (`-p`), redirected input, and plain terminals without the line editor do not support mid-turn input or drafts.

At the main prompt, type `/` for command suggestions or `@` for project files. The menu fits below the prompt and scrolls to keep the selection visible. If there’s no room even for one suggestion, Enter submits what you typed.

The line editor accepts printable characters reported as Ctrl+Alt or Ctrl+Alt+Shift, including AltGr characters and `/` inside psmux on Windows. The same rule applies in `steer>` and `queue>`.

File discovery runs in the background with a two-second deadline. If discovery finishes in time, filtering the list for sensitive paths can finish later. Keep typing to see results as they become available. Starting a new prompt or closing the session cancels both steps.

## While the agent works

| Action | Result |
| --- | --- |
| Start typing or paste | Open `steer>` to redirect the current turn. |
| Tab | Open `queue>` for a follow-up, or switch between `steer>` and `queue>`. |
| Shift+Enter or Ctrl+J | Insert a line break without submitting. |
| Enter | Submit the message. The queue notice shows its number and the recall key, with the full steer text or a short follow-up preview. |
| Ctrl+R (empty editor) | Recall the **newest** pending steer or follow-up into its original prompt, keeping spaces and line breaks. |
| Esc | Discard what you are typing, including a recalled message. |
| Ctrl+C | Cancel the running turn. |

In terminals with bracketed paste, you can paste directly into streaming output. `steer>` opens with the entire block, including tabs and trailing line breaks. Nothing is queued until you press Enter. Press Tab before or after the paste to make it a follow-up instead.

If the turn ends during a paste, the rest of the block stays with the same draft. Pasted line breaks don’t submit it. If a queued command switches sessions, the terminal discards the whole block, including any lines still arriving. If the terminal never sends the closing marker, the next reader recovers the partial draft after a second of inactivity.

Ctrl+R works while output streams. If you have started typing, clear the editor first; Ctrl+R will not overwrite your text or move the cursor. Recalling sends nothing and runs no hooks. Enter queues the edit at the back with a new number, even if the text is unchanged.

The main terminal shows a second notice for each delivered message, including in tmux. Match the session-local number to the queue notice, even when previews are identical:

```text
[#1] follow-up queued (Ctrl+R to recall): run the tests
[#2] steer queued (Ctrl+R to recall): use the existing helper
[#2] steer delivered: use the existing helper
[#1] follow-up delivered: run the tests
```

A **steer** goes to the main agent when its next tool finishes, or right after a successful response if no more tools run. Steers are plain instructions, not slash commands or `UserPromptSubmit` events. The queue and delivery notices show the entire steer on one display line, which can wrap. Line breaks are flattened and terminal control characters are made safe for display; these changes don’t edit the submitted text.

A **follow-up** waits for the current turn to succeed, then runs in submission order like a normal prompt or slash command, including hooks. Follow-ups queued while a chat mention wakes the main agent also run after a successful wake, before the next prompt.

### When main is waiting for parallel agents

Say main delegates to A, B and C in one parallel batch. A answers while B and C are still working. Enter in `steer>` sends “Ask C to check Windows too” to **main**, with A’s answer and two receipts saying B and C are still running. Neither child is canceled or restarted. The steer is not shared chat; main can use `ChatPost`, if authorized, to direct C. A running child sees chat at its next delivery boundary, not mid-inference.

While the children finish, main can reply or use its available chat tools. Other main tools are refused until collection and must be requested again if still needed. Main’s reply is interim. You can steer it again while waiting. The remaining answers arrive together, in original call order, in one additional model request before main finishes the turn. Without a steer there are no receipts or extra collection request; `queue>` never releases main early.

Early delivery requires a supported, ready batch of at least two built-in `Agent` calls in the same interactive task round, with no other tools in that batch. A single call, a mixed batch, an unsupported runner or an applicable `Agent` post-tool hook keeps the usual blocking behavior. Ctrl+C cancels the turn and waits for outstanding work to stop; it doesn’t roll back edits.

**Delivered** means the steer or prompt has entered the transcript, or a built-in slash command has been dispatched locally. It doesn’t mean the turn or command succeeded. Recalled messages, prompts blocked by hooks, unknown commands and messages left unsent by cancellation get no delivery notice. Once delivered, a message cannot be recalled or recovered as a draft, and Ctrl+C cannot undo it or a tool’s effects.

## After cancellation or failure

On cancellation or failure, undelivered messages become drafts instead of running automatically. This includes a follow-up already echoed at the prompt if its turn cannot start, and messages waiting when a `/goal` check pauses (including after Ctrl+C) or declares the goal impossible. Rejected follow-ups, such as a prompt blocked by a hook or an unknown command, are not saved as drafts. The next prompt shows the draft count and the kind and number of the **oldest** draft, without its text. Steers and follow-ups keep their submission order.

- **Ctrl+R** on an empty prompt loads that draft as a normal prompt. Edit it, submit with Enter, or clear with Ctrl+C. Even a queued `/edit` will not change mode until you submit it.
- **Ctrl+X** on an empty prompt discards that draft and shows what remains. Repeat to discard more.
- Ignore the notice to do other work; drafts stay available in this session.

If a chat wake interrupts your prompt or a turn ends while you’re typing, the next prompt restores your text and cursor. If several edits were interrupted, they return on successive prompts, oldest first. Finish or clear the current line before recovering a draft with Ctrl+R.

Up/Down still browse prompt history. Only delivered queued messages enter history. Pending, recalled, rejected and discarded messages stay out of history and the session transcript. Drafts live in memory only: they are never sent to child agents, are not restored by `/resume`, and are cleared when you exit or switch sessions (including `/clear` and handoff). Queue and delivery notices can remain in terminal scrollback or captured local output, including the full text of every submitted steer. Draft reminders don’t repeat that text.
