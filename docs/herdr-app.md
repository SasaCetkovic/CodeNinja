# CodeNinja in Herdr 2: App and Core

[Herdr App](https://github.com/herdrdev/herdr-app) is the desktop window. [Herdr Core](https://github.com/herdrdev/herdr-core) (`hc`) runs its terminals. For the `herdr` TUI, see [Herdr 1](herdr.md).

Start `codeninja` in a Core terminal in a [trusted project](security.md). [Status and recovery](#status-and-recovery) work without a mod. Restricted sessions, one-shot runs and `codeninja acp` don't start these integrations.

## Add the launcher and panel

1. Put `codeninja` on `PATH` in Herdr's shell. The panel and interactive children also need `hc` on `PATH` outside the project.
2. Run `codeninja integration install herdr-app`. Choose **CodeNinja** from the app's **+** menu. Stop here if you only want the launcher and icon.
3. To open Chat automatically and share [private session data and controls](#privacy-and-cleanup), merge this into your [CodeNinja settings](../README.md#settings), not Herdr's settings:

   ```json
   { "herdr": { "panes": true } }
   ```

4. Start CodeNinja in a **local** Herdr App terminal in a trusted project. Chat and the status bar open together below the terminal. The split stays linked to that terminal as you work elsewhere in the tab. A matching panel in the same tab is reused. After `/exit` the panel stays available to start or resume a session.

No separate `panel: true` is needed. If an older settings file contains `panel: false`, remove that explicit opt-out. For a manual panel only, use `panel: true` with `panes: false`, then open **CodeNinja panel** from the command palette. That dialog follows the selected local terminal. To place it beside CodeNinja instead, use `herdr-app ls` to find the CodeNinja **pane** ID and split it (replace `p12`):

```sh
herdr-app do pane.split --pane p12 --direction right --mod codeninja
```

The installer merges a `codeninja` entry into `programs.json` and adds the bundled mod and icon under `mods/codeninja/`. Use the same private, non-symlinked app home for installation and sessions: an absolute `HERDR_APP_HOME`, otherwise `$XDG_CONFIG_HOME/herdr-app` or `~/.config/herdr-app`.

```sh
codeninja integration update herdr-app      # refresh bundled files after upgrading CodeNinja
codeninja integration uninstall herdr-app   # remove the managed launcher and mod
```

The helpers refuse to overwrite an unmanaged launcher or modified mod files. Uninstall doesn't change settings, stop sessions or erase history.

### Customize new sessions

In Herdr App's `programs.json`, change only `programs.codeninja.run`. Both the **+** menu and the panel's **New session** action use this array. Herdr runs the first item as an executable and passes each remaining item as one argument. It doesn't parse a shell command. For example, on macOS or Linux:

```jsonc
"run": ["/usr/bin/env", "DOTNET_GCgen0size=2000000", "CodeNinja", "--mode", "edit"]
```

Use the executable's exact spelling or absolute path. This example starts **new** sessions in edit mode; it doesn't override the mode of a resumed session. Updates preserve a custom `run` array. Before uninstalling, save your custom command and restore `"run": ["codeninja"]`. Leave `mods/codeninja/.codeninja.json` alone: it records what the installer owns, not what Herdr runs.

## Use the panel

Chat and the main session's status bar stay visible together. **Review**, **Sessions** and **Needs you** open beside Chat, or above it in a narrow panel. Each list scrolls independently and the chat input stays at the bottom. With the panel focused, press **Esc** to cancel a launch confirmation, then **Esc** again to hide the list. You can also select the active button again or choose **Chat**.

By default, use Herdr's **Agents** sidebar to peek at children. For an extra tab strip above Chat, choose **Sessions → Show agent tabs**. Herdr remembers this preference across panels. Select an agent to show its live terminal in place of Main, then **Main** to return. Switching doesn't create a pane, change the chat recipient or discard a draft. Choose **Sessions → Hide agent tabs** to turn the strip off.

| View | What you can do |
| --- | --- |
| **Status bar** | One line shows elapsed time, state, mode, turns, active agents, profile, model, effort, context tokens and percentage, changed files, added and deleted lines, and branch. Scroll horizontally in a narrow pane. Hover over **Context** for input tokens, output tokens and cost. `~` marks an estimate, `*` a partial total and `?` an unknown value. |
| **Chat** | Post to [session chat](../README.md#session-chat) as the operator. Try `@agent-1 What did you find?` to reach a child. `@main` or no mention asks for a tool-free side reply. Assign work at the main prompt. |
| **Review** | See open and closed findings, assignees and dispositions, active claims and recent file activity, main's verification reports and public build notices. The badge counts unresolved findings only. The panel doesn't run checks or resolve findings. |
| **Sessions** | Focus a live local session, or choose **New session** or **Resume…** and confirm with **New tab** (Enter). Resume runs `codeninja --resume <id>` in the displayed project. Normal trust checks still apply. |

The branch and change counts come from CodeNinja's project, including when `-w` selects another worktree. The terminal's branch is a fallback until the project reports its own. **Files** includes untracked files. The green `+` and red `−` totals compare tracked text against HEAD, combining staged and unstaged edits. They exclude untracked files, binaries and submodules. Unavailable counts are omitted. Git polling pauses when the panel disconnects unless the tmux status pane still needs it.

The panel opens new and resumed sessions in a new tab without splitting the current one. To reuse an existing CodeNinja terminal, type `/resume <id>` to reopen a conversation or `/clear` to start fresh.

When CodeNinja is closed, open the panel from the same project folder. It lists up to ten saved sessions, newest first. **Enter** selects **New session**; press **Enter** again to confirm. Choose **Refresh history** to update the list. In a split, **Esc** hides the picker and **Show sessions** or **Enter** brings it back. In a dialog, **Esc** closes it.

Without a live session the panel runs `codeninja integration sessions herdr-app -- <absolute-folder>`. This reads only session IDs and modification dates for a project with saved trust. One-time trust expires when you exit. Restricted history, child transcripts and sessions that never created a transcript aren't listed. If Herdr App can't start the CLI on `PATH`, the panel also checks the user's `.dotnet/tools` and, on Unix, `.local/bin`. When a split has several project folders, focus the intended terminal before clicking the panel. It keeps that selection instead of guessing.

**Where is Chat?** Both the automatic split and the manual panel show Chat whenever connected. If you only see the picker, check `hc` on `PATH`, the project trust grant and the panel settings. Run `codeninja integration update herdr-app` after upgrading CodeNinja and start a fresh session to pick up the new agent labels.

Chat shows the session in one scrollable list, with each message's number, local time and sender. Labels show recipients, issue actions and assignments, requests and resolutions. Drag to select text or use **Copy** to copy a message without its header or labels. New messages follow the bottom only if you're already there. The panel reserves 384 KiB of the snapshot for chat. If the history exceeds that size, a notice appears above the oldest displayed message. Long messages can be shortened.

Send one line at a time (up to 4,000 characters, or the lower `chat.maxMessageChars` for chat). If confirmation times out, check the session before sending again.

### Review the session

Review shows recent activity from the current session, not a project-wide audit. The badge counts open, assigned and ready issues. A closed finding shows its disposition. Verification reports come from main’s explicit posts, separately from shared build notices. A passing report doesn’t close any issue. Opening Review doesn’t mark chat messages as read.

Lists show how many entries fit when the panel omits older rows. Use `ChatRead {"issues":"all"}` or `ChatRead {"issue_id":12}` for older findings. Check the message number in chat for the full text of a shortened report. Saved findings and reports survive resume and handoff. Claims, transfers and releases apply only to the current live room, even when you reopen the same session. Run `codeninja integration update herdr-app` after upgrading to see these sections.

### Answer a question

Keep the panel visible while children work. When a CodeNinja child calls `RequestInput`, main first tries to answer from its history. If the question reaches you, **Needs you** opens without taking keyboard focus. Choose an option or type in the question's reply field. Sending a chat message still posts to the team; it does not answer the question. Once the questions are resolved, the previous view returns. Answer trust requests and CLI approvals in the terminal.

Herdr 1 and tmux question panes take precedence. The panel only takes questions it can show in full. If no viewer is available, the panel disconnects or the [question timeout](../README.md#the-question-pane) expires, the child uses the recommended default or decides for itself. Closing the panel or switching away for about 10 seconds can disconnect it.

## Interactive Claude and Agy

On macOS or Linux, install and sign in to the CLI you want. Set `herdr.panes: true` and enable `agents.claude.interactive` or `agents.agy.interactive` as in the [runner example](../README.md#interactive-claude-and-agy-children). Restart CodeNinja. Neither the mod nor tmux is required.

Core creates a child terminal, **not a split**. Select the child's tab under **Agents** in the CodeNinja panel, peek from Herdr App's sidebar or use `hc ls` and `hc attach <terminal>` from another shell. Answer startup dialogs yourself in the child terminal named in the notice, not in **Needs you**. [Jev skips CLI dialogs on Core](jev.md#herdr-core-and-startup-dialogs) because queued keys could arrive after the dialog changes. Leave its labels and `keep` setting alone: CodeNinja checks ownership before sending input or closing the terminal. The hook relay handles chat and completion, including [mention wakes and idle timeouts](herdr.md#interactive-claude-and-agy).

Core can delay a chat wake while you type in a child's terminal. If the send times out, CodeNinja does not retry or interrupt the terminal. Canceling a wake only requests a stop after the runner's hook confirms the automatic prompt. For a CLI that does not report status, CodeNinja requests Escape rather than Core's default Ctrl+C.

CodeNinja prefers Herdr 1, then Core, then tmux for interactive children. With automatic Chat, other children get **read-only** Core output viewers. Their tabs disappear when the viewer closes, normally at the next delegation, prompt or session end. A child you keep in a separate Herdr pane no longer appears in the strip. Existing Herdr 1 or tmux viewers take precedence over automatic App splits and viewers. The tmux status bar remains independent.

## Status and recovery

`herdr.enabled` and `herdr.core` default to `true`. `core: false` disables just the Core integration, including the panel and Core child terminals. `enabled: false` disables both Herdr versions. `panes` and `metadata` default to `false`. The installed App panel follows `panes` unless explicitly overridden. `metadata` only affects [Herdr 1](herdr.md#sidebar-and-metadata).

- CodeNinja reports `working`, `idle` and `blocked` using OSC 7501. A blocked report identifies a question without sending its text. Status doesn't need the `hc` executable.
- When Core supplies a resume token and `codeninja` is on `PATH`, CodeNinja sends a signed OSC 7577 resume command as soon as the transcript exists. A **kept** terminal lost in a crash or reboot can then reopen the session without resubmitting an interrupted prompt. The command preserves `-w <name>` for a named worktree and never grants trust.
- Closing the window leaves a running terminal in Core. `/clear` removes the old resume command until the new session is saved. `/exit` clears status and resume information.

## Privacy and cleanup

With automatic Chat or `panel: true`, CodeNinja publishes snapshots **even after you close the panel**. A random Core label (`codeninja.bridge`) points the mod to `<app-home>/codeninja-live/<id>/`. The label isn't a password. Protect the app home, Core access and installed mods: another process with your account's access could read session data or act as the operator. Read-only sidebar viewers also display the child's task and output in Core.

Snapshots include project paths, session IDs, goal, usage, agent descriptions, team chat, questions and answers, open findings and closed dispositions, file claims (including recently released and transferred paths), verification history and shared build notices. They don't copy the main transcript, but shared text can contain secrets. Chat and answers can reach agents and their providers, and mentions can wake agents. The panel can't type into the main prompt, switch profiles or change permissions.

To stop publishing, set `herdr.panel` to `false` and restart CodeNinja. On normal exit the CLI tries to remove its own live directory. Uninstall leaves `codeninja-live/` alone. After a crash, remove only directories you know no running session uses.

## Troubleshooting

- **Missing status or recovery:** Check `hc ls` and `hc get <terminal>` on the same Core. Start CodeNinja directly in a Core terminal so it inherits `HC_TERMINAL_ID` and can write terminal control sequences. Use a Core version with OSC 7577 support for recovery. Don't print or copy `OSC7577_TOKEN`.
- **Panel disconnected:** Check the focused local terminal, project trust, `hc` path and app home. Run `herdr-app status` to inspect mod errors. Look for `startup-note` and `herdr` entries in [CodeNinja's diagnostics](../README.md#logging).
- **Testing the integration:** See the [isolated Herdr checks](herdr.md#run-the-integration-tests).
