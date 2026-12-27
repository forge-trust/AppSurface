#!/usr/bin/env python3
"""Exercise solution coverage routing and the final workflow verdict."""

from __future__ import annotations

import json
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

from workflow_test_support import workflow_step_script


WORKFLOW = Path(__file__).resolve().parents[1] / "workflows" / "build.yml"
ROUTING_SCRIPT = Path(".github/scripts/coverage-plan-routing.ps1")
PR_BASE = "a" * 40
DIRECT_BASE = "b" * 40
EVENT_HEAD = "c" * 40
ROUTE_MISMATCH = "The v3 fan-in decision does not match the coverage plan for this checkout."
KEYCLOAK_MISMATCH = "The Keycloak native coverage decision does not match the coverage plan for this checkout."
FIXTURE_COLLECTION_NAME = "fixture collection"
NATIVE_ROUTE_CASES = (
    ("pull_request", "true", "true", PR_BASE),
    ("pull_request", "true", "false", PR_BASE),
    ("pull_request", "false", "false", DIRECT_BASE),
    ("push", "true", "true", DIRECT_BASE),
    ("push", "false", "false", ""),
    ("workflow_dispatch", "false", "false", ""),
)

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
    output.mkdir(parents=True)
    (output / "selection.json").write_text(os.environ["FIXTURE_COVERAGE_SELECTION"])
elif args[1] == "collect":
    output = Path(args[args.index("--output") + 1])
    output.mkdir(parents=True)
    (output / "source-state.json").write_text(json.dumps({
        "baseCommit": os.environ["FIXTURE_SOURCE_BASE"],
        "headCommit": os.environ["FIXTURE_SOURCE_HEAD"],
    }))
elif args[1] == "native-coverage-inventory":
    print("{}")
