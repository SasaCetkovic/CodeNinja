"""Exercise live and snapshot Verify through the installed CLI, with real commands and loopback inference."""
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import unittest
from unittest import mock

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from test_cli import ISOLATED, IsolatedCliTestCase  # noqa: E402
from test_scenario import FIXTURE, FakeProvider  # noqa: E402


class VerifyCliTestCase(IsolatedCliTestCase):
    def run_verify(self, config, calls):
        # One call per response: the next request cannot join an in-flight build.
        responses = [{"tool_calls": [call]} for call in calls] + [{"content": "done"}]
        provider = FakeProvider(self.root, responses)
        self.addCleanup(provider.stop)
        settings = Path(self.root) / "config" / "codeninja" / "settings.json"
        provider.settings(settings)
        data = json.loads(settings.read_text(encoding="utf-8"))
        data["tools"] = {"verify": config}
        settings.write_text(json.dumps(data), encoding="utf-8")

        proc = self.run_cli("--mode", "edit", "-p", "Verify the project.")
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        bodies = provider.bodies()
        self.assertEqual(len(bodies), len(responses))
        self.assertIn("Verify", [tool["function"]["name"] for tool in bodies[0]["tools"]])
        results = [m for m in bodies[-1]["messages"] if m["role"] == "tool"]
        self.assertEqual([m["tool_call_id"] for m in results], [call["id"] for call in calls])
        return {m["tool_call_id"]: m["content"] for m in results}


