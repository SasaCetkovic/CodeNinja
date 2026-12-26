# Archive and recall tool output

**Off by default.** Enable `context.archive` in [settings](../README.md#settings) or run `/config context.archive true`, then restart. This is a JSON boolean. Check the effective layer with `/config context.archive`; a trusted project's settings can override user settings.

```json
{ "context": { "archive": true } }
```

Only a **trusted, standard** root session exposes the `Context` tool. Restricted startup and the lean, minimal and custom harnesses keep their existing limits. Native child agents do not inherit this tool, even when given a snapshot of the parent's conversation. This setting grants no new file access. Mode checks, tool hooks, repeat guards and round limits still apply.

## Operator controls

- `/context` shows active and archived character counts for **eligible tool bodies**. The history estimate includes the active view and its references. The last reported token count still describes the last provider request, not a prediction.
- `/context reset` restores the full view, including on the next resume. The model can ask to archive results again. A reset does not delete conversation records, rerun tools or undo changes to files.
- Set the effective `context.archive` to `false` and restart to remove the tool and ignore any saved view. This does not erase the saved selection. Reset before disabling if a future opt-in should start with everything visible.
- Use `/handoff` if the conversation remains too large. Handoff notes can use the accepted view; local extraction of facts still uses the saved conversation.

There is no automatic archive threshold. For example, after a long investigation, ask the model to list old tool results and archive a specific build log. Ask it to recall the last page later if the failure is relevant again.

## Model operations

The tool accepts **session-owned result IDs**, never filenames, spill paths or provider call IDs. `list` is the source of valid IDs. Pagination starts at zero; use the returned `nextOffset` until it is `null`. Counts and offsets for text are UTF-16 code units; pages never split a surrogate pair. A page may be shorter to keep the serialized reply within `tools.maxResultChars`. If even one entry or character cannot fit, the tool reports an error.

| Arguments | Result |
| --- | --- |
| `{"operation":"list"}` | Newest first, at most 20 entries per page. `results` includes `id`, `tool`, `chars`, `preview` (at most 96 characters), `archived` and `truncated`. Optional `offset` and `limit` count entries. |
| `{"operation":"archive","id":"…"}` | Requests replacement of that result's body with a short reference in subsequent provider requests. The acknowledgment is a proposal; `list` reports accepted state. |
| `{"operation":"recall","id":"…","offset":0,"limit":4096}` | Returns `id`, `text`, `truncated` and `nextOffset`. At most 4,096 characters per page, independent of JSON escaping. Recall adds a normal tool result; it does not expand the original result in every subsequent request. |

Only successful, plain-text results of at least 512 characters from earlier **completed batches** qualify, including earlier batches in this turn. The initial allowlist is `Read`, `Glob`, `Grep`, `Search`, `Symbols`, `LSP`, `Bash` and `PowerShell`. Current parallel siblings cannot archive each other. Messages without trusted output boundaries (including pre-feature and opt-out history), ambiguous or interrupted batches, mixed content and instruction-bearing bodies stay visible. User and system messages, modes, goals, permission decisions, skills, steering, chat and hook context are never archive targets. A separately attached instruction stays next to its original result, outside the archived body.

Recall reads only the stored body. It does not reopen a file, run a command or follow a spill reference. `truncated` flags known truncation markers, including invoker truncation, shell and Grep output caps, LSP result limits, clipped lines and `Read` continuation notices. A false value does not guarantee a complete file or exhaustive search: tool arguments and upstream limits may have selected only part of the data. A stale, fabricated or foreign ID is rejected.

## Requests, recovery and retention

The request view preserves roles, ordering, tool calls and IDs. Chat Completions still gets matching `tool` messages, Responses gets `function_call_output` items, and Anthropic gets matching `tool_result` blocks. Protected reasoning, the stable system prefix and tool definitions are unchanged by archive operations. The optional [usage meter](model-meter.md) remains separate. Enabling or disabling the tool changes the schema set; changing an old result can invalidate cache entries from that point onward.

A proposed change is used only after its complete tool batch has been saved. The previous accepted set remains in force until the next provider stream completes successfully. A recognized rejection of the changed history before any update (for example HTTP 400 or 422 identifying an invalid tool result) retries **only the pending request**, once, with the last accepted view. Both requests are counted in usage; the rollback request has purpose `repair`. A second such rejection ends the turn with recovery options. Authentication errors, unrelated parameter failures, context overflow, interrupted streams and cancellation do not trigger this rollback retry. Existing provider repair, overflow and handoff rules still apply. No archive retry executes a previously completed tool.

The original session JSONL keeps all stored results. When enabled, eligible new tool messages carry local body boundaries in `cn.toolBodies.v1`. Accepted IDs are saved separately in `<session-id>.context` beside the transcript, using a versioned, atomically replaced file. It contains no result text. An interrupted or failed save leaves the prior selection in place. Missing, invalid, foreign or unrecognized metadata falls back to full visible history. Branches and recovered copies start with a fresh view and new IDs derived only from their copied units. A branch cannot recall a result beyond its cut.

**Archiving is not deletion or redaction.** Earlier requests, session records, previews, recalled pages, context forks and model quotations can contain the original data. Treat sessions and any request captures as sensitive.

## Measurement

The [offline paired rehearsal](../tests/evals/README.md#archive-and-recall) checks the same long task with and without archiving, including resumed requests and exact recall pages. Both sides passed; the candidate had zero failures in two recall pages and one changed prefix. It used 13 requests instead of 9 and fewer total request bytes. The simulated cache counters include a rebuild; actual cached and fresh input, model quality and cost savings are unproven. Estimated cost was unknown. Keep the experiment opt-in.