"""


def coverage_selection(
    *,
    requires_coverage: bool = True,
    requires_solution_coverage: bool = True,
    requires_scoped_coverage: bool = False,
    requires_native_coverage: bool = False,
    use_v3_fan_in: bool = False,
    include_keycloak_native_coverage: bool = False,
) -> dict[str, bool]:
    """Create a complete replan fixture independently of the published workflow outputs."""
    return {
        "requiresCoverage": requires_coverage,
        "requiresSolutionCoverage": requires_solution_coverage,
        "requiresScopedCoverage": requires_scoped_coverage,
        "requiresNativeCoverage": requires_native_coverage,
        "useV3FanIn": use_v3_fan_in,
        "includeKeycloakNativeCoverage": include_keycloak_native_coverage,
    }


def stage_coverage_routing(root: Path) -> None:
    """Copy the shared routing script to the same relative path as a checkout."""
    script = root / ROUTING_SCRIPT
    script.parent.mkdir(parents=True, exist_ok=True)
    shutil.copyfile(WORKFLOW.parents[2] / ROUTING_SCRIPT, script)


def run_coverage_plan(
    selection: dict, *, event: str = "pull_request", pr_base: str = PR_BASE,
    source_base: str = DIRECT_BASE, source_head: str = EVENT_HEAD, push_before: str = DIRECT_BASE,
    ancestry_exit: int = 0,
) -> tuple[subprocess.CompletedProcess[str], dict[str, str], list[list[str]]]:
    plan_script = workflow_step_script(WORKFLOW.read_text(encoding="utf-8"), "Collect and plan solution coverage")
    with tempfile.TemporaryDirectory(prefix="coverage plan ") as temporary:
        root = Path(temporary).resolve()
        stage_coverage_routing(root)
        dotnet = root / "dotnet"
        dotnet.write_text(DOTNET_STUB, encoding="utf-8")
        dotnet.chmod(0o700)
        git = root / "git"
        git.write_text(
            "#!/bin/sh\n"
            '[ "$*" = "--no-replace-objects merge-base --is-ancestor $GITHUB_PUSH_BEFORE $GITHUB_SHA" ] || exit 129\n'
            f"exit {ancestry_exit}\n",
            encoding="utf-8",
        )
        git.chmod(0o700)
        output = root / "outputs"
        calls = root / "validator-calls.jsonl"
        env = dict(
            os.environ, PATH=f"{root}{os.pathsep}{os.environ['PATH']}",
            RUNNER_TEMP=str(root), GITHUB_WORKSPACE=str(root), GITHUB_EVENT_PATH=str(root / "event.json"),
            GITHUB_EVENT_NAME=event, GITHUB_SHA=EVENT_HEAD, GITHUB_PULL_REQUEST_BASE_SHA=pr_base,
            GITHUB_PUSH_BEFORE=push_before, FIXTURE_SOURCE_HEAD=source_head,
            GITHUB_RUN_ID="12345", GITHUB_RUN_ATTEMPT="2", GITHUB_OUTPUT=str(output),
            VALIDATOR_DLL=str(root / "validator.dll"), FIXTURE_COVERAGE_CALLS=str(calls),
            FIXTURE_COVERAGE_SELECTION=json.dumps(selection), FIXTURE_SOURCE_BASE=source_base,
        )
        result = subprocess.run(
            ["pwsh", "-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference = 'Stop'\n" + plan_script],
            cwd=root, env=env, text=True, capture_output=True, timeout=30,
        )
        lines = output.read_text(encoding="utf-8").splitlines() if output.exists() else []
        outputs = dict(line.split("=", 1) for line in lines)
        if len(lines) != len(outputs):
            raise AssertionError("The planner published an output more than once")
        recorded_calls = calls.read_text(encoding="utf-8").splitlines() if calls.exists() else []
        return result, outputs, [json.loads(line) for line in recorded_calls]


class WorkflowStepScriptTests(unittest.TestCase):
    def test_extracts_only_the_named_steps_literal_body(self) -> None:
        source = (
            "  first:\n    steps:\n"
            "      - name: Target\n        shell: bash\n        run: |\n"
            "          echo first\n\n          echo second\n"
            "        continue-on-error: true\n"
            "      - run: |\n          echo sibling\n"
            "  next:\n    steps:\n      - name: Other\n        run: |\n          echo other\n"
        )
        self.assertEqual(workflow_step_script(source, "Target"), "echo first\n\necho second")

    def test_rejects_missing_literal_blocks_without_crossing_step_or_job_boundaries(self) -> None:
        for suffix in (
            "      - run: |\n          echo sibling\n",
            "      - uses: example/action@v1\n        run: |\n          echo sibling\n",
            "  next:\n    steps:\n      - run: |\n          echo next-job\n",
            "        run: echo inline\n",
            "        run: |\n      - run: echo sibling\n",
        ):
            with self.subTest(suffix=suffix):
                source = "  first:\n    steps:\n      - name: Target\n" + suffix
                with self.assertRaises(ValueError):
                    workflow_step_script(source, "Target")

    def test_rejects_missing_and_duplicate_named_steps(self) -> None:
        step = "      - name: Target\n        run: |\n          echo target\n"
        for source in ("", "  first:\n    steps:\n" + step + "  next:\n    steps:\n" + step):
            with self.subTest(source=source):
                with self.assertRaises(ValueError):
                    workflow_step_script(source, "Target")


class CoverageWorkflowRoutingTests(unittest.TestCase):
    def setUp(self) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        self.initialize_native_input = workflow_step_script(workflow, "Resolve native coverage input directory")
        self.script = workflow_step_script(workflow, "Run solution coverage and gate")

    def run_gate(self, event: str, published: str, selection: dict, *,
                 published_required: str = "true", published_native: str = "false",
                 published_keycloak: str = "false", published_solution: str | None = None,
                 published_scoped: str = "false", selected_diff_base: str | None = None,
                 ) -> tuple[subprocess.CompletedProcess[str], list[list[str]]]:
        with tempfile.TemporaryDirectory(prefix="coverage routing ") as temporary:
            root = Path(temporary).resolve()
            stage_coverage_routing(root)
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
                GITHUB_SHA=EVENT_HEAD,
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
                COVERAGE_DIFF_BASE=(DIRECT_BASE if event == "pull_request" else "")
                if selected_diff_base is None else selected_diff_base,
                # The independent v3 proof value must not override the selected gate base.
                COVERAGE_V3_DIFF_BASE="d" * 40,
                COVERAGE_CLI_PATH=str(root / "appsurface"),
                FIXTURE_COVERAGE_CALLS=str(calls),
                FIXTURE_COVERAGE_SELECTION=json.dumps(selection),
                FIXTURE_SOURCE_BASE=DIRECT_BASE,
                FIXTURE_SOURCE_HEAD=EVENT_HEAD,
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

    def test_planner_publishes_each_decision_and_uses_the_typed_keycloak_selection(self) -> None:
        fields = {
            "requiresCoverage": "requires_coverage",
            "requiresSolutionCoverage": "requires_solution_coverage",
            "requiresScopedCoverage": "requires_scoped_coverage",
            "requiresNativeCoverage": "requires_native_coverage",
            "useV3FanIn": "use_v3_fanin",
            "includeKeycloakNativeCoverage": "include_keycloak_native_coverage",
        }
        for selected in fields:
            with self.subTest(selected=selected):
                result, outputs, calls = run_coverage_plan({field: field == selected for field in fields})
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(
                    {name: "true" if field == selected else "false" for field, name in fields.items()},
                    {name: outputs[name] for name in fields.values()},
                )
                inventory = ["native-coverage-inventory"]
                if selected == "includeKeycloakNativeCoverage":
                    inventory.extend(["--include-keycloak-native", "true"])
                self.assertEqual(calls[-1], inventory)

    def test_planner_validates_the_complete_selection_before_publishing_routes(self) -> None:
        selection = coverage_selection()
        selection["includeKeycloakNativeCoverage"] = "false"
        result, outputs, calls = run_coverage_plan(selection)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("includeKeycloakNativeCoverage", result.stderr)
        self.assertEqual(outputs, {"full_coverage": "false"})
        self.assertEqual([args[0] for args in calls], ["collect", "plan"])

    def test_planner_rejects_an_invalid_pr_sha_before_publishing_the_selected_base(self) -> None:
        for use_v3 in (False, True):
            for pr_base in ("", "HEAD", "0" * 40, "a" * 39, "A" * 40, "g" * 40):
                with self.subTest(use_v3=use_v3, pr_base=pr_base):
                    result, outputs, _ = run_coverage_plan(
                        coverage_selection(use_v3_fan_in=use_v3), pr_base=pr_base,
                    )
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn("full immutable event base SHA-1 commit ID", result.stderr)
                    self.assertNotIn("selected_diff_base", outputs)

    def test_keycloak_push_requires_the_collected_event_range_before_publishing_a_base(self) -> None:
        selection = coverage_selection(
            requires_native_coverage=True, use_v3_fan_in=True, include_keycloak_native_coverage=True,
        )
        for changes in (
            {"push_before": ""}, {"push_before": "0" * 40, "source_base": "0" * 40},
            {"push_before": "HEAD", "source_base": "HEAD"}, {"source_base": PR_BASE},
            {"source_head": "d" * 40},
        ):
            with self.subTest(changes=changes):
                result, outputs, _ = run_coverage_plan(selection, event="push", **changes)
                self.assertNotEqual(result.returncode, 0)
                self.assertNotIn("selected_diff_base", outputs)
                self.assertNotIn("v3_diff_base", outputs)

    def test_keycloak_push_rejects_divergent_or_unverifiable_history(self) -> None:
        selection = coverage_selection(
            requires_native_coverage=True, use_v3_fan_in=True, include_keycloak_native_coverage=True,
        )
        for ancestry_exit in (1, 128):
            with self.subTest(ancestry_exit=ancestry_exit):
                result, outputs, _ = run_coverage_plan(selection, event="push", ancestry_exit=ancestry_exit)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("ancestor", result.stderr)
                self.assertNotIn("selected_diff_base", outputs)
                self.assertNotIn("v3_diff_base", outputs)

    def test_workflow_binds_consumers_to_the_selected_plan_output(self) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        plan = workflow.split("\n  coverage-evidence-plan:\n", 1)[1].split("\n    steps:\n", 1)[0]
        native = workflow.split("\n  coverage-security-platform:\n", 1)[1].split("\n    steps:\n", 1)[0]
        build = workflow.split("\n  build:\n", 1)[1].split("\n    steps:\n", 1)[0]
        self.assertIn("      selected_diff_base: ${{ steps.plan.outputs.selected_diff_base }}\n", plan)
        self.assertIn("      v3_diff_base: ${{ steps.plan.outputs.v3_diff_base }}", plan.splitlines())
        self.assertIn("      COVERAGE_V3_DIFF_BASE: ${{ needs.coverage-evidence-plan.outputs.v3_diff_base }}\n", build)
        self.assertIn("      COVERAGE_DIFF_BASE: ${{ needs.coverage-evidence-plan.outputs.selected_diff_base }}\n", native)
        for step_name in ("Attest Linux native coverage from the solution collection", "Run solution coverage and gate"):
            with self.subTest(step=step_name):
                step = workflow.split(f"      - name: {step_name}\n", 1)[1].split("        run: |\n", 1)[0]
                self.assertIn(
                    "          COVERAGE_DIFF_BASE: ${{ needs.coverage-evidence-plan.outputs.selected_diff_base }}\n", step,
                )

    def test_gate_uses_the_published_route_and_verifies_the_result(self) -> None:
        cases = (
            ("PR baseline fan-in", "pull_request", True, True, "true", "false", PR_BASE),
            ("PR Keycloak fan-in", "pull_request", True, True, "true", "true", PR_BASE),
            ("direct PR", "pull_request", True, False, "false", "false", DIRECT_BASE),
            ("Keycloak push", "push", True, True, "true", "true", DIRECT_BASE),
            ("push with native matrix", "push", True, True, "false", "false", None),
            ("manual with native matrix", "workflow_dispatch", True, True, "false", "false", None),
            ("unselected PR", "pull_request", False, False, "false", "false", None),
        )
        for name, event, coverage_required, native_required, published, published_keycloak, expected_base in cases:
            with self.subTest(route=name):
                selection = coverage_selection(
                    requires_coverage=coverage_required,
                    requires_solution_coverage=coverage_required,
                    requires_native_coverage=native_required,
                    use_v3_fan_in=published == "true",
                    include_keycloak_native_coverage=published_keycloak == "true",
                )
                plan_result, outputs, _ = run_coverage_plan(selection, event=event)
                self.assertEqual(plan_result.returncode, 0, plan_result.stderr)
                # Every PR publishes a comparison even if the gate has no coverage producer to run.
                selected_base = DIRECT_BASE if event == "pull_request" and published == "false" else expected_base or ""
                self.assertEqual(outputs["selected_diff_base"], selected_base)
                self.assertEqual(outputs["v3_diff_base"], PR_BASE if event == "pull_request" else selected_base)
                result, calls = self.run_gate(
                    event, published, selection, published_required=str(coverage_required).lower(),
                    published_native=str(native_required).lower(), published_keycloak=published_keycloak,
                    selected_diff_base=outputs["selected_diff_base"],
                )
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
        selection = coverage_selection(requires_solution_coverage=False, requires_scoped_coverage=True)
        result, calls = self.run_gate(
            "pull_request", "false", selection, published_solution="false", published_scoped="true",
        )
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
            ("push", True, "false"),
            ("pull_request", True, ""),
        ):
            with self.subTest(event=event, planned_v3_fanin=planned_v3_fanin, published=published):
                native_required = planned_v3_fanin or event == "push"
                selection = coverage_selection(requires_native_coverage=native_required, use_v3_fan_in=planned_v3_fanin)
                result, calls = self.run_gate(event, published, selection, published_native=str(native_required).lower())
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(ROUTE_MISMATCH, result.stderr)
                self.assertEqual([args[0] for args in calls], [
                    "collect", "plan",
                ])

    def test_gate_refuses_keycloak_mismatch_even_when_v3_agrees(self) -> None:
        for selected, published_keycloak in ((True, "false"), (False, "true"), (False, "")):
            with self.subTest(selected=selected, published_keycloak=published_keycloak):
                selection = coverage_selection(
                    requires_native_coverage=True, use_v3_fan_in=True, include_keycloak_native_coverage=selected,
                )
                result, calls = self.run_gate(
                    "pull_request", "true", selection, published_native="true", published_keycloak=published_keycloak,
                )
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(KEYCLOAK_MISMATCH, result.stderr)
                self.assertEqual([args[0] for args in calls], [
                    "collect", "plan",
                ])

    def test_gate_refuses_mismatched_published_coverage_requirements(self) -> None:
        decisions = (
            ("requiresCoverage", "published_required", "solution coverage"),
            ("requiresSolutionCoverage", "published_solution", "repository-wide solution coverage"),
            ("requiresScopedCoverage", "published_scoped", "scoped coverage"),
            ("requiresNativeCoverage", "published_native", "native coverage"),
        )
        for field, argument, label in decisions:
            for selected, published in ((True, "false"), (False, "true"), (False, ""), (True, "TRUE")):
                with self.subTest(field=field, selected=selected, published=published):
                    selection = coverage_selection()
                    selection[field] = selected
                    result, calls = self.run_gate(
                        "push", "false", selection,
                        **({"published_solution": "true"} | {argument: published}),
                    )
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn(f"The {label} decision does not match the coverage plan for this checkout.", result.stderr)
                    self.assertEqual([args[0] for args in calls], [
                        "collect", "plan",
                    ])

    def test_gate_requires_boolean_replan_decisions(self) -> None:
        valid = coverage_selection()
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


class NativeLifecycleTests(unittest.TestCase):
    """Only a passing native matrix and passing same-run coverage can close the lifecycle check."""

    def test_native_gate_requires_both_results(self) -> None:
        script = workflow_step_script(WORKFLOW.read_text(encoding="utf-8"), "Require both parts of the lifecycle selection")
        for native in ("success", "failure", "cancelled", "skipped", ""):
            for coverage in ("success", "failure", "cancelled", "skipped", ""):
                with self.subTest(native=native, coverage=coverage):
                    result = subprocess.run(
                        ["bash", "-c", script], text=True, capture_output=True, timeout=5,
                        env=dict(os.environ, NATIVE_RESULT=native, COVERAGE_RESULT=coverage),
                    )
                    self.assertEqual(result.returncode == 0, native == coverage == "success", result.stdout + result.stderr)


class NativeAttestationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        cls.linux = workflow_step_script(workflow, "Attest Linux native coverage from the solution collection")
        cls.matrix = workflow_step_script(workflow, "Attest successful native coverage evidence")

    def run_attestation(
        self, script: str, **overrides: str,
    ) -> tuple[subprocess.CompletedProcess[str], dict[str, str], str]:
        with tempfile.TemporaryDirectory() as scratch:
            directory = Path(scratch)
            env = dict(
                os.environ,
                RUNNER_TEMP=str(directory / "fixture runner"),
                GITHUB_WORKSPACE=str(directory / "fixture checkout"),
                GITHUB_OUTPUT=str(directory / "github-output"),
                GITHUB_REPOSITORY="fixture/appsurface",
                GITHUB_RUN_ID="12345",
                GITHUB_RUN_ATTEMPT="2",
                COVERAGE_RUN_SCOPE="stale/appsurface",
                COVERAGE_RUN_ID="67890",
                COVERAGE_RUN_ATTEMPT="1",
                COVERAGE_CLI_PATH=str(directory / "fixture tool" / "appsurface"),
                COVERAGE_DOGFOOD_OUTPUT=str(directory / "fixture capture"),
                COVERAGE_COLLECTION_DIRECTORY_NAME=FIXTURE_COLLECTION_NAME,
                COVERAGE_NATIVE_COLLECTION_ROOT=str(directory / "fixture native collection"),
                COVERAGE_NATIVE_PLATFORM="Windows",
                COVERAGE_NATIVE_PRODUCER="windows",
                COVERAGE_KEYCLOAK_LANE="false",
                COVERAGE_USE_V3_FANIN="true",
                COVERAGE_V3_DIFF_POLICY_ID="fixture-diff-policy",
                COVERAGE_DIFF_BASE=PR_BASE,
                # Legacy and independent values must not replace the selected base.
                COVERAGE_V3_DIFF_BASE="d" * 40,
                COVERAGE_GATE_DIFF_BASE="e" * 40,
                COVERAGE_INCLUDE_KEYCLOAK="false",
            )
            env.update(overrides)
            env["PATH"] = str(directory) + os.pathsep + env["PATH"]
            dotnet = directory / "dotnet"
            dotnet.write_text(
                "#!/usr/bin/env python3\nimport json, os, sys\n"
                "from pathlib import Path\n"
                "if os.environ.get('FIXTURE_CHECK_PRIVATE_SESSION') == 'true':\n"
                "    session = Path(os.environ['RUNNER_TEMP']) / 'vstest-session'\n"
                "    session.mkdir(parents=True)\n"
                "    assert session.stat().st_mode & 0o777 == 0o700\n"
                "if os.environ.get('FIXTURE_CHECK_CAPTURE_PUBLICATION') == 'true':\n"
                "    lines = Path(os.environ['GITHUB_OUTPUT']).read_text(encoding='utf-8').splitlines()\n"
                "    assert lines == ['capture-path=' + os.environ['COVERAGE_DOGFOOD_OUTPUT']], lines\n"
                "print(json.dumps(sys.argv[1:]))\n"
                "sys.exit(int(os.environ.get('FIXTURE_ATTESTATION_EXIT', '0')))\n",
                encoding="utf-8",
            )
            dotnet.chmod(0o700)
            entry = directory / "attest.ps1"
            # Exercise the non-Darwin command path on every host while retaining the production collection branch.
            entry.write_text(
                "$ErrorActionPreference = 'Stop'\nSet-Variable -Name IsMacOS -Value $false -Force\n" + script,
                encoding="utf-8",
            )
            result = subprocess.run(
                ["pwsh", "-NoLogo", "-NoProfile", "-NonInteractive", "-File", str(entry)],
                cwd=WORKFLOW.parents[2], env=env, text=True, capture_output=True, timeout=30,
                umask=0o022,  # Exercise the workflow's own permissions even on a restrictive developer host.
            )
            output = Path(env["GITHUB_OUTPUT"])
            return result, env, output.read_text(encoding="utf-8") if output.exists() else ""

    def adapter_options(
        self, result: subprocess.CompletedProcess[str], env: dict[str, str], repository: str, platform: str,
    ) -> dict[str, str]:
        self.assertEqual(result.returncode, 0, result.stderr)
        arguments = json.loads(result.stdout)
        self.assertEqual(arguments[:7], [
            "run", "--project", "tools/ForgeTrust.AppSurface.Coverage.Dogfood/ForgeTrust.AppSurface.Coverage.Dogfood.csproj",
            "--configuration", "Release", "--no-restore", "--",
        ])
        args = arguments[7:]
        options = dict(zip(args[::2], args[1::2]))
        self.assertEqual(len(args), 2 * len(options))
        expected_common = {
            "--operation": "native",
            "--repository": repository,
            "--cli": env["COVERAGE_CLI_PATH"],
            "--output": env["COVERAGE_DOGFOOD_OUTPUT"],
            "--configuration": "Release",
            "--native-platform": platform,
            "--run-scope": env["GITHUB_REPOSITORY"],
            "--run-id": env["GITHUB_RUN_ID"],
            "--attempt": env["COVERAGE_RUN_ATTEMPT"],
        }
        self.assertEqual({key: options[key] for key in expected_common}, expected_common)
        return options

    def planned_native_base(self, event: str, use_v3: str, include_keycloak: str, expected_base: str) -> str:
        selection = coverage_selection(
            requires_native_coverage=True, use_v3_fan_in=use_v3 == "true",
            include_keycloak_native_coverage=include_keycloak == "true",
        )
        result, outputs, _ = run_coverage_plan(selection, event=event)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(outputs["selected_diff_base"], expected_base)
        self.assertEqual(outputs["v3_diff_base"], PR_BASE if event == "pull_request" else expected_base)
        return outputs["selected_diff_base"]

    def assert_planned_route(
        self, options: dict[str, str], use_v3: str, include_keycloak: str, selected_base: str,
    ) -> None:
        self.assertEqual(options["--contract-version"], "3" if use_v3 == "true" else "2")
        self.assertEqual(options.get("--diff-base"), selected_base or None)
        self.assertEqual(options.get("--diff-policy-id"), "fixture-diff-policy" if use_v3 == "true" else None)
        self.assertEqual(options.get("--include-keycloak-native"), "true" if include_keycloak == "true" else None)

    def test_command_returns_the_contract_version_passed_to_the_adapter(self) -> None:
        script = (
            ". ./.github/scripts/native-coverage-route.ps1\n"
            "$result = New-NativeCoverageCommand -Repository $env:GITHUB_WORKSPACE -Platform 'Darwin' "
            "-CollectionArguments @('--collection', 'fixture collection')\n"
            "ConvertTo-Json -InputObject $result -Depth 5 -Compress\n"
        )
        for use_v3, base, include_keycloak, expected_version in (
            ("false", "", "false", "2"),
            ("false", PR_BASE, "false", "2"),
            ("true", PR_BASE, "false", "3"),
            ("true", PR_BASE, "true", "3"),
        ):
            with self.subTest(use_v3=use_v3, base=base, include_keycloak=include_keycloak):
                result, env, _ = self.run_attestation(
                    script, COVERAGE_USE_V3_FANIN=use_v3, COVERAGE_DIFF_BASE=base,
                    COVERAGE_INCLUDE_KEYCLOAK=include_keycloak,
                )
                self.assertEqual(result.returncode, 0, result.stderr)
                wrapper = json.loads(result.stdout)
                command = wrapper["Command"]
                adapter = subprocess.CompletedProcess(result.args, result.returncode, json.dumps(command), result.stderr)
                options = self.adapter_options(adapter, env, env["GITHUB_WORKSPACE"], "Darwin")
                self.assertEqual(wrapper["RouteContractVersion"], expected_version)
                self.assertEqual(wrapper["RouteContractVersion"], options["--contract-version"])
                self.assertEqual(options["--collection"], "fixture collection")
                self.assert_planned_route(options, use_v3, include_keycloak, base)

    def test_linux_capture_uses_the_planned_route_policy_collection_and_attempt(self) -> None:
        for event, use_v3, include_keycloak, expected_base in NATIVE_ROUTE_CASES:
            with self.subTest(event=event, use_v3=use_v3, include_keycloak=include_keycloak):
                selected_base = self.planned_native_base(event, use_v3, include_keycloak, expected_base)
                result, env, _ = self.run_attestation(
                    self.linux, COVERAGE_USE_V3_FANIN=use_v3, COVERAGE_INCLUDE_KEYCLOAK=include_keycloak,
                    COVERAGE_DIFF_BASE=selected_base,
                )
                options = self.adapter_options(result, env, env["GITHUB_WORKSPACE"], "Linux")
                self.assertEqual(options["--solution-collection-root"],
                                 str(Path(env["RUNNER_TEMP"]) / FIXTURE_COLLECTION_NAME / "coverage"))
                self.assertNotIn("--collection-root", options)
                self.assertNotIn("--collection", options)
                self.assertEqual(options["--attempt"], "1")
                self.assert_planned_route(options, use_v3, include_keycloak, selected_base)

    def test_matrix_capture_uses_the_same_route_with_its_native_collection(self) -> None:
        for event, use_v3, include_keycloak, expected_base in NATIVE_ROUTE_CASES:
            with self.subTest(event=event, use_v3=use_v3, include_keycloak=include_keycloak):
                selected_base = self.planned_native_base(event, use_v3, include_keycloak, expected_base)
                result, env, output = self.run_attestation(
                    self.matrix, COVERAGE_USE_V3_FANIN=use_v3, COVERAGE_INCLUDE_KEYCLOAK=include_keycloak,
                    COVERAGE_DIFF_BASE=selected_base,
                )
                options = self.adapter_options(result, env, str(WORKFLOW.parents[2]), "Windows")
                self.assertEqual(options["--collection-root"], env["COVERAGE_NATIVE_COLLECTION_ROOT"])
                self.assertNotIn("--solution-collection-root", options)
                self.assertNotIn("--collection", options)
                self.assertNotIn("--native-producer", options)
                self.assertEqual(options["--attempt"], "1")
                self.assertIn(f"capture-path={env['COVERAGE_DOGFOOD_OUTPUT']}", output.splitlines())
                self.assert_planned_route(options, use_v3, include_keycloak, selected_base)

    def test_keycloak_matrix_capture_wires_the_producer_and_collection(self) -> None:
        for platform, producer in (("Linux", "linux-arm64-keycloak"), ("Darwin", "darwin-arm64-keycloak")):
            with self.subTest(platform=platform):
                result, env, output = self.run_attestation(
                    self.matrix, COVERAGE_NATIVE_PLATFORM=platform, COVERAGE_NATIVE_PRODUCER=producer,
                    COVERAGE_KEYCLOAK_LANE="true", COVERAGE_INCLUDE_KEYCLOAK="true",
                )
                options = self.adapter_options(result, env, str(WORKFLOW.parents[2]), platform)
                collection = str(Path(env["RUNNER_TEMP"]) /
                                 f"coverage-native-collection-{producer}-{env['GITHUB_RUN_ID']}-{env['GITHUB_RUN_ATTEMPT']}")
                self.assertEqual(options["--native-producer"], producer)
                self.assertEqual(options["--collection"], collection)
                self.assertNotIn("--collection-root", options)
                self.assertNotIn("--solution-collection-root", options)
                self.assertIn(f"collection-path={collection}", output.splitlines())
                self.assertEqual(options["--attempt"], "1")
                self.assert_planned_route(options, "true", "true", PR_BASE)

    def test_linux_keycloak_creates_private_test_sessions_and_propagates_failure(self) -> None:
        result, _, _ = self.run_attestation(
            self.matrix, COVERAGE_NATIVE_PLATFORM="Linux", COVERAGE_NATIVE_PRODUCER="linux-arm64-keycloak",
            COVERAGE_KEYCLOAK_LANE="true", FIXTURE_CHECK_PRIVATE_SESSION="true", FIXTURE_ATTESTATION_EXIT="17",
        )
        self.assertIn("--native-producer", json.loads(result.stdout))
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Native coverage capture failed", result.stderr)

    def test_linux_capture_publishes_the_path_before_invoking_the_adapter(self) -> None:
        for exit_code in ("0", "17"):
            with self.subTest(exit_code=exit_code):
                result, env, output = self.run_attestation(
                    self.linux, FIXTURE_CHECK_CAPTURE_PUBLICATION="true", FIXTURE_ATTESTATION_EXIT=exit_code,
                )
                self.assertEqual(result.returncode, int(exit_code), result.stderr)
                self.assertIn("--solution-collection-root", json.loads(result.stdout))
                self.assertEqual(output.splitlines(), [f"capture-path={env['COVERAGE_DOGFOOD_OUTPUT']}"])

    def test_linux_capture_publishes_the_path_before_resolving_the_route(self) -> None:
        result, env, output = self.run_attestation(self.linux, COVERAGE_USE_V3_FANIN="")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("did not publish a valid v3 fan-in decision", result.stderr)
        self.assertEqual(result.stdout, "")
        self.assertEqual(output.splitlines(), [f"capture-path={env['COVERAGE_DOGFOOD_OUTPUT']}"])

    def test_matrix_capture_fails_on_a_nonzero_adapter_exit(self) -> None:
        result, _, _ = self.run_attestation(self.matrix, FIXTURE_ATTESTATION_EXIT="17")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Native coverage capture failed", result.stderr)
        self.assertIn("--collection-root", json.loads(result.stdout))

    def test_both_captures_reject_invalid_plan_values_before_launch(self) -> None:
        for lane, script in (("linux", self.linux), ("matrix", self.matrix)):
            for overrides, diagnostic in (
                ({"COVERAGE_USE_V3_FANIN": ""}, "did not publish a valid v3 fan-in decision"),
                ({"COVERAGE_USE_V3_FANIN": "TRUE"}, "did not publish a valid v3 fan-in decision"),
                ({"COVERAGE_USE_V3_FANIN": "False"}, "did not publish a valid v3 fan-in decision"),
                ({"COVERAGE_V3_DIFF_POLICY_ID": ""}, "did not publish a v3 diff policy"),
                ({"COVERAGE_V3_DIFF_POLICY_ID": " "}, "did not publish a v3 diff policy"),
                ({"COVERAGE_DIFF_BASE": "HEAD"}, "requires the full immutable event base"),
                ({"COVERAGE_DIFF_BASE": "A" * 40}, "requires the full immutable event base"),
                ({"COVERAGE_USE_V3_FANIN": "false", "COVERAGE_INCLUDE_KEYCLOAK": "true"},
                 "Keycloak native inventory requires contract version 3"),
            ):
                with self.subTest(lane=lane, overrides=overrides):
                    result, _, _ = self.run_attestation(script, **overrides)
                    self.assertNotEqual(result.returncode, 0)
                    self.assertIn(diagnostic, result.stderr)
                    self.assertEqual(result.stdout, "")


class PathPolicyWorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        workflow = WORKFLOW.read_text(encoding="utf-8")
        cls.check = workflow_step_script(workflow, "Check pull request path policy")
        cls.verdict = workflow_step_script(workflow, "Verify pull request path policy verdict")
        cls.collect = workflow_step_script(workflow, "Collect solution coverage")

    def test_verdict_requires_a_successful_check_for_the_exact_head(self) -> None:
        head = "a" * 40
        for outcome, commit, expected_head, succeeds in (
            ("success", head, head, True),
            ("failure", head, head, False),
            ("skipped", head, head, False),
            ("cancelled", head, head, False),
            ("", head, head, False),
            ("success", "", head, False),
            ("success", "b" * 40, head, False),
            ("success", "", "", False),
            ("success", "HEAD", "HEAD", False),
        ):
            with self.subTest(outcome=outcome, commit=commit, head=expected_head):
                env = dict(os.environ, PATH_POLICY_OUTCOME=outcome, PATH_POLICY_COMMIT=commit,
                           PR_HEAD_COMMIT=expected_head)
                result = subprocess.run(["bash", "-c", self.verdict], env=env, text=True,
                                        capture_output=True, timeout=30)
                self.assertEqual(result.returncode == 0, succeeds, result.stderr)
                if outcome in ("", "skipped"):
                    self.assertIn("coverage-collection prerequisites", result.stderr)
                elif outcome != "success":
                    self.assertIn("Check pull request path policy", result.stderr)
                elif not succeeds:
                    self.assertIn("verified commit", result.stderr)
                else:
                    self.assertEqual(result.stderr, "")

    def run_check(self, dotnet_status: str, git_status: str = "0") -> tuple[subprocess.CompletedProcess[str], list[str], str]:
        with tempfile.TemporaryDirectory(prefix="path policy ") as temporary:
            root = Path(temporary)
            dotnet = root / "dotnet"
            dotnet.write_text(
                '#!/bin/sh\nprintf "%s\\n" "$@" > "$FIXTURE_ARGS"\nexit "$FIXTURE_DOTNET_STATUS"\n',
                encoding="utf-8",
            )
            dotnet.chmod(0o700)
            git = root / "git"
            git.write_text('#!/bin/sh\n[ "$1" = rev-parse ] && [ "$2" = HEAD ] || exit 2\n'
                           '[ "$FIXTURE_GIT_STATUS" = 0 ] || exit "$FIXTURE_GIT_STATUS"\n'
                           'printf "%s\\n" "$FIXTURE_HEAD"\n', encoding="utf-8")
            git.chmod(0o700)
            args = root / "args"
            output = root / "output"
            env = dict(os.environ, PATH=f"{root}{os.pathsep}{os.environ['PATH']}",
                       GITHUB_WORKSPACE=str(root), GITHUB_EVENT_PATH=str(root / "event.json"),
                       GITHUB_OUTPUT=str(output), VALIDATOR_DLL=str(root / "validator.dll"),
                       FIXTURE_ARGS=str(args), FIXTURE_DOTNET_STATUS=dotnet_status,
                       FIXTURE_GIT_STATUS=git_status, FIXTURE_HEAD="a" * 40)
            result = subprocess.run(["bash", "-c", self.check], env=env, text=True,
                                    capture_output=True, timeout=30)
            recorded = args.read_text(encoding="utf-8").splitlines()
            published = output.read_text(encoding="utf-8") if output.exists() else ""
            return result, recorded, published

    def test_check_publishes_commit_only_after_the_single_build_succeeds(self) -> None:
        result, args, output = self.run_check("0")
        self.assertEqual(result.returncode, 0, result.stderr)
        root = Path(args[0]).parent
        self.assertEqual(args, [str(root / "validator.dll"), "path-policy", "--repository", str(root),
                                "--event-file", str(root / "event.json"), "--event-name", "pull_request",
                                "--build-solution"])
        self.assertEqual(output, f"commit={'a' * 40}\n")
        self.assertIn("wall duration", result.stdout)
        for dotnet_status, git_status in (("1", "0"), ("2", "0"), ("0", "1")):
            with self.subTest(dotnet_status=dotnet_status, git_status=git_status):
                result, _, output = self.run_check(dotnet_status, git_status)
                self.assertNotEqual(result.returncode, 0)
                self.assertEqual(output, "")

    def test_collection_reuses_the_release_build_only_for_pull_requests(self) -> None:
        for event, commit, succeeds, reuse in (
            ("pull_request", "a" * 40, True, True),
            ("pull_request", "", False, False),
            ("push", "", True, False),
            ("workflow_dispatch", "a" * 40, True, False),
        ):
            with self.subTest(event=event, commit=commit), tempfile.TemporaryDirectory(prefix="collection ") as temporary:
                root = Path(temporary)
                dotnet = root / "dotnet"
                dotnet.write_text(
                    '#!/bin/sh\nset -eu\n'
                    'test "$APPSURFACE_PACKED_JOURNEY_BUILT_COMMIT" = "$COVERAGE_SOURCE_COMMIT"\n'
                    'test "$APPSURFACE_DOCTOR_CANDIDATE_FEED" = "$RUNNER_TEMP/coverage-candidate-feed"\n'
                    'printf "%s\\n" "$@" > "$FIXTURE_ARGS"\n', encoding="utf-8")
                dotnet.chmod(0o700)
                args = root / "args"
                env = dict(os.environ, PATH=f"{root}{os.pathsep}{os.environ['PATH']}",
                           RUNNER_TEMP=str(root), GITHUB_WORKSPACE=str(root), GITHUB_EVENT_NAME=event,
                           VALIDATOR_DLL=str(root / "validator.dll"), COVERAGE_CLI_PATH=str(root / "appsurface"),
                           COVERAGE_COLLECTION_DIRECTORY_NAME=FIXTURE_COLLECTION_NAME, COVERAGE_RUN_ATTEMPT="1",
                           COVERAGE_CLI_CANDIDATE_FEED_NAME="coverage-candidate-feed",
                           COVERAGE_CLI_CANDIDATE_VERSION="1.0.0-ci.1", COVERAGE_SOURCE_COMMIT="a" * 40,
                           COVERAGE_INCLUDE_KEYCLOAK="false", BUILT_RELEASE_COMMIT=commit, FIXTURE_ARGS=str(args))
                result = subprocess.run(["bash", "-c", self.collect], env=env, text=True,
                                        capture_output=True, timeout=30)
                self.assertEqual(result.returncode == 0, succeeds, result.stderr)
                recorded = args.read_text(encoding="utf-8").splitlines() if args.exists() else []
                self.assertEqual("--built-release-commit" in recorded, reuse)
                if reuse:
                    self.assertEqual(recorded[recorded.index("--built-release-commit") + 1], commit)
                if not succeeds:
                    self.assertIn("Pull request coverage requires the successful path-policy Release build", result.stderr)
                    self.assertEqual(recorded, [])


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
