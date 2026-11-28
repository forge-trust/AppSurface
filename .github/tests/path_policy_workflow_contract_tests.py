#!/usr/bin/env python3
"""Check the dedicated PR path-policy job and aggregate gate wiring.

Run: python3 .github/tests/path_policy_workflow_contract_tests.py
These checks inspect the workflow contract and do not execute the validator operation.
"""

from __future__ import annotations

from pathlib import Path
import re
import unittest


ROOT = Path(__file__).resolve().parents[2]
WORKFLOW_PATH = ROOT / ".github/workflows/build.yml"


def job_block(workflow: str, name: str) -> str:
    lines = workflow.splitlines()
    start = lines.index(f"  {name}:")
    end = next(
        (
            index
            for index in range(start + 1, len(lines))
            if re.fullmatch(r"  [A-Za-z0-9_-]+:", lines[index])
        ),
        len(lines),
    )
    return "\n".join(lines[start:end])


def step_block(job: str, name: str) -> str:
    lines = job.splitlines()
    start = lines.index(f"      - name: {name}")
    end = next(
        (
            index
            for index in range(start + 1, len(lines))
            if lines[index].startswith("      - ")
        ),
        len(lines),
    )
    return "\n".join(lines[start:end])


class PathPolicyWorkflowContractTests(unittest.TestCase):
    def setUp(self) -> None:
        self.workflow = WORKFLOW_PATH.read_text(encoding="utf-8")

    def test_dedicated_job_uses_read_only_exact_head_and_locked_validator(self) -> None:
        job = job_block(self.workflow, "path-policy")
        self.assertIn("if: ${{ github.event_name == 'pull_request' }}", job)
        self.assertNotRegex(job, r"(?m)^\s+needs:")
        self.assertIn("permissions:\n      contents: read", job)
        self.assertIn("actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1", job)
        self.assertIn("ref: ${{ github.event.pull_request.head.sha }}", job)
        self.assertIn("fetch-depth: 0", job)
        self.assertIn("persist-credentials: false", job)
        self.assertIn("actions/setup-dotnet@a98b56852c35b8e3190ac28c8c2271da59106c68", job)
        self.assertIn("dotnet-version: ${{ env.COVERAGE_SDK_VERSION }}", job)
        self.assertIn(
            "dotnet restore tools/ForgeTrust.AppSurface.Evidence.Validation/"
            "ForgeTrust.AppSurface.Evidence.Validation.csproj --locked-mode",
            job,
        )
        self.assertIn(
            "dotnet build tools/ForgeTrust.AppSurface.Evidence.Validation/"
            "ForgeTrust.AppSurface.Evidence.Validation.csproj --configuration Release --no-restore",
            job,
        )
        self.assertNotIn("secrets.", job)

    def test_validator_invocation_uses_the_built_dll_and_event_inputs(self) -> None:
        job = job_block(self.workflow, "path-policy")
        invocation = step_block(job, "Check pull request path policy")
        self.assertIn(
            'validation="tools/ForgeTrust.AppSurface.Evidence.Validation/bin/Release/net10.0/'
            'ForgeTrust.AppSurface.Evidence.Validation.dll"',
            invocation,
        )
        self.assertIn(
            'dotnet "$validation" --operation path-policy --repository "$GITHUB_WORKSPACE" '
            '--event-file "$GITHUB_EVENT_PATH" --event-name pull_request',
            invocation,
        )

    def test_aggregate_requires_pr_success_and_ignores_non_pr_skip(self) -> None:
        gate = job_block(self.workflow, "coverage-manifest-gate")
        self.assertRegex(gate, r"(?m)^\s+needs:.*\bpath-policy\b")
        failure = step_block(
            gate, "Fail unless planning, selected native evidence, and the build passed"
        )
        success = step_block(gate, "Confirm the selected coverage evidence gate passed")
        self.assertIn(
            "github.event_name == 'pull_request' && needs.path-policy.result != 'success'",
            failure,
        )
        self.assertIn(
            "github.event_name != 'pull_request' || needs.path-policy.result == 'success'",
            success,
        )

    def test_coverage_jobs_remain_independent_of_path_policy(self) -> None:
        for name in (
            "coverage-evidence-plan",
            "coverage-cli-candidate",
            "coverage-security-platform",
            "packed-durable-consumers",
            "coverage-collection",
            "build",
        ):
            with self.subTest(job=name):
                dependencies = "\n".join(
                    line for line in job_block(self.workflow, name).splitlines()
                    if re.match(r"^\s*needs:", line)
                )
                self.assertNotIn("path-policy", dependencies)

    def test_workflow_runs_this_contract(self) -> None:
        collection = job_block(self.workflow, "coverage-collection")
        check = step_block(collection, "Verify path-policy workflow contract")
        self.assertIn(
            "python3 .github/tests/path_policy_workflow_contract_tests.py",
            check,
        )


if __name__ == "__main__":
    unittest.main()
