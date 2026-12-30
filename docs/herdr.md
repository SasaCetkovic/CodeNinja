# Use CodeNinja inside Herdr

Start `codeninja` in a [Herdr](https://herdr.dev/tui/docs/agents/) pane in a trusted workspace. CodeNinja reports its own state; there is no plugin or `herdr integration install` step. A normal interactive session shows up as `codeninja` in `herdr agent list`.

## Settings

These are the defaults. Change the `herdr` section of your [CodeNinja settings](../settings.default.jsonc) and restart CodeNinja to apply changes.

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
- `panes` opens native Herdr splits for chat, sub-agent output and questions. It doesn't require metadata or tmux.

Outside Herdr, in [restricted mode](security.md), in a one-shot run or with `codeninja acp`, CodeNinja doesn't start the integration. No settings in Herdr itself are required. The optional features below were tested with Herdr 0.9.5.

## Sidebar and metadata

With `metadata: true`, the agent label includes the current model, for example `codeninja · fake-model`. Herdr's `state_text` shows activity and context, for example `Ready · ctx 25%`. To see both and the session input and output totals, add these rows to the `[ui.sidebar.agents]` section of **Herdr's** `config.toml` and run `herdr server reload-config`:

```toml
[ui.sidebar.agents]
rows = [
  ["state_icon", "agent", "state_text"],
  ["workspace", "tab"],
  ["$codeninja_input_tokens", "$codeninja_output_tokens"],
]
```

This changes the default [expanded agent layout](https://herdr.dev/tui/docs/configuration/) for all agents. Unreported tokens disappear. Use `rows`, not `rows_by_agent.codeninja`, because Herdr treats self-reporting agents as custom agents.

| Sidebar token | Value |
| --- | --- |
| `$codeninja_model` | Current model name, without the `codeninja` prefix |
| `$codeninja_activity` | Ready, working, running agents or waiting for input |
| `$codeninja_input_tokens`, `$codeninja_output_tokens` | Cumulative session counts when known; `*` means partial coverage |
| `$codeninja_context` | Main conversation's context fill as a percentage, or a token count when the window is unknown; `~` marks an estimate |

Metadata is separate from the lifecycle report. It doesn't include prompts, replies, tool arguments or question text. The ordinary blocked report can include a question even with metadata off. Treat the sidebar, pane contents and Herdr socket as private. CodeNinja clears its metadata on session change and normal exit.

## Native panes

Enable `panes` on macOS or Linux with a Bourne-compatible pane shell such as `sh`, `bash` or `zsh`. A chat pane opens below the main session without taking focus. Type `@agent-1 What did you find?` in chat to reach a child. Use the main prompt to assign work. Sub-agent panes show streamed output. When a child needs a decision, enter an option number or your own answer in the [question pane](../README.md#the-question-pane).

Inside Herdr, native viewers take precedence over `tmux.enabled` for these three kinds of panes. Outside Herdr the existing tmux settings still apply. The two-line tmux status bar and the interactive Claude and Agy CLI runners still require tmux. A Herdr output viewer is not an interactive third-party CLI.

Viewers run as a separate CodeNinja process in the split. They share the same local feeds as tmux viewers and exit when the feed disappears or the parent exits. CodeNinja does not close an arbitrary pane by a remembered ID. If the shell cannot launch the viewer, you may need to close the empty split yourself.

## Detach, restart and troubleshooting

Detaching leaves CodeNinja running. For a Herdr **server restart**, Herdr 0.9.2 or newer can restore the session once its transcript exists and `codeninja` is on `PATH`. CodeNinja reports `codeninja --resume <sessionId>` and includes `-w <name>` for a named worktree. The command doesn't grant trust. If you only trusted the previous run, you'll need to confirm trust again before opening that trusted transcript. Quitting with `/exit` releases the pane and removes the resume command.

If the agent is missing, check `herdr agent list` and `herdr agent explain <pane-id> --json`. For metadata inspect `herdr pane get <pane-id>`. CodeNinja needs `HERDR_ENV=1`, `HERDR_PANE_ID`, an absolute `HERDR_BIN_PATH` and `HERDR_SOCKET_PATH` from Herdr. Look for `startup-note` and `herdr` entries in the [session diagnostics log](../README.md#logging). A failed report doesn't stop the model turn.

## Run the integration tests

From the repository root on macOS or Linux with `herdr` on `PATH`, Python 3, `/bin/sh` and the normal build prerequisites:

```sh
dotnet build CodeNinja.slnx -warnaserror
CODENINJA_CMD="$PWD/src/CodeNinja/bin/Debug/net11.0/CodeNinja" python3 -B tests/e2e/herdr/lifecycle.py -v
```

Or run `tests/run-all.sh --herdr` to include these checks in the full suite. The [test script](../tests/e2e/herdr/lifecycle.py) uses a temporary home, workspace and named Herdr server, not your default session. It talks only to a loopback model fixture. It checks state transitions, usage and metadata clearing, native chat and child panes, a round trip from `RequestInput` through a human answer in the question pane, viewer cleanup and restoration of the same conversation after a server restart.
