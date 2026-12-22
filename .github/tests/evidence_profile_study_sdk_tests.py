#!/usr/bin/env python3
"""Exercise the setup outputs produced by the Issue 780 study arm script.

Run: python3 .github/tests/evidence_profile_study_sdk_tests.py
"""

from hashlib import sha1, sha256
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest


REPOSITORY = Path(__file__).resolve().parents[2]
ARM_SCRIPT = REPOSITORY / ".github" / "studies" / "issue-780" / "arm.sh"


def study_definition():
    definition = json.loads(ARM_SCRIPT.with_name("definition.json").read_bytes())
    return definition


def run_configure(definition, *, replay_receipt=None, ordinary_reference=None):
    with tempfile.TemporaryDirectory() as temporary:
        workspace = Path(temporary)
        definition_path = (
            workspace / "control" / ".github" / "studies" / "issue-780" / "definition.json"
        )
        definition_path.parent.mkdir(parents=True)
        definition_path.write_text(json.dumps(definition), encoding="utf-8")
        definition_path.with_name("ordinary-reference.json").write_bytes(
            ordinary_reference if ordinary_reference is not None
            else ARM_SCRIPT.with_name("ordinary-reference.json").read_bytes()
        )

        definition_path.with_name("untimed-replay-parity.json").write_bytes(
            replay_receipt if replay_receipt is not None else ARM_SCRIPT.with_name("untimed-replay-parity.json").read_bytes()
        )
        github_output = workspace / "github-output"
        github_output.touch()
        environment = os.environ.copy()
        environment.update(
            {
                "GITHUB_WORKSPACE": str(workspace),
                "GITHUB_OUTPUT": str(github_output),
                "RUNNER_TEMP": str(workspace),
            }
        )
        result = subprocess.run(
            ["bash", str(ARM_SCRIPT), "configure"],
            check=False,
            capture_output=True,
            text=True,
            env=environment,
            timeout=10,
        )
        return result, github_output.read_text(encoding="utf-8").splitlines()


class EvidenceProfileStudySdkTests(unittest.TestCase):
    def test_configure_emits_sdk_from_definition(self):
        definition = study_definition()
        definition["runner"].update(sdk="9.0.123", node="21.2.3", pnpm="8.7.6", aspire="7.4.5")
        replay = json.loads(ARM_SCRIPT.with_name("untimed-replay-parity.json").read_bytes())
        replay.update(schemaVersion=2, ordinaryReferenceSha256=definition["ordinaryReferenceSha256"])
        workflow = (REPOSITORY / ".github/workflows/evidence-profile-replay.yml").read_bytes()
        replay["replayWorkflowBlob"] = sha1(f"blob {len(workflow)}\0".encode() + workflow).hexdigest()
        for facts in replay["runnerFacts"].values():
            facts["toolchain"].update(dotnet="9.0.123", node="21.2.3", pnpm="8.7.6", aspire="7.4.5")
        replay_receipt = json.dumps(replay).encode()
        definition["priorUntimedReplayReportSha256"] = sha256(replay_receipt).hexdigest()

        result, output_lines = run_configure(definition, replay_receipt=replay_receipt)

        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(
            [
                f"fixture={definition['head']}",
                "sdk=9.0.123",
                "node=21.2.3",
                "pnpm=8.7.6",
                "aspire=7.4.5",
                'states=["warm","cold"]',
            ],
            output_lines,
        )

    def test_configure_reports_an_incomplete_sdk_definition(self):
        definition = study_definition()
        definition["runner"]["sdk"] = None

        result, output_lines = run_configure(definition)

        self.assertNotEqual(0, result.returncode)
        self.assertIn("study toolchain definition is incomplete", result.stderr)
        self.assertEqual([], output_lines)

    def test_configure_rejects_invalid_schedule_without_writing_outputs(self):
        for field, value, reason in (
            ("pairsPerState", 129, "study-pair-count"),
            ("minimumSuccessfulPairsPerState", 19, "study-minimum-pair-count"),
            ("states", ["cold", "warm"], "study-states"),
            ("pairOrder", {"odd": "baseline", "even": "baseline"}, "study-pair-order"),
        ):
            with self.subTest(field=field):
                definition = study_definition()
                definition[field] = value

                result, output_lines = run_configure(definition)

                self.assertNotEqual(0, result.returncode)
                self.assertIn(reason, result.stderr)
                self.assertEqual([], output_lines)


    def test_configure_rejects_old_replay_after_the_ordinary_reference_is_repinned(self):
        definition = study_definition()
        reference = json.loads(ARM_SCRIPT.with_name("ordinary-reference.json").read_bytes())
        package = next(lane for lane in reference["ordinaryWorkflows"] if lane["scope"] == "packages")
        step = next(step for step in package["jobs"][0]["steps"] if step["name"] == "Verify web assets")
        step["conclusion"] = "skipped"
        updated_reference = json.dumps(reference).encode()
        definition["ordinaryReferenceSha256"] = sha256(updated_reference).hexdigest()

        result, output_lines = run_configure(definition, ordinary_reference=updated_reference)

        self.assertNotEqual(0, result.returncode)
        self.assertIn("study-replay-reference-digest", result.stderr)
        self.assertEqual([], output_lines)

    def test_configure_rejects_duplicate_provider_steps_without_writing_outputs(self):
        definition = study_definition()
        definition["jobSteps"]["postSteps"].append("Complete job")

        result, output_lines = run_configure(definition)

        self.assertNotEqual(0, result.returncode)
        self.assertIn("study-job-post-steps", result.stderr)
        self.assertEqual([], output_lines)

    def test_configure_rejects_an_unbound_ordinary_reference_without_writing_outputs(self):
        for field, reason in (
            ("ordinaryReferenceSha256", "ordinary-reference-digest"),
            ("baselinePlanDigest", "study-ordinary-reference-package-plan"),
            ("coveragePlanDigest", "study-ordinary-reference-coverage-plan"),
            ("nativePlanDigest", "study-ordinary-reference-native-plan"),
        ):
            with self.subTest(field=field):
                definition = study_definition()
                definition[field] = "0" * 64

                result, output_lines = run_configure(definition)

                self.assertNotEqual(0, result.returncode)
                self.assertIn(reason, result.stderr)
                self.assertEqual([], output_lines)


if __name__ == "__main__":
    unittest.main(verbosity=2)
