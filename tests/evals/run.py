#!/usr/bin/env python3
"""Run paired CodeNinja outcome trials or compare previously recorded results."""
import argparse
from contextlib import contextmanager, nullcontext, suppress
from http.server import ThreadingHTTPServer
import json
import os
from pathlib import Path
import re
import shlex
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time
from types import SimpleNamespace

import archive_ledger
import checks
import experiments
from experiments import digest, settings
import report
import scripts

HERE = Path(__file__).resolve().parent
BINARY = HERE.parents[1] / "src/CodeNinja/bin/Debug/net11.0" / ("CodeNinja.exe" if os.name == "nt" else "CodeNinja")
TRUSTED_POSIX_ONLY = "Trusted experiments require POSIX: Windows can load user hooks despite a private USERPROFILE."
sys.path.insert(0, str(HERE.parent / "e2e" / "harness"))
import diagnostics_summary  # noqa: E402
import fake_provider  # noqa: E402
import scenario  # noqa: E402


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8"))


def tasks():
    manifest = read_json(HERE / "tasks.json")
    entries = manifest.pop("tasks")
    if manifest != {"version": 1, "fixtureRevision": checks.FIXTURE.name, "cleanup": "discard"}:
        raise ValueError("unsupported manifest")
    fixture = checks.snapshot(checks.FIXTURE)
    verifier = Path(checks.__file__).read_text(encoding="utf-8")
    result = {}
    for entry in entries:
        name = entry["id"]
        if (name in result or not re.fullmatch("[a-z0-9-]+", name) or entry["mode"] not in ("ask", "edit")
                or not entry["prompts"] or not all(isinstance(p, str) and p for p in entry["prompts"])):
            raise ValueError("invalid task")
        result[name] = dict(entry, taskHash=digest([manifest, entry, fixture, verifier]))
    return result


def load_pair(path):
    pair = read_json(path)
    if (set(pair) != {"model", "effort", *report.VARIANTS}
            or not re.fullmatch(r"[a-zA-Z0-9._:/-]+", pair["model"])
            or pair["effort"] not in ("low", "medium", "high", "xhigh", "max")):
        raise ValueError("invalid model pair")
    for name in report.VARIANTS:
        options = pair[name]
        if (not isinstance(options, dict) or set(options) - {"promptVariant", "harness", "context"}
                or not re.fullmatch(r"[a-zA-Z0-9_-]+", options.get("promptVariant", "default"))
                or not all(isinstance(options.get(k, {}), dict) for k in ("harness", "context"))
                or not re.fullmatch(r"[a-zA-Z0-9_-]+", options.get("harness", {}).get("preset", "standard"))
                or not isinstance(options.get("context", {}).get("modelMeter", False), bool)):
            raise ValueError("invalid variant")
    return pair


