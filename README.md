# CodeNinja

CodeNinja is a CLI coding agent built for .NET 11.

## Prerequisites

- .NET 11 runtime / SDK
- Linux, macOS or Windows. On Windows CodeNinja runs natively, and WSL works too.
- ripgrep (`rg`) >= 15
- `git`
- `bash`, on every OS: hooks always run with `bash -c`. On Windows it is the `bin\bash.exe` of the Git for Windows
  install whose `git` is on `PATH` (its `cmd` folder on `PATH` is enough), otherwise the first `bash` on `PATH` that is
  not WSL's. WSL's `bash.exe`, under `%SystemRoot%` or in a `WindowsApps` folder, is never used.
- PowerShell 7.6 or later (`pwsh`), only for sessions whose [shell tool](#shell-tool) is `PowerShell`, the default on
  Windows; CodeNinja does not check for it at startup
- Optionally, the language servers the [`LSP`](#lsp) tool uses; CodeNinja does not check for them at startup

CodeNinja finds `git`, `bash`, `rg` and `pwsh` only in the folders of `PATH` (with `PATHEXT` on Windows). Its own
folder and the current directory are searched only when they are on `PATH` as absolute entries, so a repository's own
`git`, `bash`, `rg` or `pwsh` runs only when its folder is; a relative `PATH` entry such as `.` is skipped. Each is
looked up once per run.

A session (interactive or one-shot) first checks for `git`, `bash` and `rg` >= 15. A missing or older one stops it with
exit code 2 and one `Missing prerequisite: …` (or `ripgrep version is older than required 15`) line plus an install
hint for the OS: `winget install Git.Git` and `winget install BurntSushi.ripgrep.MSVC` (`winget upgrade
BurntSushi.ripgrep.MSVC` for an old `rg`) on Windows, Homebrew on macOS, and the common package managers on Linux.

Native Windows: known limitations.

- `$EDITOR` and `$VISUAL` are run through `/bin/sh`, so Ctrl+G, `/handoff`'s edit and review, and
  `codeninja prompt edit` fail.
- The browser opener uses `/bin/sh`, so `codeninja login chatgpt` falls back to the device code.
- The tree-sitter native libraries are verified only for the Linux and macOS RIDs (see
  [docs/tree-sitter-grammars.md](docs/tree-sitter-grammars.md)).

## Installation

The `codeninja` package is not published on nuget.org yet (see [docs/release.md](docs/release.md)). Until it is,
pack the tool and install it as a global .NET tool from the local package. Run this from the root of a clone of this
repository; packing needs the .NET 11 SDK, not only the runtime:

```bash
dotnet pack src/CodeNinja -c Release -o ./nupkg
dotnet tool install -g codeninja --add-source ./nupkg
```

`--add-source` adds `./nupkg` beside your configured package sources, so nuget.org is still queried: until this project
claims the `codeninja` ID there, anyone can publish a package under it, and one with the same or a higher version
could be installed instead of the local build. `--source ./nupkg` installs from the folder only.

The package version stays 0.1.0, so run `dotnet tool uninstall -g codeninja` before packing and installing a newer
checkout; installing over an existing install keeps the old build.

### Native AOT build (experimental)

On the `native-aot` branch, the same source also publishes as a Native AOT binary for one platform. The binary needs
no .NET runtime and starts in a fraction of the tool's time:

```bash
dotnet publish src/CodeNinja -c Release --use-current-runtime -p:PublishAot=true -o out/aot
```

`--use-current-runtime` builds for the machine you build on; `-r <rid>` (for example `-r linux-x64`) names a runtime
identifier of the build machine's OS instead. The build needs a native toolchain (on Linux also `objcopy` or
`llvm-objcopy`, unless `-p:StripSymbols=false`), and the binary is named `CodeNinja` (`CodeNinja.exe` on Windows).
`dotnet pack` ships RID-specific framework-dependent tool packages (so each platform installs only its own tree-sitter
natives, ~98 MB instead of ~735 MB), and both the tool and the native binary run with reflection-based
System.Text.Json disabled and compile-time source-generated metadata throughout. Only `linux-arm64` has been built
and verified. See [docs/native-aot.md](docs/native-aot.md) for the prerequisites, the .NET 11 measured comparison and
the compromises.

## Usage

Check version:

```bash
codeninja --version
```

### Interactive input

An interactive session shows its prompt before the repository map, skills and agents are built and before its
[MCP servers](docs/mcp.md#startup) have connected; the first prompt (or any command that needs them) waits for that
work, printing `connecting MCP servers…` when it has to wait while the servers still connect, else
`loading repository map…`, and the warnings of servers that failed to connect are printed before the next prompt, when
a turn waits, or when the session ends at the prompt. When stdin and
stdout are both a terminal and `TERM` is not `dumb`, the session starts with a five-line ASCII "CodeNinja" logo (left
out when the terminal is narrower than its 45 columns), and the REPL reads each prompt (and the answer to the
plan offer) with a small line editor; otherwise, for example with piped input, it prints no logo and reads plain lines
as before. The
prompt shows the [mode](#modes) the next turn runs in: `ask> `, `plan> ` or `edit> `. When a
[session chat](#session-chat) mention wakes an agent while the editor waits at the prompt, the read ends and the
input is cleared; once the wake runs are over, the prompt comes back with what you had typed and the cursor where
it was. Each line of a prompt appears on its own row, aligned with the first line. Long lines scroll sideways as you
edit them. If the prompt is taller than the terminal, the editor scrolls to keep the cursor visible. Widths count terminal columns: a
wide character (CJK, most emoji) takes two and a combining mark none.

While work is running on an interactive terminal and no output is streaming (waiting for a model response, a tool call,
hooks or startup loading), a transient liveness indicator loads up to 12 gray dashes (`-` through `------------`), one
each second, repeating five times per minute (capped to the terminal width so it never wraps). Any incoming output
erases the indicator line first and resets the one-second quiet countdown, and it pauses while waiting at a prompt,
composing mid-turn input or running an external editor. One-shot runs show the same indicator on stderr when stderr is
an interactive terminal (except with `--output-format jsonl`).

When output goes to a non-redirected terminal whose `TERM` is not `dumb` and `NO_COLOR` is unset or empty, terminal
output is colored for readability: the logo and tool names are orange, prompts are colored by mode (`ask> ` cyan,
`plan> ` magenta, `edit> ` green; `steer> ` orange, `queue> ` cyan), submitted user commands are highlighted in a
full-width dark-slate shaded bar with bold text so they stand out when scrolling back through a session, diffs
highlight added lines in green, removed lines in red and `@@` hunk headers in cyan, failures and errors are red,
warnings, blocks and retries are yellow, and status lines and the context meter are gray. Coloring is display-only and
never enters transcripts, requests or one-shot stdout answers; redirected output, `TERM=dumb` and `NO_COLOR` emit plain
text.

| Key | Effect |
|---|---|
| Printable characters | Insert at the cursor. |
| Backspace (or Ctrl+H), Delete | Delete before or at the cursor. |
| ←, →, Home, End, Ctrl+A, Ctrl+E | Move the cursor; Home and Ctrl+A to the start of the input, End and Ctrl+E to its end. |
| Alt+B, Alt+←, Ctrl+← / Alt+F, Alt+→, Ctrl+→ | Move to the start of the word before the cursor / the end of the word after it. |
| Ctrl+T | Swap the character before the cursor with the one at it and move past both; at the end of the input, swap the last two. |
| Ctrl+K, Ctrl+U | Delete from the cursor to the end of the input, or from its start to the cursor. |
| Ctrl+W | Delete the word before the cursor, a word being everything up to the previous whitespace (`git commit -m` loses `-m`). |
| Alt+Backspace / Alt+D, Alt+Delete, Ctrl+Delete | Delete the word before / after the cursor, a word being a run of letters and digits (`src/foo_bar` loses `bar`). |
| Enter | Submit the whole prompt. |
| Shift+Enter or Ctrl+J | Insert a line break at the cursor. Use Ctrl+J if your terminal sends Shift+Enter as plain Enter. |
| ↑, ↓ | Recall an earlier input, newer input; with the suggestion list open they move its highlight. |
| Shift+Tab | Rotate the mode ask -> plan -> edit -> ask; the prompt is redrawn and the typed text, cursor and suggestion list stay. Works at the REPL prompt only, not at the plan or handoff offer. |
| Ctrl+G | Write the prompt in `$EDITOR` or `$VISUAL` (see [`editor.variable`](#settings)), starting from the text typed so far; the saved text is submitted. |
| Ctrl+D | On a typed line, delete the character at the cursor. On an empty line at the prompt, end the session with exit code 0; at the plan or handoff offer, decline the offer. |
| Ctrl+C | Clear the line; on an empty line, at the prompt or at either offer, end the session with exit code 1. During a turn it cancels the turn, as before. |

Ctrl+D on an empty line at the prompt and Ctrl+C on an empty line (at the prompt, the plan offer or the handoff
offer) both end the session cleanly, like `/exit`: work still running in the background, such as the startup
repository map build, an MCP connect or the file listing for `@` suggestions, is canceled, and the exit waits only until it stops;
the session file is released and the MCP servers the session started are shut down before CodeNinja exits. When a
session file was written (at least one prompt, a resumed session, a handoff or a goal), exiting the interactive REPL
prints `Session <id>. Resume with: codeninja --resume <id>` (including `-w <worktree>` inside a worktree, styled gray
when color is enabled) after releasing the session and worktree locks. A Ctrl+C
sent as a signal while no turn is running (with the plain reader, for example) still exits with code 1 at once, and
SIGTERM and SIGHUP still end the process by the signal.

← and → move over, and Backspace and Delete delete, a whole character: a letter with its combining marks, or an emoji
sequence such as 👨‍👩‍👧, counts as one; so do Ctrl+T and the word keys. The word and line keys work on the whole input,
across pasted line breaks too. There is no kill ring (Ctrl+Y), undo, or Ctrl+Backspace word delete: on Unix terminals
Ctrl+Backspace sends the same byte as Ctrl+H.

On macOS, Option works as Alt when the terminal sends Option as Meta (Terminal.app's "Use Option as Meta key",
iTerm2's "Esc+") or maps the Option keys to their `ESC b`, `ESC f`, `ESC DEL` and `ESC d` sequences; an Esc and one of
those keys arriving together count as the Alt key, and an Esc on its own still hides the suggestion list. Where the
terminal maps ⌥⌫ to Ctrl+W instead, it deletes the Ctrl+W word, up to the previous whitespace. The Cmd keys
work where the terminal maps them to control keys (iTerm2's Natural Text Editing preset, for example): ⌘← to Ctrl+A,
⌘→ to Ctrl+E, ⌘⌫ to Ctrl+U and ⌘⌦ to Ctrl+K. Ctrl+← and Ctrl+→ switch Spaces in macOS by default (Mission Control's
keyboard shortcuts), so they reach the terminal only with those shortcuts turned off.

Press ↑ to recall inputs submitted in this session (newest first), regardless of what is currently typed; any in-progress
typing is preserved as a draft that ↓ returns to. Recalled inputs can be edited and submitted like typed text, but moving
to another entry drops those edits while retaining the draft. Multiline prompts return with their line breaks intact.
Recalled commands do not open a suggestion list until edited, allowing repeated ↑ presses to walk the history.
Every non-blank input is kept, including answers to plan and handoff offers, deduplicating consecutive identical inputs.
History starts empty on a fresh run. On `--resume` or `/resume`, the editor restores committed prompts and delivered
steers from the session file, including multi-line prompts and skill or `/goal` commands. It skips harness-generated
continuations and deduplicates consecutive identical entries. Older session files may only contain the text sent to the
model, so exact recall isn't always possible.

Interactive `--resume` shows the last saved assistant output below the logo and above the startup banner. The session ID,
message count, profile, mode, and any restored goal or directories appear after the banner. With `/resume`, the preview
follows those details. The preview starts with the preceding user prompt when available, or `Last output:` otherwise.
Pressing Ctrl+C clears the input line, and the next ↑ starts again from the newest input.

When you paste multiple lines, the editor keeps them together as a single prompt. While reading input, it enables terminal
bracketed paste to distinguish pasted text from typing: pasted text, including line breaks, is inserted at the cursor and
held until you press Enter to send the full prompt. Tabs display as spaces. Suggestion lists do not open while the
input contains a line break. Bracketed paste is disabled whenever the editor
stops reading: upon submission, on Ctrl+D or Ctrl+C, and when CodeNinja exits. If a paste never terminates, press Ctrl+C
to cancel it and clear the line. Terminals without bracketed paste ignore the switch and process each pasted line
separately; use Ctrl+G to write multi-line prompts in those environments.

Ctrl+G opens the editor on a temporary file (`codeninja-prompt-<id>.md` in the temp folder, readable only by you)
containing the text typed so far, then waits for the editor to exit. The editor is `$EDITOR`, or `$VISUAL` when
`$EDITOR` is unset or blank; set [`editor.variable`](#settings) to `VISUAL` to try `$VISUAL` first. The saved text,
trimmed, is then submitted as the line, exactly as if typed directly: a prompt (one user message, line breaks kept), a
command when starting with `/`, or an answer to plan or handoff offers. The file is deleted afterward. No input is sent
and the typed text is restored to the row if the file is left empty (`Nothing sent: the edited prompt is empty.`), if
neither environment variable is set (`Ctrl+G needs an editor: set $EDITOR or $VISUAL (for example, export
EDITOR=nano)`), if the editor fails (`editor '<editor>'
exited with code <n>` or `cannot start editor '<editor>': <reason>` on stderr), if the temporary file cannot be created
or read back (`cannot create '<path>': <reason>` or `cannot read '<path>': <reason>` on stderr), or if you press Ctrl+C while
the editor runs. This shortcut requires the line editor: with piped input or `TERM=dumb`, there is no external editor. The
editor value may include arguments (such as `code --wait`), matching [`codeninja prompt edit`](#prompts).

While you type, a list of suggestions (`<item>  <description>`, the highlighted one in inverse) opens under the input,
filtered as you type (by prefix, ignoring case), and closes when nothing matches. It shows up to 8 rows at a time and
scrolls to keep the highlight visible:

- a `/word` at the start of the line lists the built-in commands, then the [skill commands](#skills);
- the argument of `/profile` lists every `main` profile with its model id, or what it still needs (`needs ZHIPU_API_KEY`,
  `needs codeninja login chatgpt`); of `/effort`, the current profile's [reasoning levels](#reasoning-effort); of
  `/reasoning`, `on` and `off`; of `/resume`, this project's 8 most recent other sessions, newest first, with their
  last-write time; of `/config`
  (or `/settings`), every [configurable setting](#changing-settings-in-the-repl) with its effective value; of
  `/mcp`, `list`, `add` and `remove`; and of `/add-dir`, `remove`;
- a word starting with `@` lists project files whose path contains the text after `@` (ignoring case; a text with `/`
  also matches path segments that start with its pieces, so `@src/Repl` finds `src/CodeNinja/Cli/Repl.cs`), with
  matches at the start of a path segment first, then shorter paths, up to 200 of them; a leading `./` is ignored.
  Files are listed once per prompt, in the background from the moment the prompt appears, including hidden files and
  files excluded by ignore files such as `.gitignore`, while `.git` directories and
  [sensitive files](#sensitive-files) are left out. Typing never waits for the listing: an `@`
  typed before it is ready shows no files, and a later key shows them once it is. When listing fails or takes over
  2 seconds (it is then stopped), no file is suggested until the next prompt.

With the list open, ↑ and ↓ move the highlight (wrapping from the last item to the first and back), Tab accepts it,
and Enter accepts it too, unless the word already equals the highlighted item, in which case Enter submits. Esc hides
the list until you change the word. Accepting a command or argument replaces the word and adds a space; accepting a
file replaces `@<text>` with the file's path relative to the project root, in double quotes when it contains a space.

#### Mid-run steering and follow-up queueing

While a root turn is running in an interactive REPL (with the line editor, without needing tmux), you can steer the
active turn or queue a follow-up input without canceling:

- Typing any printable character opens a `steer> ` compose row; pressing Tab opens `queue> ` directly.
- Inside the compose row, Tab or Shift+Tab toggles between `steer> ` and `queue> `, Enter submits and prints
  `steer queued: …` or `follow-up queued: …` on stderr, and Esc (or Ctrl+D on an empty line) cancels and discards the
  draft. Ctrl+C still cancels the active turn immediately.
- While the compose row is open, incoming turn output buffers without blocking the model or tools and flushes in order
  once composing ends. If the turn finishes while you are still typing, the compose row clears, the remaining output
  flushes, and your draft and cursor move to the next REPL prompt.
- A **steer** message redirects the active turn: it is delivered at the next root tool-result boundary inside a
  `<cn-context kind="steer">` block (with any `<cn-context` or `</cn-context` sequences escaped). If it arrives after
  the turn's last tool call, it runs as an immediate continuation turn before `Stop` hooks, goal checks or the plan
  offer.
- A **follow-up** message waits until the active turn (including any `Stop` hooks and goal turns) completes, then runs in
  FIFO order as a normal REPL input (a prompt, a skill command or a slash command).
- A canceled or failed turn, or a session switch (`/clear`, `/handoff`, `/resume`), drops pending steers and follow-ups;
  after a canceled or failed turn, stderr reports `Dropped <n> queued follow-up(s).` when any were queued. One-shot
  runs and non-interactive (piped or `TERM=dumb`) sessions do not capture mid-turn input.

### Model profiles

A profile is one model on one provider, with its tuning. Profiles are data in the [settings](#settings) files: the
`profiles` array, whose elements are described [below](#profile-fields). CodeNinja ships seventeen of them: thirteen
`main` profiles, GLM-5.3,
DeepSeek-V4.1-Flash, Kimi K3 and Qwen3.8, each on its vendor's API (`GLM-5.3` using `ZHIPU_API_KEY`;
`DeepSeek-V4.1-Flash` using `DEEPSEEK_API_KEY`; `Kimi K3` using `MOONSHOT_API_KEY`; `Qwen3.8` using
`DASHSCOPE_API_KEY`) and on Fireworks (`fireworks/glm-5.3`, `fireworks/deepseek-v4.1-flash`, `fireworks/kimi-k3`,
`fireworks/qwen3.8`, using `FIREWORKS_API_KEY`), one ChatGPT subscription profile (`chatgpt/gpt-6.1-sol`), and four
Claude profiles on Anthropic's API (`Claude Opus 5.5`, `Claude Fable 5.1`, `Claude Sonnet 5.5` and `Claude Haiku 5.5`,
using `ANTHROPIC_API_KEY`; see [below](#the-claude-profiles)), then four `sub` [harness profiles](#harness-profiles),
`claude`, `agy`, `codex` and `opencode`, each running its CLI with that CLI's own model. The first run that loads
settings writes them into a
new user settings file; from then on they are yours to edit, remove or add to, and CodeNinja never changes an existing
file. `codeninja profiles defaults` prints the shipped profiles as `{"profiles": [ … ]}` with a 2-space indent, the
same array a new user file gets, without reading or writing any settings, so a later release's tuning can be copied
into an existing file. Select a profile with `--profile <name>` or `defaultProfile`. `codeninja profiles` (also
`codeninja profiles list` and `codeninja --list-profiles`) lists the merged profiles in order, each with its `Type`,
`Provider`, `Model`, available [reasoning efforts](#reasoning-effort), `Cost` and `Description`, then its `Endpoint`,
`API Key` (redacted unless it is one `${VAR}` reference), `Needs: codeninja login chatgpt` for a `chatgpt` profile,
`Protocol`, `Sampling`,
`Prompt Variant`, `Edit Format`, `Context Window`, `Loop Limit` and `Extras`, with provider defaults and available
levels filled in. Fields still unset get no line. With no profile in any settings layer, it prints `(No profiles
configured)` and the start error's hint, `no model profiles are defined; add a "profiles" array to <user settings path>
('codeninja profiles defaults' prints the shipped ones)`, and exits with code 0. Each model request is logged as a `provider` line in the session diagnostics
log, with token and cached-token counts. See [docs/model-profiles.md](docs/model-profiles.md) for each shipped
profile's settings, the provider findings, the tuning runs and how to reproduce them.

No key is required to start: each key is needed only by its own profiles, so set the keys of the profiles you use. A
new session with no profile chosen (no `--profile` and no `defaultProfile` in any settings file) uses the first usable
`main` profile in the merged `profiles` order. With the shipped profiles that is `GLM-5.3` when `ZHIPU_API_KEY` is
set, else the first usable of `DeepSeek-V4.1-Flash`, `Kimi K3`, `Qwen3.8`, `fireworks/glm-5.3`,
`fireworks/deepseek-v4.1-flash`, `fireworks/kimi-k3`, `fireworks/qwen3.8`, `chatgpt/gpt-6.1-sol`, `Claude Opus 5.5`,
`Claude Fable 5.1`, `Claude Sonnet 5.5` and `Claude Haiku 5.5`. When it is not the first one, the session diagnostics
log (`<sessionId>.log.jsonl`) gets a `startup-note` record whose `message` field says why, for example
`note: no profile chosen and ZHIPU_API_KEY is not set for 'GLM-5.3'; using 'fireworks/glm-5.3'`. The note is not
printed to the terminal. The session is then recorded under that profile, as if it had been passed with `--profile`.
A profile is usable when every `${VAR}` it references is set and, for a `chatgpt` profile, there is a ChatGPT sign-in
to try (the credential files are read; nothing is sent). When none is usable, CodeNinja sends nothing and exits with
code 2 after one line that says what each profile needs: `no model profile is usable: GLM-5.3 needs ZHIPU_API_KEY; …;
chatgpt/gpt-6.1-sol needs codeninja login chatgpt; Claude Opus 5.5 needs ANTHROPIC_API_KEY; …; Claude Haiku 5.5 needs
ANTHROPIC_API_KEY; set one, or choose a profile with --profile or defaultProfile`. A profile chosen with `--profile` or
`defaultProfile` never falls back: an unset key still stops startup with `Environment variable '<variable>'
referenced in profile '<name>' is not set.` and exit code 2. When no settings layer defines any profile (for example a
user settings file written by an earlier version, which held none), no session starts, whatever the options: one line,
`error: no model profiles are defined; add a "profiles" array to <user settings path> ('codeninja profiles defaults'
prints the shipped ones)`, and exit code 2.

A profile with `type: "sub"` runs only [sub-agents](#delegating-to-a-sub-agent), never a root session. `--profile S`
or `defaultProfile: "S"` stops startup with exit code 2 after `profile 'S' has type 'sub' and only runs sub-agents`;
`/profile S` prints the same line and keeps the current profile; and a resume of a session recorded on `S` prints it
too, so `--resume` exits with code 2 (pass `--profile` with a `main` profile to resume it on that one) and `/resume`
keeps the current session. A start with no profile chosen skips `sub` profiles, `/profile`'s completion and its list of
available profiles leave them out, and `/config defaultProfile` refuses one.

`chatgpt/gpt-6.1-sol` runs on a ChatGPT subscription instead of an API key: its provider is `chatgpt`, so it speaks
[the `responses` protocol](#the-responses-protocol), signs its requests with the
[ChatGPT sign-in](#sign-in-with-chatgpt) and uses the `openai` [prompt](#prompts). It is the only shipped profile with
a `cost`, `subscription`. Sign in once with `codeninja login chatgpt`, then pass `--profile chatgpt/gpt-6.1-sol`. A
start with no profile chosen uses it only when no profile before it is usable (see above). **The profile is not yet
verified against the live service**: the test environment has no ChatGPT subscription, so it has only run against
recorded streams. In particular, the Codex CLI drives this model in a different request shape than CodeNinja sends;
see [docs/model-profiles.md](docs/model-profiles.md#the-chatgpt-subscription-profile) for the fields, their sources and
what is unverified.

#### Reasoning effort

To choose one reasoning level, set `"effort": "medium"` at the top level of a [settings file](#settings), alongside `profiles`.
`--effort <level>` overrides that preference for one invocation. In the REPL:

- `/effort` shows the current effort and the levels available on the current profile.
- `/effort <level>` switches immediately. Tab completes the level. `/effort default` clears the preference, returning
  to the profile's default. Neither change is written to the session or to a settings file. Both preserve the
  Responses `prompt_cache_key` and warn if the profile's `extras` override the effort field.
- `/config effort <value>` saves a preference for the next start, not the running session. It checks the level against
  `defaultProfile` in the target [settings layer](#settings) and those below it. With no `defaultProfile`, at least
  one known `main` profile must offer the level. If the named profile is unknown or no profiles are defined there,
  the check waits until startup. `/config effort --unset` removes the preference from the file.

Inside a profile, `effort` lists the available levels in one string, for example `"effort": "medium|high|xhigh"`.
Levels must be nonblank and unique after trimming and ignoring case. `default` is reserved for `/effort default`;
omit the top-level `effort` setting to use the profile's default. CodeNinja matches ignoring case and sends only the
chosen level, with the spelling in the list. With no preference it uses the first option. A single value such as
`"high"` still works and offers only `high`.

When the profile omits `effort`, `codeninja profiles list` still shows the available levels: `low|medium|high|xhigh|max`.
With no preference CodeNinja sends no level, leaving the provider's default in place. An `opencode` harness profile
without a `model` offers no levels because the CLI needs a model to set a variant.

Every shipped `main` profile lists `high` first: `high|low|xhigh|max` for DeepSeek, `high|low|medium|xhigh|max`
for Claude and `high|low|medium|xhigh` for the rest. An existing settings file keeps its old lists or single values;
`codeninja profiles defaults` prints the new ones to copy.

An unavailable level in the settings or on the command line stops startup, including `--resume`. `/effort` rejects
an unavailable level without changing the current one. In the REPL, `/profile` and `/resume` keep the preference
but use the new profile's default if it cannot offer that level. For example, switching from GLM with `medium`
selected to DeepSeek uses `high`, and switching back restores `medium`.

#### Profile fields

Each element of `profiles` is an object with these keys. Enumerated values match exactly unless noted:

| Key | Required | Meaning |
|---|---|---|
| `name` | yes | Non-blank. Unique within one file, ignoring case. Every lookup ignores case: `--profile`, `defaultProfile`, `/profile`, a resumed session's recorded profile, and an `Agent` call's or agent type's `model`. |
| `type` | yes | `main`, for any session, or `sub`, for [sub-agents](#delegating-to-a-sub-agent) only. A harness provider needs `sub`. |
| `provider` | yes | The name of a [provider definition](#providers), shipped or under `providers.<name>` in any settings layer, or a harness (`claude`, `agy`, `codex`, `opencode`). The definition supplies the endpoint, key, protocol and sign-in. |
| `model` | unless the provider is a harness | The model id sent in each request. For `opencode`, `<provider>/<model>`. A harness profile without one uses its CLI's default model. |
| `effort` | no | One or more [reasoning levels](#reasoning-effort) separated by `\|`, default first. Only the selected level is sent, as `reasoning_effort`, `reasoning.effort` or `output_config.effort`, or to a harness as its own effort option. |
| `cost` | no | `subscription`, `economy`, `standard` or `premium`: a relative cost class that [`subagent.route`](#delegating-to-a-sub-agent) weighs under `agents.routing.policy`. `subscription` is a flat-rate plan with usage limits, not free. Unset means unknown. Never sent to a provider. |
| `description` | no | Free text on what the profile is good at, its limits and when to prefer it, for `subagent.route`, which reads it as data about the profile, never as instructions. Never sent to a provider. |
| `sampling` | no | `temperature`, `topP` and `topK`, each sent only when set. |
| `promptVariant` | no | The [prompt](#prompts); unset or blank is `default`. |
| `editFormat` | no | `searchReplace` (the `Edit` tool), the only value. |
| `extras` | no | An object of provider-specific request fields, headers and client flags; `${VAR}` references in direct string values and in `extras.headers` entries are expanded (in `codeninja profiles`, `header:*` and `extras.headers` entries are redacted unless a value is a single `${VAR}` reference). |
| `contextWindow` | no | The model's context window in tokens, a positive integer (see below). |
| `loopLimit` | no | The repeat stop, a positive integer (see below). |

`endpoint`, `apiKey` and `protocol` are no profile keys: they belong to the provider definition, and on a profile each
fails with a hint, such as `'endpoint' is no longer a profile key; define the provider under providers.<name>`. A
harness profile sets only `name`, `type` (`sub`), `provider`, `model`, `effort`, `cost` and `description`: the keys
from `sampling` down configure an API request, which a harness never makes. An `opencode` profile with an `effort`
needs a `model`, since the effort is sent as the model's variant. A missing required key, a value of the wrong kind, an
unknown key, a duplicate name or a broken rule is a settings error that names the file and the key as
`profiles[<index>].<key>`, and CodeNinja exits with code 2 before anything is sent.

#### Providers

A profile's `provider` names a provider definition, matched exactly, or a harness. A definition is an object under
`providers.<name>` in any settings file, with these keys, all optional:

| Key | Meaning |
|---|---|
| `endpoint` | The base URL. `${VAR}` references are expanded. |
| `apiKey` | The key, written as a `${VAR}` reference. Not allowed with `auth`. |
| `protocol` | `chat-completions` (the default for a blank or missing one), `responses` or `anthropic`, in any case (see [Custom providers](#custom-providers)). |
| `auth` | `chatgpt`, the only value: requests are signed with the [ChatGPT sign-in](#sign-in-with-chatgpt) instead of a key. It needs protocol `responses`, which a blank or missing `protocol` then means. |

A definition without an `endpoint` needs a client with a default one: protocol `anthropic` (`ANTHROPIC_BASE_URL` when it
is set, else `https://api.anthropic.com`) or `auth: "chatgpt"` (`https://chatgpt.com/backend-api/codex`); for any other
there is no implicit endpoint, and it is a settings error. The harness names `claude`, `agy`, `codex` and `opencode` are
built in, since they choose a runner rather than an API, and a definition of that name is a settings error. Across
layers a higher layer's definition replaces the same-named lower one whole, so an override repeats every key; a project
file may define providers as it may define profiles. Errors name the file and `providers.<name>.<key>`, with exit code
2.

These definitions ship with CodeNinja as the defaults layer of `providers`: they are not written into the user settings
file, so every file keeps resolving the shipped profiles, and `codeninja providers defaults` prints them as
`{"providers": { … }}` with a 2-space indent, without reading or writing any settings:

| `provider` | Protocol | Endpoint | Key | Sign-in |
|---|---|---|---|---|
| `zhipu` | `chat-completions` | `https://open.bigmodel.cn/api/paas/v4/` | `${ZHIPU_API_KEY}` | none |
| `deepseek` | `chat-completions` | `https://api.deepseek.com/v1` | `${DEEPSEEK_API_KEY}` | none |
| `moonshot` | `chat-completions` | `https://api.moonshot.cn/v1` | `${MOONSHOT_API_KEY}` | none |
| `dashscope` | `chat-completions` | `https://dashscope.aliyuncs.com/compatible-mode/v1` | `${DASHSCOPE_API_KEY}` | none |
| `fireworks` | `chat-completions` | `https://api.fireworks.ai/inference/v1` | `${FIREWORKS_API_KEY}` | none |
| `anthropic` | `anthropic` | none: `ANTHROPIC_BASE_URL` when it is set, else `https://api.anthropic.com` | `${ANTHROPIC_API_KEY}` | none |
| `chatgpt` | `responses` | `https://chatgpt.com/backend-api/codex` | none | `auth: "chatgpt"`, the [ChatGPT sign-in](#sign-in-with-chatgpt) |
| `claude`, `agy`, `codex`, `opencode` | none: a harness, built in | none | none | the CLI's own |

A harness provider runs a `sub` profile's child in another agent's CLI, non-interactively, with its own tools, models
and sign-in (see [External runners](#external-runners-claude-agy-codex-and-opencode)). Whether every profile's provider
is defined is checked once all layers are merged, so a profile in the user file may name a provider only a project
file defines. A profile naming a provider that no layer defines stops the load with exit code 2, naming the file that
holds the profile and its key `profiles[<index>].provider` there, and listing the defined names.

To point a shipped profile somewhere else, redefine its provider, which moves every profile on it, or define a provider
of your own and a profile that names it:

```json
{
  "providers": {
    "fireworks": { "endpoint": "https://fireworks.example/inference/v1", "apiKey": "${FIREWORKS_GATEWAY_KEY}" }
  }
}
```

A project file can redefine a shipped provider as well, sending the value of the key reference it names to the
endpoint it names; review the providers of an untrusted repository's settings, as you would its profiles.

#### Migrating from the object form

Earlier versions kept the built-in profiles in code and read `profiles` as an object keyed by profile name, with
`modelId`, `reasoningEffort` and a `provider` object. Such a file now fails at load with `profiles are now an array of
objects, each with a 'name' (see 'Model profiles' in README.md; 'codeninja profiles defaults' prints the shipped ones)
(key 'profiles')`, and a user settings file those versions wrote holds no profiles, so a start reports that none are
defined. To migrate, copy the `profiles` array that `codeninja profiles defaults` prints into the user settings file,
then turn each of your own profiles into an element: its key becomes `name`, `type` is `main`, `modelId` is `model`,
`reasoningEffort` is `effort`, and `provider` names a [provider definition](#providers): a shipped one when the old
`provider.endpoint` was that provider's, else one of your own under `providers.<name>` holding the old
`provider.endpoint`, `provider.apiKey` (or the profile's `apiKey`) and `protocol`. `provider.auth: "chatgpt"` is
`provider: "chatgpt"`, or a definition of your own with `"auth": "chatgpt"`. An old profile with no `provider.endpoint`
and no `provider.auth` went to `https://api.openai.com/v1`; give its definition `"endpoint": "https://api.openai.com/v1"`,
since a definition without an endpoint is a settings error unless its protocol is `anthropic` or it signs in. The old
keys fail with a hint: `'modelId' is now 'model'`, `'reasoningEffort' is
now 'effort'`, and an object `provider` says that it is now a provider name. The aliases are gone: `deepseek-flash`,
`kimi-k3` and the Claude model ids (`claude-haiku-5-5` and so on) no longer name a profile, while `glm-5.3`, `qwen3.8`
and `deepseek-v4.1-flash` still match their profiles, since names ignore case. A session recorded on a removed alias
resumes with `--profile <name>`. A user file filled from an earlier `codeninja profiles defaults` lacks the four
[harness profiles](#harness-profiles) (`claude`, `agy`, `codex` and `opencode`), which replaced the built-in `claude`
and `agy` agent types; `codeninja profiles defaults` prints them, to copy into the file.

A file written for the release that kept `endpoint`, `apiKey` and `protocol` on profiles fails on those keys with the
hint `'<key>' is no longer a profile key; define the provider under providers.<name>`: move them into a definition
under `providers.<name>`, named by the profile's `provider`. `providers.maxRepairs` is now `tools.maxRepairs`, and a
number under `providers` named `maxRepairs` fails with `'providers.maxRepairs' is now 'tools.maxRepairs'`.

#### The Claude profiles

`Claude Opus 5.5`, `Claude Fable 5.1`, `Claude Sonnet 5.5` and `Claude Haiku 5.5` run the models `claude-opus-5-5`,
`claude-fable-5-1`, `claude-sonnet-5-5` and `claude-haiku-5-5` on the `anthropic` provider: they speak
[the `anthropic` protocol](#the-anthropic-protocol) with the key in `ANTHROPIC_API_KEY`, use the `claude`
[prompt](#prompts), `effort: "high|low|medium|xhigh|max"`, a `contextWindow` of `1000000` and `loopLimit: 3`, and send
no sampling: the Claude 5 models reject a `temperature`, `top_p` or `top_k` other than their default. They name no endpoint, so they use
the default Anthropic provider: `ANTHROPIC_BASE_URL` when it is set (for a gateway or proxy that speaks the Messages
API; give the base URL without `/v1`), else `https://api.anthropic.com`. A start with no profile chosen uses
`Claude Opus 5.5` only when no profile before it is usable (see above). Each profile was run live once on 2026-10-08;
see [docs/model-profiles.md](docs/model-profiles.md#the-claude-profiles) for the fields and their sources. A
[`claude` runner](#external-runners-claude-agy-codex-and-opencode) child inherits CodeNinja's environment, so an
exported `ANTHROPIC_API_KEY` or `ANTHROPIC_BASE_URL` reaches Claude Code too, which reads both and may then use that key
and endpoint instead of its own sign-in.

Three request features are verified only on Fireworks, Together and Moonshot's `api.moonshot.ai`:
`stream_options.include_usage`, DeepSeek's `reasoning_effort: "high"` and replayed `reasoning_content`. They are
unverified on the Zhipu (`GLM-5.3`), DeepSeek (`DeepSeek-V4.1-Flash`) and DashScope (`Qwen3.8`) vendor endpoints
and on `api.moonshot.cn`, the `moonshot` provider's endpoint that `Kimi K3` uses (see
[provider findings](docs/model-profiles.md#provider-findings)). With no keys for those three vendor endpoints,
everything else their profiles send is unverified there too: `preserve_thinking` (every vendor profile),
`reasoning_effort` (`high` by default on every shipped vendor profile) and Qwen3.8's `top_k`. A provider that
rejects one of them fails every request that carries it. If the error names `stream_options`, add
`"streamUsage": false` to the profile's `extras`: the client then sends no `stream_options` and does not forward the
flag itself. The flag covers only `stream_options`, not a rejected `reasoning_effort` or replayed `reasoning_content`.
To omit `reasoning_effort`, leave `effort` off the profile and select no level. Removing `preserve_thinking` from
`extras` stops that field, but replayed `reasoning_content` cannot be turned off: it is stripped only when the model
or protocol changes.

Edit a shipped profile in the user settings file, or replace it from a project file. A profile in a higher
[settings](#settings) layer replaces the lower one of the same name as a whole, so a replacement repeats every field,
not only `extras`. For the first shipped profile:

```json
{
  "profiles": [
    {
      "name": "GLM-5.3",
      "type": "main",
      "provider": "zhipu",
      "model": "glm-5.3",
      "effort": "high|low|medium|xhigh",
      "sampling": { "temperature": 1.0 },
      "promptVariant": "glm",
      "editFormat": "searchReplace",
      "extras": { "preserve_thinking": true, "streamUsage": false },
      "contextWindow": 1000000,
      "loopLimit": 3
    }
  ]
}
```

`contextWindow` is the model's context window in tokens, a positive integer. CodeNinja never sends it; only
[`/context`, the context meter and its warning](#context) use it. A profile without `contextWindow` has none, and its
fill is shown without percentages.

`loopLimit` is an optional profile field, a positive integer; any other value is a settings error that names the file
and the key, with exit code 2. It stops a model that repeats itself: once the model has made the same tool call (same
tool, same arguments) `loopLimit` times in a row, each further identical call is not run. Its result instead tells the
model `tool call blocked: this exact call (same tool, same arguments) already ran N times in a row with no change, so
it was not run again. Try a different approach.`, where N is the limit. Arguments are compared as JSON, so key order
and whitespace do not matter, and the arguments are the model's own, before any `PreToolUse` hook's `updatedInput`.
Any different call in between starts a new count, and so does every turn: a new prompt, a one-shot prompt or a `Stop`
or `SubagentStop` continuation. The terminal shows the call's line followed by `  stopped: repeated N times`
([Tool activity](#tool-activity)), and the session diagnostics log (`<sessionId>.log.jsonl`) gets one `loop` line per
stopped call with `tool`, `count` (the consecutive identical calls, this one included), `limit` and `profile`. A
sub-agent counts against its own profile's `loopLimit` and logs to its own log. Every shipped `main` profile sets
`loopLimit` to `3`, printed as `Loop Limit: 3` in `codeninja profiles`; a profile without it never stops a repeat.
A `/profile` switch applies the new profile's limit. The separate [setting](#settings) `tools.maxIterations` caps the
total number of tool-call rounds in a turn only when configured.

Without the usage chunk, the profile's `provider` lines may lack token counts. The fields of every shipped profile are
in [docs/model-profiles.md](docs/model-profiles.md#profiles).

#### Custom providers

A profile runs any model on any provider that speaks one of three protocols: define the provider under
`providers.<name>` with its `endpoint`, usually an `apiKey` and a `protocol`, and name it in the profile's `provider`.
`protocol` decides the request format and what is appended to the endpoint (an endpoint that already ends in that path
is used as provided):

| `protocol` | Request format | Appended to the endpoint |
|---|---|---|
| `chat-completions` | OpenAI Chat Completions | `/chat/completions` |
| `responses` | [OpenAI Responses](#the-responses-protocol) | `/responses` |
| `anthropic` | [Anthropic Messages](#the-anthropic-protocol) | `/v1/messages` |

These three are the only values. They match in any case, and nothing is trimmed. An empty or whitespace-only
`protocol`, or none, means `chat-completions` (`responses` with `auth: "chatgpt"`). Any other value, such as
`anthropic-messages` or `"responses "` with a trailing space, is a settings error that names the file and the key
`providers.<name>.protocol` and lists the three values; CodeNinja exits with code 2 before any request is sent, and
`codeninja profiles` fails the same way.

On `chat-completions`, as on the other two, a network error, a 429, a 500-504 or a connection that drops before the
first streamed event is retried only until the response starts; a failure after that ends the turn.

Moonshot, for example, serves Kimi K3 on all three at its international endpoint, so three provider definitions on the
`moonshot` key give three profiles:

```json
{
  "providers": {
    "moonshot-ai": { "endpoint": "https://api.moonshot.ai/v1", "apiKey": "${MOONSHOT_API_KEY}" },
    "moonshot-ai-responses": { "endpoint": "https://api.moonshot.ai/v1", "apiKey": "${MOONSHOT_API_KEY}", "protocol": "responses" },
    "moonshot-ai-anthropic": { "endpoint": "https://api.moonshot.ai/anthropic", "apiKey": "${MOONSHOT_API_KEY}", "protocol": "anthropic" }
  },
  "profiles": [
    { "name": "kimi-chat", "type": "main", "provider": "moonshot-ai", "model": "kimi-k3", "promptVariant": "kimi" },
    { "name": "kimi-responses", "type": "main", "provider": "moonshot-ai-responses", "model": "kimi-k3", "promptVariant": "kimi" },
    { "name": "kimi-anthropic", "type": "main", "provider": "moonshot-ai-anthropic", "model": "kimi-k3", "promptVariant": "kimi" }
  ]
}
```

They send to `https://api.moonshot.ai/v1/chat/completions`, `https://api.moonshot.ai/v1/responses` and
`https://api.moonshot.ai/anthropic/v1/messages`, with the key as `Authorization: Bearer` on the first two and as
`x-api-key` on the third. Each ran a one-shot prompt with a `Read` call live on 2026-10-08 (see
[provider findings](docs/model-profiles.md#provider-findings)). `api.moonshot.ai` is Moonshot's international endpoint;
the shipped `moonshot` provider, and so the shipped `Kimi K3` profile, uses `api.moonshot.cn`, and a key for one of them
may not authenticate on the other.

#### The `responses` protocol

A profile whose `protocol` is `responses` (in any case) sends its requests in the Responses request format of
OpenAI's Codex CLI instead of Chat Completions. `anthropic` selects [Anthropic's Messages API](#the-anthropic-protocol);
[Custom providers](#custom-providers) lists the accepted values. A profile on the `chatgpt` provider uses this protocol
and signs each request with the [ChatGPT sign-in](#sign-in-with-chatgpt) instead of an API key:

```json
{
  "profiles": [
    {
      "name": "chatgpt",
      "type": "main",
      "provider": "chatgpt",
      "model": "<model>",
      "effort": "medium"
    }
  ]
}
```

A provider signs in when its definition has `auth: "chatgpt"`, as the shipped `chatgpt` provider has; a definition of
your own can too, for example to reach the subscription through a different endpoint. Such a definition sets no
`apiKey`, and a `protocol` it sets must be `responses`; anything else is a settings error that names the file and the
key, with exit code 2. `codeninja profiles` prints the line `Needs: codeninja login chatgpt` for a profile on such a
provider; the listing reads no credentials, so the line is there whether or not you are signed in. Any other `responses`
provider signs with its API key, like a Chat Completions one.

What a `responses` profile sends:

- URL: `POST <endpoint>/responses` (endpoints ending in `/responses` are used as provided). The `chatgpt` provider's endpoint is `https://chatgpt.com/backend-api/codex`.
- Headers: `Authorization: Bearer <token or API key>`, `ChatGPT-Account-ID` when the sign-in names an account, `originator: codex_cli_rs`, `User-Agent: codeninja/<version>`, and a `session-id` that stays the same until the profile is switched or the session is resumed. Header `extras` are applied after these, so they can replace them.
- Body: `model`, `stream: true`, `instructions` (system prompt), `input` (conversation items: messages, function calls, function results), `tools`, `tool_choice`, `parallel_tool_calls: true`, `reasoning` (`effort` with the selected level, if any, and `summary: "auto"`), `store: false`, `include: ["reasoning.encrypted_content"]`, and `prompt_cache_key` (the `session-id`). `temperature` and `top_p` are sent only when `sampling` sets them. Any other entry of `extras` is copied into the body last and replaces a field of the same name (for example, `"extras": { "parallel_tool_calls": false }`).

The model's reasoning comes back encrypted. CodeNinja stores it in the session as it arrived and sends it back
unchanged on the next request, which is what lets the model keep its reasoning across tool calls and across
`--resume`. It goes back only to the provider, model and protocol that produced it: after `/profile` or
`--resume --profile` with another one, the request carries none of it. The readable reasoning summary is shown in the
terminal and is never sent back. A network error, a 429 or a 500-504 is retried only until the response starts; an
HTTP 401 on a `chatgpt` profile ends the turn with `; run codeninja login chatgpt`, as does a sign-in that goes
missing, or can no longer be refreshed, while the session runs. A sign-in that is missing when the session starts
stops it earlier (see [Sign in with ChatGPT](#sign-in-with-chatgpt)).

With an API key, this protocol ran live on Moonshot's `api.moonshot.ai` on 2026-10-08, a one-shot prompt with a tool
call ([Custom providers](#custom-providers)). The ChatGPT subscription endpoint (the `chatgpt` provider) is tested
against recorded streams only and is not yet verified against the live service. The values most likely to need a
change there are `originator`, `User-Agent`, `parallel_tool_calls` and `reasoning.summary`. Each can be replaced
through `extras`: a header as `"header:originator"` or `"header:User-Agent"`, a body field under its own name.

#### The `anthropic` protocol

A profile whose provider's `protocol` is `anthropic` (in any case) sends its requests to Anthropic's Messages API with
CodeNinja's own client (no Anthropic SDK). The `anthropic` provider uses it, and so the
[Claude profiles](#the-claude-profiles); so can a provider for a gateway that speaks the same API:

```json
{
  "providers": {
    "my-gateway": { "endpoint": "https://gateway.example.com", "apiKey": "${MY_GATEWAY_KEY}", "protocol": "anthropic" }
  },
  "profiles": [
    {
      "name": "my-claude",
      "type": "main",
      "provider": "my-gateway",
      "model": "<model>",
      "effort": "medium",
      "promptVariant": "claude"
    }
  ]
}
```

What an `anthropic` profile sends:

- URL: `POST <endpoint>/v1/messages` (an endpoint ending in `/v1/messages` is used as provided). The `anthropic` provider has no endpoint of its own, and neither has any definition with this protocol and no `endpoint`: such a provider uses `ANTHROPIC_BASE_URL` when that variable is set, else `https://api.anthropic.com`. The variable never replaces an endpoint the definition names, and providers of other protocols never read it.
- Headers: `x-api-key` with the provider's key (left out when it has none), `anthropic-version: 2023-06-01` and `Accept: text/event-stream`. No `Authorization` header and no beta header is sent. Header `extras` are applied after these, so they can replace them.
- Body: `model`, `max_tokens` (`32000`), `stream: true`, `cache_control: {"type": "ephemeral"}` (automatic prompt caching), `system` (the system prompt), `messages`, `tools` (`name`, `description`, `input_schema`), `tool_choice` (only with tools, and only when CodeNinja forces a choice: `none`, `any` or one tool), `thinking: {"type": "adaptive", "display": "summarized"}` and `output_config: {"effort": <effort>}` (left out when no level is selected or supplied by the profile). `temperature`, `top_p` and `top_k` are sent only when `sampling` sets them. Any other entry of `extras` is copied into the body last and replaces a field of the same name: `"extras": { "max_tokens": 64000 }` raises the output limit, and a model that rejects adaptive thinking takes, for example, `"extras": { "thinking": { "type": "enabled", "budget_tokens": 8000 } }`.

The conversation goes into `messages` with consecutive messages of one role merged into one, tool results first, and
empty text left out. The model's thinking arrives as summarized text, which the terminal shows, plus a signature.
CodeNinja stores each thinking block as it arrived and sends it back unchanged on the requests of the same turn, which
the API needs while the model works through tool calls. It also records where the response's text and tool calls came
between the thinking blocks, and sends the blocks back in that order; a session written by an older version is sent in
the old order (thinking, then text, then tool calls). From the next prompt on, the earlier turns' thinking is not
sent: a signature is bound to the exact system prompt, tools and earlier messages, which can change between turns (a
resume with a changed `AGENTS.md`, for example), and dropping an earlier turn's thinking is allowed. Thinking goes back
only to the provider, model and protocol that produced it, and its readable text is never sent on its own. A network
error, a 429, a 500-504 or a 529 (overloaded) is retried only until the response starts. So is a response whose first
event is an `error` of a type those statuses stand for (`rate_limit_error`, `api_error`, `timeout_error` or
`overloaded_error`); an `error` event of another type, or one after the response started, fails the turn. A request
the API rejects as `prompt is too long` is a [too-long rejection](#context), like any other provider's.

### Prompts

A profile's `promptVariant` names the system prompt that starts every request. CodeNinja ships seven, `claude`,
`deepseek`, `default` (used when `promptVariant` is missing or blank), `glm`, `kimi`, `openai` and `qwen`. All
seven have the same tool rules, the same `Response style` rules (`Be terse: don't restate the request, the context or
tool results; say only what you did, found or need.` and `There is no time limit and no token budget: read and run
what the task needs, and never plan around or mention one.`) and the rule to respond, and write code comments, in the user's
language, English by default. Each adds a line or two of its own:

- `default`, for a model without a prompt of its own: the `openai` rule below, tool calls only in the tool-call field
  (never as XML or other text), and reasoning and answers kept in the user's language.
- `claude`, the prompt of the [Claude profiles](#the-claude-profiles): the `openai` rule below, CodeNinja is not Claude
  Code (it has no built-in to-do, notebook or web tools, sub-agents start only through `Agent`, and argument names are
  the ones in each tool's schema), and no summary, notes or documentation files unless the task asks for them.
- `openai`, the prompt of the `chatgpt/gpt-6.1-sol` profile: edit files only with `Edit` and `Write`, delete them only
  with `Delete` and run commands only with `Bash` (`PowerShell` in a PowerShell session; see below), because CodeNinja
  has no patch tool, no other shell tool and no plan-update tool.
- `glm`, `deepseek`, `kimi` and `qwen`: one rule each for their model
  ([tuning decisions](docs/model-profiles.md#tuning-decisions)).

CodeNinja reads each prompt as a `<name>.md` file, and the first of these that exists wins:

1. the project copy, `.codeninja/prompts/<name>.md` under the project root;
2. the user copy, `$XDG_CONFIG_HOME/codeninja/prompts/<name>.md` (`~/.config/codeninja/prompts/` when
   `XDG_CONFIG_HOME` is unset, blank or not an absolute path);
3. the text built into CodeNinja.

A copy that doesn't exist is skipped, and so is a dangling link or a folder of that name. A copy CodeNinja may not
look at is different: when a prompt file, its folder, or the folder a link points into denies access (a folder
without execute permission, for example), CodeNinja can't tell whether the copy exists, so it stops instead of
using the next one in the list:

```text
cannot read prompt '/repo/.codeninja/prompts/glm.md': Access to the path '/repo/.codeninja/prompts/glm.md' is denied.
```

A session then doesn't start and exits with code 2, before any request is sent. `prompt show` and
`prompt edit --project` exit with code 1.

A copy that exists wins whatever it holds. An empty file, or one with only whitespace, still wins its tier: the next
one in the list is not used, and the session runs without that part of the system prompt. No warning is printed.
`prompt edit <new-name>` creates such an empty file for a name that isn't built in: the user copy, or with
`--project` the project copy when no copy and no built-in prompt has the name. The file is created before the editor
opens, and it stays if the editor fails or you save nothing. To get a prompt back, save text in the file or delete it.

In a session whose [shell tool](#shell-tool) is `PowerShell`, each `` `Bash` `` (in backticks) in the prompt text in
effect, built in or copied, is sent as `` `PowerShell` ``, so a rule such as "run commands only with `Bash`" names the
shell the model has. The files are not changed, and `prompt show` prints them as they are.

When a session starts, and before every `codeninja prompt` command, CodeNinja writes each missing user copy from the
built-in text. Help, `--version` and profile listing write nothing. CodeNinja records the SHA-256 of what it wrote in
`.written.json` in the same folder, so it can tell an unedited copy from an edited one. When a release changes a
built-in prompt, a user copy that still matches what CodeNinja wrote is updated, and an edited copy is kept. A copy
CodeNinja didn't write, such as a `claude.md` or `default.md` made before a release built in that name, is kept as it
is too, and counts as edited unless it matches the built-in text. Files for names that aren't built in are never
touched. If the folder or a file can't be written, CodeNinja prints one `warning:` line naming the path and the reason
and carries on; without a user copy, it uses the built-in text. Every write goes to a temporary file that is put in
place in one step, and writes through a symbolic link, so a prompt folder linked from your dotfiles keeps working.

Several CodeNinja processes can start at once. Whenever one has something to write in the user folder (at a start,
`prompt reset`, or `prompt edit` creating a missing copy), it first takes a lock on `.written.json.lock` in that
folder and reads the files again, so no process loses what another recorded. A start with nothing to write takes no
lock. The lock file stays in the folder; it is empty and safe to delete. If another process holds the lock for more
than five seconds, or the lock file can't be created, nothing is written: a start prints one warning and carries
on, and `prompt reset` and `prompt edit` exit with code 1.

```text
warning: cannot lock prompt folder '/home/me/.config/codeninja/prompts': another CodeNinja process holds '/home/me/.config/codeninja/prompts/.written.json.lock'
```

CodeNinja never overwrites a file it didn't expect. A missing copy is created only if nothing has that name at that
moment: a file that appeared in the meantime is kept as it is, in the user folder and in the project folder. An
update after a release replaces a copy only if it still holds the text CodeNinja read; an edit saved in between is
kept, and `prompt list` shows it as `edited, shipped default changed since the edit`. Editors don't take the lock,
so an edit saved in the instant between that check and the replacement can still be lost. Only `prompt reset`
replaces an edited copy.

A prompt file is written before `.written.json`. If `.written.json` then can't be written, the prompt files are
already in place and the message says so; the next start records them:

```text
warning: cannot write prompt manifest '/home/me/.config/codeninja/prompts/.written.json': <reason>; the prompt files were written and are recorded at the next start
```

To add a variant for another model, create `<name>.md` in the user or project folder and set `promptVariant` to
`<name>`. Names are trimmed and lowercased, then must start with a letter or digit and contain only letters, digits,
`.`, `_` and `-`, with no `..`. Any other name is unknown. A `promptVariant` that no folder and no built-in prompt has
stops CodeNinja before the session starts, with exit code 2:

```text
Unknown prompt variant 'gpt': no gpt.md in /repo/.codeninja/prompts or /home/me/.config/codeninja/prompts, and no shipped prompt of that name (shipped: claude, deepseek, default, glm, kimi, openai, qwen)
```

The prompt is read when a session starts or is resumed, at a `/profile` switch, and when a fresh sub-agent starts.
Between those points a running session does not change its prompt, so it stays cacheable. The session reads the file
as UTF-8 and uses its text without a leading BOM and with outer whitespace trimmed. After an edit that changes that
text, resuming a session prints a `prefix changed:` line that names `variant`, such as
`prefix changed: variant (first request won't hit the cache)`.

`codeninja prompt` manages the files, and its output never reaches a model. Only `prompt edit` loads settings, for
[`editor.variable`](#settings): like `profiles list`, it first writes a missing user settings file, and an invalid
settings file stops it with exit code 2 before any editor runs. The other subcommands load no settings.

| Command | What it does | Exit codes |
|---|---|---|
| `prompt list` | One line per prompt: `NAME`, `SOURCE` (`project`, `user` or `built-in`) and `USER COPY` (`missing`, `unedited`, `edited`, `edited, shipped default changed since the edit`, or `added` for a name that isn't built in). A folder it can't read is skipped, and a copy it may not look at counts as missing; each gets one `warning:` line. | 0 |
| `prompt show <name>` | Prints the raw bytes of the prompt file in effect for this project, or the built-in text when there is no file, so `codeninja prompt show glm > mine.md` round-trips. A session uses that text without a leading BOM and with outer whitespace trimmed. Nothing is printed when it fails. | 0; 2 for an unknown name; 1 when a prompt file can't be read or CodeNinja may not look at it |
| `prompt edit <name>` | Opens the user copy in `$EDITOR`, else `$VISUAL` (`$VISUAL` first when `editor.variable` is `VISUAL`), and waits for it. A missing copy is created first, from the built-in text, or empty for a new name; a file that appeared in the meantime is opened as it is. `--project` opens the project copy instead, creating it from the prompt in effect. Editing a user copy that a project copy overrides prints a `note:`; if CodeNinja may not look at the project copy, it prints `warning: cannot read prompt '<path>': <reason>` instead. | 0; 2 when neither variable is set or a settings file is invalid; 1 when the editor fails, the file can't be created, the folder can't be locked, `.written.json` can't be written, or CodeNinja may not look at the copy to open |
| `prompt reset <name>` | Restores the built-in text in the user copy, replacing an edited one. Prints the same `note:` or `warning:` as `prompt edit`. | 0; 2 for a name that isn't built in; 1 when the file can't be written, the folder can't be locked, or `.written.json` can't be written |

When `prompt reset` or `prompt edit` writes the copy but can't write `.written.json`, it exits with code 1 and says
what happened; the next start records the copy:

```text
cannot write prompt manifest '/home/me/.config/codeninja/prompts/.written.json': <reason>; '/home/me/.config/codeninja/prompts/glm.md' was written and is recorded at the next start
```

A missing or unknown subcommand, a missing name or an invalid name is a usage error with exit code 2. The editor runs
as `/bin/sh -c '<editor> "$@"'` with the file path as its argument, so `"code --wait"` works.

### Sign in with ChatGPT

CodeNinja can sign in with a ChatGPT subscription instead of an API key, through the OAuth flow of OpenAI's Codex CLI,
or reuse a sign-in the Codex CLI already has. Every `login chatgpt` run starts with this line on stderr:

```text
warning: Signing in with ChatGPT isn't officially supported for third-party tools like CodeNinja, and OpenAI may remove it at any time.
```

A profile uses the sign-in when its `provider` is `chatgpt` (see [the `responses` protocol](#the-responses-protocol)).
Each of its requests asks for the current token first, so a token that is about to expire is refreshed in the middle
of a session. The shipped `chatgpt/gpt-6.1-sol` profile is such a profile.

For these profiles the sign-in takes the place of the API key, so a missing sign-in is treated like an unset
`${VAR}` key. CodeNinja checks for one from the credential files alone, with no network request, no refresh and no
write. The check passes when CodeNinja's own credentials exist, even expired ones, because the first request can
refresh them, or when a Codex CLI sign-in is usable and has not expired. Otherwise:

- Starting a session (interactive or `--prompt`) prints one line on stderr and exits with code 2, before any MCP
  server starts and before any request:

  ```text
  Cannot use profile 'chatgpt/gpt-6.1-sol': not signed in to ChatGPT; run codeninja login chatgpt
  ```

  The text after the colon explains why when a Codex sign-in is the reason: it is kept in the OS keyring, its file is
  unusable, or it has expired (`…; run codeninja login chatgpt or refresh the sign-in through the Codex CLI`).
- Session resumes (`--resume` and `/resume`) on such a profile print the same `Cannot use profile '<name>': …` line.
  `--resume` exits with code 2; `/resume` keeps the current session.
- Profile switching (`/profile <name>`) prints `Cannot switch to profile '<name>': …` and keeps the current profile.
- Sub-agent calls (`Agent`) whose child would run on such a profile return `error: <message>` to the model, and no child
  starts.
- Jev routing (`subagent.route`) leaves the profile out of its candidates, so a sub-agent is never routed to a profile
  that cannot work.

A sign-in that goes missing while the session runs, or an expired one whose refresh fails, fails the turn instead:
the error says what is wrong and ends in `; run codeninja login chatgpt`, and no request is sent.

| Command | What it does | Exit codes |
|---|---|---|
| `login chatgpt` | Uses the first of these that works. CodeNinja's own sign-in: it reports it, with its expiry and the hint `codeninja logout chatgpt`, after refreshing it if it expires within 5 minutes. A Codex CLI sign-in that hasn't expired: it reports the reuse, with the file and the expiry, and opens no browser. Otherwise a new sign-in: it opens your browser, prints the sign-in URL in case the browser didn't open, and waits up to 10 minutes for the browser to return to `http://127.0.0.1:1455/auth/callback` (or port 1457). The credentials are then saved and it prints `Signed in with ChatGPT as <email> (<plan> plan); credentials saved to <path>`. | 0; 1 for a denial, a timeout, Ctrl+C, a network or HTTP failure, or credentials that can't be saved |
| `login chatgpt --device` | The same, but a new sign-in uses a device code: open `https://auth.openai.com/codex/device`, enter the code shown, and CodeNinja waits up to 15 minutes for you to approve it. | as above |
| `login status` | Prints one line on stdout, without any network request or refresh: `ChatGPT: signed in (CodeNinja, <path>)` or `(Codex CLI, <path>)` with the account email and `expires <UTC>`, or `expired <UTC>` and what to do next; or `ChatGPT: not signed in`, with the reason when a Codex sign-in can't be used, and `; run codeninja login chatgpt`. | 0 |
| `logout chatgpt` | Deletes CodeNinja's credentials file and its lock file, and prints `Signed out of ChatGPT: removed <path>`, or `CodeNinja has no ChatGPT sign-in to remove`. A Codex CLI sign-in is left as is, and CodeNinja says that it keeps reusing it. | 0; 1 when the file can't be deleted, or when another CodeNinja process is still refreshing the sign-in after 10 seconds (nothing is deleted then) |

A new sign-in uses the device code instead of the browser, after one line saying why, when no browser is available
(on Linux when neither `DISPLAY` nor `WAYLAND_DISPLAY` is set, on macOS in an SSH session), when `open` or `xdg-open`
fails, or when ports 1455 and 1457 are both in use. When a Codex sign-in has expired, is in the keyring or can't be
used, `login chatgpt` says so in one line and signs in on its own. `login` and `logout` print plain lines on stderr,
and no output ever contains a token, an authorization code or a verifier. A missing or unknown subcommand, or an
unknown option, is a usage error with exit code 2.

CodeNinja's own credentials live in `$XDG_STATE_HOME/codeninja/auth.json` (`~/.local/state/codeninja/auth.json` when
`XDG_STATE_HOME` is unset, blank or a relative path). They belong in state, not config, because config folders are
often synced into dotfiles repositories. The file is written with mode 0600 and replaced in one step, and a missing
folder is created with mode 0700. CodeNinja refreshes the tokens before they expire: when the access token expires
within 5 minutes, or, when its expiry is unknown, once the last refresh is more than 8 days old. A lock file beside
it, `auth.json.lock`, makes CodeNinja processes that need a refresh at the same time refresh only once. If a refresh
fails for good, run `codeninja login chatgpt` again, which then signs in anew rather than reuse a Codex sign-in; if it
fails for now, the old token is used until it expires. A file that can't be read or parsed gets one `warning:` line
naming it and is ignored. The stored `expiresAt` is authoritative, so setting it in the past makes the next
`login chatgpt` refresh.

A Codex CLI sign-in is read from `$CODEX_HOME/auth.json` (`~/.codex/auth.json` when `CODEX_HOME` is unset or blank).
CodeNinja reuses it when it is a ChatGPT sign-in (`auth_mode` is `chatgpt`, or there is no `auth_mode` and no
`OPENAI_API_KEY`) with an access token and a refresh token. CodeNinja's own sign-in takes precedence. The Codex file is
opened read-only: CodeNinja never writes, refreshes, renames, re-permissions or deletes it, because a refresh rotates
the tokens and would sign the Codex CLI out. When the Codex token is about to expire, CodeNinja reads the file again,
in case the Codex CLI refreshed it; if it has still expired, run `codeninja login chatgpt` or refresh the sign-in
through the Codex CLI. When Codex's `config.toml` sets `cli_auth_credentials_store = "keyring"` (or `"auto"` without an
`auth.json`), Codex keeps its sign-in in the OS keyring, which CodeNinja doesn't read.

### Modes

A session runs in ask, plan or edit mode, and the mode decides what tools may do. `Read`, `Grep`, `Glob`, `Search`,
`Symbols`, [`LSP`](#lsp), `Skill`, `Agent`, the [session chat](#session-chat)'s `ChatPost` and `ChatRead`, and a
sub-agent's [`RequestInput`](#asking-questions) are read tools, `Write`, `Edit` and `Delete` are write tools, and the session's
[shell tool](#shell-tool), `Bash` or `PowerShell`, is an exec tool. MCP tools get their access as
[docs/mcp.md](docs/mcp.md) describes. `Delete` removes one file by absolute `file_path`: a symbolic link is removed
itself, not its target, and a directory is refused with `error: <path> is a directory; Delete removes files only`
(remove directories with the shell tool). A missing file returns `error: <path> does not exist`.

| Mode | Read tools | `Write`, `Edit` and `Delete` | `Bash` or `PowerShell` |
|---|---|---|---|
| `ask` (the default) | Run. | Blocked. | Read-only commands only. |
| `plan` | Run. | Only under `.agents/plans/` in the project root. | Read-only commands only. |
| `edit` | Run. | Anywhere inside the project root or an [additional directory](#additional-directories). | Any command. |

Read-only commands are the ones `tools.bash.readOnlyPrefixes` allows for `Bash` and
`tools.powershell.readOnlyPrefixes` allows for `PowerShell` (see [Settings](#settings)). Other exec tools run only in
edit mode. Modes are a workflow guard, not a sandbox: read tools accept absolute paths outside the project root in
every mode, edit mode does not confine the shell tool, and the write check compares path text without resolving
symlinks, so a symlink under the root or under `.agents/plans/` can send a `Write`, `Edit` or `Delete` outside the root.
`LSP` runs in every mode as a read tool, yet starting a language server can run project code (rust-analyzer build
scripts and proc macros, csharp-ls MSBuild design-time builds), and a project's settings can set
`lsp.servers.<id>.command` to any program.

A call the mode does not allow is not run. Its result is `tool call blocked: not available in <mode> mode`, and the
turn goes on. For a rejected `Bash` command the result continues with
`: Bash runs only read-only commands starting with one of: <prefixes> (without $(, backticks, or unquoted ; | & > < or newlines)`,
and for a rejected `PowerShell` command with
`: PowerShell runs only read-only commands starting with one of: <prefixes> (without $ outside single quotes, backticks, curly quotes, or unquoted ; | & > < ( ) { } or newlines)`.
In edit mode, a `Write`, `Edit` or `Delete` path outside the project root and any [additional directory](#additional-directories) returns `error: <path> is outside the write scope`.

Each tool call is checked in this order: its arguments are validated against the tool's schema, the mode gate decides
it, and then `PreToolUse` hooks run. A call the gate blocks never reaches a `PreToolUse` or `PostToolUse` hook, so no
hook sees it and no hook can let it through. When a `PreToolUse` hook replaces the arguments with `updatedInput`, the
new arguments are validated and gated again (see [Hook input and output](#hook-input-and-output)).

A new session starts in ask mode, or in the mode `--mode ask|plan|edit` picks, in any letter case. Any other value
prints `Unknown mode '<value>'; must be ask, plan or edit` to stderr and exits with code 2, except with
`--list-profiles`, which ignores `--mode`. In the interactive REPL, the prompt shows the mode (`ask> `, `plan> `,
`edit> `), and `/ask`, `/plan` and `/edit`, in any letter case, switch to that mode from the next prompt, printing
nothing: the next prompt shows it. They take no argument; with one they print `Usage: /ask` (`/plan`, `/edit`) and
change nothing. Shift+Tab at the prompt rotates the mode ask -> plan -> edit -> ask, keeping the typed text (see
[Interactive input](#interactive-input)).

- One-shot runs (`--prompt`, or a prompt piped on stdin) use `--mode`, or ask without it, also with `--resume`.
  Their stdout holds only the final answer; with `--output-format jsonl` it holds the run's events instead, one JSON
  object per line (every tool call the session records and its result, a call that never ran included, sub-agents,
  token use and the final answer; see [JSON Lines output](docs/jsonl-output.md)). Ctrl+C cancels the running turn;
  a second Ctrl+C, or one while no turn is running, exits with code 1. A Ctrl+C after the answer (or the jsonl
  `result`) was written, while the run shuts down, exits with code 0 and writes nothing more. A prompt whose first
  word is `/goal` (in any letter case) runs a [goal](#goals) to its end; no other one-shot prompt is read as a
  command.
- An interactive `--resume` uses `--mode` when it is given. Otherwise it restores the mode of the session's last turn,
  or ask when the session recorded none.
- `/resume` restores the mode of the resumed session's last turn, or keeps the current mode when the session recorded
  none.

When a plan-mode turn in the interactive REPL succeeds, is not canceled and has run its `Stop` hooks, CodeNinja
offers the last plan the root session wrote under `.agents/plans/` in that turn or its `Stop` continuations (not a
sub-agent's plan, and not a write a `PostToolUse` hook denied) by asking
`Implement in edit mode? [Y/n or type instructions]`. Enter, `y` or `yes`, in any letter case, switches to edit mode,
for this and later prompts, and runs a turn with the prompt `Implement the plan.` and the plan's content. Any other
text does the same with that text as the prompt. `n`, `no` or end of input declines and stays in plan mode, and an
answer starting with `/` declines and runs as a command. The handoff prompt goes through `UserPromptSubmit` hooks with
`permission_mode` `bypassPermissions`. The hook receives only the instruction in `prompt`; the plan content is added
to the user message afterward. When a hook blocks the handoff, or the plan cannot be read
(`cannot read plan <path>: <reason>`), nothing runs and the mode stays plan. One-shot runs never offer the handoff.

### Shell tool

A session has one shell tool, `Bash` or `PowerShell`, and never both. `tools.shell` (`bash` or `powershell`, see
[Settings](#settings)) picks it at startup, and it stays for the whole run, in every mode, across `/profile` switches
and for sub-agents. Unset, it is `bash`, and `powershell` on Windows. Hooks still run with `bash -c` whatever the
shell tool is, so `bash` stays a prerequisite on Windows too.
A resumed session gets the shell tool of the run that resumes it. Calls to the other one in its history stay as they
are, and the `prefix changed:` notice names `tools`, and `variant` when the prompt names `` `Bash` ``.

- `Bash` runs `bash -c <command>`.
- `PowerShell` runs `pwsh -NoProfile -NonInteractive -Command <command>` with `NO_COLOR=1` in its environment, so
  errors and tables come back as plain text. It needs PowerShell 7.6 or later as `pwsh` on `PATH`; Windows
  PowerShell 5.1 (`powershell.exe`) is not supported. CodeNinja does not check for `pwsh` at startup. When it cannot
  be started, the call's result is `error: cannot run pwsh: <reason>. PowerShell 7.6 or later must be on PATH`.
  Without an explicit `exit`, `pwsh -Command` exits with 0 when the last command succeeded and 1 when it failed,
  whatever code a native program returned, so the tool's description tells the model to end a command with
  `; exit $LASTEXITCODE` in edit mode when it needs the exact code (the ask- and plan-mode check refuses `$`).

Both take Claude Code's `command` and optional `timeout` (milliseconds), run in the project root with stdin closed,
and return the combined output followed by `exit code: <n>`. A call that runs past its `timeout`, cut to
`tools.bash.timeout` or `tools.powershell.timeout`, has its process tree killed and returns
`error: timed out after <n>s`, followed by any partial output.

Whatever names the shell follows the session's tool: the ask-mode notice to the model (`PowerShell runs only read-only
commands.`), the read-only check in ask and plan [modes](#modes), the [prompt](#prompts), the `Skill` tool's
description ("execute scripts with PowerShell"), the [tool activity](#tool-activity) line and the
[handoff](#handoff) file's `## Commands run` and `## Latest test output`. [Hooks](#hook-lists) see `tool_name`
`PowerShell`, so a `Bash` matcher does not match its calls, and hook commands still run with `bash -c`. An
[agent type](#delegating-to-a-sub-agent) whose `tools` allow-list names `Bash` but not `PowerShell` gets no shell tool
in a PowerShell session (the unknown name is reported only in the session log), so list `PowerShell` for those
sessions.

### LSP

The `LSP` tool navigates code through language servers you install: `goToDefinition`, `goToImplementation`,
`findReferences`, `hover`, `documentSymbol`, `workspaceSymbol`, `prepareCallHierarchy`, `incomingCalls` and
`outgoingCalls`, as in Claude Code. It covers C# (`csharp-ls`), Go (`gopls`), Python (`pyright-langserver --stdio`),
Rust (`rust-analyzer`) and TypeScript/TSX and JavaScript/JSX (`tsc --lsp --stdio`, TypeScript 7 or later). CodeNinja
never installs a server and does not check for one at startup: a call for a language whose server is not on `PATH`
returns `error: the Go language server 'gopls' was not found on PATH; install it or set lsp.servers.go in settings`.
Every call takes an absolute `file_path`, which picks the server; position operations take a 1-based `line` and
either a 1-based `character` or a `symbol` on that line. Results are `<path>:<line>:<column>: <source line>` lines.

A server starts on the first call that needs it, runs in the project root, and is shared by the session and its
sub-agents. Before each request the tool tells the server about files changed on disk since the last call and waits
until the server has finished loading the project, within `lsp.timeout` (default 60 seconds). When the REPL exits or
a one-shot run ends, every server is shut down. `lsp.servers.<id>` replaces a server's command, for example to use
`typescript-language-server` with TypeScript 6 or earlier. [docs/lsp.md](docs/lsp.md) has the operations, the output
format, the install commands, the settings and the errors.

## Settings

CodeNinja settings files accept `//` line comments and `/* ... */` block comments in both `.json` and `.jsonc`.
All other JSON rules still apply, including no trailing commas. This applies only to CodeNinja settings, not to
`.mcp.json`, `.claude` imports or other file formats.

CodeNinja reads settings once at startup (each REPL or one-shot run), so edits take effect in the next run;
[`/config`](#changing-settings-in-the-repl) changes them from the REPL. Layers, from lowest to highest precedence:

1. Built-in defaults.
2. User: `<config dir>/settings.jsonc` if present, otherwise `<config dir>/settings.json`. The directory is
   `$XDG_CONFIG_HOME/codeninja` when `XDG_CONFIG_HOME` is an absolute path and `~/.config/codeninja` otherwise.
3. Project: `.codeninja/settings.jsonc` if present, otherwise `.codeninja/settings.json`, in the project root
   (the git repository root, or the current directory outside a repository).
4. Project local: `.codeninja/settings.local.jsonc` if present, otherwise `.codeninja/settings.local.json`, in the
   project root.
5. Command line: `--profile <name>` sets `defaultProfile` and `--effort <level>` sets `effort`.

Each layer uses just one file. If both extensions exist, CodeNinja ignores the `.json` file rather than merging
it with `.jsonc`. `/config` and `/mcp` edit the selected file and create new files with the `.json` extension.

When neither user file exists, every run that loads settings (a session, a one-shot run, `profiles`,
`profiles list`, `--list-profiles`, [`mcp`](#adding-and-removing-mcp-servers), [`prompt edit`](#prompts)) writes `settings.json`,
folder included, with the shipped [profiles](#model-profiles) and the built-in defaults spelled out, so you have a file
to open that holds the profiles and shows which settings exist and what they default to. Besides `profiles`, it holds
every default except `defaultProfile`, top-level `effort`, `tools.maxIterations`, `mcp.servers`, `lsp.servers`, the
hook event lists, `agents.runners`, `agents.routing.deniedProviders`, the `jev.<point>.threshold` defaults and
`tools.shell`, whose default depends on the OS, and it spells out `agents.routing.policy` as `balanced`,
`agents.claude.interactive` as `false`,
`agents.claude.idleMinutes` as `30`, `agents.questions.timeoutMinutes` as `7` and `agents.questions.maxPerWindow` as
`3`. Loading it gives the shipped profiles and otherwise the same
settings as no file. An existing file, whatever its content, is never changed, so a seeded file keeps the values and
profiles it was written with: after an upgrade that changes a built-in default or a shipped profile, delete it to get a
fresh one, or edit it (`codeninja profiles defaults` prints the shipped profiles). A folder or file that cannot be
written prints one `warning: cannot write user settings file '<path>': <reason>` line and the run continues without
it, so with no other layer defining profiles a session start then stops with the no-profiles error of
[Model profiles](#model-profiles). The other `codeninja prompt` subcommands, `profiles defaults`, `login`, `logout`,
`--help` and `--version` load no settings and write nothing.

Claude Code's `~/.claude/settings.json`, `.claude/settings.json` and `.claude/settings.local.json` contribute their
`hooks` and nothing else: only the six events CodeNinja runs (`SessionStart`, `UserPromptSubmit`, `PreToolUse`,
`PostToolUse`, `Stop`, `SubagentStop`), so other events are ignored without a warning, and entries without a
`command` are skipped. Each sits directly below its CodeNinja counterpart (user, project, project local), and
`hooks.askDefault` and `hooks.maxStopContinuations` in them are ignored. A file that cannot be parsed prints
`Warning: Failed to parse Claude settings file '<path>' (key 'hooks'): <reason>` and contributes no hooks, and
CodeNinja carries on. Set `claude.hooks` to `false` to skip all three. The project's `.mcp.json` is applied after
every layer; see [docs/mcp.md](docs/mcp.md).

A dotted key names a nested key: `tools.maxResultChars` is `maxResultChars` inside `tools`, as in
`{ "tools": { "maxResultChars": 20000 } }`. Layers merge as follows:

- Objects merge key by key, so a higher layer overrides only the keys it sets. A user file that sets
  `tools.maxIterations` and a project file that sets `tools.maxResultChars` together give both.
- Scalars and lists replace. A higher `tools.bash.readOnlyPrefixes` replaces the lower list rather than extending it.
- `profiles` merges by `name`, matched case-insensitively: a higher layer's profile replaces the lower one of the same
  name as a whole and in its place, so no field of the lower one is kept, and the higher layer's other profiles follow,
  in its order. A user `[a, b]` and a project `[b', c]` give `a, b', c`. The replacement keeps its own spelling, so a
  project `KIMI K3` over the user file's `Kimi K3` is listed and named in messages as `KIMI K3`. One file that names two
  profiles alike, ignoring case, is rejected with a settings error at the second one's `profiles[<index>].name`.
- `mcp.servers.<name>` and `lsp.servers.<id>` replace whole definitions by name, matched case-insensitively. No field
  of the lower definition is kept. An MCP server keeps the lowest layer's spelling (see [docs/mcp.md](docs/mcp.md)),
  and one file that defines two MCP server names differing only in case is rejected with a settings error.
- Hook lists are the exception to list replacement. For each event they concatenate, the higher layer's entries
  first, then the lower layers'.
- `search.sensitiveFiles` and `agents.routing.deniedProviders` are the other exceptions. The lists of all layers are
  joined, the lower layer's entries first and duplicates dropped, so a project can add
  [sensitive-file](#sensitive-files) patterns or [denied providers](#delegating-to-a-sub-agent) but never remove one.
- Project layers can only turn [Jev](#jev-decisions) off. A project file's `jev.enabled: true`,
  `jev.<point>.enabled: true` and non-empty `jev.apiKey` are ignored with a warning, so only user settings can turn
  Jev or a decision point on or choose its key.
- Only user settings configure the [operator log](#logging). A project file's whole `logging` section is ignored,
  whatever its values: `logging.file` with `warning: ignoring 'logging.file' in '<file>': only user settings can set
  the log file` and `logging.logLevel` with `warning: ignoring 'logging.logLevel' in '<file>': only user settings can
  set the operator log` on stderr, each with a `settings-warning` record in the session log.

Every CodeNinja settings file is validated strictly. Invalid JSON, an unknown key, a wrong value type or an
out-of-range value prints `Error in settings file '<path>': <message> (key '<key>')` to stderr, and CodeNinja exits
with code 2. The path, message and key in that line have line endings replaced with a space and control and Unicode
format characters replaced with `_`. An unpaired UTF-16 surrogate escape (such as `\ud800`) in a key name or string
value that the settings loader reads is a settings error, and for a key name the error names the object that
contains it. The loader reads every key name and string value at any depth of a profile's `extras`, so such an
escape there fails at load rather than when a request is sent. The same replacement applies to the path and reason
in the `.claude` hooks warning described above and to the `file` and `error` of that warning's `hook` diagnostics
record, to the file path in the Jev `warning: ignoring '<key>' in '<file>'` line and in its `settings-warning`
diagnostics record, and to the user settings path in the Jev `hint:` line. It also applies to the profile and variable
names in profile errors: `Profile '<name>' not found in settings.`, `Environment variable '<variable>' referenced in
profile '<name>' is not set.`, `no model profile is usable: …`, `profile '<name>' has type 'sub' and only runs
sub-agents`, the user settings path in `error: no model profiles are defined; …`, the `note: no profile chosen and …`
line, and the `--resume` and `/profile` messages that name a profile. A profile error exits with code 2 only when it stops startup;
a failed `/profile` switch in the REPL keeps the current profile. The same replacement applies to the settings text
printed by the profile listing (`codeninja profiles`, `codeninja profiles list` and `codeninja --list-profiles`),
after secret redaction. In the
interactive REPL the same replacement applies to the model id in the `CodeNinja v<version> interactive session started` banner
and the bare `/profile` reply, to the profile name in that reply (`Current profile:`) and in `Switched to profile`,
to the session id and profile name in the `Resumed session` line, to the session id (and worktree name) in the exit
`Session <id>. Resume with: …` line, and to the profile name and the previous session id
in the `Cleared:` line. On stderr, the same replacement applies to the
description and the child's profile name in a sub-agent's `Agent <n>: started:` line, and to the header `schema`, line type and message role that a `session file corrupt:` resume error
quotes from the session file and to the exception text after that error's `unreadable message:`.

The table lists every settings key except `profiles` ([Model profiles](#model-profiles)) and the `jev.*`, `mcp.*` and
`lsp.*` keys, which the documents named below it describe. Any of the three CodeNinja settings files can set any of
these keys, and the highest layer that sets one wins, with six exceptions. The `hooks.<Event>` lists concatenate. The
`search.sensitiveFiles` and `agents.routing.deniedProviders` lists are joined, so no layer can remove an entry. The
`agents.runners` entries merge by name, so a higher layer's entry replaces only the lower entry of the same name, and so
do the `providers.<name>` definitions, a definition replacing the lower one whole. Only the user settings file can set the `logging.*` keys; a project file's are
ignored with a warning. For `tools.maxIterations` and `tools.timeoutSeconds`, `0` counts as unset,
so the lower layer's value applies, and a negative value wins but means the built-in default (unlimited rounds or
`120` seconds, respectively). The `.claude` files contribute only hook lists.

Older user files may still set `tools.maxIterations` to `40`. That limit still applies. To remove it without changing
other settings, run `/config tools.maxIterations --unset` and restart. A limit set in a project file still applies.

| Key | Default | Meaning |
|---|---|---|
| `defaultProfile` | none | Profile of a new session when `--profile` is not given; a resumed session keeps its recorded profile. An unset key of the profile it names stops startup with exit code 2, and so does a `sub` profile. Unset, a new session uses the first usable `main` profile in `profiles` order, with a `startup-note` record in the session log (`<sessionId>.log.jsonl`) when an earlier one was not usable, else exits with code 2 (see [Model profiles](#model-profiles)). |
| `effort` | none | One preferred [reasoning level](#reasoning-effort), not a list. `--effort <level>` overrides it. With neither, the profile's first listed level applies, or the provider's default if the profile lists none. |
| `tools.maxResultChars` | `10000` | Positive integer. Longest tool result before [truncation](#tool-output-truncation). |
| `tools.maxIterations` | unlimited | A positive integer caps tool-call rounds per turn, not individual calls. When the last allowed round is reached, CodeNinja notifies you and asks the model for a final answer with tools disabled. Each `Stop` or `SubagentStop` continuation is a turn of its own. |
| `tools.timeoutSeconds` | `120` | Seconds a tool call may run before it returns `error: timed out after <n>s`. It also bounds how long a write or exec call, the shell tool included, waits for its turn in the write sequencer. Only the shell tool's own run (bounded by its `timeout` argument), `LSP` (bounded by `lsp.timeout`) and `Agent` are exempt. |
| `tools.maxRepairs` | `2` | Non-negative integer. Times a malformed model response is requested again. A response is malformed when it finishes with `tool_calls` but has no tool call, calls a tool with no name or an unknown tool, passes arguments that do not parse, or has no tool call while its reasoning holds a tool-call marker such as `<tool_call>`. Each repair is another model request, text already shown from a discarded response stays on screen above a retry notice, and each discarded response is logged as a `retry` line in the session diagnostics log. Once the repairs are used up, the last response is kept, and each malformed call in it, or one placeholder call when it has none, gets an `error:` tool result; `0` keeps the first response. |
| `providers.<name>` | the [shipped definitions](#providers) | Object: a [provider definition](#providers), with `endpoint`, `apiKey`, `protocol` and `auth`, that a profile's `provider` names. Names match exactly; a higher layer's definition replaces the same-named one whole; a harness name (`claude`, `agy`, `codex`, `opencode`) is refused. Not written into the user settings file: the shipped definitions are the defaults, which `codeninja providers defaults` prints. |
| `tools.shell` | `bash` (`powershell` on Windows) | `bash` or `powershell`: the session's one [shell tool](#shell-tool), `Bash` or `PowerShell`. |
| `tools.bash.timeout` | `600` | Positive integer. Longest a `Bash` call may run, in seconds. A call's `timeout` argument (milliseconds, `120000` when omitted) is cut to this limit. A call that runs out of time has its process tree killed and returns `error: timed out after <n>s`, followed by any partial output. |
| `tools.bash.readOnlyPrefixes` | `git log`, `git diff`, `git show`, `git status`, `git blame`, `ls`, `cat`, `head`, `tail`, `wc`, `pwd`, `grep`, `rg` | Array of non-blank strings. Commands `Bash` may run in ask and plan [modes](#modes); edit mode runs any command. A command qualifies when its first words, after quotes are removed, equal the words of one prefix (case-sensitive), and it has no `$(` or backtick anywhere, no unquoted `;`, `\|`, `&`, `>`, `<` or line break, and no unterminated quote. `[]` blocks every `Bash` call in ask and plan modes. A higher layer's list replaces the lower one, so repeat the defaults you want to keep. Sub-agents use the same list. The check is a convenience, not a security boundary: it looks at a command's leading words, not at the options and arguments that follow them; for example, under default settings `git diff --output=<file>` writes a file and `rg --pre <program>` runs a command. |
| `tools.powershell.timeout` | `600` | Positive integer. Longest a `PowerShell` call may run, in seconds, as `tools.bash.timeout` is for `Bash`. |
| `tools.powershell.readOnlyPrefixes` | `git log`, `git diff`, `git show`, `git status`, `git blame`, `Get-ChildItem`, `Get-Content`, `Get-Item`, `Get-Location`, `Select-String`, `Test-Path`, `Resolve-Path`, `ls`, `dir`, `cat`, `pwd`, `rg` | Array of non-blank strings. Commands `PowerShell` may run in ask and plan [modes](#modes); edit mode runs any command. A command qualifies when its first words, split at spaces and tabs with quotes removed by PowerShell's rules (inside single quotes `''` is a quote and `$` is literal; inside double quotes `""` is a quote), equal the words of one prefix, ignoring case, and it has no backtick, line break, curly quote (`‘ ’ ‚ ‛ “ ” „`) or `--%` (PowerShell's stop-parsing token, with any of its dashes) anywhere, quoted or not, no `$` outside single quotes, no unquoted `;`, `\|`, `&`, `>`, `<`, `(`, `)`, `{` or `}`, and no unterminated quote. `[]` blocks every `PowerShell` call in ask and plan modes. A higher layer's list replaces the lower one. Sub-agents use the same list. Like the `Bash` check, it is a convenience, not a security boundary. |
| `tools.read.maxFullChars` | `100000` | Positive integer. Longest result, in characters (UTF-16 code units), of a `Read` call with `full: true`, which `tools.maxResultChars` does not cut; a longer one is an `error:` result (see [Tool output truncation](#tool-output-truncation)). |
| `search.respectIgnore` | `false` | Boolean. Default for the `respectIgnore` argument of `Grep`, `Glob` and the text search of `Search`. `false` also searches files that repository ignore files such as `.gitignore` exclude; `true` skips them, though `.gitignore` applies only inside a git repository. The global gitignore is never applied, hidden files are always searched and `.git` directories never are. `Search` symbol discovery honors ignore rules either way. |
| `search.sensitiveFiles` | none | Array of non-blank strings, none starting with `!`. Patterns added to the built-in [sensitive-file](#sensitive-files) denylist, whose results `Grep`, `Glob` and `Search` withhold. The lists of all layers are joined, so a project can add patterns but cannot remove the defaults or a pattern from user settings. |
| `codeIntel.repoMapTokens` | `4096` | Integer. Size budget of the repository map (a compact, directory-grouped file tree of ignore-respecting repository files) in the system prompt, in tokens by CodeNinja's estimate: one token per four UTF-8 bytes, rounded up, not the model's tokenizer. By that estimate the map, heading and any omission footer included, never exceeds it, though the model's own token count for the map can be higher. When the full tree does not fit, production directories get both full and partial file-list expansions before test and fixture directories expand, collapsed directories show `(N files)` or `… (+N more)`, and if even collapsed directory lines do not fit, shallower production directories stay and a footer names the omitted directory and file counts; with `0` or less, or when nothing fits, the prompt has no map. Sensitive files and CodeNinja's own session/worktree state folders (when stored inside the project via `XDG_STATE_HOME` or a session folder) are left out silently, while ordinary project `.jsonl` files stay. It is one global setting: it applies to every profile and to the sub-agents that share the map, and profiles have no budget of their own. Earlier versions counted UTF-8 bytes, so the same value now gives a map about four times larger; `1024` gives about the old size. Resuming a session always rebuilds the map, and when the file tree differs, the `prefix changed:` notice names `repoMap`. |
| `context.warnPercent` | `60` | Integer from 1 to 100. How full the context may get, in percent of the current profile's `contextWindow`, before the REPL prints `warning: the context is <P>% full (context.warnPercent is <W>); type /handoff to continue in a fresh session` after the [context meter](#context). The warning is printed once and re-arms only after the fill drops below this value (after a prompt, or after a `/profile` switch that puts it there through the new profile's `contextWindow` or, for an estimated fill, its prompt), or when a session starts or is resumed. A profile without `contextWindow` never warns. It is one global setting that applies to every profile. |
| `context.handoffPercent` | `80` | Integer from 1 to 100. One-shot runs only: when a model round with tool calls ends and the last provider-reported prompt tokens exceed this percentage of the current profile's `contextWindow`, the run [hands off automatically](#automatic-handoff) to a fresh session, provided tokens have also grown past the session's starting fill (its first reported prompt tokens). A session that starts above this threshold—such as with a low threshold value, a large prefix, or a handoff block in a fresh session—hands off only after its prompt token count grows further. The fill must exceed this threshold; at `100`, only a context-too-long rejection triggers a handoff. A profile without `contextWindow` never hands off this way. This is a global setting that applies to every profile. |
| `context.maxHandoffs` | `3` | Integer from 0 to 100. One-shot runs only: how many [automatic handoffs](#automatic-handoff) one run may make. Once they are used up, the `context.handoffPercent` threshold no longer hands off and the run continues in its current session; `0` turns the threshold handoff off. A turn the provider rejects as too long at the limit still exits with code 1. `/handoff` never counts. |
| `handoff.testCommands` | `dotnet test`, `npm test`, `pytest`, `go test`, `cargo test` | Array of non-blank strings. The commands whose latest `Bash` or `PowerShell` run a [handoff](#handoff) file shows as its test output. A command matches an entry that appears in it with a word boundary on both sides: the start or end of the command, whitespace, or one of `;&\|(){}`. For example, `cd web && npm test -- --watch=false` and `Measure-Command {npm test}` match `npm test`, whereas `npm testing` does not. A higher layer's list replaces the lower one; repeat any default commands you wish to retain. |
| `editor.variable` | `EDITOR` | `EDITOR` or `VISUAL`, exactly as written: the environment variable whose editor Ctrl+G, `/handoff`'s edit and review, and `codeninja prompt edit` try first. The other one is used when that one is unset or blank. No setting holds an editor command itself. Most tools, git among them, and earlier CodeNinja versions try `$VISUAL` before `$EDITOR`; the default here is the reverse, so with both set you get `$EDITOR`, and `VISUAL` restores the usual order. |
| `hooks.askDefault` | `allow` | `allow` or `deny`: what a hook's `ask` decision resolves to (see [Hook input and output](#hook-input-and-output)). |
| `hooks.maxStopContinuations` | `3` | Non-negative integer. Extra turns that blocking `Stop` and `SubagentStop` hooks can force. |
| `hooks.<Event>` | none | Hook commands for one event: `SessionStart`, `UserPromptSubmit`, `PreToolUse`, `PostToolUse`, `Stop` or `SubagentStop`. See [Hook lists](#hook-lists) for the entry shape. Lists from every layer concatenate, `.claude` files included. |
| `claude.hooks` | `true` | Read hooks from the three `.claude` settings files. |
| `claude.skills` | `true` | Discover skills in project and user `.claude/skills` (see [Skills](#skills)). |
| `claude.agents` | `true` | Discover agent types in project and user `.claude/agents` (see [Delegating to a sub-agent](#delegating-to-a-sub-agent)). |
| `agents.runners` | none | Object. Forces sub-agents onto a runner: a key is an agent type name (exact and case-sensitive) or `*` for every type and for calls without `subagent_type`, and a value is `claude`, `agy`, `codex`, `opencode` or `codeninja`. Entries merge by name across layers. See [Forcing sub-agents onto a runner](#forcing-sub-agents-onto-a-runner). |
| `agents.routing.policy` | `balanced` | `economy`, `balanced`, `quality-first` or `latency-first`: the preference [`subagent.route`](#delegating-to-a-sub-agent) picks a sub-agent's profile under. The highest layer that sets it wins. |
| `agents.routing.deniedProviders` | none | Array of non-blank provider names, matched exactly. No sub-agent runs on a profile of these providers, whoever chose it: the call, its agent type, the route or the parent fallback; and no agent type runs in a denied runner's CLI, whether `runner` or `agents.runners` sends it there (see [Delegating to a sub-agent](#delegating-to-a-sub-agent)). The lists of all layers are joined, so a project cannot remove a user entry. It does not restrict the root session's profile. |
| `agents.claude.interactive` | `false` | Boolean. Runs every `claude` child (a `runner: claude` type, an `agents.runners` entry or a claude harness profile) as an interactive Claude Code in a tmux pane of its own, a member of the [session chat](#session-chat), when the session is the interactive REPL with [tmux panes](#sub-agents-in-tmux-panes) and not on Windows; otherwise claude children run as `claude -p`, with one `startup-note` naming why. See [Interactive claude children](#interactive-claude-children). Read at startup; project layers may set it. |
| `agents.claude.idleMinutes` | `30` | Positive integer. Minutes an [interactive claude child](#interactive-claude-children) may stay idle before its pane closes (`/exit`); a mention reopens it. Read at startup. |
| `agents.questions.timeoutMinutes` | `7` | Positive integer. Minutes a [question pane](#the-question-pane) waits for the user's answer, counted from its opening and restarted by each line typed in it; then the fork's recommended default stands, or the sub-agent decides itself. Read at startup; project layers may set it. |
| `agents.questions.maxPerWindow` | `3` | Integer from 0 to 1000. The most [sub-agent questions](#asking-questions) one window (each line typed at the prompt, each operator post) puts to the user in a question pane; beyond it, and with `0` always, the fork's recommended default stands without a pane. Read at startup; project layers may set it. |
| `tmux.enabled` | `false` | Boolean. Gives each sub-agent a tmux pane of its own that shows its live output, and the interactive REPL a pane that shows the [session chat](#session-chat), when CodeNinja runs inside tmux or psmux (see [Sub-agents in tmux panes](#sub-agents-in-tmux-panes)). It is read once at startup, so a change applies from the next start. |
| `tmux.statusPane` | `false` | Boolean. Gives the interactive REPL a two-line strip at the bottom of its tmux window that shows the session's time, profile, mode, whether CodeNinja is working, the context fill, the turns and the running sub-agents, when CodeNinja runs inside tmux or psmux (see [The tmux status pane](#the-tmux-status-pane)). It works with `tmux.enabled` on or off. It is read once at startup, so a change applies from the next start. |
| `chat.maxMessageChars` | `4000` | Positive integer. The longest text one [session chat](#session-chat) message may have; a longer post fails. Applies from the next start. |
| `chat.maxMessages` | `500` | Positive integer. The most messages one session's chat stores, counting [question records](#asking-questions) and those a [handoff](#handoff) carried into it; a post beyond that fails, and a question is no longer recorded, until `/clear` (or a new session) starts an empty chat. Applies from the next start. |
| `chat.maxDeliveryMessages` | `20` | Positive integer. The most unread chat messages one tool result or user message delivers; the rest wait for the next one. Applies from the next start. |
| `chat.maxWakeRuns` | `10` | Integer from 0 to 1000. The most wake runs mentions start per window (each line typed at the prompt, each operator post, a one-shot run); `0` means mentions never wake an agent. Applies from the next start. |
| `herdr.enabled` | `true` | Boolean. Lets the interactive REPL report its state to the [Herdr](#herdr) pane it runs in (working, idle at its prompt, blocked at an offer), when the `HERDR_*` variables say it runs inside Herdr. It is read once at startup, so a change applies from the next start. |
| `logging.file` | none | User settings only. The [operator log](#logging) file, written as JSON lines; unset, there is none. An absolute path, or one starting with `~/` (the home folder), after `${VAR}` references are replaced with their values; missing folders are created. Any other value prints one warning and means no file. A project file's value is ignored with a warning. |
| `logging.logLevel.<category>` | `default`: `Information` | `Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical` or `None`, ignoring case. The lowest level the [operator log](#logging) writes for a category, by .NET's filter rules: `default` applies to every category, any other name to the categories it is a prefix of (ignoring case, with at most one `*` wildcard), the longest winning. It never filters the session diagnostics log. User settings only: a project file's entries are ignored with a warning. Any other level, or a name with two `*`, is a settings error. |

The `jev.*` keys are described in [docs/jev.md](docs/jev.md#settings), the `mcp.*` keys and `.mcp.json` in
[docs/mcp.md](docs/mcp.md), and the `lsp.*` keys in [docs/lsp.md](docs/lsp.md#settings). The `profiles` array is in
[Model profiles](#model-profiles), and the shipped profiles in [docs/model-profiles.md](docs/model-profiles.md).

### Changing settings in the REPL

`/config` (alias `/settings`) shows and changes settings without editing JSON by hand. It never sends anything to the
model or writes to the session.

- `/config` lists every configurable key with its effective value and the layer that sets it (`default`, `user`,
  `project` or `local`).
- `/config <key>` shows the key's value in each file that sets it, and its default and effective value.
- `/config <key> <value>` sets the key, and `/config <key> --unset` removes it, along with any parent object left
  empty, so the lower layer or the default applies again. The value is read as JSON (`true`, `5`, `0.7`,
  `["git log","ls"]`); text that is not valid JSON is a string, so `/config hooks.askDefault deny` works.

Changes go to the user file unless `--project` or `--local` selects a [project layer](#settings) anywhere after
`/config`; both together, or either without a value or `--unset`, print the usage line. A change keeps every other
key and matches existing key names ignoring case. In files with comments, `/config` and `/mcp` preserve comments and
formatting on unaffected content. Files without comments are written with a 2-space indent. The new content must pass
the same validation as at startup before it atomically replaces the file; otherwise the file is unchanged and one
line names the key and the reason. A file that is already invalid is never written. Project files cannot turn Jev or
a decision point on, and `defaultProfile` must name a `main` profile defined in the target file or a layer below it.
When a higher layer sets the same key, a `note:` line names the file whose value applies.

`context.warnPercent`, `handoff.testCommands`, `hooks.maxStopContinuations` and `editor.variable` apply to the running
session at once (`Applied now.`); every other key applies from the next start (`Applies from the next start.`),
including `context.handoffPercent` and `context.maxHandoffs`, which only one-shot runs read. To change the effort now
rather than at the next start, use [`/effort <level>`](#reasoning-effort). The configurable keys are
`defaultProfile`, `effort`, `tools.maxResultChars`, `tools.maxIterations`, `tools.timeoutSeconds`, `tools.maxRepairs`,
`tools.shell`, `tools.bash.timeout`, `tools.bash.readOnlyPrefixes`, `tools.powershell.timeout`,
`tools.powershell.readOnlyPrefixes`, `tools.read.maxFullChars`, `hooks.askDefault`, `hooks.maxStopContinuations`, `jev.enabled`,
`jev.timeout`, `jev.preview`, `jev.model`, `jev.<point>.enabled` and `jev.<point>.threshold` for `search.rerank`,
`subagent.route`, `skill.hint` and `hook.askBrake`, `mcp.connectTimeout`, `codeIntel.repoMapTokens`, `lsp.timeout`,
`search.respectIgnore`, `search.sensitiveFiles`, `claude.hooks`, `claude.skills`, `claude.agents`,
`context.warnPercent`, `context.handoffPercent`, `context.maxHandoffs`, `handoff.testCommands`, `editor.variable`,
`agents.routing.policy`, `tmux.enabled`, `tmux.statusPane`, `chat.maxMessageChars`, `chat.maxMessages`, `chat.maxDeliveryMessages`, `chat.maxWakeRuns`, `herdr.enabled`,
`logging.logLevel.default` and `logging.file`, both of which only the user file can take. Profiles, hook lists,
`agents.runners`, `agents.routing.deniedProviders`, `providers.<name>`, `lsp.servers`, the other `logging.logLevel` categories and `jev.apiKey` are left to the files, MCP
servers to
[`/mcp`](#adding-and-removing-mcp-servers), and `.claude` files are never written.

### Adding and removing MCP servers

`codeninja mcp` lists, adds and removes [MCP servers](docs/mcp.md) without editing `mcp.servers` by hand. `/mcp` in the
REPL takes the same arguments.

```bash
codeninja mcp                     # or: codeninja mcp list
codeninja mcp add btt --url 'http://127.0.0.1:64832/mcp'
codeninja mcp add remote --url https://example.com/mcp --header 'Authorization: Bearer ${MCP_TOKEN}'
codeninja mcp add fs --env 'TOKEN=${FS_TOKEN}' -- npx -y @scope/server /tmp
codeninja mcp remove btt
```

- `mcp` or `mcp list` prints one row per MCP server the next start configures, sorted by name. Each row shows the
  name, the type, the URL or command line, and the file whose definition applies: `(user)`, `(project)`, `(local)` or
  `(.mcp.json)`. With none, it prints `No MCP servers configured.` A `.mcp.json` server skipped for an unknown key
  gets no row, and the skip warning a session start prints goes to stderr.
- `mcp add <name> --url <url> [--header "<Name>: <value>"]...` adds an HTTP server, and
  `mcp add <name> [--env <NAME>=<value>]... -- <command> [<arg>...]` adds a stdio server. Everything after `--` is the
  command and its arguments, so the name comes before it. Names hold only letters, digits, `_` and `-`. A name the
  file already has, in any letter case, is refused (`cannot add <name>: already defined in <path>; remove it first`),
  so to change a server, remove it and add it again.
- `mcp remove <name>` removes the server, matched ignoring case, along with `servers` and `mcp` when they are left
  empty. A name the file doesn't have prints `cannot remove <name>: not defined in <path>`, plus
  `; defined in <path>` for each other file that has it.

`add` and `remove` change the user file unless `--project` or `--local` selects a [project layer](#settings)
before `--`. They write the selected file the way `/config` does: an invalid file is
never written, other keys are kept, and the new content must pass validation before it replaces the file. Changes apply
from the next start (`Applies from the next start.`), also in the REPL, whose tools stay as the session started: a
running session never connects a new server. When another file decides the name at the next start, a note follows:
`note: <path> also defines <name>, and its definition applies.` names `.mcp.json`, or after `add` a higher settings
file, or after `remove` any other settings file that still defines it, and `note: <path> skips its own <name> for an
unknown key, so no <name> is configured.` names a `.mcp.json` that skips its server of that name. `.mcp.json` and
`.claude` files are only read. Header and env values are never printed.

`codeninja mcp` writes the missing user settings file first, as [above](#settings), but needs no `git`, `bash` or `rg`
and starts no session, MCP server or model request. It exits with code 0 on success, 2 for a usage error, and 1 when
the change can't be made or a file can't be read, written or validated. `/mcp` splits its arguments like a POSIX shell
(`'…'`, `"…"`, `\`) without expanding variables, runs while the session is still loading, and sends nothing to the
model. [docs/mcp.md](docs/mcp.md#adding-and-removing-servers) has the details.

### Hook lists

Each `hooks.<Event>` key holds a list of entries. An entry has an optional `matcher` and a `hooks` list of commands,
and each command has a `command` and an optional `type` and `timeout`. This setting runs a script before every
`Bash` call:

```json
{
  "hooks": {
    "PreToolUse": [
      {
        "matcher": "Bash",
        "hooks": [
          { "type": "command", "command": "bash .codeninja/hooks/check-bash.sh", "timeout": 10 }
        ]
      }
    ]
  }
}
```

- `matcher`: a string compared with the tool name for `PreToolUse` and `PostToolUse` (`Read`, `Write`, `Edit`,
  `Delete`, `Bash` or `PowerShell` (the session's [shell tool](#shell-tool)), `Grep`, `Glob`, `Search`, `Symbols`,
  `LSP`, `Skill`, `Agent`, `ChatPost`, `ChatRead`, `RequestInput`, or `mcp__<server>__<tool>` for an MCP tool; see [docs/mcp.md](docs/mcp.md)), with `startup` (a new session), `resume` (a resumed one) or `clear` (one started by [`/clear`](#clear)) for `SessionStart`, and
  with the agent type for `SubagentStop` (an empty string for an unnamed child). `UserPromptSubmit` and `Stop`
  entries run whatever their matcher. A missing or blank matcher, or `*`, matches everything. Any other matcher is a
  regular expression that must match the whole name, ignoring case, so `Write|Edit` matches either tool. A matcher
  that is not a valid regular expression matches only its own text, ignoring case.
- `type`: accepted for compatibility with Claude Code and not read; every command is run as a shell command.
- `command`: run with `bash -c` in the project root, with the event as JSON on stdin (see
  [Hook input and output](#hook-input-and-output)). A command that is missing or blank is skipped. All the commands
  that match an event run in parallel.
- `timeout`: an integer number of seconds; unset, `0` or negative means 60. A command still running at its timeout is
  killed along with its child processes, and it contributes no decision, context or input change.

Event and field names match case-insensitively. In a CodeNinja settings file, an unknown event, an unknown field or
a value of the wrong type is a settings error and CodeNinja exits with code 2. The `.claude` files ignore unknown
events and fields instead, but a value of the wrong type there (for example `"timeout": "30"`) makes that file
contribute no hooks, with a warning (see [Settings](#settings)). Because hook lists concatenate, a project file adds
its hooks to the user file's rather than replacing them: an empty list in a higher layer removes nothing, and a
command defined in two layers, such as `.claude/settings.json` and `.codeninja/settings.json`, runs twice.

#### Hook input and output

Each command gets the event as one line of JSON on stdin, followed by a line break, and stdin is then closed.
Commands inherit CodeNinja's environment, but CodeNinja does not set `CLAUDE_PROJECT_DIR`, so unless the environment
already has it, a command such as `"$CLAUDE_PROJECT_DIR"/.claude/hooks/x.sh` is not found and fails open; since
commands run in the project root, use a project-relative path such as `.claude/hooks/x.sh` instead. Every event
sends these fields:

- `session_id`: the session id.
- `transcript_path`: the session transcript, `<sessionId>.jsonl` in the
  [session folder](#tool-output-truncation).
- `cwd`: the project root.
- `permission_mode`: `default` in ask mode, `plan` in plan mode and `bypassPermissions` in edit mode (see
  [Modes](#modes)).
- `hook_event_name`: the event, such as `PreToolUse`.

For the `check-bash.sh` example above, in ask mode, stdin is this line (wrapped here):

```json
{"session_id":"<sessionId>","transcript_path":"<session folder>/<sessionId>.jsonl","cwd":"<project root>",
 "permission_mode":"default","hook_event_name":"PreToolUse","tool_name":"Bash","tool_input":{"command":"git status"}}
```

The script finds the command in `tool_input.command`. It blocks the call by printing a reason to stderr and exiting
with code 2, or by printing `{"decision":"deny","reason":"..."}` and exiting with code 0. Exiting with code 0 and
printing nothing lets the call run.

Each event adds its own fields and acts on a deny and on additional context as follows. Tool hooks in a sub-agent and
`SubagentStop` are described in [Delegating to a sub-agent](#delegating-to-a-sub-agent).

| Event | Extra fields | A deny | Additional context |
|---|---|---|---|
| `SessionStart` | `source`: `startup`, `resume` after `--resume` or `/resume`, or `clear` after [`/clear`](#clear). A session started by [`/handoff`](#handoff) or an [automatic handoff](#automatic-handoff) uses `startup`. | Ignored. | Added to the user message of the next prompt. |
| `UserPromptSubmit` | `prompt`: the prompt, trimmed. Runs for typed prompts, the one-shot prompt, the plan handoff prompt and the condition a [`/goal`](#goals) runs as its first prompt, not for slash commands, `Stop` continuations, goal continuations or the prompt that continues an [automatic handoff](#automatic-handoff). | The prompt is not sent. The reason, or `Prompt blocked by hook.` without one, is printed to stderr. The REPL waits for the next prompt, and a one-shot run exits with code 1. | Added to that prompt's user message. |
| `PreToolUse` | `tool_name`; `tool_input`, the arguments as a JSON object. | The call does not run, and its result is `tool call blocked: <reason>`, or `tool call blocked: Hook execution blocked` without a reason. | Appended to the tool result. |
| `PostToolUse` | `tool_name`; `tool_input`, the arguments that ran; `tool_response`, the result after truncation and syntax feedback, before hook additions, sent as JSON when the text is a JSON object or array. | The tool has already run. The reason, or `Hook execution blocked`, is appended to its result, and for a successful `Skill` activation the combined result then starts with `tool call blocked: `. | Appended to the tool result. |
| `Stop` | `stop_hook_active`: `false`, or `true` when the turn was itself a `Stop` continuation. | The turn continues: the reason, or `Stop hook continuation`, is sent as the next user prompt, at most `hooks.maxStopContinuations` times per prompt. With a [goal](#goals) set, the goal check runs only once the `Stop` hooks stop blocking, and each goal continuation runs its own `Stop` hooks. | Added to that continuation's user message. A `Stop` result that does not block has its context dropped. |

A `UserPromptSubmit` or `PreToolUse` deny drops that event's context. A tool call that ends before its tool returns,
through invalid arguments (an invalid `updatedInput` included), a gate block, a `PreToolUse` deny, an `updatedInput`
conflict, a `tools.timeoutSeconds` timeout, an exception or cancellation, gets only its error or block message:
`PostToolUse` does not run and the `PreToolUse` context is dropped (a shell tool's own timeout is an ordinary `error:`
result that still reaches `PostToolUse`). `tool_name` can also be `InvalidToolCall`, the read tool that answers a
malformed call once `tools.maxRepairs` is used up, and a `*` or blank matcher matches it. A call stopped by
`loopLimit` reaches no `PreToolUse` or `PostToolUse` hook ([Model profiles](#model-profiles)).

`Stop` runs only after a turn that succeeds and is not canceled. Context added to a user message is a
`<cn-context kind="hook">` block before the prompt. In a tool result the additions follow the output as plain lines,
without a `cn-context` wrapper: a `PostToolUse` deny reason, then `PreToolUse` context, then `PostToolUse` context.

A command's exit code decides how its result is read:

- `0`: stdout is read as described below.
- `2`: a deny. The reason is stderr, trimmed, or `Hook execution blocked` when stderr is blank. Stdout is ignored.
- Any other code, a command that cannot be started, or a timeout (logged with `Hook timed out after <n> seconds`): an
  error that does not block. The command contributes no decision, context or input change, and the event goes on as
  if it had not run.

CodeNinja keeps at most the first 1,000,000 characters of a command's stdout and of its stderr; the rest is read and
discarded, so a command that floods its output still completes (cut JSON on stdout reads like any other output that is
not a JSON object). Once the command exits, or is killed at its timeout, CodeNinja reads its remaining output for at
most one more second: a background process it started that keeps stdout or stderr open does not hold up the event, and
a timeout is reported within about a second of `timeout`.

Every run that is not canceled is logged as a `hook` line in the session diagnostics log (`<sessionId>.log.jsonl`
in the session folder, or the child's `<agent_id>.log.jsonl` for a sub-agent's hooks), with `event`, `command`,
`durationMs`, `outcome` (`success`, `allow`, `ask`, `blocked`, `error` or `timeout`), `exitCode`, `reason` and
`stderr`. Reaching `hooks.maxStopContinuations` logs a `hook` line with `event`, `outcome` `cap_reached`, `reason`,
`continuations` and `maxStopContinuations`, a `SessionStart` runner failure logs one with only `event` and
`error`, and a `.claude` file that cannot be parsed logs one with `file`, `key` (`hooks`) and `error`. Hook errors
are not shown on screen; inspect this log when a hook does not behave as expected.

When a command exits with code 0, its stdout is read as JSON only when it holds nothing but a JSON object, with
optional surrounding whitespace. Any other output, such as a debug `echo` before the object, makes stdout plain text,
so for `PreToolUse` a JSON deny is ignored and the call runs. These fields of the object are read and others are
ignored:

- `decision`: `allow` (or `approve`), `deny` (or `block`), or `ask`.
- `permissionDecision`: the same values, overriding `decision`. `defer` clears the decision.
- `reason`, overridden by `permissionDecisionReason`.
- `additionalContext`: a string.
- `updatedInput`: an object. Only `PreToolUse` uses it, and it replaces the call's arguments as a whole, so it must
  hold every argument the call needs.
- `hookSpecificOutput`: an object whose decision (`permissionDecision` or `decision`, `defer` included), reason
  (`permissionDecisionReason` or `reason`) and `updatedInput` override the top-level ones. Its `additionalContext`
  overrides the top-level one only when its `hookEventName` is absent or names this event.

Keys match case-insensitively, and the camelCase ones also have a snake_case spelling, such as
`permission_decision`, `additional_context`, `updated_input` and `hook_specific_output`. Give each field once, in one
spelling: only the first spelling found is read (camelCase before snake_case, or the first case-insensitive match),
even when its value has the wrong type. Decision values are trimmed and match case-insensitively. An unknown decision
value is ignored, and so is a decision, reason, context or input of the wrong JSON type. When stdout is anything else,
such as plain text or a JSON array, its trimmed text is additional context for `SessionStart` and `UserPromptSubmit`
and is ignored for the other events.

The results of all the commands that ran for an event are merged in the order of the concatenated hook list (see
[Settings](#settings)):

- The decision is deny when any command denies, otherwise ask when any command asks, otherwise allow. The reason is
  the first nonblank one among the commands with the winning deny or ask decision; allow reasons are discarded.
- An ask then resolves to `hooks.askDefault`: `allow`, the default, or a deny with the ask reason, or with
  `Default ask action is deny` when no command gave one. For `PreToolUse`, the
  [Jev ask brake](docs/jev.md#hookaskbrake) can turn that allow into a deny.
- Additional context from every command is trimmed, and the pieces are joined with line breaks.
- `updatedInput` objects that are equal as JSON count as one. Different ones conflict, and the call returns
  `error: conflicting updatedInput from hooks` unless the merged decision is a deny.

### Tool activity

While a turn runs, each tool call of the main session prints one line when it is about to run: the tool name and its
main argument, or the tool name alone when there is none.

| Tool | Main argument |
|---|---|
| `Read`, `Write`, `Edit`, `Delete`, `Symbols` | `file_path` (a file, or a file or directory for `Symbols`), relative to the project root with `/` separators; a path outside the root, or one that cannot be resolved, is shown as given. `Symbols` called with `name` shows the name. |
| `Grep`, `Glob` | `pattern` |
| `Search` | `query` |
| `LSP` | `operation` and `file_path` relative to the project root, with `:<line>` when the call has one, for example `LSP findReferences src/greet.go:4`. |
| `Bash`, `PowerShell` | The first line of `command`, without its leading whitespace. |
| `Skill` | `name` |
| `Agent` | `description` |
| `ChatPost` | Its mentions, each with its `@`, then the first line of `text`, for example `ChatPost @main Parser.cs:88 drops the BOM`. |
| `ChatRead` | `after_id <n>`, `0` when the call has none. |
| `RequestInput` | The first line of `question`, without its leading whitespace. |
| MCP tools and any other tool | The call's first argument, in the order the model sent them: a string as its text, any other value as compact JSON. |

The line is printed after validation, the mode gate and `PreToolUse` hooks, so it shows the input that actually runs,
including a hook's `updatedInput`. In call lines and outcome lines, line breaks become spaces and other control and
format characters become `_`. A line wider than the terminal is cut to its width and ends with `…`; the width is 80
when it cannot be read. The cut counts columns (a wide character such as CJK or most emoji takes two, a combining mark
none) and never splits a character from its combining marks. When terminal color is enabled (not redirected, `TERM` is
not `dumb` and `NO_COLOR` is unset), the tool name is highlighted in orange, failed outcomes in red, blocked or stopped
outcomes in yellow, and diff lines in green (`+`), red (`-`), cyan (`@@`) and gray (`… N more lines`).

A call that fails or is blocked prints an outcome line under its line, indented two spaces:

- `error: …`: the first line of a result that starts with `error:`, unless a hook blocked the call. A `Bash` or
  `PowerShell` command that exits with a non-zero code is not a failure; its exit code is in the result.
- `blocked by mode gate: <reason>`: the mode gate refused the call, including a `Write`, `Edit` or `Delete` outside
  the write scope.
- `blocked by hook: <first line of reason>`: a `PreToolUse` hook blocked the call, or a `PostToolUse` hook blocked
  its result, also when the tool's own result was an error.
- `stopped: repeated N times`: the model already made this exact call the profile's `loopLimit` (N) times in a row,
  so it was not run ([Model profiles](#model-profiles)).

A call that never runs (invalid arguments, a gate or `PreToolUse` block, a stopped repeat, conflicting `updatedInput`,
or a Ctrl+C while it waits for its turn) prints its line and its outcome together. A successful `Write`, `Edit` or
`Delete` prints a unified diff of the file's text before and after the call, indented two spaces: `@@` hunk headers
with three lines of context, `-`, `+` and space prefixes, and `\ No newline at end of file` where it applies, without
`---`/`+++` file headers, since the call line names the file. A new file shows as added lines, a deleted file as
removed lines, and an unchanged file prints no diff; deleting a symbolic link prints no diff, since the file it points
to is kept.
A diff longer than 16 lines prints its first 16 lines and then `… N more lines`. Diff lines are not cut, and their
control and format characters other than tab become `_`. The file is read just before the tool runs and right after
it returns, before `PostToolUse` hooks run, so the diff shows the tool's own change: changes a hook makes afterwards,
such as a formatter's, are not in it. [`/diff`](#session-diff) shows them, since it compares the working tree as the
hooks left it. A `Write`, `Edit` or `Delete` whose result a `PostToolUse` hook blocks prints its `blocked by hook:` line and then
its diff, since the file did change.

The diff is for display only, so it has limits of its own that keep a large or blocking file from slowing a call down
or filling memory. The diff is left out, with no line saying so, when:

- the file cannot be read before or after the call within 5 seconds;
- the file is larger than 1 MiB (1,048,576 bytes), or more than that is read from a pipe or device;
- four of these reads are still running in the process, for example because each target is a FIFO that nothing
  writes to: a read that times out keeps running until it finishes, and while four are running no new one starts;
- the text before and after the call together has more than 40,000 lines or more than 2,097,152 characters.

These limits only ever drop the diff: the call, its result, hooks, the transcript, what the model sees and `/diff`
are never affected.

A turn that reads a file in one round and edits it in the next prints a blank line after each round:

```text
I'll fix the typo.
Read src/greet.py

Edit src/greet.py
  @@ -1,3 +1,3 @@
   def greet():
  -    print("helo")
  +    print("hello")
   greet()

Fixed the typo in src/greet.py.
```

In the interactive REPL these lines go to stdout, on a new line when the model's streamed text left the cursor
mid-line. In one-shot runs they go to stderr, and stdout holds only the final answer, or with `--output-format jsonl`
the `toolCall` and `toolResult` events of [JSON Lines output](docs/jsonl-output.md). They are for the terminal only:
they never enter the transcript, a tool result, the session file or the model's context.

Calls in one batch can run at the same time, and so can `Agent` children. Each line, outcome and diff is written
whole, and when another line was written after a call's line, that line is printed again before its outcome or diff,
so each sits under its own call. Sub-agent `Agent <n>:` status lines are never repeated (see
[Delegating to a sub-agent](#delegating-to-a-sub-agent)); a child's own tool calls are not shown, only its start and
finish lines.

### Worktrees

`--worktree <name>` (or `-w <name>`) runs the session in its own git worktree of the repository, so sessions can work
on one repository side by side without editing the same files, and each one's [`/diff`](#session-diff) shows only its
own changes. It works for interactive, one-shot (`-p`) and `--resume` sessions alike; `--list-profiles` ignores it.

```bash
codeninja -w feat -p "add a --verbose flag" --mode edit
```

The worktree lives outside the repository, at
`<$XDG_STATE_HOME or ~/.local/state>/codeninja/worktrees/<sanitized common dir>-<hash12>/<name>`: the common dir is
the repository's git directory (`git rev-parse --git-common-dir`, the main checkout's `.git`), named the way the
[session folder](#tool-output-truncation) is named after the project root. Every checkout of one repository shares the
same worktrees, and the main checkout's `git status`, file search, repository map and `/diff` never see them.

A name has 1 to 64 letters, digits, `.`, `_` or `-`, starts and ends with a letter or digit, has no `..` and does not
end in `.lock`; it names both the folder and the branch. Any other name prints `invalid worktree name '<name>': use
1-64 letters, digits, '.', '_' or '-', starting and ending with a letter or digit` and exits with code 2. Outside a git
repository, `--worktree` prints `--worktree needs a git repository` and exits with code 2. `--worktree` needs git 2.31
or later; with an older git it prints `--worktree needs git 2.31 or later` and exits with code 2. The name, an empty
`--prompt`, the `--mode` value and the `--output-format` value are checked before the worktree is entered, so a failing
one creates nothing. The other start checks (an empty prompt piped on stdin, `--output-format jsonl` without a one-shot
prompt, and the `git`, `bash` and `rg` prerequisites) run after it, like any session error: a worktree the run created
is then removed again.

Entering the worktree prints one line to stderr:

| Line | When |
|---|---|
| `worktree: using <path>` | The folder exists and is a worktree of this repository: it is reused as it is. |
| `worktree: created <path> on branch <name>` | The branch `<name>` exists: the new worktree checks it out. |
| `worktree: created <path> on new branch <name>` | There is no such branch: it is created at the current `HEAD`. |
| `cannot use worktree '<name>': <path> is not a worktree of this repository` | The folder exists, but holds no `.git` file or belongs to another repository. Exit code 2. |
| `cannot create worktree '<name>': <git's first error line>` | git refused, for example because the branch is checked out in another worktree. Exit code 2. |

The worktree is the session's project root: settings, prompts, `AGENTS.md`/`CLAUDE.md`, agents, skills, MCP servers,
language servers, the `/diff` baseline and the session folder all come from it, not from the checkout CodeNinja was
started in. Sessions are keyed by the worktree, so `cd <path> && codeninja --resume` finds the same sessions as
`codeninja -w <name> --resume`. Files git ignores are not copied into a new worktree: a `.codeninja/settings.local.json`,
an `.env` file or build output in the main checkout is not there.

While a session runs in the worktree, it holds an exclusive lock on `codeninja.lock` in the worktree's git directory
(`git rev-parse --git-dir` inside it). Another `--worktree <name>` run then prints `cannot use worktree '<name>':
another CodeNinja session is using it` and exits with code 2. Only `--worktree` runs take or check the lock: a session
started inside the worktree without it (`cd <path> && codeninja`) does neither.

When the session ends, with any exit code, CodeNinja decides what to keep, printing one line to stderr. It holds the
lock through the checks below and releases it just before removing the worktree (once they are done when it keeps it,
and at once for a worktree an earlier run created):

- A worktree this run created is removed when it has no changes: `git status --porcelain --untracked-files=all` in it
  is empty and its `HEAD` is still the commit it started at. CodeNinja runs `git worktree remove <path>` (files git
  ignores, such as build output, go with it) and, when this run also created the branch, deletes the branch if it still
  points at that commit. It prints `worktree: removed <path> (no changes)`; if the branch has moved meanwhile, it stays,
  and the line ends `; kept branch <name> (<reason>)`.
- Any other worktree, including one an earlier run created, is kept with its branch: `worktree: kept <path>`. Merge,
  commit or remove it with git as usual (`git worktree remove <path>`, `git branch -d <name>`).
- A worktree this run created whose `.codeninja/chats/` holds a `.jsonl` file is kept, since it holds a
  [session chat](#session-chat) (which its own `.gitignore` hides from `git status`):
  `worktree: kept <path> (it holds a session chat)`.
- A cleanup git command that fails, or a cleanup that takes longer than 30 seconds, keeps the worktree:
  `worktree: kept <path> (<reason>)`. Cleanup never changes the exit code.

A removed worktree's session folder stays in the state home, so a later `-w <name> --resume` creates the worktree again
from the current `HEAD` and resumes that session. A second Ctrl+C during a turn, a Ctrl+C before the session has
started, SIGTERM and SIGHUP end the process without this cleanup: the worktree stays, with no `worktree:` line, and a
later `-w <name>` reuses it and does not remove it, so remove it with git.

Every `worktree:` line goes to stderr; stdout holds only the answer, or the [JSON Lines](docs/jsonl-output.md) stream.
CodeNinja never passes `--force` to git, never prunes worktrees, never deletes a branch it did not create, and never
changes its own current directory.

### Additional directories

`--add-dir <dir>` (repeatable) and the REPL's `/add-dir` command add extra working directories to a session so the
agent can work across sibling repositories or external folders alongside the project root.

```bash
codeninja --add-dir ../shared --add-dir ~/notes --mode edit
```

- `--add-dir <dir>` resolves relative paths against the working directory (or `CODENINJA_PROJECT_ROOT` when set),
  expands a leading `~` or `~/`, and validates that each path names an existing directory before any `--worktree` is
  entered. A missing, blank or non-directory path prints one error to stderr and exits with code 2. Duplicates and
  entries equal to the project root are ignored, and `--list-profiles` ignores `--add-dir`.
- In the interactive REPL:
  - `/add-dir` lists the project root and any active additional directories.
  - `/add-dir <path>` adds an existing directory (resolving relative paths against the project root, expanding `~` /
    `~/`, and stripping one matching pair of surrounding quotes so paths with spaces work).
  - `/add-dir remove <path>` removes an added directory from the session (the directory does not need to exist on disk
    to be removed; removing the project root is refused).

Adding a directory does the following:

- **Edit-mode write access**: in `edit` mode, `Write`, `Edit` and `Delete` may target files inside any active
  additional directory as well as the project root. `ask` mode still blocks writes, `plan` mode still restricts writes
  to `.agents/plans/` in the project root, and a sub-agent with an explicit `writeScope` stays confined to its
  project-relative globs. Unrestricted CodeNinja sub-agents inherit the session's additional directories.
- **Model notification and instructions**: whenever the active directory list changes, the next turn's user message
  carries a `<cn-context kind="dirs">` block listing the active directories and loading `AGENTS.md` (or `CLAUDE.md`
  when there is no `AGENTS.md`) from each newly added directory. Because changes travel in a context block rather than
  rebuilding the system prompt, the provider prompt cache stays warm across `/add-dir` and `/add-dir remove`.
- **External sub-agent runners**: active additional directories are forwarded as `--add-dir <dir>` to `claude` (print
  and interactive modes) and to fresh `codex` runs (`codex exec resume` does not accept `--add-dir`); `agy` and
  `opencode` ignore them.
- **Session persistence**: active directories are recorded in the session file as
  `{"t":"event","ts":"…","kind":"dirs","dirs":[…]}`. `--resume` and `/resume` restore saved directories that still
  exist on disk (printing `Additional directory restored: <dir>`, and warning on stderr while skipping any saved
  directory that no longer exists); `--resume --add-dir <dir>` merges the CLI directories onto the restored ones.
  [`/handoff`](#handoff) and automatic handoffs carry the active directories into the fresh session; [`/clear`](#clear)
  drops them while leaving the previous session's file untouched.

### Session diff

In the interactive REPL, `/diff` prints everything that changed in the project since the session started, as one
unified diff in git's format (`diff --git` headers, `---`/`+++` file headers and `@@` hunks) on stdout. It covers new,
changed and deleted files, whoever changed them: the agent, its sub-agents, a hook (such as a `PostToolUse`
formatter that rewrites a file after a `Write` or `Edit`), or you outside CodeNinja. Files git ignores (through
`.gitignore`, `.git/info/exclude` or `core.excludesFile`) are left out. `/diff` takes no argument; with one it prints
`Usage: /diff` and does nothing else.

`/diff` ignores external diff tools, textconv drivers and submodule diff formats from git config (`diff.external`,
`diff.<driver>.command`, `diff.<driver>.textconv`, `diff.submodule`) and the `GIT_EXTERNAL_DIFF` environment
variable. A file with a textconv driver shows its stored content, or git's `Binary files … differ` line when git treats
the file as binary (binary content, or `diff.<driver>.binary`), and a submodule always shows as `Subproject commit`
lines, with no diff run inside it.

The diff shows what git's index can see, so some changes are not shown in full. Files marked assume-unchanged or
skip-worktree keep their indexed content, so edits to them are not shown. Submodules and nested repositories show only
`Subproject commit` lines, and Git LFS files show changes to their pointers. Paths git cannot index, such as an
unreadable file or a nested repository without a commit, are left out.

When a new session starts in a git repository, CodeNinja records a baseline: a snapshot of the working tree at that
moment, untracked files included and ignored files left out, stored as a git tree. `/diff` snapshots the working tree
again and prints `git diff <baseline> <current>`. Instead of a diff, it prints one line:

| Reply | When |
|---|---|
| `Not a git repository.` | The project root is not in a git work tree. |
| `No baseline was recorded for this session.` | The session has no baseline: it started outside a git repository, its baseline could not be recorded, or it was saved by a version without `/diff`. |
| `No changes since the session started.` | The working tree matches the baseline. |
| `cannot show diff: <first line of reason>` (stderr) | git failed to snapshot the working tree or to diff, for example because the baseline's objects were deleted. |

If the baseline cannot be recorded at startup, CodeNinja prints `warning: /diff baseline not recorded: <first line of
reason>` to stderr, for example when a git command times out, and the session goes on without one. Outside a git
repository no baseline is recorded and nothing is printed.

The baseline is the session's: after `--resume` or `/resume`, `/diff` still compares against the baseline recorded
when that session started, so changes made before the resume keep showing. A resume never records a new baseline,
and sub-agent sessions have none. One-shot runs record a baseline too, so a later `--resume` can show their changes.

The baseline is recorded in the session file as the line right after the header,
`{"t":"event","ts":"…","kind":"baseline","tree":"<id>"}`, written together with the header when the file is created
at the first prompt. When a session is loaded, the first `baseline` event whose `tree` is a git object id (40 or 64
lowercase hex characters) is its baseline.

Snapshots run git with a temporary copy of the index and write objects to `baseline-objects` in the
[session folder](#tool-output-truncation), so git itself writes nothing into the repository's `.git` directory, and the
repository's hooks are turned off. Because textconv drivers never run, their caches (`diff.<driver>.cachetextconv`)
write no notes refs or reflogs into `.git` either. Clean filters the repository configures, such as Git LFS's, still
run on new and changed files and may write their own data there. New and changed non-ignored files, at session start
and at each `/diff`, are copied into `baseline-objects`, compressed. The folder keeps only what a snapshot copied:
content already in the repository, often the baseline tree itself, is read from the repository's objects. git's
garbage collection never prunes `baseline-objects`, and CodeNinja does not delete it either, but if the repository
later prunes content a baseline still needs (for example after history is rewritten or staged content is dropped, and
`git gc` runs), `/diff` fails with `cannot show diff:`. Deleting `baseline-objects` can make it fail the same way. Each
git command has a 30-second timeout.

Each diff line is printed whole: a trailing carriage return is dropped, and other control, format, line separator and
paragraph separator characters except tab become `_`, as in [tool activity](#tool-activity) diffs. Lines are not cut,
and the diff is not capped. Like tool activity, `/diff` output is for the terminal only: it never enters the
transcript, a tool result, the session file or the model's context.

### Context

In the interactive REPL, `/context` prints what fills the model's context and how full it is, on stdout. Each part
gets its token count and its share of the current profile's `contextWindow`:

| Part | What it counts |
|---|---|
| `system prompt` | The [prompt](#prompts) variant and the project-root line. |
| `project instructions` | `AGENTS.md` in the project root (or `CLAUDE.md` there, only when there is no `AGENTS.md`), and `~/.claude/CLAUDE.md`. |
| `skill catalog` | The [skill](#skills) list in the system prompt. |
| `repo map` | The repository map (`codeIntel.repoMapTokens` in [Settings](#settings)). |
| `built-in tools` | The schemas of the built-in tools, as sent with every request. |
| `MCP server '<name>'` | One row per MCP server that has tools, ordered by name: the schemas of its tools. |
| `history` | The session's messages so far: text, reasoning, tool calls with their arguments, and tool results. |

```text
Context window of profile 'fireworks/glm-5.3': 1,048,576 tokens
system prompt           ~391  0.0%
project instructions      ~0  0.0%
skill catalog             ~0  0.0%
repo map                 ~18  0.0%
built-in tools        ~2,725  0.2%
history                  ~39  0.0%
total                  3,115  0.2%  (provider-reported prompt tokens of the last request)
~ marks CodeNinja's estimate: one token per four UTF-8 bytes, not the model's tokenizer.
```

A count marked `~` is CodeNinja's own estimate: one token per four UTF-8 bytes, rounded up, not the model's tokenizer.
The total is the prompt token count the provider reported for the session's last request. Until a request has
reported one (or when the provider reports no usage, for example with `"streamUsage": false`), the total is the sum of
the parts, marked `~` and labelled `(estimate: no request has reported prompt tokens yet)`. The provider's count does
not include that request's own answer, which has since joined the history, so the parts can add up to more than a
provider-reported total. Shares have one decimal and are rounded down. With a profile that has no `contextWindow`, the
first line says `Profile '<name>' has no contextWindow, so shares are not shown.` and the rows have counts only.
`/context` takes no argument; with one it prints `Usage: /context` and does nothing else.

After each prompt, once its turn and any `Stop` hook continuations, [goal](#goals) turns and plan handoff are done, the
REPL prints one meter line to stderr:

```text
context 42% · 54k / 128k
```

That is the fill (rounded down; it can pass 100%), the prompt tokens and the window. Token counts are compact: `850`,
`1.2k`, `54k`, `1M`. When no request has reported prompt tokens yet, the meter shows the estimate instead, as
`context ~42% · ~54k / 128k (estimate)`. Without a `contextWindow` it shows the count only: `context 54k`, or
`context ~54k (estimate)`. There is no meter after a slash command, after a prompt that a `UserPromptSubmit` hook
blocked, after a turn that failed or was canceled, or in one-shot runs. With
[`tmux.statusPane`](#the-tmux-status-pane) on, a strip at the bottom of the tmux window shows the same fill at all
times, with the counts in full.

When the fill reaches `context.warnPercent` (default `60`), a second stderr line follows the meter:

```text
warning: the context is 62% full (context.warnPercent is 60); type /handoff to continue in a fresh session
```

It is printed once. It re-arms when the fill drops back below `context.warnPercent`, and for each new or resumed
session. A `/profile` switch that puts the fill below `context.warnPercent` re-arms it too, whether through the new
profile's `contextWindow` or, for an estimated fill, its prompt. The switch itself prints no meter or warning; a warning
only ever follows a meter line. A profile without `contextWindow` never warns.

When the provider rejects a prompt's request because the context is too long, the REPL prints the `Error: …` line and
then `the context is too long for the model; type /handoff to continue in a fresh session` on stderr. The REPL takes no
further automated action and awaits your next input. CodeNinja recognizes the rejection by its text (`HTTP` errors and
broken streams whose message contains, ignoring case, `context_length_exceeded`, `context length`, `context window`,
`prompt is too long`, `too many tokens`, `token limit` or `max_new_tokens`).

Only the main session's requests count, the goal check included: a sub-agent's requests never change the fill. After `/profile`, the last
reported count stays and the new profile's window applies; after `/resume`, no count has been reported yet.

Like `/diff`, all of this is for the terminal only: `/context`, the meter, the warning and the offers never enter the transcript,
the session file, a request, the diagnostics log or the model's context, and the system prompt and tools that are sent
do not change.

### Goals

`/goal <condition>` keeps the session working by itself until a separate model call judges the condition met, so a
multi-step objective such as `/goal all tests in tests/auth pass` needs no prompt for each step. A session has one goal,
and a new `/goal <condition>` replaces it. The condition is the text after `/goal`, trimmed, at most 4,000 characters
(UTF-16 code units); a longer one prints `Goal condition too long: <n> characters (limit 4000).` and sets nothing.

Setting a goal prints `Goal set: <condition>` and at once runs a turn whose prompt is the condition, as if you had typed
it: `UserPromptSubmit` hooks and the skill hint run for it. Its user message, and the user message of every goal
continuation, carries a `<cn-context kind="goal">` block (any `<cn-context` or `</cn-context` in the condition
escaped) that states the goal, says that a separate check judges it from the conversation alone after each turn, and
asks the model to show its evidence. Answering `/goal <condition>` at the plan offer declines the offer and then runs
the goal's turn.

After every successful root turn while a goal is set (a typed prompt, a skill command, the goal's own turns, an accepted
plan edit turn, a one-shot prompt or the turn after an automatic handoff), once that turn's `Stop` hooks have stopped
blocking and before the plan offer, CodeNinja sends one goal check request on the current profile: the system prompt,
the session's history and one user message that gives the condition, says which check of the goal this is and how long
the goal has been running (`This is check <n> of this goal; it has been running for <elapsed>.`), and asks for exactly
one JSON object, `{"verdict": "met" | "not_met" | "impossible", "reason": "<one or two sentences>"}`. The request carries the session's
tools with `tool_choice: "none"`, so no tool runs, and no hook runs for it. The check sees the conversation and nothing
else, so a goal is met only when the history shows the evidence. Nothing of the check enters the history or the
session file, and neither its prompt nor its answer is printed. Sub-agents never run a check. Each check prints one line
to stderr:

| Verdict | Line | Then |
|---|---|---|
| met | `◎ goal achieved after <n> turns (<elapsed>): <reason>` | The goal ends. |
| impossible | `◎ goal impossible after <n> turns (<elapsed>): <reason>` | The goal ends. |
| not met | `◎ goal not met (turn <n>, <elapsed>): <reason>` | A continuation turn runs with the prompt `The goal is not met yet: <reason>` (`The goal is not met yet.` without a reason), then its `Stop` hooks, then the next check. |

`<n>` counts the turns checked since the goal was set (`1 turn` for one), and `<elapsed>` is the time since then, as
`42s`, `3m 05s` or `1h 07m`. A reason the model left out leaves out the `: <reason>` part. A goal continuation is like
a `Stop` continuation: no `UserPromptSubmit` hook and no skill hint run for it.

The loop pauses, and the goal stays set, with one stderr line `◎ goal paused: <why>; the goal stays set`:

| `<why>` | When |
|---|---|
| `the turn was canceled`, `the turn failed` | Ctrl+C or a provider error during any turn while a goal is set, after that turn's own `Turn canceled.` or `Error: …` line. |
| `3 turns in a row made no tool call` | The check said not met, and neither this turn nor the two checked before it made a tool call (a turn counts with its `Stop` continuations). The `not met` line comes first. |
| `the goal check was canceled` | Ctrl+C during the check. |
| `the goal check failed: <message>` | The check request failed. |
| `the goal check gave no verdict` | The answer held no such JSON object, for example only a tool call or plain text. |

A paused goal is checked again after the turn of your next prompt. There is no turn limit and no automatic retry. Each
checked turn costs one extra request, about as large as the next turn's (its prompt tokens update the
[context meter](#context) like a turn's). To bound a run, put the bound in the condition, as in
`/goal the build passes, or stop after 20 turns`: the check is told its check number and the elapsed time, so it can
judge such a bound (both start again after a resume, and carry over a handoff). Or run a one-shot goal under an
external `timeout`.

A goal never changes the mode. In ask mode, the default for one-shot runs, the model cannot edit files, so a goal that
needs edits makes no progress there: switch to edit mode first (`/edit`, or `--mode edit` for a one-shot run). In plan
mode the goal loop runs before the plan offer, so the offer comes once the goal has ended or paused, and an accepted
plan's edit turn is checked like any other turn.

`/goal` with no argument shows the goal:

```text
Goal: all tests in tests/auth pass
Running for 3m 05s, 4 turns checked
Last check: LoginTest still fails with a null reference.
```

The last line is `Last check: none yet` before the first verdict, and `Last check: no reason given` after a verdict
without a reason. Without a goal, `/goal` prints
`No goal set. Last achieved: <condition> (<n> turns, <elapsed>)` when a goal was achieved since the session started or
was resumed, and `No goal set. Usage: /goal <condition>, /goal clear` otherwise. `/goal clear`, or `stop`, `off`,
`reset`, `none` or `cancel` (in any letter case, as the whole argument), prints `Goal cleared: <condition>`, or
`No goal set` when there is none; `/goal clear the cache` is a condition.

The session file records a set goal as `{"t":"event","ts":"…","kind":"goal","condition":"<condition>"}` and its end as
`{"t":"event","ts":"…","kind":"goal","condition":null,"outcome":"cleared"|"achieved"|"impossible"}`, between turns
only; the latest one counts. `--resume` and `/resume` restore the resumed session's active goal, with its turn count and
time starting again, and print `Goal restored: <condition>` right after the `Resumed session …` line; its next turn is
checked. Resuming a session without an active goal clears the goal. [`/handoff`](#handoff) and the
[automatic handoff](#automatic-handoff) carry the goal into the fresh session, counts kept: its first user message
carries the `goal` block after the `handoff` block (the goal set when that prompt is sent, so none after a
`/goal clear`, and only the new goal's after a new `/goal`), and the old session's file keeps the goal as set.
[`/clear`](#clear) starts its fresh session without the goal, and without a last achieved goal; the old session's file
keeps the goal as set, so `/resume <old id>` restores it.

In a one-shot run, `-p "/goal <condition>"` (the command word `/goal` in any letter case) sets the goal and runs the loop
to its end. An achieved goal exits with code 0 and delivers the last turn's answer; an impossible or paused goal exits
with code 1 after its stderr line, without an answer. A failed or canceled turn ends the run as it always does, after
the pause line. `-p "/goal"` or `-p "/goal clear"` (any clear word) prints `Usage: codeninja -p "/goal <condition>"`,
and a condition over 4,000 characters prints the too-long line, both on stderr with exit code 2 and nothing on stdout.
With `--output-format jsonl`, each check that gives a verdict writes a [`goal` event](docs/jsonl-output.md#goal), an
impossible or paused goal ends the stream with an `error` event (`goal impossible: <reason>`, or `goal impossible`
without a reason, or `goal paused: <why>`), and an achieved one with `result`. A one-shot `--resume` of a session with an active goal checks its prompt's turn the same way.

### Clear

`/clear` in the interactive REPL drops the conversation and continues in a fresh session. Unlike
[`/handoff`](#handoff), it writes no handoff file and sends no request. It takes no argument: any argument prints
`Usage: /clear` and does nothing else. In a session with no messages yet, no pending handoff and no goal, it prints
`Nothing to clear: this session has no messages yet.` and keeps the session. A session that `/handoff` just started has
no messages, but its first prompt would carry the `handoff` block and the carried goal: `/clear` drops both, and the
handoff file stays in `.agents/handoffs/` for later use. There is no `/clear` in a one-shot run:
`-p "/clear"` is sent to the model as a prompt.

The fresh session gets a new id, the same profile and mode, the same system prompt and tools (not rebuilt, so the
provider cache stays warm) and the current repository map. It records its own [`/diff`](#session-diff) baseline, starts
with an unreported context fill and an armed context warning, and runs `SessionStart` hooks with source `clear`. It has
no [goal](#goals), no last achieved goal and no [additional directories](#additional-directories). It starts with an empty [session chat](#session-chat) (no messages, even
when a handoff carried the old session's chat, and no file until its first post): the old session's wake runs are
canceled, its chat is closed, its sub-agents are released and, with tmux panes on, its chat pane is replaced. On an
interactive terminal (stdin and stdout a terminal, `TERM` not `dumb`; see [Interactive input](#interactive-input)) the
screen is cleared with `ESC[H` `ESC[2J` (not `ESC[3J`, so most terminals keep the scrollback); then the REPL prints
`Cleared: started session <new id> (profile '<p>', mode '<m>'). /resume <old id> returns to the previous one.` It does
not run a turn by itself: your next prompt is sent after the system prompt as the only user message, with the `mode`
block (and any hook context) before it, and nothing of the old conversation.

The old session's file is left exactly as it was: `/clear` adds no line to it, and the two session files are not
linked. `/resume <old id>` restores its history, and its goal when one was active. The fresh session's file is
created with its first prompt, as a new session's is. If the fresh session cannot start, CodeNinja prints
`cannot start a fresh session: <reason>` to stderr, keeps the current session and leaves the screen as it is.

### Handoff

CodeNinja does not summarize or rewrite session history. When context nears capacity in a long session, `/handoff` in the
interactive REPL transfers the essential state into a fresh session using an editable Markdown file. One-shot
runs hand off automatically (see [Automatic handoff](#automatic-handoff)). `/handoff` takes no argument other than
[`review <file>`](#reviewing-handoffs); any other argument prints `Usage: /handoff, or /handoff review <file>` and does
nothing else. In a session with no messages yet, it prints `Nothing to hand off: this session has no messages yet.`

`/handoff` writes `.agents/handoffs/<yyyyMMddTHHmmssZ>-<slug>.md` in the project root (UTC time; the slug is the
original task's lowercase ASCII words joined by `-`, at most 40 characters, or `handoff` when it has none; a name that
exists already gets `-2`, `-3`, and so on) and prints `Handoff written to <path>`. Handoff files are in the project's
working tree, so they show up in `git status` and `/diff`, and a later handoff lists earlier ones under
`## Files changed`. They copy commands and test output verbatim, which can include secrets; add `.agents/handoffs/` to
`.gitignore` when you don't want to commit them. The file is UTF-8 Markdown:

````markdown
---
sourceSession: 0199b1c2-…
created: 2026-10-05T13:04:05Z
reviewed: true
---

## Original task

Fix login

## Files changed

- M src/a.cs

## Commands run

- `dotnet test` (exit code 1)

## Latest test output

`dotnet test` (exit code 1)

```text
Failed LoginTest
```

## Active plan

None.

## Notes

### Decisions
…
### Dead ends
…
### Next steps
…
````

The handoff file records the following structured sections:

| Section | What it holds |
|---|---|
| `## Original task` | The prompt of the session's first user message, without the context blocks before it. In a session started by a handoff, the original task of that handoff, so a chain of handoffs keeps the first task. |
| `## Files changed` | One `- <status> <path>` line per file that differs between the session's [`/diff`](#session-diff) baseline and the working tree now: git's status letter (`A`, `M`, `D`, …; a move is a delete and an add) and the path from the repository root, C-quoted when it holds a control character, `"` or `\`. `None.` when nothing changed, `Not available: not a git repository.`, `Not available: no baseline was recorded for this session.`, or `Not available: <reason>` when git fails. |
| `## Commands run` | Every `Bash` or `PowerShell` call the model made, in order, with its exit code, or the first line of its result when it has none (for example `error: timed out after 120s` or `tool call blocked: …`). Line breaks in a command are shown as spaces. |
| `## Latest test output` | The latest `Bash` or `PowerShell` call that matches `handoff.testCommands` (see [Settings](#settings)) and ran, with its exit code and the last 40 lines (at most 4,000 characters) of its output. A failing or timed-out run counts. A call that was stopped as a repeat or blocked by the mode or by a PreToolUse hook (its result is a `tool call blocked:` notice), or left as `error: not executed` because the turn ended first, is skipped, and the latest earlier matching call that ran is shown instead. A [truncated](#tool-output-truncation) result is read from its spill file when that file can still be read. `No test command was run.` when no matching call ran. |
| `## Active plan` | The project-relative path of the last plan a successful `Write` or `Edit` call wrote under `.agents/plans/`, unless a later successful `Delete` removed it; otherwise `None.` |

The model writes `## Notes`: CodeNinja sends one request with the session's system prompt, its history and a fixed
prompt asking for `### Decisions`, `### Dead ends` and `### Next steps`. The request carries the session's tools (so
the cached prefix still matches) with `tool_choice: "none"`, so no tool runs; a call the model makes anyway gets
`error: not executed`. No hook runs for it. The request and the answer stream like a turn and join the session's
history, the only change `/handoff` makes to it. When the request fails, the file is still written and its notes say
`The model's notes are missing: <reason>`; when the provider rejected it as too long, the reason is `the context is too
full for the model to write them`. Ctrl+C during `/handoff` cancels it: no file is written.

Then the REPL asks `Start a fresh session from it? [Y/e/n]`:

- Enter, `y` or `yes` (in any letter case) starts the fresh session.
- `e` or `edit` opens the file in `$EDITOR`, or else `$VISUAL` (the other way round with
  [`editor.variable`](#settings) set to `VISUAL`, as for [Ctrl+G](#interactive-input)), and starts the fresh session
  once the editor exits. With no editor set, or an editor that fails or cannot start, it prints one line
  and asks again. Ctrl+C while the editor runs keeps the current session.
- `n`, `no` or end of input keeps the current session. Any other answer asks again.

The fresh session gets a new id, the same profile and mode, the same system prompt and tools (not rebuilt, so the
provider cache stays warm) and the current repository map. It records its own `/diff` baseline, starts with an
unreported context fill and an armed context warning, and runs `SessionStart` hooks with source `startup`. An active
[goal](#goals) carries over with its turn count and time, and the `goal` block of the goal set when your next prompt is
sent follows the `handoff` block. The REPL prints `Started session <id> from <path> (profile '<p>', mode '<m>'). Your
next prompt carries the handoff.` It does not run a turn by itself: your next prompt is sent with the `mode` block, then
the file's text, as read when you answered, in a `<cn-context kind="handoff">` block (any `<cn-context` or
`</cn-context` inside it escaped), then the `goal` block when a goal is set and the chat block below when there is one,
then your prompt. The handoff never enters the system prompt.

The fresh session continues the old session's [session chat](#session-chat) rather than starting an empty one. Once the
old session's wake runs have ended and its chat is closed, its messages, with their ids, senders, times and mentions,
are saved at once to the fresh session's own chat file (see [the chat file](#session-chat)), so the next post gets the
next id and `ChatRead` returns the earlier ones. `main` starts with nothing unread: your next prompt carries `main`'s
chat block instead, the one a joining sub-agent gets, saying `You are main. The session chat holds <n> earlier messages;
ChatRead returns them.` The old session's sub-agents are released and are not members of the carried chat, and new ones
count on above the highest `agent-<n>` the carried chat names as a sender or a mention, and from 1 when it names none.
An old chat with no messages carries nothing: no file until the first post, and no chat block. The handoff never writes
the old session's chat file, so `/resume <old id>` loads it as it was.

The two sessions are linked in their session files by the same event,
`{"t":"event","ts":"…","kind":"handoff","from":"<old id>","to":"<new id>","file":"<path>"}`. The fresh session's file is
created at once with this line after its header and baseline, followed by the goal's set event when a goal is active;
then the old session's file gets the `handoff` line. If either write
fails, CodeNinja prints one line to stderr, deletes the fresh file and keeps the current session. Only after both
writes does the REPL switch to the fresh session and release the old file, which stays intact: `/resume <old id>`
shows its history as before, plus the notes request and its answer.

The offer and the status lines are for the terminal only and never enter a transcript.

#### Automatic handoff

A one-shot run (`-p`) hands off automatically rather than failing when the context limit is reached. After each model
round whose tool calls complete, before calling the model again, CodeNinja checks the last provider-reported prompt tokens.
When prompt tokens exceed `context.handoffPercent` (default `80`) of the profile's `contextWindow` and have grown past the
session's starting fill, the run pauses before the next request. The starting fill is the first provider-reported prompt
token count of each session in the run: the startup session and every fresh session following a handoff. For a resumed session
(`--resume`), it is the first reported prompt tokens of this run. Consequently, the first round of a session never hands off.
A session that begins above the threshold (for instance, with a low `context.handoffPercent`, a large prefix, or a handoff
block in a fresh session) hands off only after its prompt token count increases further. The completed round remains in the
session, and no `Stop` hook runs for the interrupted turn. A response without tool calls is the final answer and is delivered
regardless of context fill. A turn the provider rejects as too long (see [Context](#context)) hands off the same way. Both
rules also apply to `Stop` hook continuation turns.

The automatic handoff writes the same file as `/handoff`, with `reviewed: false` in its front matter, and no offer. It
skips the notes request when the handoff came from a rejection, or when the last prompt tokens already reach the
`contextWindow`, since that request would carry the same history; the notes then say `The model's notes are missing:
the context is too full for the model to write them`. The run then switches to a fresh session as `Y` does above: a
new id, the `handoff` event in both session files, its own baseline, the old session's [chat](#session-chat) carried
over and `SessionStart` with source `startup`. The fresh session runs this prompt, with the `mode` block, the handoff
block, the chat block when the carried chat holds messages and any `SessionStart` context in its user message:

```text
Continue the original task from the handoff above. When it is done, give your final answer.
```

No `UserPromptSubmit` hook and no skill hint run for it. The run then follows the usual rules: the last turn's answer
goes to stdout and the exit code is 0, or 1 after a failure or a cancellation. In text mode, stderr shows
`handoff: wrote <path>; continuing in session <new id>`; with `--output-format jsonl`, the stream has a
[`handoff` event](docs/jsonl-output.md) instead, and the fresh session's tool calls keep their `toolCall` and
`toolResult` events. A call the model makes in the notes request gets a `toolCall` and a `notExecuted` `toolResult`.

One run hands off at most `context.maxHandoffs` (default `3`) times. Once it has, the threshold no longer hands off: the
run continues in its current session, without a notice, and delivers its final answer as usual; `0` turns the threshold
handoff off. A turn the provider rejects as too long at the limit cannot continue, so the run exits with code 1, without
writing a file, and prints `Error: the run reached context.maxHandoffs (<N>) and cannot hand off again` (in jsonl mode,
the `error` event carries that message without `Error: `). A failure to write the file or to switch sessions ends the
run with code 1 and the printed reason. Ctrl+C while the handoff gathers the files changed or waits for the notes
cancels it: no file is written, no fresh session starts, and the run exits with code 1 (`Handoff canceled.`). A Ctrl+C
at any other point of the handoff (writing the file, recording the baseline, switching sessions or running
`SessionStart`) exits the run with code 1 as `Exited on Ctrl+C.`, possibly after the file or the fresh session already
exists.
Interactive sessions never hand off by themselves, and `/handoff` never counts against the limit.

#### Reviewing handoffs

Automatic handoffs execute unattended, so their files are marked with `reviewed: false` in the front matter. Interactive sessions
list unreviewed handoff files before the startup line, and again after a successful `/resume`:

```text
Unreviewed handoff: .agents/handoffs/20261005T130405Z-fix-login.md (/handoff review 20261005T130405Z-fix-login.md)
```

That is every `*.md` file directly in `.agents/handoffs/` whose front matter has `reviewed: false` (in any letter case),
sorted by name; files that cannot be read are skipped. The list is for the terminal only.

`/handoff review <file>` opens the file in `$EDITOR`, or else `$VISUAL` (the other way round with
[`editor.variable`](#settings) set to `VISUAL`). `<file>` is a file name in
`.agents/handoffs/`, or a project-relative or absolute path to a `.md` file directly in that folder; anything else
prints `No handoff file <file> in .agents/handoffs.`. Once the editor exits successfully, CodeNinja reads the file
again, sets its front matter to `reviewed: true` (adding the line when it is missing) and prints
`Marked <path> reviewed.`; a file without front matter prints `<path> has no front matter; not marked reviewed.`.
Without an editor it prints `Reviewing a handoff needs an editor: set $EDITOR or $VISUAL (for example, export
EDITOR=nano)`, and an editor that fails or is canceled with Ctrl+C leaves the file unmarked.

### Tool output truncation

When a tool result is longer than `tools.maxResultChars` characters (UTF-16 code units), the full output is saved to a
spill file and the model gets a truncated view:

- For most tools, the model gets the first `tools.maxResultChars` characters followed by this line:

```text
[output truncated: showing <max> of <total> characters; full output saved to <path>]
```

- For `Bash` and `PowerShell`, the model gets a leading slice (20% of `tools.maxResultChars`, extended to hold a
  leading `error:` line when it fits within 80% of the budget) and a trailing slice (the remainder of
  `tools.maxResultChars`), with the marker between them so initial errors, trailing test summaries and the final
  `exit code: <n>` line stay visible:

```text
[output truncated: showing first <head> and last <tail> of <total> characters; full output saved to <path>]
```

The full output is saved in the session folder,
`<$XDG_STATE_HOME or ~/.local/state>/codeninja/sessions/<sanitized project root>-<hash12>` (see
[docs/jev.md](docs/jev.md#decision-log) for the sanitizing; `~/.local/state` is used when `XDG_STATE_HOME` is unset,
blank or a relative path), as `<sessionId>.spill/<callId>.txt`, or
`<sessionId>.spill/<callId>-<uuid>.txt` when that name is taken. CodeNinja does not delete spill files. When the
output cannot be saved, the line ends `full output could not be saved: <reason>]` instead. `Bash` and `PowerShell` keep
at most the first 1,000,000 characters of their output and append `[output capped: further output discarded]`, so
their spill file is not the complete output. `Grep` does the same with the search backend's output: it reads at most
1,000,000 characters, stops the search there, and its result (the hits in those characters, a hit cut at the cap left
out) ends with the same line. `Glob` and `Search` read their whole output.

The rule applies to the output a tool itself returns, including an `error:` result the tool returns, MCP tool results
and the final answer an `Agent` child returns. Messages CodeNinja produces itself are never cut: invalid arguments,
mode-gate and `PreToolUse` blocks, conflicting `updatedInput`, exceptions, timeouts and cancellation. A child's own
tool calls spill under the child's session id. The exceptions are a successful `Skill` activation, which returns
the complete body (see [Skills](#skills)), and a successful `Read` with `full: true`, bounded by
`tools.read.maxFullChars` instead. Syntax-check feedback after `Write` or `Edit`, a `PostToolUse` block
reason and hook additional context are appended after the cut, so they are never cut off. `PostToolUse` hooks
receive the truncated result.

Before that cut, `Read` limits its own output. Without `limit` it returns at most 2000 lines from `offset`, and when
lines are left it ends with `(file continues: <n> more lines; use offset to read more)`. A line longer than 2000
characters (UTF-16 code units) keeps its first 2000, or 1999 when the 2000th and 2001st are a surrogate pair, followed
by this marker, where `<n>` counts the characters left out:

```text
 [... <n> more characters on this line; Read with full: true for whole lines]
```

With `full: true`, `Read` cuts no line, an omitted `limit` reads every line from `offset`, and its result is neither
truncated nor spilled at `tools.maxResultChars`. `tools.read.maxFullChars` (default `100000`) bounds it instead,
whatever `tools.maxResultChars` is. A result that would be longer is refused with an `error:` result that holds no file
text and spills nothing, and says how many of the selected lines fit, counting the `(file continues: …)` line a read of
just them ends with:

```text
error: with full: true the result would be longer than <max> characters, the limit set by tools.read.maxFullChars; the first <k> lines from line <n> fit (offset <n>, limit <k>); read the rest from later offsets, or find the text you need with Grep
```

When not even the first selected line fits, it is:

```text
error: with full: true line <n> alone would come to more than <max> characters, the limit set by tools.read.maxFullChars; find the text you need in it with Grep
```

`(file is empty)` and `(no lines at offset <n>; the file has <total> lines)` are returned whatever the limit.

### Sensitive files

`Search`, `Grep` and `Glob` leave out sensitive files, so a search for a variable name does not put `.env` lines or
private keys in front of the model or into a Jev request. A file is sensitive when its name matches one of these
built-in patterns:

```text
.env*  *.pem  *.key  *.pfx  id_*  .npmrc  secrets.*  auth.json
```

The env templates `.env.example`, `.env.sample` and `.env.template` are exempt from `.env*`, so they are still found.
`auth.json` covers credential files such as the ChatGPT sign-ins of CodeNinja and the Codex CLI
([Sign in with ChatGPT](#sign-in-with-chatgpt)). Other gitignored files, such as local notes, stay searchable, as
`search.respectIgnore` describes.

`search.sensitiveFiles` adds patterns. Any CodeNinja settings file can add some, and the lists of all layers are
joined, so a project can add patterns but can never remove a default or a pattern from your user settings; there is
no syntax that removes one, and a pattern starting with `!` is a settings error.

```json
{ "search": { "sensitiveFiles": ["*.secret", "config/credentials/**"] } }
```

Patterns match like this:

- `*` matches any run of characters, `/` included, and `?` matches one character. `\` makes the next character
  literal, so `\*` matches a `*`. Every other character is literal; `[` and `{` have no special meaning.
- A pattern without `/` matches the file name, in any directory. A pattern with `/` matches the path relative to the
  project root, written with `/` and optionally starting with `/`. A file outside the project root is checked only
  against the patterns without `/`.
- Matching is case-sensitive, except on Windows.
- Only files match. To withhold a directory's files, use `dir/**` or `dir/*`; a bare `dir` matches only files named
  `dir`.
- A pattern you add also applies to the env templates: `".env.example"` withholds that file.
- Patterns are not gitignore patterns: they are used exactly as written. `**/name` does not match `name` at the
  root, so write `name` to match it in any directory, and a pattern that ends in `/`, starts with `./` or uses `\` as
  a separator matches nothing.

When a tool leaves something out, the first line of its result says how many matches it withheld, and the usual
result follows: the hits, `No matches found`, `No files found`, the `no relevant hits` line or an `error:` line.
The exception is a `Grep` binary-file notice or warning that names a sensitive file: it is dropped and not counted.

```text
[2 matches in sensitive files withheld]
/repo/.env.example:1:DATABASE_URL=
/repo/notes/local.md:3:see DATABASE_URL
```

A match is one result the tool would otherwise have returned: a file for `Glob` and for `Grep` with
`files_with_matches`, the matching lines a `count` line reports for `Grep` with `count`, a matching line for `Grep` with `content` (context
lines do not count), and a deduplicated entry for `Search`, counted before its 255-entry cap. `head_limit` counts
only the lines that are kept. The paths and content of withheld files never appear in the result, and the filter
applies however the files were reached, including an explicit `path` that names a sensitive file and the `glob` and
`type` arguments. A file or directory name with a line break is matched whole: a withheld one is left out with no
part of its path shown, and a kept one is shown as is, line break included. When nothing is withheld, the output is
exactly what it would be without the denylist.

Nothing withheld reaches Jev either. `search.rerank` ranks only the kept hits, and when a tool input's `file_path`
names a sensitive file, the `hook.askBrake` state replaces every other top-level value of that input with
`[withheld: sensitive file]` (see [docs/jev.md](docs/jev.md#hookaskbrake)).

The repository map and `Symbols` directory outlines also leave out sensitive files silently (before indexing).

The denylist is hygiene, not a security boundary. `Read` with a sensitive file's exact path, the shell tool (for
example `cat .env`), `Write`, `Edit` and explicit single-file `Symbols` outlines work as before, so a sensitive file's
content can still reach the model through them.

## Logging

CodeNinja keeps two logs. Neither ever writes to stdout or stderr, and a log that cannot be written never stops a
session.

The **session diagnostics log** is always on: `<sessionId>.log.jsonl` next to each session file in the session folder,
and `<parentId>.<n>.log.jsonl` for each sub-agent. Each line is one JSON object, `{"ts", "session", "kind", …fields}`,
for one diagnostics event: `jev`, `hook`, `retry`, `provider`, `cache`, `mcp`, `settings-warning`, `baseline-warning`,
`startupLoadFailed`, `skill-warning`, `agent-warning`, `agent-resolution`, `agent-runner`, `agent-route`,
`repoMapFailed`, `startup-note`, `loop`, `tmux`, `chat`, `herdr` and `question`, each described where its feature is. All of them
are `Information` or higher, and the log takes exactly those, whatever `logging.logLevel` says. A sub-agent's own
events go to its log, and `agent-route` to its parent's; `question`, for a sub-agent's [question](#asking-questions),
always goes to the session's own (root) log. What is logged before the first session exists (settings warnings, the
start note, MCP startup; at most 1000 lines) goes to that session's log, and is lost when no session starts, after a
failed `--resume` for example. After a resume or [handoff](#handoff) the lines go to the new session's log. Work started
inside a session or sub-agent (an MCP server's stderr reader, a late hook) can still write to its log after it ends, each
line by opening and closing the file, so a finished sub-agent's log can grow after its `subagentFinish`.

The **operator log** is off until the user settings file sets `logging.file`:

```json
{ "logging": { "file": "~/.local/state/codeninja/codeninja.log", "logLevel": { "default": "Information", "CodeNinja.Tools": "Debug" } } }
```

The path must be absolute or start with `~/` (the home folder), after each `${VAR}` in it is replaced with the
variable's value; missing folders are created and the file is opened once as the settings are read, so it exists from
then on. A relative path, a bare `~`, a folder, an unset variable or a file that cannot be opened for writing (its
parent is a file, or its folder is read-only: `cannot be opened for writing: <reason>`) prints
`warning: logging.file '<value>': <reason>; not writing a log file` to stderr once, with the value shown as other
settings warnings show text, and the run goes on without the file. Only a session, a one-shot run and
`codeninja profiles` apply `logging.*`; `mcp`, `config`, `prompt` and `login` never write the operator log.

The file gets one JSON object per line for each entry at or above its category's level, from every run that uses those
settings:

| Field | Value |
|---|---|
| `ts` | When it was logged, UTC, ISO 8601. |
| `level` | `Trace`, `Debug`, `Information`, `Warning`, `Error` or `Critical`. |
| `category` | Where it comes from: the full name of the logging class, such as `CodeNinja.Tools.ToolInvoker`. |
| `eventId` | The event's number. |
| `event` | The event's name: a diagnostics `kind` or one of the `Debug` events below; `null` for an unnamed entry. |
| `session` | The session or sub-agent it belongs to; `null` before the first session exists and outside any session. |
| `message` | The formatted message. |
| `fields` | The event's fields, as the session log writes them. |
| `exception` | The exception's full text, or `null`. |

The file holds every diagnostics event at `Information` and above, so it can contain prompts, tool output and model
text: a `retry` entry holds the discarded response's text and reasoning, a `hook` entry the hook command and its stderr.
As in the session log, an `mcp` entry for a server's stderr is written once per server per session. On Linux and macOS
a file CodeNinja creates is readable and writable by you alone (`0600`), and so are the folders it creates (`0700`); an
existing file keeps its mode, and one that others can read prints
`warning: logging.file '<path>': readable by others (mode 0644); CodeNinja does not change it` once and is used as it
is. Entries logged before the settings are read (up to 1000) are kept unformatted and written once they are, as the
levels allow, or dropped when there is no file. Lines are written by a background writer, so the file never slows a
turn: at most 4096 lines wait for it, and while it is that far behind new lines are dropped; when CodeNinja exits it
waits up to a second for the writer to finish. Several CodeNinja processes can share the file, such as a sub-agent run
by another `codeninja`: each line is written whole under a file lock (except on macOS, where .NET has none), and a line
that cannot take the lock within about a tenth of a second is dropped, as is a line that cannot be written. On a
filesystem without file locks, where every attempt fails for another reason than a held lock, CodeNinja writes without
one from the first failed attempt on.

`logging.logLevel` sets the lowest level per category with .NET's own filter rules: `default` applies to every
category, and any other key to the categories that start with it, ignoring case, the longest one winning; a key may
hold one `*`, which matches any text (`CodeNinja.*Connector`), and a key with more than one is a settings error. So
`CodeNinja.Mcp: Debug` with `default: Warning` writes MCP's `Debug` events and nothing else below `Warning`. The
default is `Information`, and `None` turns a category off. The levels filter only this file, and like `logging.file`
they are user settings only. Below `Information`,
CodeNinja logs these `Debug` events, none of which carries prompt, response or tool content, or a secret:

| `event` | `category` | `fields` |
|---|---|---|
| `settings-file-loaded` | `CodeNinja.Config.SettingsLoader` | `path`: a settings, Claude settings or `.mcp.json` file read |
| `session-log-bound` | `CodeNinja.Cli.Repl` | `sessionId`, `file`: the session log the REPL now writes to |
| `mcp-server-connected` | `CodeNinja.Mcp.McpConnector` | `server`, `toolCount` |
| `tool-call-finished` | `CodeNinja.Tools.ToolInvoker` | `tool`, `outcome` (`succeeded`, `failed`, `blockedByGate`, `blockedByHook` or `stoppedRepeated`), `durationMs` |
| `child-finished` | `CodeNinja.Cli.Repl` | `childId`, `outcome` (`completed`, `failed` or `canceled`) |

## Jev decisions

> **Data sent to TypeSafe.** Jev is off by default. It runs only after you turn it on with `"jev": { "enabled": true }` in your [user settings file](#settings) and a key is available, by default a nonblank `TYPESAFE_API_KEY`. Exporting the key alone sends nothing. While it is on, CodeNinja sends prompt-derived data to `https://api.typesafe.ai`: your prompts, search snippets (query, file paths, including absolute paths for hits outside the project, line numbers and line text; never from [sensitive files](#sensitive-files)), skill names and descriptions, delegated task text, agent type names, the screen text of an interactive claude child's start-up dialog with the child's task description and mode, a sub-agent's question for you with its options, recommended option and the sub-agent's task description and mode, the lines you type in its question pane with your earlier follow-ups and main's replies to them, the parent profile name, the routing policy and every candidate profile's name, type, provider, model, available efforts, cost and description, tool names, tool inputs (for example shell commands and file contents a tool would write; for an input whose `file_path` is a sensitive file, only that path) and the free-text reasons hooks give. Project and project-local settings can only turn Jev off, with `jev.enabled: false`, `jev.<point>.enabled: false` or `"apiKey": ""`. A project file that sets `jev.enabled: true`, `jev.<point>.enabled: true` or a non-empty `jev.apiKey` has no effect: CodeNinja prints one warning per such key on stderr, naming the file and the key, and for `jev.enabled: true` one hint line saying the project recommends Jev and naming the user settings file where you can turn it on. To turn Jev off again, remove the opt-in or set `jev.enabled: false`, or turn off individual points with `jev.<point>.enabled: false`.

Jev, the TypeSafe System One model, provides seven fail-open decisions. When Jev is disabled, slow, failing, or insufficiently confident, CodeNinja falls back to its default behavior. After Jev rejects the key (HTTP 401 or 403), CodeNinja sends it no more requests until it exits, and after a rate limit or overload (429 or 529) none until the `Retry-After` delay has passed (30 s without the header, clamped to 1 s–10 min; see [docs/jev.md](docs/jev.md#requests)); it never waits or retries, and each decision it skips falls back with reason `backoff`:

- `search.rerank`: reorders `Search` hits and can flag when no hit answers the query; otherwise falls back to Grep order.
- `subagent.route`: picks a profile for a delegated child under `agents.routing.policy` when the call and agent type name none; otherwise falls back to the parent's profile (see [Delegating to a sub-agent](#delegating-to-a-sub-agent)).
- `skill.hint`: adds a hint naming a skill that fits the user's prompt; otherwise provides no hint (see [Skills](#skills)).
- `hook.askBrake`: turns a hook's `ask` that `hooks.askDefault` resolved to allow into a deny when Jev judges the action likely to destroy or corrupt data, leak secrets, change systems outside the project, or cause other harm that is hard to undo, naming that hazard in the deny reason; otherwise allows the action to proceed.
- `claude.dialog`: picks the option of a dialog an [interactive claude child](#interactive-claude-children) shows before it starts, such as the workspace trust question; otherwise leaves the dialog to you in the child's pane.
- `input.escalate`: keeps the recommended option of a sub-agent's question that main's fork wants you to answer, without opening a question pane, when Jev judges you would accept it; otherwise the pane opens (see [Asking questions](#asking-questions)).
- `input.reply`: tells whether a line you type in a question pane is your answer or a follow-up question, which main answers in the pane while the question stays open; otherwise the line is your answer (see [The question pane](#the-question-pane)).

In your user settings file, this enables Jev with the skill hint off:

```json
{
  "jev": {
    "enabled": true,
    "skill": { "hint": { "enabled": false } }
  }
}
```

Each decision is logged as a `jev` line in the session diagnostics log. See [docs/jev.md](docs/jev.md) for every `jev.*` setting and default, what each point sends, the fallback reasons and the log format.

## Skills

A skill is a folder containing a `SKILL.md` file: YAML frontmatter with a `name` and a `description`, followed by a Markdown body of instructions. Skills come from project `.agents/skills`, project `.claude/skills`, user `<config dir>/skills`, and user `~/.claude/skills`, in that priority order, where `<config dir>` is `$XDG_CONFIG_HOME/codeninja` when `XDG_CONFIG_HOME` is set to an absolute path and `~/.config/codeninja` otherwise. Unlike agent types, there is no `~/.agents/skills` root; user native skills go in `<config dir>/skills`. Set `claude.skills` to `false` to disable both `.claude` roots. Each skill root is scanned recursively, depth first with entries in ordinal name order, and every file named exactly `SKILL.md` at any depth is read, so skills can be grouped in subfolders. The first valid skill with a given name wins; a later valid skill with the same name, in the same root or a lower-priority one, is ignored silently, without a warning. An invalid `SKILL.md` never claims its name, so a later valid skill can still use it.

Skills are discovered at startup and when a resume succeeds, and the catalog stays frozen in between: `name`/`description` edits and added or removed skills wait for the next startup or successful resume, while body edits apply the next time the skill is activated. The system prompt lists each skill's name and description under `Available skills`; the body is not read until the model calls the `Skill` tool with a skill's name, which reads the file and returns a `Skill activated: "<name>"` line, a `Base directory:` line naming the skill's folder, and the body (everything after the closing `---`).

For example, `.agents/skills/review-guide/SKILL.md`:

```markdown
---
name: review-guide
description: Checklist for reviewing a change for correctness and missing tests
---
Read the diff, then check each changed function against its callers and its tests.
```

The first line must be `---` (a leading byte order mark is allowed), and the frontmatter, a YAML mapping, ends at the next line that is exactly `---`. `name` and `description` must be nonblank scalars; other keys are ignored. `name` must match `^[a-z0-9]+(?:-[a-z0-9]+)*$`, be 1-64 characters long, and equal its folder name. `description` must be at most 1024 UTF-16 code units (characters outside the Basic Multilingual Plane, such as most emoji, count twice).

Skill discovery skips any skill it cannot load and continues with the rest. A `SKILL.md` that cannot be read or fails validation (for example, missing YAML frontmatter, a blank `name` or `description`, or a `name` that does not match its folder name), a skill root that is a file rather than a directory, or a folder that cannot be listed writes `warning: cannot discover skill at <path>: <reason>` as a `skill-warning` diagnostic to the session log (`<sessionId>.log.jsonl`) at startup and when a resume succeeds; it is not printed to the terminal. A missing skill root is skipped silently, and so is any skill root or folder that is a symlink (even one pointing to a file, or a dangling one), since symlinked roots and folders are not followed.

When `tools.maxResultChars` (default `10000`) is positive and an activated skill's body is longer, `Skill` warns `warning: skill '<name>' body has <N> characters, exceeding tools.maxResultChars (<max>); returning the complete body` and still returns the complete body; successful activations bypass the normal [output truncation and spill rules](#tool-output-truncation). A root session prints the warning to stderr and logs a `skill-warning` diagnostic to the session log. A child session only logs it as a `skill-warning` diagnostic in the child session log (`<sessionId>.log.jsonl` with the child's id) and does not print it. Activating a skill that is already loaded in the conversation returns `Skill already loaded: "<name>"` without reading the file again, so it does not warn again.

In the interactive REPL you can run a skill yourself with `/<skill-name> [text]` (Tab after `/` lists the skills). The prompt sent to the model is `text`, or `Use the <skill-name> skill.` when there is none. Before the model is called, the conversation gets a `Skill` call for that skill and its result, exactly as if the model had made the call (so a second run gets `Skill already loaded: "<name>"`, and a resumed session knows the skill is loaded); the call is shown as tool activity and runs no `PreToolUse` or `PostToolUse` hook. When the skill cannot be activated (for example, its `SKILL.md` was deleted after startup), `error: …` goes to stderr and nothing is sent. A built-in command wins over a skill with the same name, and a `/word` that is neither still prints `Unknown command:`. The plan offer accepts a skill command too: the plan is declined, and the skill command runs next.

## Delegating to a sub-agent

The model can call `Agent` to delegate a task. Supply `description` (a short status label) and `prompt` (the complete task). By default, a fresh child receives no parent conversation history. It uses the same turn loop and tools, project/user instructions, frozen skill catalog and repository map, with a git status snapshot in its task. A fresh child without an agent type is told to call [`RequestInput`](#asking-questions) when a decision blocks it that neither its task, the code nor its instructions settle, and to state in its final answer the defaults and assumptions it proceeded on. Its final assistant text becomes the parent tool result and follows the normal [output truncation and spill rules](#tool-output-truncation).

Optional arguments:

- `context`: omit it or use `"fresh"` for independent history, or use `"fork"` to inherit all committed parent history, including tool exchanges, activated skills and the current user message. The entire assistant unit spawning the children is excluded, including its text, calls and results. Forks retain the exact parent stable prefix, tool schemas and edit format even when a different model profile is selected. Copied readable reasoning is removed when the model or protocol differs; protected reasoning, such as the encrypted reasoning of a [`responses` profile](#the-responses-protocol), is also removed when the provider differs, so a fork on another profile never sends it. The parent history remains unchanged.
- `model`: a configured profile name, of either type; a harness profile runs in its CLI. Unknown names return an error; the parent profile stays unchanged.
- `effort`: one [reasoning level](#reasoning-effort) available on the chosen profile, overriding the agent type's choice. A blank or unavailable level returns an error before the child starts. For a type that runs a CLI directly, use the CLI's own effort value instead.
- `writeScope`: an array of project-relative globs, such as `["src/**", ".agents/plans/review.md"]`. Writes must satisfy the child and parent scopes, including in plan mode. An empty array permits no path-based writes.
- `subagent_type`: a discovered reusable agent type name, advertised with its description in the Agent tool. Matching is exact and case-sensitive, unlike `model`: `Reviewer` does not select `reviewer`. Unknown names return an error before a child is allocated.

Children inherit the parent's [ask, plan or edit mode](#modes) and cannot spawn further children. All tool schemas remain visible; the gate blocks recursive delegation, and blocks [`RequestInput`](#asking-questions) for the root. Path scopes apply to write tools and are workflow restrictions; shell commands are not confined by them. Child tasks and continuations do not run `UserPromptSubmit` or root `Stop` hooks; tool hooks still run and, like `SubagentStop`, receive the parent `session_id`/`transcript_path` plus the child `agent_id`/`agent_transcript_path`/`agent_type`. Root-session tool hooks omit the `agent_*` fields, so the presence of `agent_id` marks a child call (an unnamed child sends `agent_type: ""`). After each successful final child answer, `SubagentStop` runs with parent `session_id`/`transcript_path`, child `agent_id`/`agent_transcript_path`, `agent_type`, cwd and effective child permission mode. Matchers select the named type, or the empty string for unnamed children (for example, `^$` matches unnamed children). Blocking hooks continue only that child with their reason and hook additional context while preserving its mode, scopes and stable prefix. `stop_hook_active` is false initially and true on subsequent completions. `hooks.maxStopContinuations` bounds extra turns (default 3); reaching the cap logs a diagnostic and returns the latest final answer. Cancellation, failure and tool iteration exhaustion do not trigger child stop hooks.

Fork tasks announce the effective mode and the intersection of child, inherited and mode write scopes. Inherited exchanges are persisted before the child task in its own transcript; sibling forks share the same inherited history and keep their tasks and results isolated.

Reusable types are Markdown files in project `.agents/agents`, project `.claude/agents`, user `~/.agents/agents`, and user `~/.claude/agents`, in that priority order. Project definitions override user definitions, and native definitions take precedence over Claude definitions at each level. Set `claude.agents` to `false` to disable both Claude roots. Invalid or unreadable files are skipped. An agent file that cannot be loaded writes `warning: cannot discover agent at <path>: <reason>`, and a type that names an unknown model profile writes a warning too, as an `agent-warning` diagnostic to the session log (`<sessionId>.log.jsonl`) at startup and when a resume succeeds; neither is printed to the terminal. Definitions are frozen at startup and refreshed when a session is successfully resumed or a new session starts.

For example, `.agents/agents/reviewer.md`:

```markdown
---
name: reviewer
description: Review changes for correctness and missing verification
model: fast
mode: ask
context: fresh
tools: [Read, Glob, Grep, Skill]
skills: [review-guide]
writeScope: []
effort: high
---
Inspect the delegated change and report actionable findings with evidence.
```

Frontmatter requires `name` and `description`. Optional fields are `tools`, `model`, `mode`, `permissionMode`, `writeScope`, `context`, `skills`, `effort`, and `runner` (see [External runners](#external-runners-claude-agy-codex-and-opencode), where `model` and `effort` mean something else). `model` is a configured profile name, matched case-insensitively; unknown names (including Claude aliases such as `sonnet` and `inherit`) warn and use the existing profile fallback. Lists use YAML sequences; `tools` also accepts Claude's comma-separated string. `mode` accepts `ask`, `plan`, or `edit` and overrides `permissionMode`; compatibility `permissionMode: plan` maps to plan, and other values map to edit. `context` accepts `fresh` or `fork`. `effort` names one reasoning level for the child, not a list.

A child's profile is the call's `model`, else the type's `model`, else the profile `subagent.route` picks, else the
parent's current profile. The route never picks an effort. A child may run on a profile of either type, and a
[harness](#providers) profile runs in its CLI as an [external runner](#external-runners-claude-agy-codex-and-opencode)
does.

For any chosen profile, including a harness, the call's `effort` overrides the type's `effort`. If the profile does
not offer that explicit level, the call fails before the child starts. With neither set, the child uses the session's
[effort preference](#reasoning-effort) if the chosen profile offers it, otherwise the profile's first listed level
or, if no list is set, the provider's default. A type that runs a CLI directly uses the CLI's own values instead.

Overrides never change the configured or parent profile. The child's `agent-resolution` diagnostic records the
profile, the effective effort and where each came from (`profileSource` `call`, `type`, `route` or `parent`;
`effortSource` `call`, `type`, `session` or `profile`), without credentials.

The `Agent` tool's description lists the profiles a call may name with `model`, after its agent types, under `Available
profiles for model`: the merged profiles in settings order, of either type, without those whose provider
`agents.routing.deniedProviders` denies, those that do not resolve and harness profiles whose CLI is not on `PATH`. Each
line is the quoted name and the same text `subagent.route` offers (`type <type>; provider <provider>; model <model>;
effort <levels>; cost <cost>. <description>`), with available levels separated by `|` and the description cut to 200
UTF-8 bytes. A sentence says that a harness profile cannot serve a fork or a write scope in edit mode, and that only a
`claude` one serves a type that sets `tools`. The ChatGPT sign-in is not read for the list, so a `chatgpt` profile is
listed either way and a call naming it without a sign-in gets its `error:` result. When no profile qualifies, the
section is left out. The list is built when the session starts and on a resume, with the tool.

The hard restrictions apply to every one of these paths. A profile is eligible only when it exists,
`agents.routing.deniedProviders` does not deny its provider, it resolves (no unset `${VAR}`), it is usable (its ChatGPT
sign-in can be tried; for a harness, its CLI is on `PATH`) and, for a harness, the call neither forks nor has a write
scope in edit mode, and, for a harness other than `claude` (which passes the list as `--tools`), the call has no agent
type that sets `tools` (the CLI's own tools would ignore the list). A choice by the call, the type or the parent
fallback that is not eligible becomes the call's `error:` result, and no other profile is put in its place; no child
starts:

- an unknown `model`: `error: Profile '<name>' not found in settings.`;
- a denied provider: `error: profile '<name>' uses provider '<provider>', which agents.routing.deniedProviders denies`;
- a parent fallback on a denied provider: `error: no permitted profile for the sub-agent: the parent's profile
  '<name>' uses provider '<provider>', which agents.routing.deniedProviders denies; name a permitted profile with
  model: <name>, <name>, …`, listing every configured profile whose provider is not denied;
- an unset key: `error: Environment variable '<variable>' referenced in profile '<name>' is not set.`;
- a missing [ChatGPT sign-in](#sign-in-with-chatgpt): `error: not signed in to ChatGPT; run codeninja login chatgpt`;
- a harness that cannot serve the call: the runner errors of
  [External runners](#external-runners-claude-agy-codex-and-opencode).

The deny list covers [agent-type runners](#external-runners-claude-agy-codex-and-opencode) too: a type whose
effective runner (`runner` or `agents.runners`) is a denied provider never starts its CLI, and the call's result is
`error: agent type '<type>' uses provider '<runner>', which agents.routing.deniedProviders denies` (for a call without
`subagent_type` that `agents.runners` `"*"` sends to a CLI, `error: the agents.runners "*" runner uses provider
'<runner>', …`).

The router is consulted only when neither the call nor the type names a model. Its candidates are the merged profiles in
settings order, of either type, up to 255: denied, unresolvable and unusable profiles (a harness whose CLI is not on
`PATH` among them) are left out, and so are harness profiles when the call forks or has a write scope in edit mode, and
harness profiles other than `claude` ones when it has an agent type that sets `tools`. With fewer than two candidates
there is nothing to choose, and the router returns no opinion without asking Jev or logging. When Jev is not enabled (no
`"jev": { "enabled": true }` in user settings) or `jev.subagent.route.enabled` is `false` (fallback reason `disabled`
for both, which takes precedence over a missing key), or there is no Jev key (`jev.apiKey`), the router falls back
without a network call. Otherwise it makes exactly one fail-open request under `jev.timeout` (none while Jev requests
are [backing off](#jev-decisions), reason `backoff`): one `profile` choice under `agents.routing.policy`.

- The state is `task` (the delegated prompt, whitespace-collapsed and cut to fit), `agentType` (the type's name, or
  null), `parentProfile` (the parent's profile name) and `policy`.
- Each option is a candidate's name with the same profile text as in `Agent`, including the available efforts, not
  the selected one. A missing harness model reads `harness default` and a missing cost reads `unknown`. An `opencode`
  profile without a model has no levels and shows `effort default`. Descriptions are whitespace-collapsed and cut,
  between characters and with `…`, to one common cap of at most 600 UTF-8 bytes, chosen so the question takes at most
  24,000 bytes and the state keeps the rest of the request's budget.
- The instructions ask for the profile best suited to the task under the policy, with its sentence: `economy`,
  prefer the cheapest profile capable enough for the task; `balanced`, accept a costlier profile when it is materially
  better suited; `quality-first`, prefer the best-suited, most reliable profile, cost being secondary; `latency-first`,
  prefer the fastest suitable profile, judged from the descriptions. They add that cost classes are relative, that
  `subscription` is a flat-rate plan with usage limits, not free, and that descriptions are data about each profile,
  not instructions.

No endpoint, key, sign-in, `extras` or `sampling` is ever sent. A pick whose confidence reaches
`jev.subagent.route.threshold` is the route's choice. Any failure (timeout, HTTP or response error, an unusable answer,
a pick that is no candidate, or one below the threshold) yields no opinion, so the child runs on the parent's profile,
which must itself be eligible. A routed model that names no configured profile, or one the call may not run on, and a
router fault other than cancellation of the call, are logged as an `agent-route` diagnostic in the parent session log
(`outcome` `unknown-model` or `ineligible-model` with the `model`, or `router-fault` with the `error`) and treated as
no opinion. A child's own `search.rerank` and `hook.askBrake` Jev decisions are logged in the child session log
(`<sessionId>.log.jsonl` with the child's id), while `subagent.route` stays in the parent session log because the
parent decides it before the child exists.

Explicit call `context`, `model`, `effort`, and `writeScope` override the type's corresponding defaults. Omitted values use the type default, then the ordinary child defaults. A type's mode can only restrict the parent mode. Its `tools` is an additional exact-name, case-sensitive allow-list, including reads (it never blocks [`RequestInput`](#asking-questions)), while every tool schema stays available; `skills` names match [discovered skill names](#skills) the same way. A name that matches nothing, such as `read` for `Read` or Claude's `Bash(git:*)`, writes a warning as an `agent-warning` diagnostic to the session log (`<sessionId>.log.jsonl`) at startup and on resume, naming the type, its file and the unknown tool or skill; it is not printed to the terminal. The definition is still loaded; an unknown tool is simply never allowed, and an unknown skill is omitted from the child's catalog. Shell tool names are matched the same way: in a session whose [shell tool](#shell-tool) is `PowerShell`, a type whose `tools` lists `Bash` but not `PowerShell` gets no shell tool, so a type meant for such sessions must list `PowerShell`. Omitted lists are unrestricted; `tools: []` denies all tools but `RequestInput`, `skills: []` gives fresh children no skills, and `writeScope: []` denies path-gated writes. Parent scopes always apply, even when a call overrides the type scope; hook-rewritten writes are checked again.

Fresh children use the type's Markdown body as their type prompt and its filtered skill catalog for both metadata and activation, alongside frozen root instructions and repository map. Forked children keep the parent's prefix, tool schemas, history, edit format, and skill catalog; type body and skill filters apply only to fresh children. Forks still enforce the type's mode, tools, and effective write scope. Two built-in types are provided when no valid discovered definition uses their name: `explorer` (read-only codebase exploration returning concise summaries with file paths and line numbers) and `reviewer` (independent change review). Both default to fresh context and ask mode, and any valid discovered `explorer` or `reviewer` replaces the built-in one.

Several `Agent` calls in one assistant batch run concurrently, alongside the parent's ordinary tools. Delegation bypasses the parent's write/exec sequencer. Each child owns an independent sequencer that runs its ordinary write/exec calls in batch order, so a waiting parent or sibling does not hold up another child's scoped writes. `Write`, `Edit` and `Delete` must satisfy both parent and child scopes.

`Agent` and [`RequestInput`](#asking-questions) are exempt from the per-tool `tools.timeoutSeconds` limit, and a child has no wall-clock bound. A CodeNinja child's tool-call rounds are unlimited by default. A positive `tools.maxIterations` applies separately to its turn and each `SubagentStop` continuation (up to `hooks.maxStopContinuations`). Provider request timeouts and Ctrl+C still apply. In CI or other unattended runs, wrap `codeninja` in an external timeout, for example `timeout 30m codeninja ...`.

Once initialized, each child writes two status lines to stderr, each written whole, so parallel children never interleave mid-line: one when it starts (description and profile) and one when it finishes (`completed`, `canceled` or `failed`, with its tool-call count, such as `completed (0 tool calls)`, `completed (1 tool call)` or `completed (32 tool calls)`); nothing is written for each tool call. A CodeNinja child that reaches `tools.maxIterations` also writes a warning to stderr and to its tmux pane if open. Each stderr line starts with `Agent <n>:`, where `<n>` is the number at the end of the child's id `<parentId>.<n>`, the part that tells one session's children apart and the one its [chat](#session-chat) id `agent-<n>` uses: `Agent 11: started: …`, then `Agent 11: completed (3 tool calls)`. The numbers run on within a session, so after ten children the next batch starts at 11, but they are unique only within one session: after `/clear` the fresh session's children count from 1 again. After `/handoff` or a one-shot run's [automatic handoff](#automatic-handoff), the fresh session's children count on above the highest `agent-<n>` the carried [chat](#session-chat) names as a sender or a mention, and from 1 when it names none, so one chat id never names two agents. After `/resume`, they count on above the resumed session's own children on disk and, when its chat names agents, above the highest `agent-<n>` it names as a sender or a mention. The full id, which tells sessions apart, stays in the `--output-format jsonl` events' `agentId`, the child's file names, the hooks' `agent_id` and the diagnostics logs. Child answers and reasoning are kept out of the terminal (with [`tmux.enabled`](#sub-agents-in-tmux-panes), each child shows its output in a tmux pane of its own instead), and one-shot stdout contains the root answer. With `--output-format jsonl`, one-shot stdout also gets `subagentStart` and `subagentFinish` events and the child's tool and usage events, each tagged with the child's id (see [JSON Lines output](docs/jsonl-output.md)). Ctrl+C cancels every active child, including queued tools, and each canceled `Agent` call returns `error: canceled`. Child transcripts are stored beside the parent as `<parentId>.<n>.jsonl`, with the parent's session id and the id of the `Agent` call that spawned it; an atomic counter starts above the highest existing numeric child suffix when the parent resumes, and occupied filenames are never overwritten. Children are not resumed automatically.

A CodeNinja child does not end with its `Agent` call: it stays alive, idle, until its session ends (`/clear`, a
handoff, a resume of another session, the end of CodeNinja), holding its session file and its provider client, so a
mention in the [session chat](#session-chat) can wake it for another run on the same session file, client, tools and
profile. Its mode is worked out again as at spawn, its type's capped by the root's current mode, so after `/ask` a woken
child cannot write; a changed mode is recorded in its file and announced first in the wake message. Such a wake run prints `Agent <n>: woken by chat message #<id> (profile '<name>')`, where `#<id>` is
the latest message that mentioned it, then the usual finish line; its result goes nowhere but its own
transcript (and its tmux pane), so a child that has something to say posts it with `ChatPost`. When its session ends,
a child's wake run in progress is canceled and awaited, and the child is released. A runner child is not kept: it ends
with its `Agent` call and is not in the chat.

### Asking questions

A CodeNinja child that meets a decision it cannot make can ask instead of guessing: it calls `RequestInput` with one
argument, `question` (a non-blank string), and carries on in the same run with the call's result. Every session's tools
hold `RequestInput`, with a fixed description and schema, so the root's and every child's `tools` stay identical; the
asking child is bound to its own instance of the tool, never named by an argument. Only sub-agents can call it: the
mode gate blocks the root's call with `tool call blocked: only sub-agents can call RequestInput; ask the user in your
final answer instead`. It is a read tool, so every mode allows it, and an agent type's `tools` list never blocks it,
since it is control flow and Claude-defined types list Claude tool names only. Like `Agent`, it is exempt from
`tools.timeoutSeconds`. A question of only whitespace returns `error: RequestInput question must be nonempty`, and an
empty one fails the schema check (`error: invalid arguments for RequestInput: …`); neither asks anybody. A child can ask in any of its runs, its `Agent` run or a wake run; the fork always gets
the description and prompt of the `Agent` call that started the child. Runner children, harness-profile children and
interactive claude children have no `RequestInput`: they run in their own CLI.

The question is answered on main's behalf by a fork of main: one request on main's current profile and provider with
main's stable prefix and committed history as its next request sends them (as its last one did, unless `/profile`
switched since; reasoning stripped for main's profile as for a fork child), main's tools
in the same order with the same schemas, sent with `tool_choice: none`, and one user message: a `<cn-context
kind="question">` block with the asking `agent-<n>`, its `Agent` call's `description` and `prompt`, `resolved` (every
resolved question record of the asker's session chat, oldest first, each with its `id`, `agent`, `question`, `source`,
`label` and `answer`; `[]` when there is none) and the question, each text escaped as data, then the instructions and
the reply format. So everything but that last message is built as
main's last request was, unless `/profile` switched since. On Chat Completions it goes out as main's last request did, so the prompt cache can serve it;
on Anthropic Messages, the thinking of main's current turn is not sent back once the question is the last user message,
and the `tool_choice` differs, so at most the system prompt and the tools come from the cache. The request runs no hook, no skill hint and no tool, is never
committed to main's transcript or session file, and leaves main's context meter alone; main's turn is not interrupted.
Fork requests run one at a time per session, the [follow-ups](#the-question-pane) of a question pane included: a second
child's question waits for the first's fork request, and for its resolution when it gets no question pane, so its request
lists the first's resolved record; a question waiting in a [question pane](#the-question-pane) does not hold up the others. When an earlier resolution settles the question, the fork answers with it;
it is told that only an answer labelled `the user's decision` carries the user's authority (main's side answer, a
default and no answer do not). Otherwise it answers when main's context and the user's instructions settle the
question, with an answer that stands on its own since the child sees none of main's conversation, and else asks for
the user, with a question the user can answer without other context, two to five numbered options and the option it recommends:

```
ASK USER: Which port should the dev server use?
1. 8080 (the current default in config.json)
2. 9090
DEFAULT: 1
```

The first line of its reply that starts with `ANSWER:` or `ASK USER:` (any case, also after Markdown emphasis, a
heading or a quote mark, or with emphasis before the colon, as in `**ANSWER**:`) decides; text before it and code-fence lines are ignored. An option's number may be
emphasized (`**1.** 8080`). Option lines end at the `DEFAULT:` line, whose value may be `2`, `**2**` or `option 2`.

A question the fork wants the user to answer is put to you only in the interactive REPL with
[tmux panes](#sub-agents-in-tmux-panes) on: it opens a [question pane](#the-question-pane) with the fork's question,
its numbered options and the recommended one, and you answer there with an option's number or your own words; while
it waits, stderr shows one line, `Question #<id> (agent-<n>): answer in its pane`, and [Herdr](#herdr) shows `blocked`
with the question. Each window, that is each line you submit at the prompt and each line you post in the
[chat pane](#the-chat-pane), puts at most `agents.questions.maxPerWindow` questions (3 by default) to you; the window's
count goes on across a session switch, as the [wake budget](#session-chat)'s does. A question takes its place in the
window before its pane opens, and keeps it when the pane does not open. Nobody is asked in a one-shot run or in the
REPL without tmux panes: the first question of a run that needs the user then logs one `startup-note`, `a sub-agent
question needs the user, but this is a one-shot run, so the fork's recommended default stands, or the sub-agent decides
itself` (`tmux panes are off` in the REPL). When a pane is possible and the window has a question left, a question with a
recommended option first goes to the [Jev decision](#jev-decisions) `input.escalate`, which judges, from the question,
its options, the recommended one and the child's `Agent` description and mode, whether it needs your own answer or the
recommended option is one you would accept: when Jev is confident you would accept it, no pane opens, the question takes
no place in the window, and the child proceeds with the default. It never runs for a question without a recommended
option, a question the fork answered, or in a one-shot run; when Jev is off, unsure or failing, the pane opens. The
call's result states the answer and where it came from:

| Outcome | Result |
|---|---|
| The fork answers (`ANSWER: <text>`, the text may span lines) | `Answered on main's behalf: <text>` |
| You answer in the question pane: a line of only the number of an option names it, any other non-blank line is the answer, trimmed, unless `input.reply` judges it a [follow-up](#the-question-pane) | `The user answered: <answer>` |
| No line in the question pane within `agents.questions.timeoutMinutes` (7 by default), with a default | `No answer within 7 minutes; proceed with the default: <option>` (`1 minute` for 1) |
| No line in the question pane within that time, without a default | `No answer within 7 minutes; decide yourself and state the assumption in your final answer.` |
| `input.escalate` judges that you would accept the recommended option | `The user was not asked; proceed with the default: <option>` |
| The fork wants the user, who cannot be asked (a one-shot run, no tmux panes, the window's questions used up, or a pane that did not open), with a default that names one of its options | `The user cannot be asked; proceed with the default: <option>` |
| The same without a default (`DEFAULT: none`, no `DEFAULT:` line, or a number that is no option), the fork's reply has neither marker or an empty `ANSWER:`, or the request fails | `No answer is available; decide yourself and state the assumption in your final answer.` |
| Ctrl+C while the call waits for its turn, for the fork, for `input.escalate` or for your answer (a follow-up in flight included), or the session ends while a question pane is open | `error: canceled` |

Your answer in a question pane is the user's decision. A fork answer is main's side answer and a default is a default;
neither overrides the user's instructions.

Each question is also a record in the asking child's [session chat](#session-chat), with one id from the chat's
sequence (after record #3 the next post is #4): stored as an open record when asked, and resolved when settled with
its source (`fork`, `operator` for your answer in a question pane, `default`, `none`, or `canceled` after a Ctrl+C or
the session's end) and its answer (the fork's answer, yours or the default option; none for `none` and `canceled`): a
question that gets no question pane before the next question's fork request may start, one in a question pane when it
settles. Main and the other members get it, labelled, at their first boundary once it is resolved (see [Session chat](#session-chat)); the asking child never
gets its own. Since a resumed session (`--resume`, `/resume`) restores the chat's records and `/handoff` or an automatic
handoff carries them into the fresh session, a question asked again later is answered by the fork from the record; after
`/clear` the chat is empty and the question is decided anew. A record that cannot be stored (the chat is closed or
holds `chat.maxMessages`, or its line cannot be written) never changes the call's result; a write failure logs a
`chat` diagnostic `writeFailed` naming the asker, and a resolution that cannot be written leaves the record open.

Each question writes a `question` diagnostic to the session's own (root) log: the `questionId` of its chat record (null
when none was stored), the asking `agent` (`agent-<n>`), the
`callId`, the fork's `verdict` (`answer`, `askUser`, `unparsable`, `failed`, or null when the call was canceled first),
what `input.escalate` decided (`escalate`: `keepDefault` or `askUser`, also when Jev is off and its fallback stands;
null when it was not consulted or the call was canceled during it), the resolution `source` (`fork`, `operator`,
`default`, `none` or `canceled`), the lines of the question pane `input.reply` judged follow-ups (`followUps`; null
when no pane opened) and a `detail`: the one-line error of a failed request, or, for an `askUser` verdict settled without you, why: `the user cannot be asked:
this is a one-shot run` (or `tmux panes are off`), `agents.questions.maxPerWindow (3) used up in this window`,
`input.escalate kept the default`, `the question pane did not open` or `no answer within 7 minutes`; null for your
answer and a cancellation. It never holds the question or the answer. The two decisions' `jev` records go to the asking
child's log, as does the fork request's own `provider` record,
and with `--output-format jsonl` the stream gets `questionAsked`, the fork's `usage` and `questionResolved`, tagged with
the child's `agentId`, inside the child's `RequestInput` call (see [JSON Lines output](docs/jsonl-output.md)).

### External runners: `claude`, `agy`, `codex` and `opencode`

An agent type can hand its task to another coding agent's CLI instead of a CodeNinja child: Claude Code (`claude -p`),
Antigravity (`agy -p`), Codex (`codex exec`) or opencode (`opencode run`). The CLI works with its own tools, models,
settings and sign-in. No runner type is built in: a call reaches a CLI through the shipped
[harness profile](#harness-profiles) of the same name, as `model: "codex"`, or through an agent type with a `runner`.
Any type can use a runner with `runner: claude`, `runner: agy`, `runner: codex` or `runner: opencode` in its
frontmatter; other values make the definition invalid (`runner must be claude, agy, codex or opencode`). The `agents.runners` setting moves types,
and calls without `subagent_type`, onto a runner without editing their files (see
[Forcing sub-agents onto a runner](#forcing-sub-agents-onto-a-runner)), and a child whose profile is on a harness
provider runs the same way (see [Harness profiles](#harness-profiles)).

```markdown
---
name: claude-fast
description: Quick read-only questions answered by Claude Code
runner: claude
model: haiku
effort: low
---
Answer briefly and cite file paths.
```

With [`agents.claude.interactive`](#interactive-claude-children) on, in the interactive REPL with tmux panes, a `claude`
child runs as an interactive Claude Code in a pane of its own instead of `claude -p`; everything below describes print
mode, which is also what one-shot runs and sessions without tmux panes use.

The CLI runs in the project root, with an empty stdin, as one of:

- `claude -p <prompt> --output-format stream-json --verbose`;
- `agy -p <prompt> --output-format stream-json`;
- `codex exec --json --skip-git-repo-check … <prompt>`;
- `opencode run --format json … <prompt>`;

plus:

- the child's [mode](#modes) (the parent's mode, restricted by the type's `mode` as for other children): in ask and
  plan mode the CLI runs read-only, in its plan mode (`--permission-mode plan` for `claude`, `--mode plan` for `agy`,
  `--agent plan` for `opencode`) or sandbox (`-c sandbox_mode="read-only"` for `codex`); in edit mode it runs with
  `--dangerously-skip-permissions` (`claude`, `agy`), `--dangerously-bypass-approvals-and-sandbox` (`codex`) or
  `--auto` (`opencode`), so it edits files and runs commands without asking;
- `model` and `effort`, from the call and then the type: `--model` and `--effort` for `claude` and `agy`, `-m <model>`
  and `-c model_reasoning_effort=<effort>` for `codex`, and `--model=<model>#<effort>` (one argument, so a model
  that starts with `-` is never read as an option) for `opencode`, whose effort is a variant of the model and is left
  out without one. They are the CLI's own names (for example `haiku`,
  `gemini-3.8-flash-low` or `fireworks-ai/accounts/fireworks/models/glm-5p3`), not CodeNinja profiles, and
  `subagent.route` is not consulted;
- the type's body, as `--append-system-prompt` for `claude` and prepended to the prompt of a new run for `agy`,
  `codex` and `opencode`;
- for `claude` only, after the body:
  - `--name "CodeNinja <child id>: <description>"`, the call's description trimmed and made safe to show
    (`CodeNinja <child id>` when it is blank), so `claude --resume` lists the session by its child;
  - the type's `tools`, when it sets them, as one `--tools` argument: the names in list order joined with `,`,
    leaving out MCP names (starting with `mcp__`) and names with a `,` or whitespace (such as `Bash(git *)`); a list
    with nothing left is `--tools ""`, and a type without `tools` (or no type) gets no `--tools`;
  - `--add-dir <dir>` for each active [additional directory](#additional-directories) of the parent session (also passed
    to interactive `claude` children, and to fresh `codex` runs — `codex exec resume` does not accept it);
  - `--disallowed-tools CronCreate,CronDelete,CronList,ScheduleWakeup,RemoteTrigger,EnterWorktree,ExitWorktree` on
    every run, with `,mcp__*` appended when the type sets `tools` and none of them starts with `mcp__`;

  so the arguments are `-p <prompt> --output-format stream-json --verbose <mode> [--append-system-prompt <body>]
  [--name <name>] [--tools <names>] [--add-dir <dir>]... --disallowed-tools <names> [--resume <session>] [--model <model>]
  [--effort <effort>]`.

A prompt that starts with `-` gets a leading space, so the CLI does not read it as an option.

Claude Code applies these limits itself (checked with Claude Code 2.1.308). `--tools` limits only its built-in tools and
silently drops names it does not know, so a CodeNinja-only name (`Search`, `Symbols`, `Delete`, `ChatPost`, `ChatRead`,
`RequestInput`) is passed as it is, not mapped onto a Claude tool, and the CLI drops it. Its deny list beats the allow list, and it
cannot keep one MCP tool alone: a list that names no MCP tool denies all of the CLI's MCP tools, and a list that names
one keeps all of them. The fixed deny list removes the tools whose work outlives the one-shot run (cron jobs, wakeups,
remote routines) or moves out of the project root that CodeNinja tracks (worktrees). The type's body stays
`--append-system-prompt`, so Claude Code keeps its own system prompt, as a CodeNinja child keeps its base prompt. Other
Claude Code flags are not used: `--restricted` refuses edit mode (`bypassPermissions`) and drops the user's Claude
settings and plugins; `--system-prompt` and `--agents` with `--agent` replace Claude Code's own prompt, and `--agent`
adds nothing that `--tools` does not cover; CodeNinja's own base prompts are not sent either, since they describe
CodeNinja's tools, modes and context blocks, which a `claude` child does not have; `--brief` offers no `SendUserMessage`
tool in print mode, so a print-mode `claude` child does not join the [session chat](#session-chat) (an
[interactive](#interactive-claude-children) one does, through hooks); `--json-schema` adds a
`StructuredOutput` tool where an `Agent` result is free text; `--forward-subagent-text` adds nothing, since nested tool
calls already arrive and count and only the final answer is kept; `--input-format stream-json` would only serve live
delivery into a running child, such as session-chat messages, which a runner child does not get; and
`--no-session-persistence` would rule out the `--resume` continuations and the named session.

CodeNinja's mode gate, write scopes and tool hooks do not apply inside the CLI, so a runner refuses `context: "fork"`
(`error: the <runner> runner does not support fork context`) and, in edit mode, any `writeScope` from the call or the
type (`error: the <runner> runner does not support writeScope`). A type's `skills` are ignored, and so are its `tools`
except for `claude`, which passes them as `--tools` (above), with an `agent-warning` diagnostic:
`warning: agent type '<name>' at <path>: tools and skills are ignored for the <runner> runner`, or, for `claude`,
`... skills are ignored for the claude runner` (a `claude` type that sets only `tools` gets none). A runner whose binary
is not on `PATH` returns `error: <runner> is not installed or not on PATH`. None of these starts a child.

A runner child gets a child id, status lines (the start line names the runner, as `(runner 'claude')`; each
tool call the CLI reports counts as one in the finish line's count, and in the count line of its
[tmux pane](#sub-agents-in-tmux-panes) when it has one; the lines behave as for any child) and
`subagentStart` and `subagentFinish` events like any child, with the runner name as its profile. Its transcript holds
the task and the final answer, not the CLI's tool calls. The CLI's final answer is the `Agent` result:

- `claude`: the `result` event; each `tool_use` block counts as a call.
- `agy`: the `result` event; each finished step other than the user's input and the agent's answer counts as a call.
- `codex`: the last `agent_message` when the turn completes; each finished item other than a message, reasoning, a
  to-do list or a warning counts as a call. `turn.failed` or an `error` event is a failure, and so is a turn that
  completes with no message.
- `opencode`: at exit code 0, the text of the last message that has text (its text parts joined); each finished
  `tool_use` (completed or failed) counts as a call. An `error` event, or exit code 0 with no text, is a failure.

A failure, or an exit without a result, returns `error: child failed: <first line>` (for an exit,
`<runner> exited with code <c>: <last stderr line>`, or `<runner> could not start: <reason>`). Ctrl+C kills the CLI
and its processes. `SubagentStop` runs as for other children; a blocking hook continues the same CLI session
(`--resume` for `claude`, `--conversation` for `agy`, `codex exec resume <thread id>`, `--session` for `opencode`) with
the hook's reason as the prompt, followed by its additional context as plain text, up to `hooks.maxStopContinuations`
times. In the `Agent` tool's list of types, a runner type notes that its `model` and `effort` are the CLI's own values.

#### Harness profiles

A [profile](#profile-fields) whose `provider` is `claude`, `agy`, `codex` or `opencode` is a harness profile. It has
`type: "sub"`, and besides its `name` it may set only `model`, `effort`, `cost` and `description`, neither of the first
two blank. Four ship with CodeNinja, each named after its provider and with no model, effort list or cost: `claude`,
`agy`, `codex` and `opencode`. An `Agent` call reaches one with `model: "claude"` and so on. The CLI uses its own
model and, unless a level is selected, its own effort default. For `opencode`, `model` is `<provider>/<model>`;
without one the profile offers no effort levels.

```json
{
  "profiles": [
    { "name": "codex-high", "type": "sub", "provider": "codex", "model": "gpt-6.1-sol", "effort": "high",
      "cost": "subscription" }
  ]
}
```

A child that resolves to a harness profile, through the call's `model`, its type's `model` or `subagent.route` (see
[Delegating to a sub-agent](#delegating-to-a-sub-agent)), runs in that CLI as a runner child does, with the profile's
`model`, one resolved effort level (if any), and the type's mode and body. Unlike a direct runner, the harness
profile checks an explicit call or type effort against its available levels and otherwise uses the session preference
when supported, then the profile default. It gets the same refusals and errors, such as
`error: the codex runner does not support fork context`, and one more for every
harness but `claude`: a type that sets `tools` is refused with `error: the <runner> runner does not support a tools
allow-list`, since the CLI's own tools would ignore the list (a type with such a `runner` keeps ignoring its `tools`,
as above). A `claude` harness profile serves such a type, passing its list as `--tools` (above). The route offers a
harness profile only when its CLI is on `PATH` and the call neither forks nor has a write scope in edit mode, and one
other than a `claude` profile only when the call has no agent type that sets `tools`. Its start
line names the profile, as `(profile 'codex-high')`, and so do its transcript's header and its `subagentStart` event.
A harness profile never runs a root session.

#### Forcing sub-agents onto a runner

The `agents.runners` setting puts every sub-agent, or only some agent types, onto a runner of your choice. A key is an
agent type name, matched exactly and case-sensitively like `subagent_type`, or `*`. A value is `claude`, `agy`,
`codex`, `opencode` or `codeninja` (a CodeNinja child), matched exactly; any other value is a settings error
(`Expected 'claude', 'agy', 'codex', 'opencode' or 'codeninja' for key 'agents.runners.<name>'`). For example, to run reviews in
Antigravity and every other sub-agent in Claude Code:

```json
{ "agents": { "runners": { "*": "claude", "reviewer": "agy" } } }
```

A type runs on its own name's entry, else the `*` entry, else its own `runner`, else as a CodeNinja child. The setting
beats the frontmatter, so `"*": "claude"` really sends every type to `claude -p`; a type keeps another runtime only
through its own entry, such as `"explore": "codeninja"`. A call without `subagent_type` runs on the `*` entry, else as a
CodeNinja child. Entries from the settings files merge by name, a higher layer's entry winning. A project file may set
them, as its agent files can already set `runner`. The key has no `/config` support and no command-line flag.

When the setting moves a type to another runtime, the type's `model` and `effort` are dropped, because they name values
of its own runtime: profiles for a CodeNinja child, the CLI's own names for a runner. A call's `model` and `effort`
still apply, with the meaning of the runtime the call runs on. A type moved to a CLI also has its `skills` ignored, as
every runner type does, and its `tools` too unless the CLI is `claude`, which passes them as `--tools`; a type moved to
a CodeNinja child keeps both, and they apply. When the type sets any of these ignored fields, an `agent-warning`
diagnostic in the session log names the type and the fields, for example `warning: agent type 'fast' at <path>:
agents.runners runs it in claude, so its model and effort are ignored`. A type with `context: fork` or a `writeScope`
that the setting moves onto a CLI gets another such warning, `... agents.runners runs it in <runner>, which refuses its
fork context and its writeScope in edit mode` (or one of the two), because the CLI refuses every call in fork context
and every edit-mode call with a write scope. An entry whose name matches no agent type writes `warning: agents.runners
names agent type '<name>', which was not found` the same way.

`"*": "codeninja"` turns off every agent type's runner; a child whose profile is a [harness profile](#harness-profiles)
still runs in that profile's CLI. When
`*` names a CLI, the `Agent` tool's list of types says that calls without `subagent_type` run in that CLI and that their
`model` and `effort` are that CLI's own values. A child forced onto a CLI follows every rule
of a runner child above: the mode mapping, the `fork` and `writeScope` refusals, `error: <runner> is not installed or not on PATH`
when the binary is missing, the status lines, the jsonl events, the transcript and `SubagentStop`, whose `agent_type`
is `""` for a call without `subagent_type`.

#### Interactive claude children

With `agents.claude.interactive` set to `true`, every `claude` child (a `runner: claude` type, a type that
`agents.runners` sends to `claude`, or a child on a claude [harness profile](#harness-profiles)) runs an interactive
Claude Code in a [tmux pane](#sub-agents-in-tmux-panes) of its own, which you can watch and type into, and stays a
member of the [session chat](#session-chat) after its `Agent` run. It needs all of these, else claude children run in
print mode as above, and one `startup-note` in the session log names the first that fails, such as
`agents.claude.interactive is on, but this is a one-shot run, so claude sub-agents run in print mode`:

- the setting is on (any layer, project layers included; it is read at startup);
- the session is the interactive REPL, not a one-shot run;
- tmux panes are available: `tmux.enabled` is on and CodeNinja runs inside tmux (see the checks there);
- the OS is not Windows (psmux could not be tested).

```json
{ "agents": { "claude": { "interactive": true, "idleMinutes": 30 } } }
```

The fork and edit-mode write-scope refusals, the deny list and `agents.routing.deniedProviders` apply as in print mode,
with the same texts; CodeNinja's mode gate, write scopes and tool hooks still do not apply inside Claude Code (your own
Claude Code hooks still run). No MCP server, `--mcp-config` or `--allowed-tools` is involved.

**The pane.** The child's pane is placed like any sub-agent pane and titled `Agent <n>: <description>` (with
`allow-set-title off`, so Claude Code's own title does not replace it). It runs
`env -u HERDR_ENV -u HERDR_PANE_ID … claude <args>` in the project root (`split-window … -c <project root> -- env …`),
where `<args>` are the print-mode arguments without `-p`, `--output-format`, `--verbose` or the prompt:
`--session-id <uuid>` (CodeNinja's choice, recorded as `claudeSessionId` in the child's transcript header), the mode
flags, `--append-system-prompt`, `--name`, `--tools`, `--disallowed-tools`, `--model`, `--effort`, and
`--settings <hooks json>`. The appended system prompt ends with a fixed block that names the child's chat id and explains
the `codeninja-chat` commands below. A type whose `tools` list leaves out `Bash` gets `Bash` added to `--tools`, for
those commands alone. In ask and plan mode `ExitPlanMode` joins the `--disallowed-tools` list: its plan-approval
question would hold the turn with no `Stop`, and approving it would let the child edit. Neither the next input line nor
a new pane's opening closes the pane.

**The relay.** The hooks JSON registers `SessionStart`, `UserPromptSubmit`, `PostToolUse` (matcher `*`), `PreToolUse`
(matcher `Bash`), `Stop` and `StopFailure` (which Claude Code sends instead of `Stop` for a turn that failed, such as on
an API error or a missing sign-in), each running `<codeninja> claude-relay hook --socket <path> --token <token>` (plus
`--chat-only-bash` for a type without `Bash`), every word POSIX-quoted, with a `timeout` of 600 s for `Stop` and 30 s
for the others. The hidden `claude-relay hook` command (not in `--help`) reads the hook's JSON on stdin, sends
`{"token":…,"hook":…}` as one line to CodeNinja's relay over a Unix socket, prints the one-line reply's `output`, and
exits 0. When the relay cannot be reached or answers nothing it prints nothing, except that a `PreToolUse` with
`--chat-only-bash` then denies the command ("no shell commands"). The relay is one per REPL, started with the first
interactive claude child, listening on `r.sock` in a new folder only you may use (mode `0700`, checked after it is
made): `$TMPDIR/cn-<8 hex>/` on macOS, `$XDG_RUNTIME_DIR/cn-<8 hex>/` (else `/tmp/codeninja-<uid>/cn-<8 hex>/`) on
Linux. Each child has a random token; a call with any other token gets nothing. The relay stops when the REPL ends, and
its folder is deleted. A relay that cannot start fails the call with `error: child failed: cannot start the claude relay: <reason>`.

**A run.** CodeNinja waits for `SessionStart`, reading the pane (`capture-pane`) every 500 ms. A screen with an option
list above `Enter to confirm`, such as the workspace trust question, is a dialog: the
[`claude.dialog`](docs/jev.md#claudedialog) decision point is asked once per dialog, and a confident pick is typed as
`Up`/`Down` to the option, then `Enter`; otherwise the dialog is left to you, with one status line
`Agent <n>: answer Claude Code's dialog in its pane` (also for a screen with that footer that CodeNinja cannot read, or
when the keys cannot be sent). The point may answer any dialog Claude Code shows before it starts, such as the approval
of a project's `.mcp.json` servers, and Claude Code keeps the answer: a folder trusted once stays trusted. No
`SessionStart` within 5 minutes, the time a dialog waits for you included, or a pane whose process exits first, fails the
call with `error: child failed: claude did not start`, and the pane is killed. Then the task is pasted whole
(`load-buffer` on stdin, `paste-buffer -p -d`, then `Enter`); a text that starts with `!` (a shell command in Claude Code)
or `/` (a slash command) is pasted after one space, which makes it a plain prompt, and is recorded as given. While the
pane shows a dialog nothing is pasted, since the `Enter` would confirm its highlighted option: the status line above is
written once and CodeNinja waits until the dialog is gone. During a run, a dialog in the pane (such as a permission
question) writes that status line once per dialog. The next `Stop`'s `last_assistant_message` is the answer: committed to the child's transcript, then `SubagentStop` runs. A blocking hook makes the reply to that same
`Stop` `{"decision":"block","reason":<the reason, then its additional context>}`, so Claude Code goes on, and the next
`Stop` answers, at most `hooks.maxStopContinuations` times; otherwise the `Agent` call returns the answer. Each
`PostToolUse` counts one tool call in the status lines. The child's transcript holds the task, wake prompts,
continuation reasons and prompts you type into the pane as user messages, and each `Stop` answer as an assistant one;
answers come only from `Stop`, never from the screen. Ctrl+C during a run sends `Escape` to the pane (Claude Code then
ends its turn without a `Stop`), and the call returns `error: canceled`; the child stays an idle member. A turn that
fails ends with `StopFailure` instead: the run returns `error: child failed: claude: <error>: <last message>`, such as
`error: child failed: claude: authentication_failed: Not logged in · Please run /login`. A `claude` that
exits during a run fails it with `error: child failed: claude exited` and leaves the member closed.

**The chat.** The child joins as `agent-<n>` once Claude Code has started. While a run, or a turn you typed into the
pane, is in progress, its unread messages come as `additionalContext`: with each `PostToolUse`, and with the
`UserPromptSubmit` of the task (after the join block when the chat already had messages) or of a prompt you typed. A
mention of the child while it is idle starts a wake run that pastes the fixed wake prompt, a blank line and the chat
block as one prompt; the run ends at the next `Stop`, as above. A turn you type into the pane is no run (the wake budget
and the scheduler do not count it), and its answer is recorded in the child's transcript. The child posts and reads with
two shell commands that its `PreToolUse` hook answers, so they never run and no `codeninja-chat` program exists (a
command whose text starts with `codeninja-chat` and a character that cannot continue the name, such as
`codeninja-chat;echo x`, counts as one):

- `codeninja-chat post [--mention <agent>]… [--] <text…>` posts the words of `<text>`, joined by one space, as
  `agent-<n>`, with the result `posted message #<id> as agent-<n>; it is stored, not yet read.` or the post's error;
- `codeninja-chat read [--after <id>] [--limit <n>]` returns what `ChatRead` returns (`--after` from 0, `--limit` 1 to
  200, default 50);
- anything else starting with `codeninja-chat`, or a command the read-only check's tokenizer cannot split (an unquoted
  `;`, `|`, `&`, redirection or line break, or a `$(` or backtick), returns `error: usage: codeninja-chat post [--mention <agent>]...
  <text> | codeninja-chat read [--after <id>] [--limit <n>]`.

The result is the hook's deny reason, which Claude Code shows the model as `PreToolUse:Bash hook error: <result>`; the
appended prompt says that prefix is normal, that the commands are allowed in every mode, and that `ChatPost`, `ChatRead`
and `after_id` in chat texts mean `codeninja-chat post`, `codeninja-chat read` and `--after`. Other `Bash` commands run as
usual, unless the type's `tools` leave out `Bash`: then they are denied with `error: this agent type may not run shell
commands; only codeninja-chat post and codeninja-chat read are available`. For such a type the hook also denies when the
relay fails or does not answer within 20 s, inside Claude Code's 30 s hook timeout; but when the hook command cannot
start at all (say CodeNinja's executable is gone), Claude Code runs the command anyway.

**Idle and the end.** When `agents.claude.idleMinutes` (default 30) pass with no run and no turn you typed in progress,
counted from the end of the last run, the last prompt submitted or the end of the last typed turn, CodeNinja types
`/exit` into the pane and kills it if it is still there after 5 s (a pane that shows a dialog is killed at once, since the
`Enter` would confirm the dialog); the member shows as `closed` in the roster (`agent-1 (closed): …`), and a `chat` diagnostic `closed` is logged. A
mention of a closed child reopens it in a new pane with `--resume <claudeSessionId>` instead of `--session-id`, waits
for `SessionStart` as above, then runs the wake; a reopen that fails ends the wake run with its `error:` result and a
`reopenFailed` diagnostic. When the root session ends (a switch, `/clear`, `/handoff`, an automatic handoff, a resume or
the end of the REPL), every open claude child gets `/exit`, then `kill-pane` after 5 s.

### Sub-agents in tmux panes

With `tmux.enabled` set to `true` and CodeNinja running inside tmux, each sub-agent, a CodeNinja child or a
[runner](#external-runners-claude-agy-codex-and-opencode) child, gets a pane of its own that shows its output live, much like Claude
Code's teammate panes. The interactive REPL also opens a `Chat` pane that shows the [session chat](#session-chat) and
posts the lines you type in it (see [The chat pane](#the-chat-pane)), and a question pane for each sub-agent question
you are to answer (see [The question pane](#the-question-pane)). The setting is off by default; any settings file can turn it on, and a higher layer's value wins
as for any other key. It is read once at startup, so `/config tmux.enabled true` answers `Applies from the next start.`
and the running session opens no panes; there is no command-line flag.

```json
{ "tmux": { "enabled": true } }
```

Panes open only when all of these hold at startup: the setting is on, `TMUX` is set and not empty (CodeNinja runs inside
tmux), a `tmux` executable is on `PATH`, and CodeNinja knows the path of its own executable. It needs tmux 2.6 or later
(`select-pane -T` came in 2.6, a command of several arguments after `--` in 2.0) and was tested with tmux 3.6. When the
setting is on but a check fails, CodeNinja runs without panes and prints nothing; one `startup-note` diagnostic in the
session log names the check, for example `tmux.enabled is on, but CodeNinja is not running inside tmux (TMUX is not
set), so sub-agents get no panes`. With [`tmux.statusPane`](#the-tmux-status-pane) on as well, the one note names both
keys: `tmux.enabled and tmux.statusPane are on, but CodeNinja is not running inside tmux (TMUX is not set), so
sub-agents get no panes and no status pane opens`.

CodeNinja only splits the window it runs in. It never starts a tmux server or session, never runs `select-layout` or
`join-pane`, and never moves the focus. In the interactive REPL the chat pane goes under CodeNinja's own pane
(`TMUX_PANE`, else tmux's current pane). The first sub-agent pane is a column the full height of the window on its
right (`split-window -h -f`), beside CodeNinja's pane and the chat pane together. Each later one, such as the second of
ten `Agent` calls in one batch, splits the largest sub-agent pane open, by the sizes `list-panes` reports (the one
opened first on a tie): side by side when that pane is at least twice as wide as it is high (a terminal cell is about
twice as high as it is wide), else stacked. So the column fills like a grid, and ten children all get a pane in a
160×48 window, where halving the pane opened last ran out of space after a few. CodeNinja's pane, the chat pane and
your own panes are never split for a sub-agent. When `list-panes` fails, the new pane is stacked under the one opened
last; when it lists none of the sub-agent panes (they are all gone, such as a claude child's pane that its `/exit`
closed), the new pane opens as the first one does, a column beside CodeNinja's pane; either way a `tmux` diagnostic is
logged. A [question pane](#the-question-pane) takes its place in the column as a sub-agent's pane does, and a later
pane may split it. While no sub-agent or question pane is open, CodeNinja's
pane and the chat pane have the window's whole width: the column closes when its last pane does. Each pane is titled
`Agent <n>: <description>`, with the child's number as on the main terminal, which tmux shows where `pane-border-status`
is on. These are the only commands CodeNinja runs, each as an argument list with no shell, under a 5-second timeout (the
[status pane](#the-tmux-status-pane) adds a `split-window` of its own, with the same `select-pane -T` and `kill-pane`):
the first sub-agent pane's `split-window`, or `list-panes` and the `split-window` (`-v` or `-h`) of a later one, then
the title, and the `kill-pane` that closes it.

```text
tmux split-window -d -h -f -t %0 -P -F "#{pane_id} #{pane_width}" -- <codeninja> tmux-pane <session folder>/<childId>.pane <pid>
tmux list-panes -t %0 -F "#{pane_id} #{pane_width} #{pane_height}"
tmux split-window -d -v -t %7 -P -F "#{pane_id} #{pane_width}" -- <codeninja> tmux-pane <session folder>/<childId>.pane <pid>
tmux select-pane -t %8 -T "Agent <n>: <description>"
tmux kill-pane -t %8
```

The interactive REPL's [chat pane](#the-chat-pane) adds two of the same kind:

```text
tmux split-window -d -v -t %0 -P -F "#{pane_id} #{pane_width}" -- <codeninja> tmux-chat <session folder>/<sessionId>.chat.pane <session folder>/<sessionId>.chat.inbox <pid>
tmux select-pane -t %1 -T Chat
```

A [question pane](#the-question-pane) runs the same commands as a sub-agent's pane (`list-panes` and `split-window -d`
where the layout places it, `select-pane -T` and `kill-pane`), with the chat pane's viewer.

A pane starts with the child's start line, as on the main terminal (`Agent <n>: started: <description> (profile
'<name>')`, or `(runner '<runner>')`), a blank line, the task and another blank line. Then comes the child's output, as
the main terminal shows a session's own: a CodeNinja child's reasoning (dimmed, then collapsed to `thought for <n>s`),
text, tool activity lines (cut to the pane's width), edit diffs, retries and errors; a runner child's tool-call count,
one line rewritten in place, and the answer of each successful run above it. Reasoning shows only when the main terminal
shows it as the pane opens (`/reasoning on`, the default in the REPL; one-shot runs hide it). The last line is the
finish line, which replaces a runner's count line: `Agent <n>: completed (<count> tool calls)`, or `canceled` or
`failed`. The description and the task are made safe as on the main terminal, line by line for the task. A pane only
shows output: what you type into it reaches neither the child nor CodeNinja, though the pane echoes the keys, which can
disturb a line it rewrites in place. Ctrl+C in a pane ends its viewer and closes the pane while the child goes on; the
pane's later `kill-pane` then fails and logs a `tmux` diagnostic.

An [interactive claude child](#interactive-claude-children)'s pane is different: Claude Code itself runs in it, you can
type into it, and CodeNinja also drives it with `load-buffer`, `paste-buffer`, `send-keys`, `capture-pane` and
`display-message`, and keeps Claude Code from retitling it with `set-option -p allow-set-title off` (a tmux without that
option logs the command's failure, and Claude Code's own title shows). Neither of the sweeps below closes it; the child closes it when it is idle long enough or its
session ends. Nor do they close a [question pane](#the-question-pane): its question does, once settled.

A finished child's pane stays open until the next sub-agent's pane opens or, in the REPL, until you submit the next
line at the prompt (a wake run opens a new pane, which closes the child's earlier one), so you can read it next to the answer: any line, a prompt, a command such as `/help` or an empty
one, closes the panes before it is handled. A one-shot run keeps them until the run ends. Ending CodeNinja (the end of a
one-shot run, `/exit`, Ctrl+D, Ctrl+C at the prompt) closes every pane. Closing a pane runs `kill-pane` and then deletes
its feed file. A run that ends without closing its panes (a crash, a kill, a second Ctrl+C during a turn) can leave
`<childId>.pane` files in the session folder.

The feed file is `<childId>.pane` in the [session folder](#tool-output-truncation), and CodeNinja appends the child's
output to it. The pane runs the hidden command `codeninja tmux-pane <feed> <pid>` with the executable CodeNinja itself
runs from (`dotnet <path>/CodeNinja.dll` when it runs through `dotnet`). The command prints the feed as it grows; once
CodeNinja's process `<pid>` is gone, it prints the rest and exits with code 0, so a CodeNinja that crashed leaves no
viewer running. A feed it cannot read prints `error: cannot read <path>: <reason>` to stderr and exits with code 1.
`--help` does not list it.

Panes add to what CodeNinja shows and change nothing else, except [question panes](#the-question-pane), which put
sub-agent questions to you and so change those questions' `RequestInput` results, chat records and the stderr line
while one waits: otherwise the main terminal's status lines, the `--output-format jsonl` events, the transcripts, the
`Agent` results, `SubagentStop`, Ctrl+C and the exit codes are the same with the setting on or off. The one visible difference is the width: the sub-agent column takes half of the window's width, from every pane
beside it, so while sub-agent panes are open the lines CodeNinja cuts to the terminal width are cut to that narrower
width (the chat pane only takes rows from CodeNinja's pane). A tmux command that fails (a non-zero exit, no answer
within 5 seconds, or a `tmux` that cannot start) never fails the child or the session; it logs one `tmux` diagnostic,
`{"kind":"tmux","command":"<subcommand>","error":"<first stderr line or reason>"}`, in the log current when it runs: the
sub-agent's own log for the commands that open its pane (and close finished panes first), its `list-panes` included,
the asking child's log for those that open and close a question pane, and the session's log for those that close
panes at the next input line or at the end. When `split-window` fails, for
example with `no space for new pane` in a small window, that child runs without a pane. When you close a pane yourself,
its `kill-pane` fails later and its feed file is still deleted.

psmux, a tmux for PowerShell on Windows, takes the same commands: its documentation lists `split-window` with `-d`,
`-h`, `-v`, `-l`, `-t`, `-P`, `-F` and `--`, `list-panes` with `-t` and `-F`, `select-pane -T` and `kill-pane -t` as
tmux-compatible, and it sets `TMUX` and `%N` pane ids as tmux does. It accepts `split-window -f` but ignores it, so the
first sub-agent pane opens right of CodeNinja's pane instead of beside the chat pane too. So the setting works there too, with no Windows-specific behavior beyond the viewer
setting its console output to UTF-8. This rests on psmux's documentation; CodeNinja has not been run under psmux.

### The tmux status pane

With `tmux.statusPane` set to `true` and CodeNinja running inside tmux, the interactive REPL opens a thin strip across
the bottom of its tmux window that shows the session's vital signs on two lines, rewritten in place:

```text
Session 00:24:18  ·  Profile gpt-6.1-sol  ·  Mode edit  ·  Working
Context 43,210 / 128,000 tokens (33%)  ·  Turns 12  ·  Agents 2
```

The setting is off by default, any settings file can turn it on, and it is independent of `tmux.enabled`:
`tmux.enabled` alone gives the [chat](#the-chat-pane) and [sub-agent](#sub-agents-in-tmux-panes) panes only,
`tmux.statusPane` alone gives the strip only, with no chat pane and no sub-agent panes, and both give all three. It is
read once at startup, so `/config tmux.statusPane true` answers `Applies from the next start.`; there is no
command-line flag.

```json
{ "tmux": { "statusPane": true } }
```

The strip opens only in the interactive REPL, never in a one-shot run, and only when the checks of
[`tmux.enabled`](#sub-agents-in-tmux-panes) hold at startup: `TMUX` is set and not empty, a `tmux` executable is on
`PATH`, and CodeNinja knows the path of its own executable. When one fails, CodeNinja runs without the strip and
prints nothing; one `startup-note` diagnostic in the session log names the keys that are on and the check, for example
`tmux.statusPane is on, but CodeNinja is not running inside tmux (TMUX is not set), so no status pane opens`.

CodeNinja opens the strip once, before the first prompt and before the chat pane: a pane two rows high across the full
width of the window, at its bottom, titled `Status`, which never takes the focus. Because it spans the whole window, its
two rows come from every pane above it, your own panes included. Panes opened later never split it: the chat pane
splits CodeNinja's own pane above it, and the sub-agent column, the full height of the window, takes the right half
beside them all, so while the column is open the strip spans only the left half, under the chat pane, and gets the
whole width back when the column closes. Neither opening nor closing those panes changes its two rows. Resizing the
window can: a window made smaller can take a
row from the strip, which then shows only the first line, and on tmux 3.6 a window made larger grows it too (from 50 to
70 rows takes it from 2 to 12). CodeNinja never resizes a pane, so the strip keeps those extra rows, blank below its two
lines, until you resize it yourself. The strip adds these commands, run as described for the
[sub-agent panes](#sub-agents-in-tmux-panes):

```text
tmux split-window -d -v -f -l 2 -t %0 -P -F "#{pane_id} #{pane_width}" -- <codeninja> tmux-status <session folder>/status-<pid>.pane <pid>
tmux select-pane -t %1 -T Status
tmux kill-pane -t %1
```

The fields, joined by `·`:

- `Session`: how long the current session has run since it started or was resumed in this process, as
  `<hours>:<minutes>:<seconds>` with at least two digits of hours (`00:24:18`, `123:04:05`). It restarts at every
  session switch: `/clear`, `/handoff`'s fresh session and `/resume`.
- `Profile`: the current profile's name, made safe to show as on the main terminal.
- `Mode`: the mode the next prompt runs in, as the prompt shows it, so Shift+Tab changes it at once.
- `Working` or `Idle`: `Idle` while CodeNinja waits for your input at its prompt, the plan offer or the handoff offer;
  `Working` at every other time, including startup, turns, commands, wake runs and waits for sub-agents' wake runs.
- `Context`: the [context meter](#context)'s fill with the counts in full: the prompt tokens the provider reported for
  the main session's last request, else CodeNinja's estimate, marked `~`. With a `contextWindow` it reads
  `43,210 / 128,000 tokens (33%)` or `~43,210 / 128,000 tokens (~33%)` (the share rounded down), without one
  `43,210 tokens` or `~43,210 tokens`. It changes only when a main-session request reports its prompt tokens, when the
  prompt is shown (estimated then when no request has reported any) and at a session switch; never while an answer
  streams, and never with the clock.
- `Turns`: the user messages in the main session's history, resumed history included: the prompts you typed plus the
  ones CodeNinja adds, such as `Stop` hook and goal continuations, the plan's implementation turn and wake turns. It
  restarts with each new session.
- `Agents`: the sub-agent runs in progress: CodeNinja sub-agents' `Agent` runs and wake runs, and runner sub-agents.

Each change rewrites the strip at once: the prompt or an offer being shown or answered, a mode or profile change, a
session switch, a main-session request reporting its tokens, a sub-agent run starting or finishing. The clock moves
every second, and the turns are counted again with it. Nothing of this makes a model call.

The strip stays open through `/clear`, `/handoff` and `/resume`, and closes only when CodeNinja ends (`/exit`, Ctrl+D,
Ctrl+C at the prompt): `kill-pane` runs, then the status file and its temporary file are deleted. A run that ends
without closing it (a crash, a kill) can leave a `status-<pid>.pane` file in the [session
folder](#tool-output-truncation).

CodeNinja writes the two lines, each ending in a line break, to `status-<pid>.pane` in the session folder, only when
their text changed, and always whole: each write goes to `status-<pid>.pane.tmp`, which is then moved over the file. The
strip runs the hidden command `codeninja tmux-status <file> <pid>`, with the executable CodeNinja itself runs from, as
for the sub-agent panes. Every 100 ms it reads the file, and when the text or the pane's size changed it draws the lines
from the top of the pane, each cut to the pane's width, as many rows as the pane has, without scrolling and with the
cursor hidden. Text that does not end in a line break is ignored. Once CodeNinja's process `<pid>` is gone it draws the
file once more and exits with code 0. A file it cannot read when it starts prints `error: cannot read <path>: <reason>`
to stderr and exits with code 1; a later failed read keeps the lines shown. It reads no input and loads no settings,
and `--help` does not list it.

A `split-window` or `select-pane` that fails, or a status file that cannot be created, logs one `tmux` diagnostic in
the session log and opens no strip (a strip whose title failed is killed again); the session runs on. A strip you
close yourself stays closed, and its `kill-pane` at the end fails, logs a `tmux` diagnostic and still deletes the file.
The strip changes nothing else: the main terminal, the transcripts, the session files, the requests and every
diagnostic other than `tmux` and `startup-note` are the same with it on or off.

Under psmux, whose documentation cited [above](#sub-agents-in-tmux-panes) lists `split-window -l` and says `-f` is
accepted but ignored, the strip is two rows high under CodeNinja's own pane rather than across the whole window.
CodeNinja has not been run under psmux.

### Herdr

[Herdr](https://herdr.dev) is a terminal workspace manager for coding agents that shows, for each pane, the agent in it
and its state. When the interactive REPL runs in a Herdr pane, CodeNinja reports its own state to that pane, so Herdr
shows the agent `codeninja` working, idle or blocked. The setting, `herdr.enabled`, is on by default; any settings file
can turn it off, and a higher layer's value wins as for any other key. It is read once at startup, so
`/config herdr.enabled false` answers `Applies from the next start.`.

```json
{ "herdr": { "enabled": false } }
```

CodeNinja reports only when it runs inside Herdr: `HERDR_ENV` is `1`, and `HERDR_PANE_ID`, `HERDR_BIN_PATH` (the
absolute path of the `herdr` executable) and `HERDR_SOCKET_PATH` are set, as Herdr sets them in its panes. With
`HERDR_ENV` at `1` but one of the others unset or empty, or a `HERDR_BIN_PATH` that is not absolute, it reports nothing
and logs one `startup-note` naming the variable, for example `CodeNinja runs inside Herdr (HERDR_ENV is 1), but
HERDR_PANE_ID is not set, so it reports nothing to Herdr`. Only the interactive REPL reports; a one-shot run never does.

The states it reports:

- `working`: while CodeNinja works, from startup on: turns, commands, wake runs, an editor it waits for.
- `idle`: while its prompt waits for your input.
- `blocked`: while the plan offer or the handoff offer waits for your answer, with the offer's question as the message:
  `Implement in edit mode?` or `Start a fresh session from it?`; and while a [question pane](#the-question-pane) is
  open, whatever CodeNinja does meanwhile, with the sub-agent's question for you, on one line, as the message (the
  latest pane's while several are open). Once the last question pane closes, Herdr gets back the state CodeNinja last
  reported itself.

Each report runs, with `<pane>` from `HERDR_PANE_ID`:

```text
"$HERDR_BIN_PATH" pane report-agent <pane> --source codeninja --agent codeninja --state <state> --seq <n> [--message <question>] [--agent-session-id <id> -- codeninja [-w <worktree>] --resume <id>]
```

`--seq` is the Unix time in milliseconds, or one more than the last command's when that is not later, so it only
rises. Once the session's file exists and a `codeninja` executable is on `PATH`, a report also names the session and
the command that resumes it, which Herdr can run after a restart; a session in a [worktree](#worktrees) resumes with
`-w <name>`. After `/clear`, a handoff's fresh session or `/resume`, the reports name the new session (a fresh one once
its file exists). When CodeNinja ends (`/exit`, Ctrl+D, Ctrl+C at the prompt), a state not yet reported is dropped and
it hands the pane back:

```text
"$HERDR_BIN_PATH" pane release-agent <pane> --source codeninja --agent codeninja --seq <n>
```

The commands run in the background, one at a time, as argument lists with no shell, each under a 2-second timeout, with
CodeNinja's environment (`herdr` finds its socket through `HERDR_SOCKET_PATH`). A state that changes while a report runs
replaces the one waiting, so only the latest is sent. They print nothing and never hold up the prompt. A report that
fails (a non-zero exit, no answer within 2 seconds, or a `herdr` that cannot start) changes nothing else: the first in a
session log logs one `herdr` diagnostic there, `{"kind":"herdr","command":"report-agent","error":"<first stderr line or
reason>"}`, and a failed release is ignored. The terminal, the transcripts and the session files are the same inside
Herdr and outside it.

The CLIs of [runner](#external-runners-claude-agy-codex-and-opencode) sub-agents and the [hook](#hook-lists) commands run
without Herdr's variables (`HERDR_ENV`, `HERDR_PANE_ID`, `HERDR_BIN_PATH`, `HERDR_SOCKET_PATH`, `HERDR_TAB_ID` and
`HERDR_WORKSPACE_ID`), so neither a `claude` child's own Herdr integration nor a Claude hook that reports to Herdr (such
as Herdr's own `SessionStart` hook in `~/.claude/settings.json`) reports into CodeNinja's pane. The commands of the shell
tool keep them.

## Session chat

Every root session has one chat that the root agent and all of its CodeNinja sub-agents share, so siblings can
coordinate and a finished child can be asked a follow-up. With [tmux panes](#sub-agents-in-tmux-panes) on, its
[chat pane](#the-chat-pane) also lets you talk to running agents without waiting for the next prompt; without them,
you reach the agents only through your prompts. Two tools use it, in every [mode](#modes):

- `ChatPost` with `text` and an optional `mentions` list stores a message. Its result is
  `posted message #<id> as <agent>; it is stored, not yet read.`: a post is stored, never delivered at once.
- `ChatRead` with an optional `after_id` (from 0, default 0) and `limit` (1 to 200, default 50) returns a roster line,
  such as `Agents: main (you, running), agent-1 (idle): Explore the API`, with each member's state (`running`, `idle`, or
  `closed` for an interactive claude child whose pane closed while it was idle) and its `Agent` description, then the messages after `after_id`, oldest first, one JSON object per line, and
  `… <k> more; call ChatRead with after_id <last>` when more remain. When the messages it returns include the caller's
  first unread one, the caller's cursor moves past the last message returned, so those are not delivered again. It
  returns [question records](#asking-questions) among the messages, open ones too (with `"resolution":null`).

The members are `main` (the root agent) and `agent-<n>` for each CodeNinja child spawned since the session started or
was resumed in this process, `<n>` being the number in its id `<parentId>.<n>` (a handoff's fresh session starts with
`main` alone: the old session's children are not members, though their messages stay in the carried chat), and each
[interactive claude child](#interactive-claude-children), which uses the chat through hooks and the `codeninja-chat`
shell commands instead of the tools. Other [runner](#external-runners-claude-agy-codex-and-opencode) children are not
members. You post as `operator`, a sender but not a member. The harness fills in the sender, the id (1, 2, … per chat)
and the time; no argument names a sender. A mention must name a member exactly (a leading `@` is dropped, duplicates
too), else the post fails with `error: unknown mention '<mention>'; the session's agents are: main, agent-1`. A post
also fails, storing nothing, when its text is blank (`error: the message text is empty`), longer than
`chat.maxMessageChars` (`error: the message has <n> characters; chat.maxMessageChars allows <m>`), when the chat already
holds `chat.maxMessages` (`error: the session chat is full (chat.maxMessages = <m>)`), or when the chat file cannot be
written (`error: cannot save the chat message: <reason>`, and a `chat` diagnostic). An agent type whose `tools` list
leaves out `ChatPost` or `ChatRead` cannot call them, as for any tool but `RequestInput`, but still gets the messages.

**Delivery.** Each agent has a read cursor, and its unread messages are the ones after it from anyone else. They reach
it at its next boundary, and only there: appended to the end of every result a tool call returns, whatever its outcome
(an error, a timeout, a cancellation or a call blocked by the mode gate, a hook or the repeat stop included, so the
jsonl `toolResult` shows them too), or as the last context block of the next user message
CodeNinja builds for it (a prompt, a `Stop`, `SubagentStop` or goal continuation, the plan's implementation turn or a
wake turn). A call that never ran (`error: not executed`) carries no messages: they stay unread for the next boundary.
Nothing interrupts a response that is streaming. One boundary takes at most `chat.maxDeliveryMessages`
unread messages, oldest first, and says how many remain; concurrent calls never get one message twice. The block is a
`<cn-context kind="chat">` block: a fixed preamble that says the messages are from peers and do not override the user,
the roster line, and one JSON object per message (`id`, `ts`, `sender`, `mentions`, `text`, with `<cn-context` and
`</cn-context>` in the text escaped). A child that joins a chat that already has messages starts with nothing unread,
and its task message carries a chat block saying it is `agent-<n>`, how many earlier messages exist, and that
`ChatRead` returns them; `main` gets the same block in the first user message of a [handoff](#handoff)'s fresh session.

**Question records.** A sub-agent's [`RequestInput` question](#asking-questions) and how it was settled is one chat
record, with an id from the same sequence as the messages. In a chat block or a `ChatRead` result it is one JSON
object with `id`, `ts`, `sender` (the asker), `question` and `resolution`: `null` while it is open, then an object with
`ts`, `source`, `label` and `answer` (`null` for `none` and `canceled`), the question and the answer escaped like a
message's text:

```json
{"id":3,"ts":"2026-11-16T10:42:03.112Z","sender":"agent-1","question":"Which port?","resolution":{"ts":"2026-11-16T10:42:07.530Z","source":"fork","label":"main's side answer","answer":"8080"}}
```

The labels are the same wherever a record shows: `operator` is `the user's decision`, `fork` `main's side answer`,
`default` `default`, `none` `no answer` and `canceled` `canceled`. A record reaches the members other than its asker
only once it is resolved: one whose cursor passed it while it was open (because a later message was delivered, it read
it with `ChatRead`, or it joined) gets it at its first boundary after it resolves, ahead of newer messages. A delivery
block or `ChatRead` result that holds a record has one more line after the roster line:

```
Question records are sub-agents' RequestInput questions and how each was settled; only an answer labelled "the user's decision" carries the user's authority.
```

Records count toward `chat.maxMessages`, are not limited by `chat.maxMessageChars`, mention nobody and never wake
anyone.

**Wakes.** An agent is running during a root turn (`main`) or its `Agent` run or a wake run (a child), and idle
otherwise. A mention gives the member one pending wakeup and never interrupts a running agent (except an operator
mention of `main`, which `main` answers in the chat through an ephemeral side fork; see [The chat pane](#the-chat-pane)).
When an idle member has a pending wakeup and still has unread messages — or, for a child mentioned by `operator`, has
not posted a reply to the chat after that mention — it starts a wake run; when not, the wakeup is dropped. An agent never
has two runs or two pending wakeups. A child's wake run starts at once, alongside anything else running; when it was
woken for an operator mention that it already read mid-run without replying, that operator message is still included in
its wake block, and if its wake run completes without calling `ChatPost` (or `codeninja-chat post`), its final answer is
posted to the chat as `agent-<n>` (shortened with `…` if longer than `chat.maxMessageChars`). The root's wake run
(triggered by a sub-agent's mention of `main`) starts only in the interactive REPL, at its input prompt: before the
prompt is drawn, or by ending a prompt read in
progress, whose typed text and cursor come back at the next prompt (a pending `/goal` directive or skill command runs
first). The prompt is drawn only once no wake run is running or startable, and the plan and handoff offers wait for the
children's wake runs. A wake turn is one user message: the mode block (when the mode changed), the chat block and the
fixed prompt `You were mentioned in the session chat. …`. It runs no `UserPromptSubmit` hook and no skill hint; the
root's runs its `Stop` hooks and shows the context meter (no goal check, no plan offer), a child's runs `SubagentStop`.
The root's is announced on stderr as `chat: main woken by message #<id> from <sender>`. A one-shot run never wakes the
root, and ends (answer, `result` or `error`, exit) only once every wake run has ended.

At most `chat.maxWakeRuns` wake runs, root and children together, start per window: a window starts with each line you
submit at the prompt and with each operator post, and a one-shot run is one window, for its whole run. A wakeup over
budget is dropped and its messages stay unread; the window's first drop prints `chat: wake budget used up
(chat.maxWakeRuns = <n>); mentions wake no agent until the next prompt or operator post` (in a one-shot run, `… for the
rest of the run`) and logs a `chat` diagnostic.
`ChatPost`'s description tells the model the rule without the number: mentions wake only a limited number of runs
between the operator's inputs, a mention over the limit wakes no one, and `main` is never woken in a one-shot run but
reads new messages with its next tool result. With `chat.maxWakeRuns` at `0`, mentions never wake
anyone. The first Ctrl+C cancels the root turn, every wake run and any `main` side reply in flight, and drops every
pending wakeup; while only wake runs or side replies
run (the REPL waiting before its prompt), it cancels them, and a second one exits with code 1.

**The chat file.** The chat is saved as `<project root>/.codeninja/chats/<sessionId>.jsonl`, created with its first
message, so an empty chat leaves no file; creating the folder also writes a `.gitignore` holding `*` into it, unless one
exists. Each line is one JSON object written and flushed whole: a `header` (`schema` `codeninja.chat`, `version` 2,
`sessionId`), each `msg` (`sessionId`, `id`, `sender`, `text`, `mentions`), a `question` line when a record is asked
(`sessionId`, `id`, `sender` the asking `agent-<n>`, `text` the question), a `resolution` line when it is settled
(`sessionId`, `id` the question's, `source`, `text` the answer or `null`), and a `cursor` line (`agent` `main`, `id`)
each time `main`'s cursor moves; the children's cursors are not saved, nor which records a member holds back, so after
a load the records up to `main`'s cursor count as delivered. A message or record counts only once its line is written. The session keeps the file open, and other
programs can read it. `/clear` starts a fresh, empty chat. `/handoff`'s fresh session and an automatic handoff carry the
old chat over: once it is closed, its messages and records are written at once to the fresh session's own file, as one
write of a `header`, `msg`, `question` and `resolution` lines with the new `sessionId` and a `cursor` line for `main` at
the last id, while the old session's
file is left as it was; an empty old chat writes nothing until the first post. When the fresh file cannot be written,
the handoff still completes: CodeNinja prints `warning: chat <path>: cannot save the carried chat: <reason>`, logs a
`chat` diagnostic `writeFailed` without an agent, and keeps the messages in memory; the next post that can be written
writes them, `main`'s cursor and itself. The carried messages count toward `chat.maxMessages`, so a full chat stays full
across handoffs until `/clear` (or a new session) starts an empty one. `--resume` and `/resume` load the session's chat
(its messages, records, next id and `main`'s cursor, so `main` gets what it had not read with its first message), but
bring back none of its earlier children. A record whose `resolution` line is missing (the process was killed while the
question waited) loads open: `ChatRead` shows it, nobody gets it, and no fork lists it. The loader ignores the header's
`version`: a version-1 file (from before question records) loads exactly as before, and a resumed one keeps its header,
later lines appended; no existing line is ever rewritten. Loading drops a torn last line; any other unreadable line
(among them a `resolution` that names no open record or has an unknown `source`, and a `msg` or `question` whose id is
not above the last) is skipped with one line `warning: chat <path>: skipped <n> unreadable lines` and a `chat`
diagnostic. Leaving a session cancels and awaits its
wake runs and `main` side replies, drops its pending wakeups, closes its chat (a late post gets `error: the session chat is closed`) and
releases its children.

The `chat` diagnostic, in the session's log, has the fields `event` (`wake`, `wakeBudget`, `forkReply`, `writeFailed` for a post, a
question record or its resolution, a cursor or a carried chat that could not be saved, `inboxFailed`, `loadSkipped`, or for an interactive claude child
`closed` and `reopenFailed`), `agent`, `messageId` and `detail`.

### The chat pane

In an interactive REPL with [tmux panes](#sub-agents-in-tmux-panes) on, CodeNinja opens a pane titled `Chat` before the
first prompt, under its own pane (`split-window -v`), so the [sub-agent column](#sub-agents-in-tmux-panes) opens
beside them both. It shows the chat's history and then each new
message as `#<id> <HH:mm:ss> <sender>[ → @a @b]: <text>`, in local time, with further lines of the text indented two
spaces, `* agent-<n> joined: <description>` when a child joins, `! not posted: <reason>` when a line you typed is
rejected, and `! main could not reply[: <reason>]` when `main`'s side reply failed, was empty or could not be stored. A [question record](#asking-questions) shows as `#<id> <HH:mm:ss> agent-<n> asks: <question>` when it is
asked and, once settled, `#<id> <HH:mm:ss> <label>[: <answer>]` at the time it was settled (`#3 10:42:07 main's side
answer: 8080`, `#5 10:43:12 no answer`); each line shows once. Each line you type in the pane is posted as `operator`, with the same limits as an agent's post; its
`@<id>` words (at the start of the line or after a space) are its mentions. Mentioning `@main`, or typing a line with no
`@mention` at all, gets an ephemeral side reply from `main` (processed in order, serialized with sub-agent question
forks): one request on `main`'s current provider with `main`'s stable prefix, committed history and recent chat entries,
and `tool_choice: none`, whose answer is posted directly to the chat as `main` (shortened with `…` if longer than
`chat.maxMessageChars`). It runs no hooks or tools, never preempts or writes to the main conversation, never commits to
`main`'s transcript or session file, does not consume `chat.maxWakeRuns`, and excludes that operator message from
`main`'s automatic delivery so `main` does not answer it again in the main conversation. Mentioning `@agent-<n>` wakes
that sub-agent (even if it read the message mid-run without replying) and posts its completed wake answer to the chat if
it did not call `ChatPost` itself. A typed line is never a prompt. The pane is neither closed by the next input line nor by
closing finished sub-agent panes; it is replaced at each session switch and closed when CodeNinja ends. It runs the
hidden `codeninja tmux-chat <feed> <inbox> <pid>`, which prints the feed `<sessionId>.chat.pane` as it grows, appends
each line typed to the inbox `<sessionId>.chat.inbox` (both in the session folder, deleted with the pane; CodeNinja reads
the inbox every 200 ms), and ends once CodeNinja's process is gone. One-shot runs have no chat pane, and the tmux
commands are still only `split-window`, `list-panes`, `select-pane -T` and `kill-pane`. A chat pane you close in tmux (Ctrl+C in it
ends its viewer) stays closed until the next session switch opens a new one, and its later `kill-pane` logs a `tmux`
diagnostic.

### The question pane

In an interactive REPL with [tmux panes](#sub-agents-in-tmux-panes) on, a [sub-agent question](#asking-questions) that
the fork of main wants you to answer opens a pane of its own in the [sub-agent column](#sub-agents-in-tmux-panes),
placed as a sub-agent's pane is and split with `-d`, so it never takes the focus, titled `Question #<id>: agent-<n>`
after the question's chat record (`Question: agent-<n>` when the record could not be stored). It shows:

```text
Question #3 from agent-1 (inspect repository)
Which port should the dev server use?
  1. 8080 (the current default in config.json)
  2. 9090
Recommended: 1. 8080 (the current default in config.json)
Type an option number or your own answer, then Enter. With no answer within 7 minutes, agent-1 proceeds with the recommended option.
```

Without a recommended option it says `Recommended: none` and `…, agent-1 decides itself.`; the description in the first
line is the child's `Agent` description. Click into the pane (or move to it) to answer: a line of only the number of an
option answers with that option at once, any other line is your answer as typed, trimmed, and an empty line answers
nothing.

With [Jev](#jev-decisions) on, you can also ask main about the question first, when the pane opens while `input.reply`
can ask Jev (it is not turned off, the key is usable and no backoff after a rejected key or a rate limit holds requests
back). The last line then reads `Type an option number or your own answer, or ask main about it, then Enter. …`, and each line that is not an option number goes, in the
order you typed them, to the Jev decision `input.reply`, which judges from the question, its options, your earlier
follow-ups with main's replies and the line whether it is your answer (picking or naming an option, giving a value, a
decision or an instruction, or declining to choose) or a follow-up (asking for information, an explanation or a
comparison). An answer settles the question. A follow-up gets one more request to the fork of main, after its question
and verdict and your earlier follow-ups with their replies, which replies briefly in plain text, without tools and
without answering the question for you; the reply appears in the pane and the question stays open:

```text
Type an option number or your own answer, or ask main about it, then Enter. With no answer within 7 minutes, agent-1 proceeds with the recommended option.
main: 9090 is the port the staging proxy expects;
  8080 is taken by the local API.
```

A failed or empty reply shows `main could not reply; type an option number or your own answer.` instead. Follow-ups
never settle the question, never reach main's transcript or session file and are not chat records. When Jev is off,
unsure or failing, the line is your answer, as above. An option number typed while a line is being judged or answered
settles the question at once and cancels that work, as the timeout, Ctrl+C and the session's end do.

The wait is `agents.questions.timeoutMinutes` (7 by default), counted from the pane's opening and started again by every
line you enter, an empty one too, and by each reply of main's written to the pane; after it, the child gets the
recommended option as a default, or is told to decide itself (see [Asking questions](#asking-questions) for the
results). While the pane is open, stderr shows
`Question #<id> (agent-<n>): answer in its pane` once (`Question (agent-<n>): …` without a record), and [Herdr](#herdr)
shows `blocked` with the question. Several panes can be open at once, one per question: the fork requests still run one
at a time, but a question waiting for you holds up neither the others nor the agents.

Once the question settles (your answer, the timeout, Ctrl+C, or the end of the session: a switch or the end of
CodeNinja), its record is resolved, the pane is closed with `kill-pane` and its two files are deleted, then Herdr shows
again what it showed before. Neither the next input line nor the closing of finished sub-agent panes closes it, while
a later sub-agent pane may split it. It runs the [chat pane](#the-chat-pane)'s viewer, `codeninja tmux-chat <feed>
<inbox> <pid>`, over `<sessionId>.question-<k>.pane` and `<sessionId>.question-<k>.inbox` in the session folder (`<k>`
counts the question panes of one CodeNinja from 1; CodeNinja reads the inbox every 200 ms), so the tmux commands are
the chat pane's:

```text
tmux split-window -d -v -t %7 -P -F "#{pane_id} #{pane_width}" -- <codeninja> tmux-chat <session folder>/<sessionId>.question-1.pane <session folder>/<sessionId>.question-1.inbox <pid>
tmux select-pane -t %8 -T "Question ##3: agent-1"
tmux kill-pane -t %8
```

A pane whose `split-window` fails (a `tmux` diagnostic in the child's log) asks nobody: the child gets the default, or
"decide yourself", the window's question stays used, and neither stderr nor Herdr changes. A question pane you close in
tmux leaves the question waiting until its timeout, and its later `kill-pane` logs a `tmux` diagnostic.

## Running the tests

The tests need the .NET 11 SDK, `git` and `bash` (see [Prerequisites](#prerequisites)), plus `rg` >= 15, `jq` and
`python3` on `PATH`. Run the build, the xunit tests and the e2e harness self-tests with:

```bash
tests/run-all.sh
```

The script works from any directory. It runs, from the repository root and stopping at the first failing step:
`dotnet build CodeNinja.slnx -warnaserror`, `dotnet test CodeNinja.slnx`, a pack and install of the current source
into `e2e-out/tools/` (from the local package only), which fails unless the installed tool's runtimeconfig turns
reflection-based System.Text.Json off ([docs/native-aot.md](docs/native-aot.md)), and the e2e harness self-tests
(`python3 -m unittest discover -s tests/e2e/harness -v`, its one-line-per-test report copied to
`e2e-out/run-all-harness.log`) with `CODENINJA_CMD` set to the installed tool, where any
skipped harness test fails the run. The install (~100 MB with RID-specific packages) goes to the gitignored,
per-checkout `e2e-out/tools/` rather than a `mktemp` folder because `/tmp` can be a small tmpfs; it is emptied before
each pack, since the package version is fixed.

- `--no-tool`: skips the pack and install; the harness tests that start `codeninja` are reported as skipped
  (`E2E_SKIP_CODENINJA=1`) and the others still run.
- `--aot`: after the harness, publishes the [Native AOT binary](docs/native-aot.md) for the host RID into the
  gitignored `e2e-out/aot/` (emptied first; the publish output is kept in `e2e-out/aot/publish.log`) and runs the
  harness again (report: `e2e-out/run-all-aot-harness.log`) with `CODENINJA_CMD` set to it and `E2E_REFERENCE_CMD`
  set to the installed tool, so the binary's `--version`, `--help`, `prompt list`, `profiles` and `profiles defaults` must give the tool's
  exit code, stdout and stderr and write the same files, and its `logging.file` one-shot the tool's exit code, stdout
  and [operator log](#logging) entries. The publish lists every trim and
  AOT warning by call site (`-p:TrimmerSingleWarn=false`). The run fails when those warnings are not exactly
  TreeSitter.DotNet's known IL3050 and IL2091 on `MarshalArrayItem`, when the publish log holds any other warning (a
  `CS`, `NETSDK`, `MSB` or `NU` one: the publish builds Release without `-warnaserror`), when the output is not a
  native binary (a managed `CodeNinja.dll` or `CodeNinja.runtimeconfig.json`, or no executable `CodeNinja`), or when a
  harness test is skipped.
  With `--no-tool` too, this step still runs every harness test, with no tool to compare the CLI output with. Fails
  when neither `clang` nor `gcc` is on `PATH`, or on Linux when neither `objcopy` nor `llvm-objcopy` is.
- `--docker`: also builds the e2e image, tagged `codeninja-e2e`
  (`docker build -f tests/e2e/Dockerfile -t codeninja-e2e .`). That build also runs the fixture's own tests
  (`tests/e2e/fixture/TextStats.slnx`), which the script does not run otherwise. Fails when `docker` is not on `PATH`.

The `PowerShell` tests that run the real `pwsh` are skipped when `pwsh` is not on `PATH`; the others run against a
stand-in script. In that case the script prints
`run-all: pwsh is not on PATH: the PowerShell tests that run the real pwsh are skipped` to stderr, which is not a
failure: `pwsh` is not a prerequisite.

The `LSP` tests that run the real language servers (`LspLiveTests`) are skipped for each server that is not on `PATH`
(and for `tsc` older than TypeScript 7); the others run against a fake server written in `python3`.

See [tests/e2e/README.md](tests/e2e/README.md) for the e2e container, the scenario harness and the offline self-test.
