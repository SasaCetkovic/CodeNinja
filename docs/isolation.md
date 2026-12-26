# Docker execution isolation

Use `codeninja isolated` when **the whole agent**, including its startup and child processes, must stay off the host. A normal invocation still runs locally. [Project trust](security.md) controls whose configuration and instructions are loaded; `--mode` controls tool permissions. Neither creates a container.

The [ACP editor adapter](acp.md) is **local only**. Neither `isolated acp` nor `acp --isolation docker` is supported. If your workflow requires Docker, use the launcher below, not an ACP fallback.

## Setup

1. Use a non-root account with access to a trusted local Linux Docker daemon at `/var/run/docker.sock`. The launcher looks for the CLI at `/usr/bin/docker`, `/usr/local/bin/docker`, then `/opt/homebrew/bin/docker`. It ignores Docker contexts, `DOCKER_HOST`, shell aliases and your Docker configuration. Access to the daemon is privileged; do not grant it to the project.
2. From a **trusted CodeNinja source checkout matching your CLI**, build the worker. Never use a Dockerfile or build context supplied by the target project. The build downloads public SDK, NuGet, OS and checksum-pinned ripgrep dependencies. Rebuild when updating CodeNinja.

   ```sh
   docker --host=unix:///var/run/docker.sock build -f tests/isolation/Dockerfile -t codeninja-isolation:1 .
   ```

3. Start a dedicated, operator-controlled OpenAI-compatible inference gateway on host IPv4 loopback. It must accept unauthenticated `POST /v1/chat/completions` and return `200 text/event-stream`. A local model server can serve this role. For a remote service, keep its credentials in the gateway and configure a fixed upstream, allowed model, rate and spend limits **there**. Do not use a general-purpose forward proxy, a server that fetches arbitrary URLs or runs tools, or an endpoint shared with administrative functions. Don't put credentials in the workspace or prompt.
4. Open a dedicated, secret-free project directory. The mount is exactly the current directory (or the explicit `CODENINJA_PROJECT_ROOT`), **not** a Git-discovered parent. Use a fresh clone rather than a linked worktree. For example, with model `local-coder` served on port 8080:

   ```sh
   cd /path/to/project
   unset CODENINJA_PROJECT_ROOT
   codeninja isolated --proxy-port 8080 --model local-coder
   codeninja isolated --proxy-port 8080 --model local-coder --mode edit \
     --output-format jsonl -p 'Create a short README for this project.'
   # Only for a project whose integrations and shell commands you want to enable:
   codeninja isolated --proxy-port 8080 --model local-coder --trust-project --mode edit
   ```

Place `isolated` first. Both `--proxy-port` (1–65535) and `--model` (1–256 ASCII letters, digits or `._:/-`) are required. No prompt starts the REPL on a terminal or reads a one-shot prompt from a pipe. `-p`/`--prompt` is passed to the worker via stdin. The REPL banner and `/context` show, for example, `Project trust: restricted | Mode: ask | Isolation: docker`.