def environment(root):
    # Start empty. In particular no proxy, API key, git override, developer home or sign-in.
    paths = [p for p in os.get_exec_path() if os.path.isabs(p)]
    env = {"PATH": os.pathsep.join(paths), "HOME": str(root / "home"), "TMPDIR": str(root),
           "XDG_CONFIG_HOME": str(root / "home/.config"), "XDG_STATE_HOME": str(root / "home/.local/state"),
           "XDG_DATA_HOME": str(root / "data"), "XDG_CACHE_HOME": str(root / "cache"),
           "CODENINJA_PROJECT_ROOT": str(root / "repo"), "GIT_CEILING_DIRECTORIES": str(root),
           "GIT_CONFIG_GLOBAL": os.devnull, "GIT_CONFIG_NOSYSTEM": "1", "DOTNET_NOLOGO": "1",
           "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "NO_PROXY": "*"}
    if os.name == "nt":
        # Windows needs SystemRoot to start programs. Keep the profile and temp files private.
        # The Windows OS profile can outlive a redirected HOME/USERPROFILE. Pin the sign-in store explicitly.
        env.update(SystemRoot=os.environ["SystemRoot"], USERPROFILE=env["HOME"], TMP=str(root), TEMP=str(root),
                   CODEX_HOME=str(root / "home/.codex"), APPDATA=str(root / "home/AppData/Roaming"),
                   LOCALAPPDATA=str(root / "home/AppData/Local"))
    if dotnet := shutil.which("dotnet", path=env["PATH"]):
        env["DOTNET_ROOT"] = str(Path(dotnet).resolve().parent)
    return env


class Workspace(scenario.Scenario):
    def __init__(self, root, command, config, trusted_fixture=False):
        self.trusted_fixture = trusted_fixture
        self.ledger = False
        config_path = root / "settings.json"
        config_path.write_text(json.dumps(config), encoding="utf-8")
        super().__init__(SimpleNamespace(out=str(root), fixture=checks.FIXTURE, settings=config_path,
                                         state_home=None, codeninja=shlex.quote(command)))
        self.prepare_workspace()

    def _make_env(self):
        return environment(Path(self.out))

    def diagnostics(self):
        events = []
        for entry in self._session_files():
            if entry.name.endswith(".log.jsonl"):
                events.extend(records(entry.path))
        return events


def records(path):
    events, skipped = diagnostics_summary.read_jsonl(path)
    if skipped:
        raise ValueError("malformed evidence")
    return events


class MeasuredProvider(fake_provider.FakeProvider):
    def __init__(self, script, requests_path, archive_variant):
        super().__init__(script, requests_path)
        self.archive_variant = archive_variant
        self.sizes = []

    def next_index(self, path, body_text):
        index = super().next_index(path, body_text)
        self.sizes.append(len(body_text.encode("utf-8")))
        if self.archive_variant and index < len(self.script):
            archive_ledger.prepare(self.script, index, json.loads(body_text)["messages"],
                                   self.archive_variant == "candidate")
        return index


@contextmanager
def offline(root, task, trusted_fixture=False, archive_variant=None):
    repo = root / "repo"
    script = (archive_ledger.responses(repo, archive_variant == "candidate") if archive_variant
              else scripts.responses(task, repo))
    if trusted_fixture:
        experiments.review_script(script, repo, ledger=bool(archive_variant))
    fake = MeasuredProvider(script, root / "requests.jsonl", archive_variant)

    class QuietHandler(fake_provider.make_handler(fake)):
        def log_message(self, *args):
            pass

    with ThreadingHTTPServer(("127.0.0.1", 0), QuietHandler) as server:
        worker = threading.Thread(target=server.serve_forever, args=(0.05,), daemon=True)
        worker.start()
        try:
            yield server.server_port, fake
        finally:
            server.shutdown()
            worker.join()


def inside_checkout(path):
    # ProjectRootResolver walks to the nearest .git marker even above GIT_CEILING_DIRECTORIES.
    root = Path(path).resolve(strict=True)
    return any(os.path.lexists(parent / ".git") for parent in (root, *root.parents))


def turn(work, prompt, mode, session, timeout):
    trust = "--restricted"
    if work.trusted_fixture:
        if inside_checkout(work.repo):
            raise ValueError("unreviewed fixture: enclosing Git checkout")
        experiments.review_fixture(Path(work.repo), ledger=work.ledger)  # includes every resume
        if os.name == "nt":
            raise ValueError(TRUSTED_POSIX_ONLY)
        trust = "--trust-project"
    argv = work.command + [trust, "--mode", mode, "--output-format", "jsonl", "-p", prompt]
    if session:
        argv += ["--resume", session]
    path = Path(work.out) / "turn.jsonl"
    with path.open("wb") as stream:
        proc = subprocess.Popen(argv, cwd=work.repo, env=work.env, start_new_session=True,
                                stdin=subprocess.DEVNULL, stdout=stream, stderr=subprocess.DEVNULL)
        try:
            code = proc.wait(timeout=timeout)
        except BaseException:
            try:
                if os.name == "nt":
                    proc.kill()
                else:
                    os.killpg(proc.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            proc.wait()
            raise
    events = records(path)
    if (not events or events[0]["type"] != "start" or events[0]["schemaVersion"] != 1
            or events[0]["mode"] != mode or not events[0]["sessionId"]
            or (session and events[0]["sessionId"] != session)
            or any(e["type"] in ("start", "result", "error") for e in events[1:-1])
            or (code, events[-1]["type"]) not in ((0, "result"), (1, "error"))
            or (code == 0 and not isinstance(events[-1]["text"], str))):
        raise ValueError("unexpected CLI stream")
    return events


def evaluate(row, task, work, timeout):
    repo = Path(work.repo)
    before = checks.snapshot(repo)
    if before != checks.snapshot(checks.FIXTURE):
        raise ValueError("fixture copy mismatch")
    if row.get("experiment") == "archive":
        with (repo / "ledger.sql").open("x", encoding="utf-8", newline="\n") as file:
            file.write(archive_ledger.LEDGER)
        work.ledger = True
        before = checks.snapshot(repo)
    events, session = [], None
    row["reason"] = "cli"
    started = time.monotonic()
    try:
        for prompt in task["prompts"]:
            exchange = turn(work, prompt, task["mode"], session, timeout)
            events.extend(exchange)
            session = exchange[0]["sessionId"]
            for event in exchange:
                if event["type"] == "handoff":
                    session = event["to"]
            if exchange[-1]["type"] == "error":
                break
    except (KeyboardInterrupt, subprocess.TimeoutExpired):
        # A killed process may leave torn logs or a partial workspace. Keep only completed
        # turns, and never let bad evidence replace the interruption (Ctrl+C stops the run).
        with suppress(KeyError, TypeError, ValueError, OverflowError):
            row.update(report.metrics(events, []))
        raise
    finally:
        row["elapsedMs"] = round((time.monotonic() - started) * 1000)
    row["unrelatedChanges"] = checks.unrelated(before, checks.snapshot(repo), task["permittedChanges"])
    row.update(report.metrics(events, work.diagnostics()))
    last = events[-1]
    if last["type"] == "error":
        if last.get("canceled"):
            row.update(verdict="canceled", reason="canceled")
        else:
            row.update(verdict="fail", reason="turn")
    elif row["unrelatedChanges"]:
        row.update(verdict="fail", reason="unrelated")
    else:
        row["reason"] = "verifier"
        if checks.verify(task["verifier"], repo, last["text"]):
            row.update(verdict="pass", reason="ok")
        else:
            row.update(verdict="fail", reason="incorrect")
    return events


def trial(command, revision, task, pair, variant, repetition, timeout, proxy_port=None, experiment=None):
    if experiment is not None and (proxy_port is not None or pair != experiments.pair(experiment)):
        raise ValueError("experiments must use the fixed offline settings")
    trusted_fixture = experiment is not None and experiment != "meter"
    source = "live" if proxy_port is not None else "offline"
    config = settings(pair, variant, source)  # stable, no temporary port or path
    row = {"task": task["id"], "taskHash": task["taskHash"], "fixtureRevision": checks.FIXTURE.name,
           "variant": variant, "repetition": repetition, "source": source, "binaryRevision": revision,
           "model": pair["model"], "effort": pair["effort"], "configurationHash": digest(config),
           "promptVariant": config["profiles"][0]["promptVariant"],
           "harnessPreset": config.get("harness", {}).get("preset", "standard" if experiment else None),
           "modelMeter": config.get("context", {}).get("modelMeter", False if experiment else None),
           "elapsedMs": None, "unrelatedChanges": None, "verdict": "evaluator_error", "reason": "setup"}
    if experiment:
        row.update(experiment=experiment, startup="trusted-fixture" if trusted_fixture else "restricted")
    try:
        with tempfile.TemporaryDirectory(prefix="cn-eval-") as temp:
            root = Path(temp).resolve()
            archive_variant = variant if experiment == "archive" else None
            provider = (offline(root, task, trusted_fixture, archive_variant) if proxy_port is None
                        else nullcontext((proxy_port, None)))
            with provider as (port, fake):
                config["providers"]["eval"]["endpoint"] = f"http://127.0.0.1:{port}/v1"
                work = Workspace(root, command, config, trusted_fixture)
                events = evaluate(row, task, work, timeout)
                if fake is not None:
                    # Confirm the advertised controls reached the wire. Retain neither bodies nor paths.
                    requests = root / "requests.jsonl"
                    bodies = [request["body"] for request in records(requests)] if requests.exists() else []
                    if len(bodies) > len(fake.script):
                        # The fake server's out-of-responses HTTP 500 is not a solution failure.
                        row.update(verdict="evaluator_error", reason="script")
                    elif not bodies or any(b.get("model") != pair["model"] or b.get("reasoning_effort") != pair["effort"]
                                           for b in bodies):
                        row.update(verdict="evaluator_error", reason="configuration")
                    elif experiment:
                        row["requestBytes"] = sum(fake.sizes)
                        try:
                            if archive_variant:
                                archive_ledger.evidence(row, bodies, Path(work.repo), fake.script, fake.sizes, events)
                            else:
                                row.update(experiments.evidence(row, bodies, Path(work.repo), task["prompts"][0]))
                        except (KeyError, TypeError, ValueError, IndexError):
                            row.update(verdict="evaluator_error", reason="controls")
    except subprocess.TimeoutExpired:
        row.update(verdict="canceled", reason="timeout")
    except KeyboardInterrupt:
        row.update(verdict="canceled", reason="interrupt")
    except Exception:
        # No exception messages: they can contain requests, paths, output and credentials.
        if row["verdict"] != "evaluator_error":
            row.update(verdict="evaluator_error", reason="cleanup")
    return row


def binary_revision(command):
    with tempfile.TemporaryDirectory(prefix="cn-version-") as temp:
        root = Path(temp).resolve()
        (root / "repo").mkdir()
        version = subprocess.run([command, "--version"], cwd=root / "repo", env=environment(root),
                                 stdin=subprocess.DEVNULL, capture_output=True, check=True, text=True, timeout=30)
        value = version.stdout.strip()
        if not re.fullmatch(r"\d+\.\d+\.\d+(?:\+[a-f0-9]+)?", value):
            raise ValueError("unrecognized revision")
        return value


def run(args):
    if args.source == "live":
        if (any(k in os.environ for k in ("CI", "GITHUB_ACTIONS", "TF_BUILD", "GITLAB_CI"))
                or not args.isolated or not 1 <= args.proxy_port <= 65535):
            raise ValueError("live runs require explicit isolation outside CI")
    pair = experiments.pair(args.experiment) if args.experiment else load_pair(args.pair)
    catalog = archive_ledger.catalog() if args.experiment == "archive" else tasks()
    selected = args.task or list(catalog)
    if args.repeat < 1 or args.timeout < 1 or len(set(selected)) != len(selected) or set(selected) - catalog.keys():
        raise ValueError("invalid selection")
    command = str(args.codeninja.resolve(strict=True))
    revision = binary_revision(command)
    args.out.mkdir(mode=0o700, parents=True, exist_ok=False)
    rows = []
    for number in range(1, args.repeat + 1):
        for name in selected:
            for variant in report.VARIANTS:
                row = trial(command, revision, catalog[name], pair, variant, number, args.timeout,
                            args.proxy_port, args.experiment)
                rows.append(row)
                # Checkpoint only reduced evidence. Never reuse a previous trial folder.
                path = args.out / "results.tmp"
                path.write_text(json.dumps({"version": 1, "trials": rows}, indent=2) + "\n", encoding="utf-8")
                path.replace(args.out / "results.json")
                if row["reason"] == "interrupt":
                    return 130
    text, matched = report.compare(rows)
    (args.out / "comparison.md").write_text(text, encoding="utf-8")
    print(text, end="")
    return 0 if matched and all(r["verdict"] == "pass" for r in rows) else 1


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="source", required=True)
    for source in ("offline", "live"):
        p = commands.add_parser(source)
        p.add_argument("--codeninja", type=Path, default=BINARY)
        p.add_argument("--out", type=Path, required=True, help="new results directory")
        if source == "offline":
            variants = p.add_mutually_exclusive_group()
            variants.add_argument("--pair", type=Path, default=HERE / "pair.json")
            variants.add_argument("--experiment", choices=experiments.NAMES,
                                  help="fixed rehearsal; harness/prompt/archive runs trust only a pinned fixture")
        else:
            p.add_argument("--pair", type=Path, required=True, help="explicit settings for the approved model")
            p.set_defaults(experiment=None)
        p.add_argument("--task", action="append", help="task ID, repeatable; default: all")
        p.add_argument("--repeat", type=int, default=1)
        p.add_argument("--timeout", type=int, default=120, help="per-turn timeout in seconds")
        if source == "live":
            p.add_argument("--isolated", action="store_true", required=True, help="confirm external sandbox")
            p.add_argument("--proxy-port", type=int, required=True, help="operator's loopback chat-completions proxy")
        else:
            p.set_defaults(proxy_port=None)
    compare = commands.add_parser("compare")
    compare.add_argument("files", nargs="+", type=Path)
    args = parser.parse_args(argv)
    if os.name == "nt" and args.source == "offline" and args.experiment not in (None, "meter"):
        parser.error(TRUSTED_POSIX_ONLY)
    try:
        if args.source == "compare":
            rows = []
            for path in args.files:
                result = read_json(path)
                if result["version"] != 1:
                    raise ValueError("unknown results format")
                rows.extend(result["trials"])
            text, matched = report.compare(rows)
            print(text, end="")
            return 0 if matched else 1
        if args.source == "offline" and inside_checkout(tempfile.gettempdir()):
            parser.error("choose a temporary directory outside a Git checkout (TMPDIR)")
        return run(args)
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as error:
        parser.error(f"{type(error).__name__}: check binary, settings, selection, CI guard and fresh output path")


if __name__ == "__main__":
    sys.exit(main())
