"""One-variable settings, trust boundary, request guards and loopback integration."""
from contextlib import redirect_stderr, redirect_stdout
from copy import deepcopy
import io
import json
from pathlib import Path
import shutil
import tempfile
import unittest
from unittest import mock

import checks
import experiments
import report
import run


class ExperimentTests(unittest.TestCase):
    def test_pairs_mirror_shipped_profile_controls_and_change_exactly_one_setting(self):
        path = run.HERE.parents[1] / "src/CodeNinja/Config/DefaultProfiles.json"
        profiles = {p["name"]: p for p in run.read_json(path)["profiles"]}
        for name in experiments.NAMES:
            with self.subTest(name=name):
                pair = experiments.pair(name)
                profile = profiles["Kimi K3.1 Pro" if name.startswith("kimi-") else "GLM 5.4"]
                self.assertEqual(profile["model"], pair["model"])
                self.assertEqual(profile["effort"].split("|")[0], pair["effort"])
                self.assertEqual({k: profile[k] for k in pair["profile"]}, pair["profile"])
                left, right = [run.settings(pair, side, "offline") for side in report.VARIANTS]
                if name == "harness":
                    self.assertEqual("standard", left["harness"]["preset"])
                    left["harness"]["preset"] = "lean"
                elif name in ("meter", "archive"):
                    setting = "modelMeter" if name == "meter" else "archive"
                    self.assertFalse(left["context"][setting])
                    left["context"][setting] = True
                else:
                    self.assertEqual(profile["promptVariant"], left["profiles"][0]["promptVariant"])
                    self.assertEqual(name.split("-")[1], left["harness"]["preset"])
                    left["profiles"][0]["promptVariant"] = "descriptive"
                self.assertEqual(left, right)

    def test_experiments_cannot_grant_trust_to_live_or_custom_pairs(self):
        with mock.patch.object(run, "binary_revision") as binary:
            for args in (["live", "--isolated", "--proxy-port", "9", "--pair", "any.json"],
                         ["offline", "--pair", "any.json"]):
                with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as exc:
                    run.main([*args, "--experiment", "harness", "--out", "unused"])
                self.assertEqual(2, exc.exception.code)
            binary.assert_not_called()
        for pair, proxy in ((experiments.pair("harness"), 9), (run.load_pair(run.HERE / "pair.json"), None)):
            with self.assertRaises(ValueError):
                run.trial("unused", "unused", {}, pair, "baseline", 1, 1, proxy, "harness")

    def test_offline_refuses_a_temp_directory_inside_a_checkout(self):
        with tempfile.TemporaryDirectory() as temp, mock.patch.object(run, "run") as execute:
            root = Path(temp)
            (root / ".git").mkdir()
            scratch = root / "tmp"
            scratch.mkdir()
            with (mock.patch.object(tempfile, "gettempdir", return_value=str(scratch)),
                  redirect_stderr(io.StringIO()) as error, self.assertRaises(SystemExit) as exc):
                run.main(["offline", "--out", str(root / "out")])
            self.assertEqual(2, exc.exception.code)
            self.assertIn("outside a Git checkout", error.getvalue())
            execute.assert_not_called()

    def test_trust_checks_copy_again_before_every_turn_and_limits_script(self):
        with tempfile.TemporaryDirectory() as temp:
            repo = Path(temp) / "repo"
            shutil.copytree(checks.FIXTURE, repo)
            experiments.review_fixture(repo)
            work = mock.Mock(repo=repo, trusted_fixture=True, ledger=False)
            for path in (repo.parent / ".git", repo / ".mcp.json", repo / "schema.sql"):
                path.write_bytes(b"not reviewed")
                with self.assertRaisesRegex(ValueError, "unreviewed fixture"), mock.patch("subprocess.Popen") as popen:
                    run.turn(work, "unused", "ask", "resume", 1)
                popen.assert_not_called()
                path.unlink()
            for tool, path in (("Read", repo.parent / "other.sql"), ("Write", repo / "program.py"),
                               ("Bash", repo / "schema.sql")):
                call = {"name": tool, "arguments": {"file_path": str(path)}}
                with self.assertRaises(ValueError):
                    experiments.review_script([{"tool_calls": [call]}], repo)
            with self.assertRaises(ValueError):
                experiments.review_script([{"chunks": []}], repo)

    def test_controls_bind_map_mode_protocol_options_schemas_and_results_not_prompt(self):
        repo = Path("/fixture")
        names = sorted(experiments.LEAN)
        row = dict(experiment="glm-lean", promptVariant="glm", harnessPreset="lean", modelMeter=False)
        body = {"tools": [{"function": {"name": n}} for n in names], "temperature": 1,
                "messages": [{"role": "system", "content": experiments.MARKERS["glm"] +
                              f"\n\nThe project root is `{repo}`\n\nRepository files:\nfoo"},
                             {"role": "user", "content": "mode: ask"},
                             {"role": "assistant", "tool_calls": [{"id": "one"}]},
                             {"role": "tool", "tool_call_id": "one", "content": "result"}]}
        control = experiments.evidence(row, [body], repo)["controlHash"]
        with self.assertRaisesRegex(ValueError, "unexpected prompt"):
            experiments.evidence(dict(row, promptVariant="descriptive"), [body], repo)
        for field in ("system", "user", "tool", "tools", "temperature"):
            changed = deepcopy(body)
            if field == "temperature":
                changed[field] = 0
            elif field == "tools":
                changed[field].reverse()
            else:
                next(m for m in changed["messages"] if m["role"] == field)["content"] += " changed"
            self.assertNotEqual(control, experiments.evidence(row, [changed], repo)["controlHash"])
        with self.assertRaisesRegex(ValueError, "prefix"):
            experiments.evidence(row, [body, body], repo)

    def test_harness_controls_keep_the_prompt_mode_and_project_instructions(self):
        repo = Path("/fixture")
        row = dict(experiment="harness", promptVariant="descriptive", harnessPreset="lean", modelMeter=False)
        prompt = experiments.MARKERS["descriptive"] + f"\n\nThe project root is `{repo}`. Use an absolute `file_path`; rules."
        body = {"tools": [{"function": {"name": n}} for n in sorted(experiments.LEAN)],
                "messages": [{"role": "system", "content": prompt + "\n\nInstructions.\n\nRepository files:\nfoo"},
                             {"role": "user", "content": '<cn-context kind="mode">ask: read-only.</cn-context>\nInspect'},
                             {"role": "assistant", "tool_calls": [{"id": "one"}]},
                             {"role": "tool", "tool_call_id": "one", "content": "result"}]}
        control = experiments.evidence(row, [body], repo, "Inspect")["controlHash"]
        for i, original in ((0, "A reply"), (0, "Instructions"), (1, "ask")):
            changed = deepcopy(body)
            message = changed["messages"][i]
            message["content"] = message["content"].replace(original, "edit" if i else "New " + original)
            self.assertNotEqual(control, experiments.evidence(row, [changed], repo, "Inspect")["controlHash"])

        standard = deepcopy(body)
        standard["tools"] += [{"function": {"name": n}} for n in ("Agent", "Delete", "ChatRead", "ChatPost")]
        standard_row = dict(row, harnessPreset="standard")
        mode = '<cn-context kind="mode">ask: read-only, extra tools.</cn-context>\n'
        workflow = experiments.ROOT_REVIEW_WORKFLOW
        standard["messages"][1]["content"] = mode + workflow + "Inspect"
        self.assertEqual(control, experiments.evidence(standard_row, [standard], repo, "Inspect")["controlHash"])
        self.assertEqual(mode + workflow + "Inspect", standard["messages"][1]["content"])
        for tail in ("Inspect", workflow.replace("checks", "unrelated") + "Inspect", "Inspect" + workflow,
                     workflow + "Changed task", workflow * 2 + "Inspect"):
            changed = deepcopy(standard)
            changed["messages"][1]["content"] = mode + tail
            with self.assertRaisesRegex(ValueError, "unexpected first task or review workflow"):
                experiments.evidence(standard_row, [changed], repo, "Inspect")
        later = {**standard, "messages": standard["messages"] + [{"role": "user", "content": "Inspect again"}]}
        changed = deepcopy(later)
        changed["messages"][-1]["content"] = workflow + "Inspect again"
        self.assertNotEqual(experiments.evidence(standard_row, [standard, later], repo, "Inspect")["controlHash"],
                            experiments.evidence(standard_row, [standard, changed], repo, "Inspect")["controlHash"])

    def test_meter_requires_one_numeric_block_after_a_complete_batch(self):
        calls = [{"id": name} for name in ("one", "two", "three")]
        batch = [{"role": "assistant", "tool_calls": calls}]
        batch += [{"role": "tool", "tool_call_id": c["id"], "content": "result"} for c in calls]
        meter = {"role": "user", "content": '<runtime-usage round="1" last_input_tokens="100" window_tokens="1000000" '
                                            'cache_read_pct="0" estimated_api_usd="?"/>'}
        self.assertEqual(1, experiments.check_meter(batch + [meter], True))
        self.assertEqual(0, experiments.check_meter(batch, False))
        for history in (batch, batch + [meter, meter], [meter] + batch, batch[:-1] + [meter],
                        batch[:2] + [meter] + batch[2:] + [meter],
                        batch + [dict(meter, content=meter["content"] + " extra text")],
                        batch + [dict(meter, content=meter["content"].replace('"100"', '"' + '1' * 256 + '"'))]):
            with self.assertRaises(ValueError):
                experiments.check_meter(history, True)
        with self.assertRaises(ValueError):
            experiments.check_meter(batch + [meter], False)

    def test_offline_cli_verifies_all_pairs_and_replays_only_reduced_evidence(self):
        with tempfile.TemporaryDirectory() as temp:
            for name in experiments.NAMES:
                if name == "archive":  # dedicated ledger task and process test
                    continue
                with self.subTest(name=name):
                    if run.os.name == "nt" and name != "meter":
                        with redirect_stderr(io.StringIO()) as error, self.assertRaises(SystemExit) as exc:
                            run.main(["offline", "--experiment", name, "--out", str(Path(temp) / name)])
                        self.assertEqual(2, exc.exception.code)
                        self.assertIn(run.TRUSTED_POSIX_ONLY, error.getvalue())
                        self.skipTest(run.TRUSTED_POSIX_ONLY)
                    out = Path(temp) / name
                    args = ["offline", "--experiment", name, "--task", "navigation", "--out", str(out)]
                    with redirect_stdout(io.StringIO()) as stdout:
                        code = run.main(args)
                    path = out / "results.json"
                    rows = run.read_json(path)["trials"]
                    self.assertEqual(0, code, [r["reason"] for r in rows])
                    self.assertNotIn("Find the index", json.dumps(rows))
                    self.assertNotIn(str(out), json.dumps(rows))
                    self.assertIn("not evaluated", stdout.getvalue())
                    with redirect_stdout(io.StringIO()) as replay:
                        self.assertEqual(0, run.main(["compare", str(path)]))
                    self.assertEqual(stdout.getvalue(), replay.getvalue())
                    left, right = rows
                    self.assertEqual(left["controlHash"], right["controlHash"])
                    self.assertFalse(report.compare([left, dict(right, controlHash="changed")])[1])
                    with self.assertRaisesRegex(ValueError, "wrong experiment settings"):
                        report.compare([left, dict(right, configurationHash="changed")])
                    with self.assertRaisesRegex(ValueError, "wrong experiment settings"):
                        report.compare([dict(row, startup="other") for row in rows])
                    self.assertEqual([1, 1], [r["prefixReuses"] for r in rows])
                    self.assertEqual([2, 2], [r["usage"]["total"]["requests"] for r in rows])
                    if name == "meter":
                        self.assertEqual([0, 1], [r["meterAppearances"] for r in rows])
                        self.assertGreater(right["requestBytes"], left["requestBytes"])
                        self.assertEqual(["restricted"] * 2, [r["startup"] for r in rows])
                    else:
                        self.assertEqual(["trusted-fixture"] * 2, [r["startup"] for r in rows])
                        if name == "harness":
                            self.assertGreater(left["toolCount"], right["toolCount"])
                            self.assertEqual(5, right["toolCount"])
                            self.assertIn("| candidate | descriptive | lean | off |", stdout.getvalue())
