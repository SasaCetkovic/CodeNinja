"""Offline tests that run codeninja directly, in an isolated HOME, XDG folders and CODENINJA_PROJECT_ROOT: the CLI
basics, code parsing (the syntax check after a Write and the repo map in the system prompt), that git, bash, zsh, rg and
pwsh planted in the project root never run, runs with a PATH lacking them, and the operator log (logging.file) against
fake_provider.py. tests/run-all.sh runs them against the installed tool and, with --aot, against the Native AOT binary
(docs/native-aot.md), with E2E_REFERENCE_CMD set to the tool.

Run: CODENINJA_CMD=/path/to/codeninja python3 -m unittest discover -s tests/e2e/harness -p test_cli.py -v
Set E2E_SKIP_CODENINJA=1 to skip (rather than fail) these tests. Set E2E_REFERENCE_CMD to a second command (split with
shlex) to make each CLI basics test run it too, in fresh isolated folders of its own, and require the same exit code,
stdout, stderr and files written under HOME and the XDG folders, and to make the operator log test require the same
exit code, stdout and logged entries (level, category and event, in order); unset, nothing is compared.
"""
import glob
import json
import os
import re
import shlex
import shutil
import stat
import subprocess
import sys
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from test_scenario import FakeProvider, TempDirTestCase, codeninja_cmd, hermetic_env, require_codeninja  # noqa: E402

# The isolated folders a run gets as HOME and XDG_*_HOME; CliBasicsTests compares what is written there.
ISOLATED = ("home", "config", "state", "data", "cache")

# Absent inside the e2e image, which carries only the fixture and the harness.
CSPROJ = os.path.normpath(os.path.join(HERE, "..", "..", "..", "src", "CodeNinja", "CodeNinja.csproj"))


