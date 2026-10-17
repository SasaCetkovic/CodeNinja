"""Offline tests that run codeninja directly, in an isolated HOME, XDG folders and CODENINJA_PROJECT_ROOT: the CLI
basics, and code parsing (the syntax check after a Write and the repo map in the system prompt) against
fake_provider.py. tests/run-all.sh runs them against the installed tool and, with --aot, against the Native AOT binary
(docs/native-aot.md).

Run: CODENINJA_CMD=/path/to/codeninja python3 -m unittest discover -s tests/e2e/harness -p test_cli.py -v
Set E2E_SKIP_CODENINJA=1 to skip (rather than fail) these tests.
"""
import os
import re
import shlex
import subprocess
import sys
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from test_scenario import FakeProvider, TempDirTestCase, codeninja_cmd, hermetic_env, require_codeninja  # noqa: E402

# Absent inside the e2e image, which carries only the fixture and the harness.
CSPROJ = os.path.normpath(os.path.join(HERE, "..", "..", "..", "src", "CodeNinja", "CodeNinja.csproj"))


def git(cwd, *args):
    """git without the developer's global or system config (no signing, hooks or templates of theirs), with the
    identity and flags scenario.py uses."""
    env = dict(os.environ, GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1")
    subprocess.run(["git", "-c", "user.name=CodeNinja E2E", "-c", "user.email=e2e@codeninja.invalid",
                    "-c", "commit.gpgsign=false", "-c", "init.defaultBranch=main"] + list(args),
                   cwd=cwd, env=env, check=True, stdout=subprocess.DEVNULL)


def csproj_version():
    if not os.path.exists(CSPROJ):
        return None
    with open(CSPROJ, encoding="utf-8") as f:
        match = re.search(r"<Version>([^<]+)</Version>", f.read())
    return match.group(1) if match else None


class IsolatedCliTestCase(TempDirTestCase):
    def setUp(self):
        require_codeninja()
        self.root = self.make_dir("cn-e2e-cli-")
        for name in ("home", "config/codeninja", "state", "data", "cache", "project"):
            os.makedirs(os.path.join(self.root, name))
        self.project = os.path.join(self.root, "project")
        git(self.project, "init", "-q")

    def run_cli(self, *args, timeout=120):
        env = hermetic_env()
        env.update(HOME=os.path.join(self.root, "home"), XDG_CONFIG_HOME=os.path.join(self.root, "config"),
                   XDG_STATE_HOME=os.path.join(self.root, "state"), XDG_DATA_HOME=os.path.join(self.root, "data"),
                   XDG_CACHE_HOME=os.path.join(self.root, "cache"), CODENINJA_PROJECT_ROOT=self.project)
        return subprocess.run(shlex.split(codeninja_cmd()) + list(args), cwd=self.project, env=env,
                              stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=timeout)


# ---------------------------------------------------------------------------------------------------------------
class CliBasicsTests(IsolatedCliTestCase):
    def test_version_is_the_project_version(self):
        proc = self.run_cli("--version")
        self.assertEqual(proc.returncode, 0, proc.stderr)
        version = csproj_version()
        # The informational version: the csproj Version, then "+<commit>" when built from a git checkout.
        expected = re.escape(version) if version else r"\d+\.\d+\.\d+"
        self.assertRegex(proc.stdout.strip(), rf"^{expected}(\+[0-9a-f]+)?$")

    def test_prompt_list_lists_the_shipped_default(self):
        proc = self.run_cli("prompt", "list")
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertRegex(proc.stdout, r"(?m)^NAME\s+SOURCE\s+USER COPY$")
        self.assertRegex(proc.stdout, r"(?m)^default\s")

    def test_profiles_lists_the_built_in_profiles(self):
        proc = self.run_cli("profiles")
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertIn("Available model profiles:", proc.stdout)
        self.assertRegex(proc.stdout, r"(?m)^\s+- fireworks/deepseek-v4\.1-flash:$")


# ---------------------------------------------------------------------------------------------------------------
class CodeParsingTests(IsolatedCliTestCase):
    def test_syntax_check_after_write_and_repo_map_in_the_system_prompt(self):
        os.makedirs(os.path.join(self.project, "src"))
        with open(os.path.join(self.project, "src", "app.py"), "w", encoding="utf-8") as f:
            f.write("def greet(name):\n    return 'hello ' + name\n")
        git(self.project, "add", "-A")
        git(self.project, "commit", "-q", "-m", "init")
        broken_py = os.path.join(self.project, "src", "broken.py")
        broken_cs = os.path.join(self.project, "src", "Broken.cs")
        provider = FakeProvider(self.root, [
            {"tool_calls": [
                {"id": "call_py", "name": "Write", "arguments": {"file_path": broken_py, "content": "def f(:\n    pass\n"}},
                {"id": "call_cs", "name": "Write", "arguments": {"file_path": broken_cs, "content": "class X { void M( { } }\n"}},
            ]},
            {"content": "done"},
        ])
        self.addCleanup(provider.stop)
        provider.settings(os.path.join(self.root, "config", "codeninja", "settings.json"))

        proc = self.run_cli("--mode", "edit", "-p", "Write the two files.")

        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertEqual(proc.stdout.strip(), "done")
        bodies = provider.bodies()
        self.assertEqual(len(bodies), 2)

        system = bodies[0]["messages"][0]
        self.assertEqual(system["role"], "system")
        self.assertIn("Repository map (one-based line:column):", system["content"])
        self.assertIn("src/app.py:1:5: function greet", system["content"].splitlines())

        results = {m["tool_call_id"]: m["content"] for m in bodies[1]["messages"] if m["role"] == "tool"}
        header = "Syntax check (one-based line/column; columns count UTF-16 code units):"
        self.assertEqual(results["call_py"].splitlines()[1:], [header, f"{broken_py}:1:7: MISSING ())"])
        self.assertEqual(results["call_cs"].splitlines()[1:], [header, f"{broken_cs}:1:17: ERROR (ERROR)"])


if __name__ == "__main__":
    unittest.main()
