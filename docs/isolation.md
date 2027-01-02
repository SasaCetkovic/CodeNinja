# Docker execution isolation

`codeninja isolated` runs the whole agent, including startup and child processes, in a Docker container instead of on the host. Normal runs stay local: [project trust](security.md) gates config and instructions, `--mode` gates tool permissions, and neither creates a container.

The [ACP editor adapter](acp.md) is local only. Neither `isolated acp` nor `acp --isolation docker` is supported; use `codeninja isolated` directly if you need Docker.

## Setup

1. Use a non-root account with access to a trusted local Linux Docker daemon at `/var/run/docker.sock`. The launcher checks `/usr/bin/docker`, `/usr/local/bin/docker`, then `/opt/homebrew/bin/docker`, ignoring Docker contexts, `DOCKER_HOST`, shell aliases, and Docker config. Daemon access is privileged; don't grant it to the project.
2. Build the worker image from a trusted CodeNinja checkout matching your CLI. Never use a target project's Dockerfile or build context. Building downloads public SDK, NuGet, OS, and checksum-pinned ripgrep dependencies; rebuild when updating CodeNinja.

   ```sh
   docker --host=unix:///var/run/docker.sock build -f tests/isolation/Dockerfile -t codeninja-isolation:1 .
   ```

3. Start a dedicated, operator-controlled OpenAI-compatible gateway on host IPv4 loopback. It must accept unauthenticated `POST /v1/chat/completions` and return `200 text/event-stream`. A local model server works; for a remote API, keep credentials in the gateway and set a fixed upstream, allowed model, and rate/spend limits there. Don't use a general forward proxy, a server that fetches arbitrary URLs or runs tools, or an endpoint shared with admin functions. Don't put credentials in the workspace or prompt.
4. Open a dedicated, secret-free project directory, using a fresh clone rather than a linked worktree. Only the current directory (or `CODENINJA_PROJECT_ROOT` if nonempty) is mounted, not a Git parent. Example with `local-coder` on port 8080:

   ```sh
   cd /path/to/project
   unset CODENINJA_PROJECT_ROOT
   codeninja isolated --proxy-port 8080 --model local-coder
   codeninja isolated --proxy-port 8080 --model local-coder --mode edit \
     --output-format jsonl -p 'Create a short README for this project.'
   # Only for a project whose integrations and shell commands you want to enable:
   codeninja isolated --proxy-port 8080 --model local-coder --trust-project --mode edit
   ```

Put `isolated` first. `--proxy-port` (1–65535) and `--model` (1–256 ASCII letters, digits, or `._:/-`) are required. Omit `-p`/`--prompt` to start the REPL on a terminal or read a one-shot prompt from a pipe. With [JSONL output](jsonl-output.md), the launcher requires `-p` or redirected stdin and exits `2` before starting Docker if neither is present. The REPL banner and `/context` show status like `Project trust: restricted | Mode: ask | Isolation: docker`.

For a one-shot run, put `--system-prompt` after `isolated`, for example `codeninja isolated --proxy-port 8080 --model local-coder --system-prompt 'Reply in Spanish.' -p 'Explain the entry point.'` The nonblank literal replaces the worker's entire system message, not the user task or permissions. The launcher passes it as one argument to the worker, so don't include secrets. Use a matching worker image. The launcher checks compatibility before forwarding the literal. An older image fails with exit `2` rather than printing the unrecognized argument, dropping the option or retrying locally.