class VerifyTests(VerifyCliTestCase):
    def check_textstats(self, mode):
        project = Path(self.project)
        solution = "TextStats.slnx"
        for name in (solution, ".gitignore"):
            shutil.copyfile(Path(FIXTURE) / name, project / name)
        for folder in ("src", "tests"):
            shutil.copytree(Path(FIXTURE) / folder, project / folder, ignore=shutil.ignore_patterns("bin", "obj"))

        # CodeNinja.Tests restores the same SDK and xUnit packages during run-all. Never fetch a missing package.
        (project / "NuGet.Config").write_text(
            "<configuration><packageSources><clear /></packageSources></configuration>", encoding="utf-8")
        packages = os.environ.get("NUGET_PACKAGES") or str(Path.home() / ".nuget" / "packages")

        # Count actual Build calls, including any implicit rebuild by dotnet test, outside the observed sources.
        tests = project / "tests" / "TextStats.Tests"
        (tests / "Directory.Build.targets").write_text("""<Project>
  <Target Name="RecordTestBuild" AfterTargets="Build">
    <WriteLinesToFile File="$(MSBuildProjectDirectory)/obj/verify-builds.txt" Lines="build" Overwrite="false" />
  </Target>
</Project>""", encoding="utf-8")

        match = "FullyQualifiedName=TextStats.Tests.TextStatisticsTests.CharacterCount_NullIsZero"
        missing = "FullyQualifiedName=TextStats.Tests.TextStatisticsTests.NoSuchTest"
        calls = [{"id": "check", "name": "Verify", "arguments": {"action": "test", "filters": [match, missing]}}]
        if mode == "snapshot":
            # A separate response, not a simultaneous request. This solution has two projects,
            # NuGet dependencies and a custom target, but no global.json or packages.lock.json.
            calls.insert(0, {"id": "compile", "name": "Verify", "arguments": {"action": "build"}})
            calls.append({"id": "again", "name": "Verify", "arguments": {"action": "test", "filters": [match]}})
        with mock.patch.dict(os.environ, NUGET_PACKAGES=packages, NuGetAudit="false", DOTNET_CLI_TELEMETRY_OPTOUT="1",
                             DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true"):
            results = self.run_verify({"mode": mode, "solution": solution}, calls)
        if mode == "snapshot":
            self.assertTrue(results["compile"].startswith("passed B1 single"), results["compile"])
            self.assertNotIn("reused", results["compile"])
            self.assertIn("reused B1", results["check"])
            self.assertIn("reused B1", results["again"])
            self.assertRegex(results["again"], r"^passed T3 .+snapshot S")
            self.assertIn(f"{match} · passed · 1 passed, 0 failed, 0 skipped", results["again"])
        result = results["check"]
        self.assertIn(f"{match} · passed · 1 passed, 0 failed, 0 skipped", result)
        self.assertIn(f"{missing} · failed · no tests executed · 0 passed, 0 failed, 0 skipped", result)
        return result

    def test_one_build_and_one_result_for_passing_and_unmatched_filters(self):
        result = self.check_textstats("live")
        self.assertRegex(result, r"^error: failed .*build B\d+ .*live observation L\d+")
        builds = Path(self.project) / "tests" / "TextStats.Tests" / "obj" / "verify-builds.txt"
        self.assertEqual(builds.read_text(encoding="utf-8-sig").splitlines(), ["build"])

    def test_snapshot_reuses_completed_build_for_different_filters_without_checkout_outputs(self):
        result = self.check_textstats("snapshot")
        self.assertRegex(result, r"^error: failed .*build B\d+ .*snapshot S")
        self.assertIn("current", result)
        self.assertEqual([p for p in Path(self.project).rglob("*") if p.name in ("bin", "obj")], [])


class PythonSnapshotTests(VerifyCliTestCase):
    def make_root(self):
        # Unlike the TextStats fixture, this project isn't even a Git repository.
        root = self.make_dir("cn-e2e-python-")
        for name in ISOLATED + ("config/codeninja", "project"):
            (Path(root) / name).mkdir(parents=True, exist_ok=True)
        return root

    def test_test_only_snapshot_writes_junit_outside_checkout(self):
        project = Path(self.project)
        (project / "value.txt").write_text("42", encoding="utf-8")
        (project / "check.py").write_text(f'''import sys
from pathlib import Path

checkout = Path({self.project!r}).resolve()
assert not Path.cwd().is_relative_to(checkout)
assert not Path(sys.argv[1]).resolve().is_relative_to(checkout)
assert int(Path("value.txt").read_text(encoding="utf-8")) == 42
Path(sys.argv[1]).write_text(
    '<testsuite name="values" tests="1" failures="0" errors="0" skipped="0">'
    '<testcase name="answer"/></testsuite>', encoding="utf-8")
''', encoding="utf-8")
        recipe = {
            "inputs": ["check.py", "value.txt"],
            "test": ["python3", "-I", "-B", "-S", "check.py", "{report}"],
        }
        results = self.run_verify({"mode": "snapshot", "recipe": recipe}, [
            {"id": "check", "name": "Verify", "arguments": {"action": "test"}},
        ])
        result = results["check"]
        self.assertRegex(result, r"^passed T\d+")
        self.assertIn("snapshot S", result)
        self.assertNotIn("reused", result)
        self.assertEqual(sorted(p.name for p in project.iterdir()), ["check.py", "value.txt"])

    def test_reuses_build_but_runs_each_test_and_rebuilds_after_same_size_edit(self):
        project = Path(self.project)
        source = project / "src" / "value.txt"
        source.parent.mkdir()
        source.write_text("one", encoding="utf-8")
        (project / "undeclared.txt").touch()
        (source.parent / "ignored.bin").touch()
        # Record actual command executions outside the checkout and mirror, independently of receipts.
        log = Path(self.root) / "calls.txt"
        common = f"""from pathlib import Path
assert not Path.cwd().is_relative_to(Path({self.project!r}).resolve())
assert not Path('undeclared.txt').exists()
assert not Path('src/ignored.bin').exists()
value = Path('src/value.txt').read_text(encoding='utf-8')
artifact = Path('out/value.txt')
stamp = Path('out/value.stamp')
with open({str(log)!r}, 'a', encoding='utf-8') as log:
    print(Path(__file__).stem, value, file=log)
"""
        (project / "build.py").write_text(common + """artifact.parent.mkdir(exist_ok=True)
artifact.write_text(value.upper(), encoding='utf-8')
stamp.write_text(value, encoding='utf-8')
""", encoding="utf-8")
        (project / "check.py").write_text(common + """assert artifact.read_text(encoding='utf-8') == value.upper()
assert stamp.read_text(encoding='utf-8') == value
print('codeninja-tests: passed=1 failed=0 skipped=0')
""", encoding="utf-8")
        recipe = {
            "inputs": ["build.py", "check.py", "src/*.txt"], "outputs": ["out/value.txt", "out/*.stamp"],
            "build": ["python3", "-I", "-S", "-B", "build.py"],
            "test": ["python3", "-I", "-S", "-B", "check.py"], "reuse": True,
        }
        results = self.run_verify({"mode": "snapshot", "recipe": recipe}, [
            {"id": "cold", "name": "Verify", "arguments": {"action": "build"}},
            {"id": "first", "name": "Verify", "arguments": {"action": "test"}},
            {"id": "again", "name": "Verify", "arguments": {"action": "test"}},
            {"id": "edit", "name": "Edit", "arguments": {"file_path": str(source), "old_string": "one", "new_string": "two"}},
            {"id": "changed", "name": "Verify", "arguments": {"action": "test"}},
        ])
        snapshots = {}
        for key in ("cold", "first", "again", "changed"):
            result = results[key]
            self.assertRegex(result, r"^passed B\d+" if key == "cold" else r"^passed T\d+")
            self.assertIn("current", result)
            self.assertEqual("reused" in result, key in ("first", "again"), result)
            match = re.search(r"snapshot (S\w+)", result)
            self.assertIsNotNone(match, result)
            snapshots[key] = match.group(1)
        self.assertEqual(snapshots["cold"], snapshots["first"])
        self.assertEqual(snapshots["cold"], snapshots["again"])
        self.assertNotEqual(snapshots["cold"], snapshots["changed"])
        self.assertEqual(log.read_text(encoding="utf-8").splitlines(),
                         ["build one", "check one", "check one", "build two", "check two"])
        self.assertEqual(source.read_text(encoding="utf-8"), "two")
        self.assertFalse((project / "out").exists())

    @unittest.skipUnless(os.name == "posix", "needs POSIX executable Python scripts")
    def test_default_recipe_reuses_inferred_output_across_filtered_tests(self):
        if shutil.which("python3") is None:
            self.skipTest("needs python3 on PATH for script shebangs")
        project = Path(self.project)
        source = project / "value.txt"
        source.write_text("one", encoding="utf-8")
        ignored = project / "notes" / "local.txt"
        ignored.parent.mkdir()
        ignored.write_text("ignored", encoding="utf-8")
        (ignored.parent / "included.md").write_text("include me", encoding="utf-8")
        (project / ".env").write_text("FAKE_SECRET=not-a-real-secret\n", encoding="utf-8")
        (project / ".codex").mkdir()
        (project / ".codex" / "state.json").write_text("{}", encoding="utf-8")

        log = Path(self.root) / "observed.jsonl"
        common = f"""#!/usr/bin/env python3
import json
from pathlib import Path
import sys

mirror = Path.cwd().resolve()
assert not mirror.is_relative_to(Path({self.project!r}).resolve())
assert Path(__file__).resolve().is_relative_to(mirror)
for omitted in ('notes/local.txt', '.env', '.codex'):
    assert not Path(omitted).exists(), omitted
assert Path('notes/included.md').read_text(encoding='utf-8') == 'include me'
value = Path('value.txt').read_text(encoding='utf-8')
artifact = Path('generated/compiled.dat')
args = sys.argv[1:]

def record(phase):
    with open({str(log)!r}, 'a', encoding='utf-8') as log:
        print(json.dumps([phase, value, args]), file=log)
"""
        build = project / "tools" / "build"
        build.parent.mkdir()
        build.write_text(common + """
assert not args
artifact.parent.mkdir()
artifact.write_text(value.upper(), encoding='utf-8')
record('build')
""", encoding="utf-8")
        build.chmod(0o755)
        check = project / "check"
        check.write_text(common + """
checks = {
    'upper': lambda: artifact.read_text(encoding='utf-8') == value.upper(),
    'size': lambda: artifact.stat().st_size == len(value.encode('utf-8')),
}
if args:
    assert len(args) == 2 and args[0] == '--select', args
    selected = args[1:]
else:
    selected = list(checks)
assert all(checks[name]() for name in selected)
record('test')
print(f'codeninja-tests: passed={len(selected)} failed=0 skipped=0')
""", encoding="utf-8")
        check.chmod(0o755)
        recipe = {
            "build": ["tools/build"], "test": ["./check"],
            "exclude": ["notes/**/*.txt"], "filterArgs": ["--select", "{filter}"],
        }
        results = self.run_verify({"mode": "snapshot", "recipe": recipe}, [
            {"id": "cold", "name": "Verify", "arguments": {"action": "build"}},
            {"id": "upper", "name": "Verify", "arguments": {"action": "test", "filters": ["upper"]}},
            {"id": "edit-ignored", "name": "Edit", "arguments": {
                "file_path": str(ignored), "old_string": "ignored", "new_string": "excluded"}},
            {"id": "size", "name": "Verify", "arguments": {"action": "test", "filters": ["size"]}},
            {"id": "all", "name": "Verify", "arguments": {"action": "test"}},
            {"id": "edit-source", "name": "Edit", "arguments": {
                "file_path": str(source), "old_string": "one", "new_string": "two"}},
            {"id": "changed", "name": "Verify", "arguments": {"action": "test", "filters": ["upper"]}},
        ])
        cold = re.match(r"^passed (B\d+) single · snapshot (S\w+) · current", results["cold"])
        self.assertIsNotNone(cold, results["cold"])
        build_id, snapshot_id = cold.groups()
        for key, selected, count in (("upper", "upper", 1), ("size", "size", 1), ("all", "all", 2)):
            result = results[key]
            self.assertRegex(result, r"^passed T\d+")
            self.assertIn(f"snapshot {snapshot_id} · current · reused {build_id}", result)
            self.assertIn(f"{selected} · passed · {count} passed, 0 failed, 0 skipped", result)
        self.assertRegex(results["changed"], r"^passed T\d+ .+snapshot S\w+ · current")
        self.assertNotIn(f"snapshot {snapshot_id} ·", results["changed"])
        self.assertNotIn("reused", results["changed"])
        self.assertEqual([json.loads(line) for line in log.read_text(encoding="utf-8").splitlines()], [
            ["build", "one", []], ["test", "one", ["--select", "upper"]],
            ["test", "one", ["--select", "size"]], ["test", "one", []],
            ["build", "two", []], ["test", "two", ["--select", "upper"]],
        ])
        self.assertEqual(ignored.read_text(encoding="utf-8"), "excluded")
        self.assertEqual(source.read_text(encoding="utf-8"), "two")
        self.assertFalse((project / "generated").exists())

    @unittest.skipUnless(os.name == "posix", "needs the POSIX .venv/bin/python layout")
    def test_development_recipe_uses_live_venv_but_runs_mirrored_script(self):
        if importlib.util.find_spec("venv") is None:
            self.skipTest("requires Python's venv module")
        project = Path(self.project)
        # Use the normal POSIX symlink layout to check that Verify preserves the venv launch path.
        proc = subprocess.run([sys.executable, "-I", "-m", "venv", "--without-pip", "--symlinks", ".venv"],
                              cwd=project, check=False, capture_output=True, text=True, timeout=30)
        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        (project / "check.py").write_text(f'''from pathlib import Path
import os
import shutil
import sys

checkout = Path({self.project!r}).resolve()
assert Path(os.environ['VIRTUAL_ENV']).resolve() == checkout / '.venv'
assert Path(shutil.which('python')).parent.resolve() == checkout / '.venv/bin'
mirror = Path.cwd().resolve()
assert not mirror.is_relative_to(checkout)
assert Path(__file__).resolve().is_relative_to(mirror)
assert not Path('.venv').exists()
assert Path(sys.prefix).resolve() == checkout / '.venv', sys.prefix
assert sys.prefix != sys.base_prefix
print('codeninja-tests: passed=1 failed=0 skipped=0')
''', encoding="utf-8")
        recipe = {"test": [".venv/bin/python", "-I", "-B", "check.py"]}
        results = self.run_verify({"mode": "snapshot", "recipe": recipe}, [
            {"id": "check", "name": "Verify", "arguments": {"action": "test"}},
        ])
        result = results["check"]
        self.assertRegex(result, r"^passed T\d+ · snapshot S\w+ · current · test-only recipe")
        self.assertIn("all · passed · 1 passed, 0 failed, 0 skipped", result)
