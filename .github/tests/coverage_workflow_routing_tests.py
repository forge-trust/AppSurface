#!/usr/bin/env python3
"""Exercise solution coverage routing and the final workflow verdict."""

import json
import os
import subprocess
import tempfile
import unittest
from pathlib import Path

from workflow_test_support import workflow_step_script


WORKFLOW = Path(__file__).resolve().parents[1] / "workflows" / "build.yml"
PR_BASE = "a" * 40
DIRECT_BASE = "b" * 40
ROUTE_MISMATCH = "The v3 fan-in decision does not match the coverage plan for this checkout."
FIXTURE_COLLECTION_NAME = "fixture collection"

DOTNET_STUB = """#!/usr/bin/env python3
import json
import os
import sys
from pathlib import Path

args = sys.argv[1:]
if args[0] in ("restore", "build"):
    sys.exit(0)
with Path(os.environ["FIXTURE_COVERAGE_CALLS"]).open("a") as calls:
    calls.write(json.dumps(args[1:]) + "\\n")
if args[args.index("--operation") + 1] == "plan":
    output = Path(args[args.index("--output") + 1])
    output.mkdir()
    (output / "selection.json").write_text(os.environ["FIXTURE_COVERAGE_SELECTION"])
"""


class CoverageWorkflowRoutingTests(unittest.TestCase):
    def setUp(self) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        self.initialize_native_input = workflow_step_script(workflow, "Resolve native coverage input directory")
        self.script = workflow_step_script(workflow, "Run solution coverage and gate")

    def run_gate(self, event: str, published: str, selection: dict) -> tuple[subprocess.CompletedProcess[str], list[list[str]]]:
        with tempfile.TemporaryDirectory(prefix="coverage routing ") as temporary:
            root = Path(temporary).resolve()
            dotnet = root / "dotnet"
            dotnet.write_text(DOTNET_STUB, encoding="utf-8")
            dotnet.chmod(0o700)
            calls = root / "validator-calls.jsonl"
            github_env = root / "github-env"
            env = dict(
                os.environ,
                PATH=f"{root}{os.pathsep}{os.environ['PATH']}",
                RUNNER_TEMP=str(root),
                GITHUB_WORKSPACE=str(root),
                GITHUB_EVENT_PATH=str(root / "event.json"),
                GITHUB_EVENT_NAME=event,
                GITHUB_SHA="c" * 40,
                GITHUB_RUN_ID="12345",
                GITHUB_RUN_ATTEMPT="2",
                GITHUB_ENV=str(github_env),
                COVERAGE_COLLECTION_DIRECTORY_NAME=FIXTURE_COLLECTION_NAME,
                COVERAGE_USE_V3_FANIN=published,
                COVERAGE_DIFF_BASE=DIRECT_BASE if event == "pull_request" else "",
                COVERAGE_V3_DIFF_BASE=PR_BASE if event == "pull_request" else "",
                COVERAGE_CLI_PATH=str(root / "appsurface"),
                FIXTURE_COVERAGE_CALLS=str(calls),
                FIXTURE_COVERAGE_SELECTION=json.dumps(selection),
            )
            subprocess.run(
                ["bash", "-c", self.initialize_native_input], cwd=root, env=env, check=True, timeout=30,
            )
            env.update(line.split("=", 1) for line in github_env.read_text(encoding="utf-8").splitlines())
            result = subprocess.run(
                ["bash", "-c", self.script], cwd=root, env=env, text=True, capture_output=True, timeout=30,
            )
            return result, [json.loads(line) for line in calls.read_text(encoding="utf-8").splitlines()]

    def test_gate_uses_the_published_route_and_verifies_the_result(self) -> None:
        cases = (
            ("PR fan-in", "pull_request", True, True, "true", PR_BASE),
            ("direct PR", "pull_request", True, False, "false", DIRECT_BASE),
            ("push with native matrix", "push", True, True, "false", None),
            ("manual with native matrix", "workflow_dispatch", True, True, "false", None),
            ("unselected PR", "pull_request", False, False, "false", None),
        )
        for name, event, coverage_required, native_required, published, expected_base in cases:
            with self.subTest(route=name):
                result, calls = self.run_gate(event, published, {
                    "requiresCoverage": coverage_required, "requiresNativeCoverage": native_required,
                })
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual([args[:2] for args in calls], [
                    ["--operation", "collect"], ["--operation", "plan"],
                    ["--operation", "run"], ["--operation", "verify"],
                ])
                args = calls[2]
                options = dict(zip(args[::2], args[1::2]))
                self.assertEqual(len(args), 2 * len(options))
                self.assertEqual(options.get("--diff-base"), expected_base)
                self.assertEqual(options.get("--native-coverage-contract-version"), "3" if published == "true" else None)
                root = Path(options["--repository"])
                native_directory = str(root / "coverage-native-inputs") if published == "true" else None
                self.assertEqual(options.get("--native-coverage-directory"), native_directory)
                self.assertEqual("--coverage-cli" in options, coverage_required)
                collection_directory = str(root / FIXTURE_COLLECTION_NAME) if coverage_required else None
                self.assertEqual(options.get("--coverage-collection"), collection_directory)

    def test_gate_refuses_a_published_route_that_disagrees_with_the_replan(self) -> None:
        for event, native_required, published in (
            ("pull_request", True, "false"),
            ("pull_request", False, "true"),
            ("push", True, "true"),
            ("pull_request", True, ""),
        ):
            with self.subTest(event=event, native_required=native_required, published=published):
                result, calls = self.run_gate(event, published, {
                    "requiresCoverage": True, "requiresNativeCoverage": native_required,
                })
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(ROUTE_MISMATCH, result.stderr)
                self.assertEqual([args[:2] for args in calls], [
                    ["--operation", "collect"], ["--operation", "plan"],
                ])

    def test_gate_requires_a_boolean_replan_decision(self) -> None:
        result, calls = self.run_gate("pull_request", "false", {
            "requiresCoverage": True, "requiresNativeCoverage": "false",
        })
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual([args[:2] for args in calls], [
            ["--operation", "collect"], ["--operation", "plan"],
        ])


class CoverageGateVerdictTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        cls.script = workflow_step_script(workflow, "Verify coverage gate dependencies")

    def run_verdict(self, **overrides: str) -> subprocess.CompletedProcess[str]:
        env = dict(
            os.environ,
            COVERAGE_PLAN_RESULT="success",
            PACKED_DURABLE_CONSUMERS_RESULT="success",
            COVERAGE_COLLECTION_RESULT="success",
            COVERAGE_NATIVE_REQUIRED="true",
            COVERAGE_NATIVE_RESULT="success",
            COVERAGE_BUILD_RESULT="success",
        )
        env.update(overrides)
        return subprocess.run(["bash", "-c", self.script], env=env, text=True, capture_output=True, timeout=30)

    def assert_blocked_by(self, result: subprocess.CompletedProcess[str], job: str, status: str) -> None:
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertEqual(result.stdout, "")
        self.assertIn(f"Coverage evidence gate blocked by {job} ({status or 'missing result'}).", result.stderr)

    def test_passes_with_the_expected_native_results(self) -> None:
        for required, status in (("true", "success"), ("false", "success"), ("false", "skipped")):
            with self.subTest(native_required=required, native_result=status):
                result = self.run_verdict(COVERAGE_NATIVE_REQUIRED=required, COVERAGE_NATIVE_RESULT=status)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(result.stdout.strip(), "The selected coverage evidence gate passed.")

    def test_each_required_job_must_succeed(self) -> None:
        required_jobs = {
            "COVERAGE_PLAN_RESULT": "coverage-evidence-plan",
            "PACKED_DURABLE_CONSUMERS_RESULT": "packed-durable-consumers",
            "COVERAGE_COLLECTION_RESULT": "coverage-collection",
            "COVERAGE_BUILD_RESULT": "build",
        }
        for variable, job in required_jobs.items():
            for status in ("failure", "cancelled", "skipped", ""):
                with self.subTest(job=job, status=status):
                    self.assert_blocked_by(self.run_verdict(**{variable: status}), job, status)

    def test_native_skip_requires_unselected_coverage(self) -> None:
        for required, status in (
            ("true", "skipped"), ("true", "failure"), ("true", "cancelled"), ("true", ""),
            ("false", "failure"), ("false", "cancelled"), ("false", ""),
        ):
            with self.subTest(native_required=required, native_result=status):
                result = self.run_verdict(COVERAGE_NATIVE_REQUIRED=required, COVERAGE_NATIVE_RESULT=status)
                self.assert_blocked_by(result, "coverage-security-platform", status)

    def test_reports_the_upstream_failure_before_a_dependent_build_skip(self) -> None:
        result = self.run_verdict(COVERAGE_NATIVE_RESULT="failure", COVERAGE_BUILD_RESULT="skipped")
        self.assert_blocked_by(result, "coverage-security-platform", "failure")


if __name__ == "__main__":
    unittest.main(verbosity=2)
