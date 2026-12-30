# Archive and recall tool output

Off by default. Enable `context.archive` in [settings](../README.md#settings) or run `/config context.archive true`, then restart. Check the active setting with `/config context.archive`; trusted project settings can override user settings.

```json
{ "context": { "archive": true } }
```

Only trusted, standard root sessions get the `Context` tool. It is unavailable during restricted startup, in lean, minimal, or custom harnesses, and in native child agents (even with a snapshot of the parent conversation). Nonstandard harnesses reject edited prompts naming `Context` in backticks; adding it to `harness.tools` is not supported. Enabling it grants no new file access, and normal mode checks, tool hooks, repeat guards, and round limits still apply.

## Operator controls

- `/context` shows active and archived character counts for eligible tool outputs. The history estimate includes active content and archive references; the reported token count still reflects the last provider request, not a prediction.
- `/context reset` restores the full view, including on later resumes. The model can archive results again later. Resetting does not delete conversation records, rerun tools, or undo file changes.
- To disable the feature, set the active `context.archive` setting to `false` and restart. This removes the tool and ignores any saved selection without erasing it, so run `/context reset` first if you want re-enabling it later to start with everything visible.
- Use `/handoff` if the conversation is still too large. Handoff notes can use the accepted view; local fact extraction still uses the saved conversation.

There is no automatic threshold. For example, after a long investigation, ask the model to list old tool results and archive a build log, then ask it to recall the last page later if that failure matters again.

## Model operations

`Context` accepts only session result IDs from `list`, never filenames, spill paths, or provider call IDs, and rejects stale, fabricated, or foreign IDs. Pagination starts at `0`; pass each returned `nextOffset` until it is `null`. List offsets count entries. Recall offsets, limits and result sizes count UTF-16 code units; an emoji such as 🐦 takes two. Recall never splits a surrogate pair. If `limit: 1` is too small for the first character, increase it.

Pages shrink to stay within `tools.maxResultChars` after JSON escaping. Even a single list entry may have a shorter or empty preview. If the cap cannot fit one entry or one whole character with the required JSON fields, the tool returns an error.

| Arguments | Result |
| --- | --- |
| `{"operation":"list"}` | Up to 20 entries per page, newest first: `id`, `tool`, `chars`, `preview` (up to 96 chars), `archived`, `truncated`. Optional `offset` and `limit`. |
| `{"operation":"archive","id":"…"}` | Requests replacing that result with a short reference in later requests. `list` shows what is accepted. |
| `{"operation":"recall","id":"…","offset":0,"limit":4096}` | Returns `id`, `text`, `truncated`, and `nextOffset` (up to 4,096 chars per page). Adds a normal tool result instead of expanding the original output in every later request. |

Only successful, plain-text results of at least 512 characters from earlier completed batches qualify (including earlier batches in the same turn, not parallel tools in the current batch). Eligible tools: `Read`, `Glob`, `Grep`, `Search`, `Symbols`, `LSP`, `Bash`, `Zsh`, and `PowerShell`.

Everything else stays visible: history from when the feature was off, interrupted or ambiguous batches, mixed content, instruction-bearing outputs, user and system messages, modes, goals, permission decisions, skills, steering, chat, and hook context. Instructions attached separately to a tool result stay visible outside the archived body.

Recall reads only the stored output; it never reopens files, reruns commands, or follows spill references. `truncated` flags known truncation signs (shell, Grep, or LSP limits, clipped lines, and `Read` continuation notices), but `false` does not guarantee a complete file or exhaustive search since tool arguments or upstream limits may have returned only part of the data.

## Requests, recovery and retention

Archiving replaces only archived tool outputs; message structure, reasoning, the system prefix, and tool definitions stay intact. The optional [usage meter](model-meter.md) stays separate. Turning the tool on or off changes the tool schema, and archiving an older result can invalidate prompt cache entries from that point on.

A proposed archive is sent only after its tool batch is saved, and is not committed until the next provider response succeeds. Until then, the previous accepted view stays the fallback: if the provider rejects the updated history as an invalid tool result before output arrives (such as HTTP 400 or 422), that single request is retried once with the last accepted view, without rerunning completed tools. Both attempts count toward usage (the retry has purpose `repair`), and a second rejection ends the turn with recovery options. Auth errors, unrelated parameter errors, context overflow, interrupted streams, and cancellation do not trigger this rollback; normal repair, overflow, and handoff rules still apply.

Each request or history estimate takes a snapshot of the selection. Accepting a change or resetting the archive affects later snapshots, not ones already in use.

The session JSONL keeps all stored results. Accepted archive IDs are saved in a separate `<session-id>.context` file beside the transcript, with no result text. Failed saves leave the prior selection intact, and missing or invalid metadata falls back to showing the full history. Branched and recovered copies start unarchived with new IDs; a branch cannot recall anything outside its copied history.

**Archiving is not deletion or redaction.** Original output can still appear in earlier requests, session records, previews, recalled pages, context forks, and model quotes. Treat sessions and request captures as sensitive.

## Measurement

The [offline paired rehearsal](../tests/evals/README.md#archive-and-recall) runs the same long task with and without archiving, including resumed requests and exact recall pages. Both runs passed. With archiving, two recall pages succeeded with no errors, the prefix changed once, and the run took 13 requests instead of 9 with fewer total request bytes. Simulated cache counters included a rebuild and estimated cost was unknown, so actual cache hits, model quality, and cost savings remain unproven. The feature stays opt-in.
