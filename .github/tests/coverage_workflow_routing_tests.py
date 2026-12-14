#!/usr/bin/env python3
"""Exercise solution coverage routing and the final workflow verdict."""

from __future__ import annotations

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
KEYCLOAK_MISMATCH = "The Keycloak native coverage decision does not match the coverage plan for this checkout."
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
if args[1] == "plan":
    output = Path(args[args.index("--output") + 1])
    output.mkdir()
    (output / "selection.json").write_text(os.environ["FIXTURE_COVERAGE_SELECTION"])
"""


class CoverageWorkflowRoutingTests(unittest.TestCase):
    def setUp(self) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        self.initialize_native_input = workflow_step_script(workflow, "Resolve native coverage input directory")
        self.script = workflow_step_script(workflow, "Run solution coverage and gate")

    def run_gate(self, event: str, published: str, selection: dict, *,
                 published_required: str = "true", published_native: str = "false",
                 published_keycloak: str = "false", published_solution: str | None = None,
                 published_scoped: str = "false") -> tuple[subprocess.CompletedProcess[str], list[list[str]]]:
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
                COVERAGE_RUN_ATTEMPT="1",
                GITHUB_ENV=str(github_env),
                VALIDATOR_DLL=str(root / "validator.dll"),
                COVERAGE_COLLECTION_DIRECTORY_NAME=FIXTURE_COLLECTION_NAME,
                COVERAGE_REQUIRED=published_required,
                COVERAGE_SOLUTION_REQUIRED=published_required if published_solution is None else published_solution,
                COVERAGE_SCOPED_REQUIRED=published_scoped,
                FULL_COVERAGE=str(event != "pull_request").lower(),
                COVERAGE_NATIVE_REQUIRED=published_native,
                COVERAGE_USE_V3_FANIN=published,
                COVERAGE_INCLUDE_KEYCLOAK=published_keycloak,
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
            recorded_calls = calls.read_text(encoding="utf-8").splitlines() if calls.exists() else []
            return result, [json.loads(line) for line in recorded_calls]

    def test_gate_uses_the_published_route_and_verifies_the_result(self) -> None:
        cases = (
            ("PR baseline fan-in", "pull_request", True, True, "true", "false", PR_BASE),
            ("PR Keycloak fan-in", "pull_request", True, True, "true", "true", PR_BASE),
            ("direct PR", "pull_request", True, False, "false", "false", DIRECT_BASE),
            ("push with native matrix", "push", True, True, "false", "false", None),
            ("manual with native matrix", "workflow_dispatch", True, True, "false", "false", None),
            ("unselected PR", "pull_request", False, False, "false", "false", None),
        )
        for name, event, coverage_required, native_required, published, published_keycloak, expected_base in cases:
            with self.subTest(route=name):
                result, calls = self.run_gate(event, published, {
                    "requiresCoverage": coverage_required,
                    "requiresSolutionCoverage": coverage_required,
                    "requiresScopedCoverage": False,
                    "requiresNativeCoverage": native_required,
                    "useV3FanIn": published == "true",
                    "includeKeycloakNativeCoverage": published_keycloak == "true",
                }, published_required=str(coverage_required).lower(), published_native=str(native_required).lower(),
                    published_keycloak=published_keycloak)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual([args[0] for args in calls], [
                    "collect", "plan",
                    "run", "verify",
                ])
                args = calls[2][1:]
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
                self.assertEqual(options.get("--evidence-attempt"), "1" if coverage_required else None)
                for arguments in calls[1:]:
                    option_values = dict(zip(arguments[1::2], arguments[2::2]))
                    self.assertEqual(option_values["--full-coverage"], str(event != "pull_request").lower())

    def test_scoped_coverage_does_not_reuse_solution_collection(self) -> None:
        result, calls = self.run_gate("pull_request", "false", {
            "requiresCoverage": True,
            "requiresSolutionCoverage": False,
            "requiresScopedCoverage": True,
            "requiresNativeCoverage": False,
            "useV3FanIn": False,
            "includeKeycloakNativeCoverage": False,
        }, published_solution="false", published_scoped="true")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual([args[0] for args in calls], ["collect", "plan", "run", "verify"])
        self.assertIn("--coverage-cli", calls[2])
        self.assertNotIn("--coverage-collection", calls[2])
        self.assertNotIn("--evidence-attempt", calls[2])

    def test_gate_refuses_a_published_route_that_disagrees_with_the_replan(self) -> None:
        for event, planned_v3_fanin, published in (
            ("pull_request", True, "false"),
            ("pull_request", False, "true"),
            ("push", False, "true"),
            ("pull_request", True, ""),
        ):
            with self.subTest(event=event, planned_v3_fanin=planned_v3_fanin, published=published):
                native_required = planned_v3_fanin or event == "push"
                result, calls = self.run_gate(event, published, {
                    "requiresCoverage": True,
                    "requiresSolutionCoverage": True,
                    "requiresScopedCoverage": False,
                    "requiresNativeCoverage": native_required,
                    "useV3FanIn": planned_v3_fanin,
                    "includeKeycloakNativeCoverage": False,
                }, published_native=str(native_required).lower())
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(ROUTE_MISMATCH, result.stderr)
                self.assertEqual([args[0] for args in calls], [
                    "collect", "plan",
                ])

    def test_gate_refuses_keycloak_mismatch_even_when_v3_agrees(self) -> None:
        for selected, published_keycloak in ((True, "false"), (False, "true"), (False, "")):
            with self.subTest(selected=selected, published_keycloak=published_keycloak):
                result, calls = self.run_gate("pull_request", "true", {
                    "requiresCoverage": True,
                    "requiresSolutionCoverage": True,
                    "requiresScopedCoverage": False,
                    "requiresNativeCoverage": True,
                    "useV3FanIn": True,
                    "includeKeycloakNativeCoverage": selected,
                }, published_native="true", published_keycloak=published_keycloak)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(KEYCLOAK_MISMATCH, result.stderr)
                self.assertEqual([args[0] for args in calls], [
                    "collect", "plan",
                ])

    def test_gate_refuses_mismatched_published_coverage_requirements(self) -> None:
        for field, label in (("requiresCoverage", "solution coverage"), ("requiresNativeCoverage", "native coverage")):
            for selected, published in ((True, "false"), (False, "true"), (False, "")):
                with self.subTest(field=field, selected=selected, published=published):
                    selection = {
                        "requiresCoverage": True, "requiresNativeCoverage": False,
                        "requiresSolutionCoverage": True, "requiresScopedCoverage": False,
                        "useV3FanIn": False, "includeKeycloakNativeCoverage": False,
                    }
                    selection[field] = selected
                    result, calls = self.run_gate("push", "false", selection,
                        published_required=published if field == "requiresCoverage" else "true",
                        published_native=published if field == "requiresNativeCoverage" else "false")
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn(f"The {label} decision does not match the coverage plan for this checkout.", result.stderr)
                    self.assertEqual([args[0] for args in calls], [
                        "collect", "plan",
                    ])

    def test_gate_requires_boolean_replan_decisions(self) -> None:
        valid = {
            "requiresCoverage": True, "requiresNativeCoverage": False,
            "requiresSolutionCoverage": True, "requiresScopedCoverage": False,
            "useV3FanIn": False, "includeKeycloakNativeCoverage": False,
        }
        for field, selected in valid.items():
            for value in (str(selected).lower(), None):
                with self.subTest(field=field, value=value):
                    selection = valid.copy()
                    if value is None:
                        del selection[field]
                    else:
                        selection[field] = value
                    result, calls = self.run_gate("pull_request", "false", selection)
                    self.assertNotEqual(result.returncode, 0)
                    self.assertEqual([args[0] for args in calls], [
                        "collect", "plan",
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
            COVERAGE_REQUIRED="true",
            COVERAGE_CLI_CANDIDATE_RESULT="success",
            PACKED_DURABLE_CONSUMERS_RESULT="success",
            COVERAGE_COLLECTION_RESULT="success",
            COVERAGE_NATIVE_REQUIRED="true",
            COVERAGE_NATIVE_RESULT="success",
            COVERAGE_BUILD_RESULT="success",
            COVERAGE_EVENT_NAME="pull_request",
            COVERAGE_PATH_POLICY_RESULT="success",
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
            "COVERAGE_PATH_POLICY_RESULT": "path-policy",
            "PACKED_DURABLE_CONSUMERS_RESULT": "packed-durable-consumers",
            "COVERAGE_COLLECTION_RESULT": "coverage-collection",
            "COVERAGE_BUILD_RESULT": "build",
        }
        for variable, job in required_jobs.items():
            for status in ("failure", "cancelled", "skipped", ""):
                with self.subTest(job=job, status=status):
                    self.assert_blocked_by(self.run_verdict(**{variable: status}), job, status)

    def test_non_pull_request_allows_skipped_path_policy(self) -> None:
        result = self.run_verdict(COVERAGE_EVENT_NAME="push", COVERAGE_PATH_POLICY_RESULT="skipped")
        self.assertEqual(result.returncode, 0, result.stderr)

    def test_native_skip_requires_unselected_coverage(self) -> None:
        for required, status in (
            ("true", "skipped"), ("true", "failure"), ("true", "cancelled"), ("true", ""),
            ("false", "failure"), ("false", "cancelled"), ("false", ""),
        ):
            with self.subTest(native_required=required, native_result=status):
                result = self.run_verdict(COVERAGE_NATIVE_REQUIRED=required, COVERAGE_NATIVE_RESULT=status)
                self.assert_blocked_by(result, "coverage-security-platform", status)

    def test_cli_candidate_result_must_match_coverage_selection(self) -> None:
        for required, status in (("true", "success"), ("false", "skipped")):
            with self.subTest(coverage_required=required, candidate_result=status):
                result = self.run_verdict(
                    COVERAGE_REQUIRED=required, COVERAGE_CLI_CANDIDATE_RESULT=status,
                    COVERAGE_NATIVE_REQUIRED=required, COVERAGE_NATIVE_RESULT=status,
                )
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(result.stdout.strip(), "The selected coverage evidence gate passed.")

        for required, status in (
            ("true", "skipped"), ("true", "failure"), ("true", "cancelled"), ("true", ""),
            ("false", "success"), ("false", "failure"), ("false", "cancelled"), ("false", ""),
        ):
            with self.subTest(coverage_required=required, candidate_result=status):
                result = self.run_verdict(COVERAGE_REQUIRED=required, COVERAGE_CLI_CANDIDATE_RESULT=status)
                self.assert_blocked_by(result, "coverage-cli-candidate", status)

    def test_reports_failed_candidate_before_skipped_collection_or_build(self) -> None:
        result = self.run_verdict(
            COVERAGE_CLI_CANDIDATE_RESULT="failure",
            COVERAGE_COLLECTION_RESULT="skipped", COVERAGE_NATIVE_RESULT="skipped", COVERAGE_BUILD_RESULT="skipped",
        )
        self.assert_blocked_by(result, "coverage-cli-candidate", "failure")

    def test_reports_the_upstream_failure_before_a_dependent_build_skip(self) -> None:
        result = self.run_verdict(COVERAGE_NATIVE_RESULT="failure", COVERAGE_BUILD_RESULT="skipped")
        self.assert_blocked_by(result, "coverage-security-platform", "failure")


if __name__ == "__main__":
    unittest.main(verbosity=2)