def git(cwd, *args):
    """git without the developer's global or system config (no signing, hooks or templates of theirs), with the
    identity and flags scenario.py uses."""
    env = dict(os.environ, GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1")
    subprocess.run(["git", "-c", "user.name=CodeNinja E2E", "-c", "user.email=e2e@codeninja.invalid",
                    "-c", "commit.gpgsign=false", "-c", "init.defaultBranch=main"] + list(args),
                   cwd=cwd, env=env, check=True, stdout=subprocess.DEVNULL)


def tool_results(provider):
    """The tool results the second request carried, by call id."""
    bodies = provider.bodies()
    assert len(bodies) == 2, f"expected two requests, got {len(bodies)}"
    return {m["tool_call_id"]: m["content"] for m in bodies[1]["messages"] if m["role"] == "tool"}


def reference_cmd():
    """The command whose output the CLI basics must equal (E2E_REFERENCE_CMD), or None to compare nothing."""
    return os.environ.get("E2E_REFERENCE_CMD", "").strip() or None


def written_files(root):
    """Every file under root's isolated folders: its path relative to root and its contents, with root as <root>."""
    files = {}
    for name in ISOLATED:
        for dirpath, _, filenames in os.walk(os.path.join(root, name)):
            for filename in filenames:
                path = os.path.join(dirpath, filename)
                with open(path, "rb") as f:
                    files[os.path.relpath(path, root)] = f.read().replace(root.encode(), b"<root>")
    return files


def csproj_version():
    if not os.path.exists(CSPROJ):
        return None
    with open(CSPROJ, encoding="utf-8") as f:
        match = re.search(r"<Version>([^<]+)</Version>", f.read())
    return match.group(1) if match else None


class IsolatedCliTestCase(TempDirTestCase):
    def setUp(self):
        require_codeninja()
        self.root = self.make_root()
        self.project = os.path.join(self.root, "project")

    def make_root(self):
        """A fresh root holding the isolated folders and a git project."""
        root = self.make_dir("cn-e2e-cli-")
        for name in ISOLATED + ("config/codeninja", "project"):
            os.makedirs(os.path.join(root, name), exist_ok=True)
        git(os.path.join(root, "project"), "init", "-q")
        return root

    def run_cli(self, *args, timeout=120, cmd=None, root=None, path=None):
        """Runs the command in root's project. With path, the run's PATH is only that; the command itself is still
        found through the harness's PATH, and the .NET runtime through DOTNET_ROOT."""
        root = root or self.root
        project = os.path.join(root, "project")
        env = hermetic_env()
        env.pop("ZDOTDIR", None)
        env.update(HOME=os.path.join(root, "home"), XDG_CONFIG_HOME=os.path.join(root, "config"),
                   XDG_STATE_HOME=os.path.join(root, "state"), XDG_DATA_HOME=os.path.join(root, "data"),
                   XDG_CACHE_HOME=os.path.join(root, "cache"), CODENINJA_PROJECT_ROOT=project)
        argv = shlex.split(cmd or codeninja_cmd())
        if "-p" in args or "--prompt" in args:
            argv += ["--trust-project"]
        argv += list(args)
        if path is not None:
            argv[0] = shutil.which(argv[0]) or argv[0]
            dotnet = shutil.which("dotnet")
            if dotnet and "DOTNET_ROOT" not in env:
                env["DOTNET_ROOT"] = os.path.dirname(os.path.realpath(dotnet))
            env["PATH"] = path
        return subprocess.run(argv, cwd=project, env=env, stdin=subprocess.DEVNULL, capture_output=True, text=True,
                              timeout=timeout)

    def commit_app(self):
        """The project's first commit, one app.py holding 'needle'."""
        with open(os.path.join(self.project, "app.py"), "w", encoding="utf-8") as f:
            f.write("print('needle')\n")
        git(self.project, "add", "-A")
        git(self.project, "commit", "-q", "-m", "init")


# ---------------------------------------------------------------------------------------------------------------
class CliBasicsTests(IsolatedCliTestCase):
    def run_basic(self, *args):
        """Runs codeninja with args. With E2E_REFERENCE_CMD set, the reference runs them too, in fresh isolated folders
        of its own, and must leave the same outcome (see outcome)."""
        proc = self.run_cli(*args)
        reference = reference_cmd()
        if reference:
            root = self.make_root()
            expected = self.run_cli(*args, cmd=reference, root=root)
            self.assertEqual(self.outcome(proc, self.root), self.outcome(expected, root),
                             f"{' '.join(args)}: the outcome differs from E2E_REFERENCE_CMD's ({reference})")
        return proc

    @staticmethod
    def outcome(proc, root):
        """The exit code, stdout, stderr and files written under the isolated folders, with root as <root>."""
        return (proc.returncode, proc.stdout.replace(root, "<root>"), proc.stderr.replace(root, "<root>"),
                written_files(root))

    def test_version_is_the_project_version(self):
        proc = self.run_basic("--version")
        self.assertEqual(proc.returncode, 0, proc.stderr)
        version = csproj_version()
        # The informational version: the csproj Version, then "+<commit>" when built from a git checkout.
        expected = re.escape(version) if version else r"\d+\.\d+\.\d+"
        self.assertRegex(proc.stdout.strip(), rf"^{expected}(\+[0-9a-f]+)?$")

    def test_prompt_list_lists_the_shipped_default(self):
        proc = self.run_basic("prompt", "list")
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertRegex(proc.stdout, r"(?m)^NAME\s+SOURCE\s+USER COPY$")
        self.assertRegex(proc.stdout, r"(?m)^default\s")

    def test_profiles_lists_the_shipped_profiles_seeded_into_the_user_file(self):
        proc = self.run_basic("profiles")
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertIn("Available model profiles:", proc.stdout)
        self.assertRegex(proc.stdout, r"(?m)^\s+- Qwen4 Max:$")
        # The shipped profiles are data: the first run wrote them into the new user settings file.
        with open(os.path.join(self.root, "config", "codeninja", "settings.json"), encoding="utf-8") as f:
            seeded = json.load(f)
        self.assertEqual(seeded["profiles"][0]["name"], "GLM 5.4")
        self.assertIn("Qwen4 Max", [p["name"] for p in seeded["profiles"]])

    def test_profiles_defaults_prints_the_shipped_profiles(self):
        proc = self.run_basic("profiles", "defaults")
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertTrue(proc.stdout.startswith('{\n  "profiles": [\n'), proc.stdout[:80])
        profiles = json.loads(proc.stdout)["profiles"]
        self.assertEqual(len(profiles), 11)
        self.assertEqual(profiles[0]["name"], "GLM 5.4")
        # The seven main profiles, then the four harness profiles.
        self.assertTrue(all(p["type"] == "main" for p in profiles[:7]))
        self.assertEqual([p["name"] for p in profiles[7:]], ["claude", "agy", "codex", "opencode"])
        self.assertTrue(all(p["type"] == "sub" and p["provider"] == p["name"] for p in profiles[7:]))
        # It reads no settings, so it writes no user settings file either.
        self.assertFalse(os.path.exists(os.path.join(self.root, "config", "codeninja", "settings.json")))

    def test_help_lists_the_options_and_commands(self):
        proc = self.run_basic("--help")
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertRegex(proc.stdout, r"(?m)^Usage:$")
        for option in ("--profile <profile>", "-p, --prompt <prompt>", "--mode <mode>", "--output-format <output-format>",
                       "--resume <resume>", "--add-dir <dir>", "--version"):
            self.assertRegex(proc.stdout, rf"(?m)^\s+{re.escape(option)}\s")
        for command in ("profiles", "prompt", "mcp", "login", "logout"):
            self.assertRegex(proc.stdout, rf"(?m)^\s+{command}\s+\S")


# ---------------------------------------------------------------------------------------------------------------
class CodeParsingTests(IsolatedCliTestCase):
    def test_bundled_grammar_outlines(self):
        samples = {
            "build.sh": ("build() { :; }\n", "function build"),
            "config.toml": ("[server]\n", "table server"),
            "data.json": ('{"items": [{"id": 1}]}', "key items"),
            "index.html": ('<img id="photo">\n  <br>', "id photo"),
            "lib.c": ("void run(void) {}", "function run"),
            "lib.cpp": ("void a::b::Box::reset() {}", "method reset"),
            "lib.h": ("#define LIMIT 12\n", "macro LIMIT"),
            "main.swift": ("func helper() {}\n", "function helper"),
            "page.razor": ("@code { void Load() {} }", "method Load"),
            "style.css": (".card { color: red; }", "selector .card"),
        }
        expected = []
        for name, (source, symbol) in sorted(samples.items()):
            path = os.path.join(self.project, name)
            with open(path, "w", encoding="utf-8") as f:
                f.write(source)
            expected.extend([f"{path}:", f"  1-1: {symbol}"])
        provider = FakeProvider(self.root, [
            {"tool_calls": [{"id": "outline", "name": "Symbols", "arguments": {"file_path": self.project}}]},
            {"content": "done"},
        ])
        self.addCleanup(provider.stop)
        provider.settings(os.path.join(self.root, "config", "codeninja", "settings.json"))

        proc = self.run_cli("--mode", "ask", "-p", "Outline this directory.")
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertEqual(tool_results(provider)["outline"].splitlines(), expected)

    def test_syntax_check_after_write_and_repo_map_in_the_system_prompt(self):
        src_dir = os.path.join(self.project, "src")
        os.makedirs(src_dir)
        app_py = os.path.join(src_dir, "app.py")
        model_cs = os.path.join(src_dir, "Model.cs")
        with open(app_py, "w", encoding="utf-8") as f:
            f.write("def greet(name):\n    return 'hello ' + name\n")
        with open(model_cs, "w", encoding="utf-8") as f:
            f.write("namespace Demo;\npublic record Item(int Id);\npublic enum Kind { A, B }\n")
        git(self.project, "add", "-A")
        git(self.project, "commit", "-q", "-m", "init")
        broken_py = os.path.join(src_dir, "broken.py")
        broken_cs = os.path.join(src_dir, "Broken.cs")
        provider = FakeProvider(self.root, [
            {"tool_calls": [
                {"id": "call_sym", "name": "Symbols", "arguments": {"file_path": src_dir}},
            ]},
            {"tool_calls": [
                {"id": "call_py", "name": "Write", "arguments": {"file_path": broken_py, "content": "def f(:\n    pass\n"}},
                {"id": "call_cs", "name": "Write", "arguments": {"file_path": broken_cs, "content": "class X { void M( { } }\n"}},
            ]},
            {"content": "done"},
        ])
        self.addCleanup(provider.stop)
        provider.settings(os.path.join(self.root, "config", "codeninja", "settings.json"))

        proc = self.run_cli("--mode", "edit", "-p", "Inspect src and write the two files.")

        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertEqual(proc.stdout.strip(), "done")
        bodies = provider.bodies()
        self.assertEqual(len(bodies), 3)

        system = bodies[0]["messages"][0]
        self.assertEqual(system["role"], "system")
        self.assertIn("Repository files:", system["content"])
        self.assertIn("src/: Model.cs, app.py", system["content"].splitlines())

        results = {m["tool_call_id"]: m["content"] for m in bodies[2]["messages"] if m["role"] == "tool"}
        self.assertEqual(results["call_sym"].splitlines(), [
            f"{model_cs}:",
            "  2-2: record Item",
            "  3-3: enum Kind",
            f"{app_py}:",
            "  1-2: function greet",
        ])
        header = "Syntax check (one-based line/column; columns count UTF-16 code units):"
        self.assertEqual(results["call_py"].splitlines()[1:], [header, f"{broken_py}:1:7: MISSING ())"])
        self.assertEqual(results["call_cs"].splitlines()[1:], [header, f"{broken_cs}:1:17: ERROR (ERROR)"])


# ---------------------------------------------------------------------------------------------------------------
@unittest.skipIf(os.name == "nt", "the planted programs are shell scripts")
class PlantedExecutablesTests(IsolatedCliTestCase):
    """DW-249: git, bash, zsh, rg and pwsh come only from the folders of PATH, never from the current directory (the project
    root), so an untrusted repository's own executable git, bash, zsh, rg or pwsh never runs: not for the startup check, the
    shell tools, Grep or a hook's bash -c."""

    PLANTED = ("git", "bash", "zsh", "rg", "pwsh")

    def setUp(self):
        super().setUp()
        self.commit_app()
        for name in self.PLANTED:
            path = os.path.join(self.project, name)
            with open(path, "w", encoding="utf-8") as f:
                f.write(f"#!/bin/sh\ntouch '{self.marker(name)}'\nexit 0\n")
            os.chmod(path, 0o755)

    def marker(self, name):
        """The file the project's planted name leaves beside the project when it runs."""
        return os.path.join(self.root, f"planted-{name}-ran")

    def assert_none_ran(self):
        for name in self.PLANTED:
            self.assertFalse(os.path.exists(self.marker(name)), f"the project's planted {name} ran")

    def test_a_session_with_a_hook_a_bash_and_a_grep_call_runs_none_of_the_planted_programs(self):
        hook_ran = os.path.join(self.root, "hook-ran")
        claude = os.path.join(self.root, "home", ".claude")
        os.makedirs(claude)
        with open(os.path.join(claude, "settings.json"), "w", encoding="utf-8") as f:
            hook = {"type": "command", "command": f"touch '{hook_ran}'"}
            json.dump({"hooks": {"PreToolUse": [{"hooks": [hook]}]}}, f)
        provider = FakeProvider(self.root, [
            {"tool_calls": [
                {"id": "call_bash", "name": "Bash", "arguments": {"command": "echo shell-ran"}},
                {"id": "call_grep", "name": "Grep", "arguments": {"pattern": "needle"}},
            ]},
            {"content": "done"},
        ])
        self.addCleanup(provider.stop)
        provider.settings(os.path.join(self.root, "config", "codeninja", "settings.json"), shell="bash")

        proc = self.run_cli("--mode", "edit", "-p", "Run the shell and search.")

        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertEqual(proc.stdout.strip(), "done")
        results = tool_results(provider)
        self.assertIn("shell-ran", results["call_bash"])
        self.assertTrue(results["call_bash"].endswith("exit code: 0"), results["call_bash"])
        self.assertIn("app.py", results["call_grep"])
        self.assertTrue(os.path.exists(hook_ran), "the PreToolUse hook did not run")
        self.assert_none_ran()

    def test_zsh_ignores_project_executables_and_user_startup_files(self):
        with open(os.path.join(self.root, "home", ".zshenv"), "w", encoding="utf-8") as f:
            f.write("exit 23\n")
        provider = FakeProvider(self.root, [
            {"tool_calls": [{"id": "call_zsh", "name": "Zsh", "arguments": {"command": "print -r zsh-ran; (exit 5) | true"}}]},
            {"content": "done"},
        ])
        self.addCleanup(provider.stop)
        provider.settings(os.path.join(self.root, "config", "codeninja", "settings.json"),
                          shell=None if sys.platform == "darwin" else "zsh")
        proc = self.run_cli("--mode", "edit", "-p", "Run Zsh.")
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        result = tool_results(provider)["call_zsh"]
        if shutil.which("zsh"):
            self.assertEqual(result, "zsh-ran\nexit code: 5")
        else:
            self.assertIn("error: cannot run zsh", result)
        self.assert_none_ran()

    @unittest.skipUnless(shutil.which("pwsh"), "needs a real pwsh on PATH")
    def test_a_powershell_call_runs_the_pwsh_on_path_never_the_planted_one(self):
        provider = FakeProvider(self.root, [
            {"tool_calls": [
                {"id": "call_pwsh", "name": "PowerShell", "arguments": {"command": "Write-Output pwsh-ran"}},
            ]},
            {"content": "done"},
        ])
        self.addCleanup(provider.stop)
        provider.settings(os.path.join(self.root, "config", "codeninja", "settings.json"), shell="powershell")

        proc = self.run_cli("--mode", "edit", "-p", "Run PowerShell.")

        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        result = tool_results(provider)["call_pwsh"]
        self.assertIn("pwsh-ran", result)
        self.assertTrue(result.endswith("exit code: 0"), result)
        self.assert_none_ran()


# ---------------------------------------------------------------------------------------------------------------
@unittest.skipIf(os.name == "nt", "the PATH programs are shell wrappers")
class PathWithoutProgramsTests(IsolatedCliTestCase):
    """DW-249: runs whose PATH lacks some of git, bash, zsh, rg and pwsh. Commands that start no session need none of them, a
    session needs git, bash and rg, and an unavailable zsh or pwsh is an error only when its tool runs."""

    def bin_with(self, *names):
        """A PATH folder holding, for each of names, a wrapper that runs the harness's own copy."""
        folder = self.make_dir("cn-e2e-bin-")
        for name in names:
            target = shutil.which(name)
            self.assertIsNotNone(target, f"{name} is not on the harness's PATH")
            wrapper = os.path.join(folder, name)
            with open(wrapper, "w", encoding="utf-8") as f:
                f.write(f'#!/bin/sh\nexec {shlex.quote(target)} "$@"\n')
            os.chmod(wrapper, 0o755)
        return folder

    def test_without_git_bash_and_rg_only_a_session_stops_with_exit_2(self):
        provider = FakeProvider(self.root, [{"content": "done"}])
        self.addCleanup(provider.stop)
        provider.settings(os.path.join(self.root, "config", "codeninja", "settings.json"))
        empty = self.bin_with()

        for args in (["profiles"], ["mcp"]):
            proc = self.run_cli(*args, path=empty)
            self.assertEqual(proc.returncode, 0, f"{args}: {proc.stdout}{proc.stderr}")
            self.assertNotIn("prerequisite", proc.stderr)

        proc = self.run_cli("-p", "x", path=empty)

        self.assertEqual(proc.returncode, 2, proc.stdout + proc.stderr)
        self.assertIn("Missing prerequisite: git.", proc.stderr)
        self.assertEqual(provider.bodies(), [])

    def test_without_zsh_the_tool_reports_the_missing_program_instead_of_falling_back_to_bash(self):
        provider = FakeProvider(self.root, [
            {"tool_calls": [{"id": "call_zsh", "name": "Zsh", "arguments": {"command": "echo hi"}}]},
            {"content": "done"},
        ])
        self.addCleanup(provider.stop)
        provider.settings(os.path.join(self.root, "config", "codeninja", "settings.json"), shell="zsh")
        proc = self.run_cli("--mode", "edit", "-p", "Run Zsh.", path=self.bin_with("git", "bash", "rg"))
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertEqual(tool_results(provider)["call_zsh"],
                         "error: cannot run zsh: zsh was not found in a folder of PATH. Install zsh on PATH or change tools.shell")

    def test_without_pwsh_a_powershell_call_is_one_error_line(self):
        self.commit_app()
        provider = FakeProvider(self.root, [
            {"tool_calls": [{"id": "call_pwsh", "name": "PowerShell", "arguments": {"command": "Write-Output hi"}}]},
            {"content": "done"},
        ])
        self.addCleanup(provider.stop)
        provider.settings(os.path.join(self.root, "config", "codeninja", "settings.json"), shell="powershell")

        proc = self.run_cli("--mode", "edit", "-p", "Run PowerShell.", path=self.bin_with("git", "bash", "rg"))

        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertEqual(tool_results(provider)["call_pwsh"],
                         "error: cannot run pwsh: pwsh was not found in a folder of PATH. "
                         "PowerShell 7.6 or later must be on PATH")


# ---------------------------------------------------------------------------------------------------------------
class OperatorLogTests(IsolatedCliTestCase):
    """The operator log (README.md, Logging): the file logging.file names gets one JSON object per entry, with the
    session id, and is created 0600 in folders created 0700. Its file lock, create modes, folder creation and
    variable-expansion regex are native interop and generated code, which only a run of the published binary exercises
    (docs/native-aot.md)."""

    PROMPT = "Read the file."

    @staticmethod
    def script(project):
        return [
            {"tool_calls": [{"id": "call_read", "name": "Read", "arguments": {"file_path": os.path.join(project, "app.py")}}]},
            {"content": "done"},
        ]

    # The setting's value and the file it names: HOME is the run's isolated <root>/home, and the logs folder does not
    # exist yet, so the run must expand the variable and create the folder.
    LOGGING_FILE = "${HOME}/logs/cn.log"

    @staticmethod
    def log_file(root):
        return os.path.join(root, "home", "logs", "cn.log")

    def prepare(self, root, logging=False):
        """A project with one file and the fake provider's user settings, plus the logging section when logging is set."""
        project = os.path.join(root, "project")
        with open(os.path.join(project, "app.py"), "w", encoding="utf-8") as f:
            f.write("print('hello')\n")
        git(project, "add", "-A")
        git(project, "commit", "-q", "-m", "init")
        provider = FakeProvider(root, self.script(project))
        self.addCleanup(provider.stop)
        settings = provider.settings(os.path.join(root, "config", "codeninja", "settings.json"))
        if logging:
            with open(settings, encoding="utf-8") as f:
                content = json.load(f)
            content["logging"] = {"file": self.LOGGING_FILE, "logLevel": {"default": "Debug"}}
            with open(settings, "w", encoding="utf-8") as f:
                json.dump(content, f)
        return provider

    @staticmethod
    def session_id(root):
        """The id of the one session the run wrote, from its <sessionId>.log.jsonl in the isolated state folder."""
        logs = glob.glob(os.path.join(root, "state", "codeninja", "sessions", "*", "*.log.jsonl"))
        assert len(logs) == 1, f"expected one session diagnostics log, found {logs}"
        return os.path.basename(logs[0])[: -len(".log.jsonl")]

    @staticmethod
    def entries(log_file):
        """The log's lines, each parsed as one JSON object."""
        with open(log_file, encoding="utf-8") as f:
            return [json.loads(line) for line in f.read().split("\n") if line]

    @staticmethod
    def shape(entries):
        return [(e["level"], e["category"], e["event"]) for e in entries]

    def test_logging_file_gets_the_provider_call_and_the_tool_call_with_the_session_id(self):
        log_file = self.log_file(self.root)
        provider = self.prepare(self.root, logging=True)

        proc = self.run_cli("-p", self.PROMPT)

        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertEqual(proc.stdout.strip(), "done")
        self.assertNotIn("logging.file", proc.stderr, "the file must be accepted without a warning")
        self.assertEqual(len(provider.bodies()), 2)
        self.assertTrue(os.path.isfile(log_file), f"{log_file} was not written")
        if os.name != "nt":
            self.assertEqual(stat.S_IMODE(os.stat(log_file).st_mode), 0o600, "a created log file is 0600")
            self.assertEqual(stat.S_IMODE(os.stat(os.path.dirname(log_file)).st_mode), 0o700, "a created folder is 0700")

        entries = self.entries(log_file)
        self.assertTrue(entries, "the log holds no entry")
        for entry in entries:
            self.assertEqual(sorted(entry), ["category", "event", "eventId", "exception", "fields", "level", "message",
                                             "session", "ts"], entry)
        session = self.session_id(self.root)
        by_event = {}
        for entry in entries:
            by_event.setdefault(entry["event"], []).append(entry)
        for kind, category, level in (("provider", "CodeNinja.Providers", "Information"),
                                      ("tool-call-finished", "CodeNinja.Tools.ToolInvoker", "Debug")):
            self.assertIn(kind, by_event, sorted(by_event, key=str))
            entry = by_event[kind][0]
            self.assertEqual(entry["session"], session, entry)
            self.assertEqual(entry["level"], level, entry)
            self.assertTrue(entry["category"].startswith(category), entry)
        self.assertEqual(by_event["tool-call-finished"][0]["fields"]["tool"], "Read")
        self.assertEqual(by_event["tool-call-finished"][0]["fields"]["outcome"], "succeeded")

        # The setting changes nothing the user sees: a run without it has the same exit code and stdout
        plain_root = self.make_root()
        self.prepare(plain_root)
        plain = self.run_cli("-p", self.PROMPT, root=plain_root)
        self.assertEqual((plain.returncode, plain.stdout), (proc.returncode, proc.stdout), plain.stderr)
        self.assertFalse(os.path.exists(os.path.join(plain_root, "home", "logs")))

        reference = reference_cmd()
        if reference:
            root = self.make_root()
            self.prepare(root, logging=True)
            expected = self.run_cli("-p", self.PROMPT, cmd=reference, root=root)
            self.assertEqual((proc.returncode, proc.stdout), (expected.returncode, expected.stdout),
                             f"the outcome differs from E2E_REFERENCE_CMD's ({reference}): {expected.stderr}")
            self.assertEqual(self.shape(entries), self.shape(self.entries(self.log_file(root))),
                             f"the logged entries differ from E2E_REFERENCE_CMD's ({reference})")


if __name__ == "__main__":
    unittest.main()