The worker also accepts `--harness` ([preset rules](model-profiles.md#harness-presets)). For a reviewed project, `codeninja isolated --proxy-port 8080 --model local-coder --trust-project --harness minimal --mode edit` exposes only `Bash` and sends no repository map. Omit `--mode edit` for ask. `minimal` rejects plan mode, PowerShell, restricted startup and unverified or local execution. It does not disable trusted project hooks or replace the container boundary. Host settings are not copied into the worker.

## Permissions, persistence and compatibility

* The default is `--restricted --mode ask`, even if the host remembers a grant. `--trust-project` applies only inside this run; it does not enable edits. Restricted `--mode edit` permits the ordinary built-in file edits but not shell execution. Trusted shell, hooks, stdio MCP, language servers, Git helpers and child agents run inside the worker, never via host binaries. Missing executables and blocked network integrations do not fall back to the host.
* `ask` starts with a **read-only mount**. A later interactive mode switch cannot make that mount writable: restart with the appropriate initial mode. `plan` and `edit` need a writable mount. Normal tool gates still apply, including the plan-path rule. These are application permissions, not filesystem restrictions on arbitrary trusted processes. A trusted hook can modify a writable mount independently of tool calls.
* The selected directory is a **live bind mount**. Edits immediately affect the host and survive exit, failure and cancellation. Back up or version your work. The rest of the container is disposable. Settings, trust grants, session records and logs in the worker home are private to the run, not available for a later `--resume`. Project files or logs deliberately written under `/workspace` persist.
* For automation, use `isolated` on every invocation, supply the gateway and model explicitly, and check the exit code. The normal one-shot JSONL contract applies once a session starts; setup errors can fail before stdout. The launcher does not inherit host profiles, credentials, settings, Git identity, login state, extra roots or a host session. `--profile`, `--resume`, `--add-dir` and `--worktree` are not launcher options. Paths inside the agent start at `/workspace`. To stop using isolation, explicitly run the regular CLI instead.

| Configuration | Support |
| --- | --- |
| Non-root Linux host with local Docker Engine, Linux amd64/arm64 worker | Supported. Use a current Engine/CLI with `bind-recursive=disabled`, default seccomp and memory/PID limits. |
| macOS with a local Linux Docker VM exposing the standard socket and sharing the selected directory | Supported with those same checks; tested on Apple Silicon with OrbStack. |
| Windows host, root invocation, remote contexts, alternate sockets, non-Docker engines | Not supported. No automatic alternative backend. |
| Trusted prebuilt image, non-root worker, loopback-only chat-completions gateway | Supported for interactive, piped and one-shot text/JSONL operation. |
| Host credentials/sockets, multiple mounts, arbitrary outbound connections, persistent worker state | Not provided. |

## Boundary and limits

The host launcher does not inspect Git, load project settings, expand provider keys or start project tools. It canonicalizes the mount and starts a named container with `--pull=never`, a read-only root filesystem, a 512 MiB `/tmp` tmpfs, no Linux capabilities, no new privileges, 512 PIDs and 2 GiB memory. It runs as the invoking UID:GID. Only a fixed environment is provided: system `PATH`, `/tmp/home`, private XDG config/state, `/workspace` project root, locale, terminal type and .NET telemetry/banner controls. Before normal startup, the supervisor checks that the workspace mount is read-only for ask and writable for plan and edit. The worker verifies its supervisor, root and workspace mounts, privilege restrictions and loopback-only network. An environment variable or project file cannot declare isolation.

`--network=none` leaves only the container's own loopback. A small in-container HTTP adapter exchanges length-prefixed messages over Docker stdin/stdout with a host relay, **not** a mounted socket or general TCP tunnel. The relay permits serial, streaming JSON chat requests up to 16 MiB for exactly the selected model, rejects duplicate or unknown top-level fields, and reconstructs the HTTP request to `http://127.0.0.1:PORT/v1/chat/completions`. It forwards no worker headers, authorization, proxy settings or cookies, does not follow redirects, and returns only successful SSE bodies, not upstream error details. The operator gateway must treat request bodies as untrusted. Any code in the worker can use this model channel, send workspace data and incur charges. It is not a data-loss prevention system.

Do not mount a home, system tree or directory containing credentials, sockets, live services or unrelated files. The launcher rejects the home and its ancestors, selected system paths, commas, double quotes and control characters. The supervisor checks the tree without following symlinks and refuses special files, hard links and unreadable directories before agent startup. Nested mounts are excluded. Keep the directory and its parents stable: no concurrent host writers, mount changes or new host sockets. Symlinks resolve in the container; do not blindly follow links, run generated code or activate modified Git/editor configuration on the host afterward.

The host OS, terminal, Docker daemon/VM, image and model gateway are trusted. Containers share the daemon kernel; this does not protect against kernel or daemon vulnerabilities, terminal escape handling, side channels, resource exhaustion or malicious host software. Use a separate machine or VM for higher-risk work. Programs sharing a worker are not isolated from each other or the worker's own state.

A missing image, unsupported daemon option, failed preflight or broken relay fails the invocation; **no local retry** occurs. An unreachable model endpoint can fail at the first request. The launcher removes its own container on exit, interrupt, hangup or termination; Docker also uses `--rm`. If the host or daemon crashes, inspect `docker ps -a --filter name=codeninja-isolated-` and `docker rm --force <specific-container>` only for a confirmed leftover. This never requires deleting the project.

## Verification

From the trusted source tree with Python 3, .NET 11 SDK and a working local Docker installation:

```sh
dotnet test tests/CodeNinja.Tests --filter FullyQualifiedName~IsolationTests
python3 -B tests/isolation/run.py
```

The separate Docker test builds the image and a fresh host CLI, uses temporary homes and a scripted loopback gateway, and fails rather than skipping when Docker is unavailable. It checks interactive status, restricted edit and ask denial, a project hook and root and delegated Bash probes, a host marker and socket, synthetic secrets, unapproved network/model destinations and redirects, unsafe workspace refusal, and cancellation cleanup. No live model or developer configuration is required.
