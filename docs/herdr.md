# Use CodeNinja inside Herdr 1 (TUI)

Using the Herdr 2 desktop app or `hc`? See [Herdr App and Core](herdr-app.md) for the launcher, live panel, child terminals and session recovery.

Start `codeninja` in a [Herdr 1](https://herdr.dev/tui/docs/agents/) pane in a trusted workspace. CodeNinja reports its own state; there is no plugin or `herdr integration install` step. A normal interactive session shows up as `codeninja` in `herdr agent list`.

## Settings

These are the defaults relevant to Herdr 1. Change the `herdr` section of your [CodeNinja settings](../settings.default.jsonc) and restart CodeNinja to apply changes. The additional `core` and `panel` switches are for [Herdr 2](herdr-app.md) only.

```json
{
  "herdr": {
    "enabled": true,
    "metadata": false,
    "panes": false
  }
}
```

- `enabled` controls the entire integration. By default CodeNinja reports `working`, `idle` and `blocked`, including the question when waiting for a decision. It releases the pane on exit.
- `metadata` adds the current model, activity, token totals and context usage to Herdr. It doesn't require extra panes.
- `panes` opens native Herdr splits for chat, sub-agent output, questions and [opted-in interactive runners](#interactive-claude-and-agy). It doesn't require metadata or tmux.

Outside Herdr, in [restricted mode](security.md), in a one-shot run or with `codeninja acp`, CodeNinja doesn't start the integration. No settings in Herdr itself are required. The optional features below were tested with Herdr 0.9.5.

## Sidebar and metadata

With `metadata: true`, Herdr's `agent` row shows just the active CodeNinja profile name. The model ID is available separately. Each value has a matching `_label` token so you can style, move or omit the label without changing the value. For one item per line, update `[ui.sidebar.agents]` in **Herdr's** `config.toml`, then reload the config in Herdr (default: `Ctrl+B`, then `Shift+R`):

```toml
[ui.sidebar.agents]
rows = [
  ["state_icon", "agent"],
  ["$codeninja_model_label", "$codeninja_model"],
  ["$codeninja_effort_label", "$codeninja_effort"],
  ["$codeninja_activity_label", "$codeninja_activity"],
  ["$codeninja_context_label", "$codeninja_context"],
  ["$codeninja_input_tokens_label", "$codeninja_input_tokens"],
  ["$codeninja_output_tokens_label", "$codeninja_output_tokens"],
  ["workspace"],
  ["tab"],
]
```

This changes the default [expanded agent layout](https://herdr.dev/tui/docs/configuration/) for all agents. Each label disappears with its value, so there is no empty `Input` or `Output` row before the first usage report. Herdr still identifies the agent as `codeninja` for automation. Use `rows`, not `rows_by_agent.codeninja`, because Herdr treats self-reporting agents as custom agents.

| Sidebar token | Label | Value |
| --- | --- | --- |
| `$codeninja_model` | Model | Current model ID |
| `$codeninja_effort` | Effort | Current `/effort` level or `provider default` |
| `$codeninja_activity` | Activity | Ready, working, running agents or waiting for input |
| `$codeninja_context` | Context | Main conversation's context fill as a percentage, or a token count when the window is unknown; `~` marks an estimate |
| `$codeninja_input_tokens` | Input | Cumulative session input tokens when known; `*` means partial coverage |
| `$codeninja_output_tokens` | Output | Cumulative session output tokens when known; `*` means partial coverage |

Metadata is separate from the lifecycle report. It doesn't include prompts, replies, tool arguments or question text. The ordinary blocked report can include a question even with metadata off. Treat the sidebar, pane contents and Herdr socket as private. CodeNinja clears its metadata on session change and normal exit.

## Native panes

Enable `panes` on macOS or Linux with a Bourne-compatible pane shell such as `sh`, `bash` or `zsh`. A chat pane opens below the main session without taking focus. Type `@agent-1 What did you find?` in chat to reach a child. Use the main prompt to assign work. Sub-agent panes show streamed output. When a child needs a decision, enter an option number or your own answer in the [question pane](../README.md#the-question-pane).

When available, native Herdr panes take precedence over `tmux.enabled` for viewers and interactive children. Outside Herdr, the existing tmux settings still apply. The two-line tmux status bar still requires tmux.

### Interactive Claude and Agy

With `herdr.panes` on, opt into either interactive runner in CodeNinja settings. You don't need tmux or `herdr.metadata`:

```json
{
  "herdr": { "enabled": true, "panes": true },
  "agents": {
    "claude": { "interactive": true, "idleMinutes": 30 },
    "agy": { "interactive": true, "idleMinutes": 30 }
  }
}
```

Restart CodeNinja in a trusted project in Herdr. The settings change how an [external runner](../README.md#interactive-claude-and-agy-children) launches, not which agent is selected. Install and sign in to the corresponding CLI first. When CodeNinja delegates to it, you can type in its pane, answer approval dialogs or mention the agent in chat. An idle pane closes after `idleMinutes`; mentioning the child can reopen its conversation while the parent session is live.

Check the launch status before asking Agy to post. `print · final answer only` means it returns its review to the parent without joining chat. Ask main to relay any finding with attribution. `interactive · chat joined` appears only after registration. The child receives the live roster even in an empty chat. For an independent review, give it the decision and relevant files, then ask for the strongest counterexample and a test that would distinguish the alternatives.

Interactive children can report a defect once with `codeninja-chat post --issue open -- '…'` or look up a finding with `codeninja-chat read --issue-id 12`. These are private relay commands, **not shell commands**. Agy's intentional denial contains `[codeninja-chat ok]` or `[codeninja-chat error]`; `posted message #…` means stored, not necessarily read. Claude keeps its own hook response format. Final answers don't go to chat automatically, except that CodeNinja posts the answer to an operator-triggered wake if the child hasn't posted since the mention.

Only explicit mentions can wake an idle child, subject to `chat.maxWakeRuns`. If you leave edit mode after launching an interactive editor, or remove one of its additional directories, CodeNinja refuses the wake rather than reusing broader permissions. Start a fresh ask-mode reviewer instead. This check doesn't revoke a running CLI's access or change what you can type in its pane.

CodeNinja uses Herdr's local Unix socket to send input and close interactive panes. It checks the pane and terminal identities first. The runner replaces the pane's shell through a private, temporary launcher. Multiline input relies on the CLI enabling bracketed paste. If the pane can't be verified, CodeNinja won't send the prompt or retry an uncertain submission. Fix the pane or socket issue and start a new child. One-shot runs and sessions with no supported pane backend use print mode.

### Output viewer cleanup

Each output viewer runs as a separate CodeNinja process in its split. Before showing the feed, it clears the new split's screen and scrollback so the shell's launch command doesn't remain above the first message. This also happens when chat starts empty. The viewer uses the same local feed format as a tmux viewer and exits when its feed disappears or the parent exits. CodeNinja does not close a viewer by a remembered pane ID. If the shell cannot launch the viewer, you may need to close the empty split yourself.

## Detach, restart and troubleshooting

Detaching leaves CodeNinja running. For a Herdr **server restart**, Herdr 0.9.2 or newer can restore the session once its transcript exists and `codeninja` is on `PATH`. CodeNinja reports `codeninja --resume <sessionId>` when it saves the first prompt, without waiting for a model reply. Restoring an interrupted turn opens the saved conversation without resubmitting the prompt.

After `/clear`, CodeNinja replaces the old resume command with `codeninja` until the new transcript exists. A restart in that interval starts a fresh session with the normal startup defaults. Both commands include `-w <name>` for a named worktree. Neither grants trust. If you only trusted the previous run, you'll need to confirm trust again before opening that trusted transcript. Quitting with `/exit` releases the pane and removes the resume command.

If the agent is missing, check `herdr agent list` and `herdr agent explain <pane-id> --json`. For metadata inspect `herdr pane get <pane-id>`. CodeNinja needs `HERDR_ENV=1`, `HERDR_PANE_ID`, an absolute `HERDR_BIN_PATH` and `HERDR_SOCKET_PATH` from Herdr. Look for `startup-note` and `herdr` entries in the [session diagnostics log](../README.md#logging). A failed report doesn't stop the model turn.

## Run the integration tests

From the repository root on macOS or Linux with `herdr` on `PATH`, Python 3, `/bin/sh` and the normal build prerequisites:

```sh
dotnet build CodeNinja.slnx -warnaserror
CODENINJA_CMD="$PWD/src/CodeNinja/bin/Debug/net11.0/CodeNinja" python3 -B tests/e2e/herdr/lifecycle.py -v
```

The [Herdr 1 script](../tests/e2e/herdr/lifecycle.py) uses a temporary home, workspace and named Herdr server, not your default session. It checks state transitions, metadata, native panes, a `RequestInput` round trip, cleanup and restoration after a server restart. A loopback model and local Claude and Agy stand-ins exercise the hook relay, multiline input and chat wakes without external accounts.

`tests/run-all.sh --herdr` adds both generations to the full suite. It also needs Node.js 22.15+ for the mod tests. To run just the [Core protocol and panel tests](../tests/e2e/herdr/core.py) and [mod tests](../tests/e2e/herdr/mod.mjs) after building:

```sh
CODENINJA_CMD="$PWD/src/CodeNinja/bin/Debug/net11.0/CodeNinja" python3 -B tests/e2e/herdr/core.py -v
node --test tests/e2e/herdr/mod.mjs
```

These use a stand-in `hc` and a simulated mod host. If `herdr-app` is on `PATH`, the mod tests also run `herdr-app check` on a temporary copy. Neither test needs your running Core or desktop session.

For a separate [real Core check](../tests/e2e/herdr/live_core.py), put `hc` and `rg` on `PATH` and run the following. It starts its own Core with a private socket and temporary home, using a loopback provider and stand-ins for Claude and Agy.

```sh
CODENINJA_CMD="$PWD/src/CodeNinja/bin/Debug/net11.0/CodeNinja" python3 -B tests/e2e/herdr/live_core.py -v
```
