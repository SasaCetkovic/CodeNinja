"""Exercise live Verify through the installed CLI, with real .NET tests and loopback inference."""
import json
import os
from pathlib import Path
import shutil
import sys
from unittest import mock

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from test_cli import IsolatedCliTestCase  # noqa: E402
from test_scenario import FIXTURE, FakeProvider  # noqa: E402


class VerifyTests(IsolatedCliTestCase):
    def test_one_build_and_one_result_for_passing_and_unmatched_filters(self):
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
        provider = FakeProvider(self.root, [
            {"tool_calls": [{"id": "check", "name": "Verify", "arguments": {"action": "test", "filters": [match, missing]}}]},
            {"content": "done"},
        ])
        self.addCleanup(provider.stop)
        settings = Path(self.root) / "config" / "codeninja" / "settings.json"
        provider.settings(settings)
        config = json.loads(settings.read_text(encoding="utf-8"))
        config["tools"] = {"verify": {"mode": "live", "solution": solution}}
        settings.write_text(json.dumps(config), encoding="utf-8")

        with mock.patch.dict(os.environ, NUGET_PACKAGES=packages, NuGetAudit="false", DOTNET_CLI_TELEMETRY_OPTOUT="1",
                             DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true"):
            proc = self.run_cli("--mode", "edit", "-p", "Verify both test filters.")

        self.assertEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        bodies = provider.bodies()
        self.assertEqual(len(bodies), 2)
        self.assertIn("Verify", [tool["function"]["name"] for tool in bodies[0]["tools"]])
        results = [m for m in bodies[1]["messages"] if m["role"] == "tool"]
        self.assertEqual([m["tool_call_id"] for m in results], ["check"])
        result = results[0]["content"]
        self.assertRegex(result, r"^error: failed .*build B\d+ .*live observation L\d+")
        self.assertIn(f"{match} · passed · 1 passed, 0 failed, 0 skipped", result)
        self.assertIn(f"{missing} · failed · no tests executed · 0 passed, 0 failed, 0 skipped", result)
        self.assertEqual((tests / "obj" / "verify-builds.txt").read_text(encoding="utf-8-sig").splitlines(), ["build"])