The worker also accepts `--harness` ([preset rules](model-profiles.md#harness-presets)). On a reviewed project, `codeninja isolated --proxy-port 8080 --model local-coder --trust-project --harness minimal --mode edit` exposes only `Bash` and omits the repo map (drop `--mode edit` for `ask`). `minimal` rejects `plan` mode, Zsh, PowerShell, restricted startup, and unverified or local execution, and doesn't disable trusted project hooks or replace the container boundary.

## Permissions, persistence and compatibility

* Runs default to `--restricted --mode ask`, ignoring saved host grants. `--trust-project` applies only to that run and doesn't enable edits. Restricted `--mode edit` allows built-in file edits, not shell execution. Trusted shell commands, hooks, stdio MCP, language servers, Git helpers, and child agents run inside the container, never on the host; missing tools and blocked network integrations never fall back to the host.
* `ask` mounts the project read-only. Switching modes interactively won't make it writable; restart with `--mode plan` or `--mode edit`. Normal tool gates still apply (including the plan-path rule), but they're app-level checks: on a writable mount, trusted processes and hooks can modify files outside tool calls.
* The workspace is a live bind mount: edits hit the host immediately and survive exit, failure, or cancellation, so back up or version your work. Everything else in the container is disposable. Worker-home settings, trust grants, session records, and logs stay private to the run and aren't available for `--resume`; anything written under `/workspace` persists.
* For automation, pass `isolated`, `--proxy-port`, and `--model` on every call and check the exit code. The one-shot JSONL contract applies once the session starts; setup errors can fail before stdout. Host profiles, credentials, settings, Git identity, login state, extra roots, and sessions aren't inherited, and `--profile`, `--resume`, `--add-dir`, and `--worktree` aren't launcher options. Agent paths start at `/workspace`. Run the regular CLI to leave isolation.

| Configuration | Support |
| --- | --- |
| Non-root Linux host, local Docker Engine, Linux amd64/arm64 worker | Supported. Needs a current Engine/CLI with `bind-recursive=disabled`, default seccomp, and memory/PID limits. |
| macOS with local Linux Docker VM exposing `/var/run/docker.sock` and sharing the project directory | Supported with the same requirements; tested on Apple Silicon with OrbStack. |
| Windows host, root invocation, remote contexts, alternate sockets, non-Docker engines | Not supported. No fallback backend. |
| Host credentials/sockets, multiple mounts, arbitrary outbound network, persistent worker state | Not provided. |

## Boundary and limits

The host launcher never inspects Git, loads project settings, expands provider keys, or starts project tools, and env vars or project files can't declare isolation. Containers start with `--pull=never`, a read-only rootfs, a 512 MiB `/tmp` tmpfs, no Linux capabilities, no new privileges, 512 PIDs, 2 GiB memory, the invoking UID:GID, and a fixed minimal environment. Startup checks verify the root and workspace mount modes, dropped privileges, and loopback-only networking.

`--network=none` leaves only container loopback. Model requests travel over Docker stdio to a host relay, not a mounted socket or TCP tunnel. The relay allows serial streaming JSON chat requests up to 16 MiB for the exact `--model`, rejects duplicate or unknown top-level fields, and reconstructs requests to `http://127.0.0.1:PORT/v1/chat/completions`. It forwards no worker headers, auth, proxy settings, or cookies, doesn't follow redirects, and returns only successful SSE bodies (no upstream error details). Treat request bodies as untrusted in the gateway. Any code in the worker can call this channel, send workspace data, and incur charges; this isn't data-loss prevention.

The gateway must start its SSE response promptly. The host and worker HTTP clients each have a 100-second request-to-headers timeout, not a deadline for the stream. The worker's serial HTTP shim also limits idle socket reads and writes to 10 seconds. Cancelling one turn can close its worker connection; the shim drains the remaining response before accepting another request. The upstream may continue generating and charging during that time. Set limits at the gateway.

Don't mount a home directory, system tree, or anything with credentials, sockets, live services, or unrelated files. After resolving links, the launcher rejects the current home and its ancestors, selected private subtrees such as `~/.ssh` and `~/.config`, system trees such as `/usr` and `/var/lib` and their ancestors, shared roots such as `/tmp` and `/Users`, and paths with commas, double quotes, or control characters. Dedicated projects such as `/tmp/my-project` are allowed. These checks are not a scan for secrets.

Preflight walks the tree without following symlinks and rejects special files, hard links, and unreadable directories; nested mounts are excluded. Keep the directory and its parents stable (no concurrent host writers, mount changes, or new host sockets). Symlinks resolve inside the container; afterward, don't blindly follow links, run generated code, or activate modified Git/editor config on the host.

The host OS, terminal, Docker daemon/VM, image, and model gateway are trusted. Because containers share the daemon kernel, this doesn't protect against kernel or daemon vulnerabilities, terminal escape handling, side channels, resource exhaustion, or malicious host software; use a separate machine or VM for higher-risk work. Processes inside a worker aren't isolated from each other or worker state.

A missing image, unsupported daemon option, failed preflight, or broken relay aborts the run with no local retry. An unreachable model endpoint can fail at the first request. Containers run with `--rm`. On exit, interrupt, hangup, or termination the launcher stops its `docker run` client before requesting forced removal, even during startup. If Docker reports automatic removal in progress, the launcher retries for up to 10 seconds to confirm cleanup. After a cleanup warning or a host or daemon crash, check `docker ps -a --filter name=codeninja-isolated-` and run `docker rm --force <specific-container>` only on confirmed leftovers; you never need to delete the project.

## Verification

From the trusted source tree, run policy and in-memory gateway tests with the .NET 11 SDK and Python 3:

```sh
dotnet test tests/CodeNinja.Tests --filter FullyQualifiedName~IsolationTests
python3 -B -m unittest discover -s tests/isolation
```

Then, on a supported host with local Docker, run `python3 -B tests/isolation/run.py` to verify the actual daemon, mount layout and worker image.

The Docker suite builds the image and a fresh host CLI using temporary homes and a scripted loopback gateway (no live model or local config needed), and fails instead of skipping if Docker is unavailable. It tests status output, mode and mount enforcement, hooks and shell boundaries, host/network isolation, relay filtering, unsafe workspace rejection, and cancellation cleanup.
