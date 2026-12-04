"""Verify Issue 780 receipts retain their wire format and reject incomplete evidence."""

import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


REPOSITORY = Path(__file__).resolve().parents[2]
TESTS = Path(__file__).resolve().parent
DEFINITION_PATH = REPOSITORY / ".github" / "studies" / "issue-780" / "definition.json"
RECEIPT_SCRIPT = DEFINITION_PATH.with_name("receipt.py")
QUALIFY_SCRIPT = DEFINITION_PATH.with_name("qualify.py")

if str(TESTS) not in sys.path:
    sys.path.insert(0, str(TESTS))

from evidence_study_quality_tests import write_qualification_fixture


def write_json(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value), encoding="utf-8")


def write_receipt_inputs(root, definition, *, pair, closed_obligations=None, artifacts=None):
    plan_digest = definition["baselinePlanDigest"]
    if closed_obligations is None:
        closed_obligations = ["package-checks-0", "package-checks-1", "package-checks-2"]
    write_json(root / "plan" / "evidence-plan.json", {"PlanDigest": plan_digest})
    write_json(
        root / "plan" / "selection.json",
        {
            "producerIds": ["package-checks"],
            "requiresPackageChecks": True,
            "requiresCoverage": False,
            "requiresNativeCoverage": False,
        },
    )
    write_json(root / "changes" / "source-state.json", {"sourceDigest": definition["sourceDigest"]})
    (root / "policy.json").write_bytes(b"receipt policy fixture\n")

    if artifacts is None:
        artifacts = [
            {"LogicalName": "package-manifest", "RelativePath": "proof/package-artifact-manifest.json"},
            {"LogicalName": "package-report", "RelativePath": "proof/package-validation-report.md"},
            {"LogicalName": "result", "RelativePath": "proof/result.json"},
            {"LogicalName": "transcript", "RelativePath": "proof/transcript.json"},
        ]
    write_json(
        root / "proof" / "evidence-manifest.json",
        {
            "PlanDigest": plan_digest,
            "ClaimKind": "TargetedComplete",
            "ExecutionVerdict": "Passed",
            "Eligibility": "PullRequestGate",
            "SelectedObligationIds": closed_obligations,
            "ClosedObligationIds": closed_obligations,
            "UnmediatedObligationIds": [],
            "ReuseCount": 0,
            "Metrics": {
                "CleanupCompleted": True,
                "ResourceReadinessMilliseconds": 0,
                "CleanupMilliseconds": 12,
            },
            "ResourceResults": [],
            "ProducerResults": [{"ProducerId": "package-checks", "Artifacts": artifacts}],
        },
    )
    write_json(
        root / "proof" / "artifacts" / "package-checks" / "proof" / "transcript.json",
        [
            {"Stage": "gate", "ExitCode": 0},
            {"Stage": "verify", "ExitCode": 0},
            {"Stage": "verify-packages", "ExitCode": 0},
        ],
    )
    phase_lines = [
        "ASEVD_STUDY planner.plan.resolve 1.0",
        "ASEVD_STUDY planner.plan.write 2.0",
        "ASEVD_STUDY planner.run.resolve 3.0",
        "ASEVD_STUDY planner.run.write 4.0",
        "ASEVD_STUDY manifest.run.build 10.0",
        "ASEVD_STUDY manifest.run.write 11.0",
        "ASEVD_STUDY planner.run.replan 5.0",
        "ASEVD_STUDY planner.verify.resolve 6.0",
        "ASEVD_STUDY planner.verify.replan 7.0",
    ]
    (root / "phases").write_text("\n".join(phase_lines) + "\n", encoding="utf-8")

    return {
        **os.environ,
        "ARM": "baseline",
        "PAIR": str(pair),
        "STATE": "warm",
        "GITHUB_RUN_ID": "46171759317",
        "GITHUB_RUN_ATTEMPT": "1",
        "GITHUB_SHA": "747b30b762adc6b7b58f4c82e081c6b98a22049f",
        "WARM_SEED_SHA": "c" * 64,
        "ImageVersion": definition["runner"]["build"],
    }


class EvidenceProfileStudyReceiptTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.definition = json.loads(DEFINITION_PATH.read_text(encoding="utf-8"))

    def test_complete_receipt_preserves_sample_bytes_under_optimized_python(self):
        with tempfile.TemporaryDirectory(prefix="issue-780-receipt-") as temporary_directory:
            root = Path(temporary_directory)
            environment = write_receipt_inputs(root, self.definition, pair=1)
            completed = subprocess.run(
                [sys.executable, "-O", "-B", str(RECEIPT_SCRIPT), str(root), str(DEFINITION_PATH)],
                check=False,
                capture_output=True,
                text=True,
                env=environment,
                timeout=10,
            )

            self.assertEqual(0, completed.returncode, completed.stderr)
            expected = {
                "schemaVersion": 1,
                "run": 46171759317,
                "attempt": 1,
                "studySha": "747b30b762adc6b7b58f4c82e081c6b98a22049f",
                "head": self.definition["head"],
                "base": self.definition["base"],
                "arm": "baseline",
                "pair": 1,
                "state": "warm",
                "sourceDigest": self.definition["sourceDigest"],
                "policySha256": hashlib.sha256(b"receipt policy fixture\n").hexdigest(),
                "planDigest": self.definition["baselinePlanDigest"],
                "claim": "TargetedComplete",
                "resources": 0,
                "cleanupMs": 12,
                "resourceStartupMs": 0,
                "plannerMs": 28.0,
                "manifestMs": 21.0,
                "cacheSeedSha256": "c" * 64,
                "runnerImage": self.definition["runner"]["image"],
                "runnerImageVersion": self.definition["runner"]["build"],
                "sdk": self.definition["runner"]["sdk"],
                "selection": True,
                "node": self.definition["runner"]["node"],
                "pnpm": self.definition["runner"]["pnpm"],
                "aspire": self.definition["runner"]["aspire"],
            }
            self.assertEqual(
                json.dumps(expected, indent=2).encode("utf-8") + b"\n",
                (root / "sample.json").read_bytes(),
            )

    def test_missing_package_check_2_under_optimized_python_blocks_qualification(self):
        with tempfile.TemporaryDirectory(prefix="issue-780-receipt-gate-") as temporary_directory:
            probes, qualification_path, github_output, qualify_environment = write_qualification_fixture(
                Path(temporary_directory), self.definition
            )
            failed_probe = probes / "probe-warm-baseline-1"
            sample_path = failed_probe / "sample.json"
            sample_path.unlink()
            receipt_environment = write_receipt_inputs(
                failed_probe,
                self.definition,
                pair=0,
                closed_obligations=["package-checks-0", "package-checks-1"],
            )
            receipt_environment.update(
                {
                    "GITHUB_RUN_ID": qualify_environment["GITHUB_RUN_ID"],
                    "GITHUB_RUN_ATTEMPT": qualify_environment["GITHUB_RUN_ATTEMPT"],
                    "GITHUB_SHA": qualify_environment["GITHUB_SHA"],
                    "WARM_SEED_SHA": qualify_environment["SEED_SHA"],
                }
            )
            receipt = subprocess.run(
                [sys.executable, "-O", "-B", str(RECEIPT_SCRIPT), str(failed_probe), str(DEFINITION_PATH)],
                check=False,
                capture_output=True,
                text=True,
                env=receipt_environment,
                timeout=10,
            )

            self.assertNotEqual(0, receipt.returncode, receipt.stdout)
            self.assertIn("study-receipt-package-checks-obligations", receipt.stderr)
            self.assertFalse(sample_path.exists())

            qualification = subprocess.run(
                [sys.executable, "-B", str(QUALIFY_SCRIPT), str(probes), str(qualification_path)],
                check=False,
                capture_output=True,
                text=True,
                env=qualify_environment,
                timeout=10,
            )

            self.assertNotEqual(0, qualification.returncode, qualification.stdout)
            self.assertFalse(qualification_path.exists())
            self.assertEqual("", github_output.read_text(encoding="utf-8"))


    def test_baseline_receipt_uses_the_revised_ordinary_proof_inventory(self):
        with tempfile.TemporaryDirectory(prefix="issue-780-reference-receipt-") as directory:
            root = Path(directory)
            reference_path = root / "ordinary-reference.json"
            reference = json.loads(DEFINITION_PATH.with_name(reference_path.name).read_bytes())
            [ordinary] = [lane for lane in reference["ordinaryWorkflows"] if lane["scope"] == "packages"]
            [proof] = ordinary["proofs"]
            proof["planDigest"] = "d" * 64
            proof["closedObligations"].append("package-checks-3")
            proof["proofFiles"].append({"LogicalName": "additional-proof", "RelativePath": "proof/additional.txt"})
            write_json(reference_path, reference)
            definition_path = root / "definition.json"
            definition = {
                **self.definition,
                "baselinePlanDigest": proof["planDigest"],
                "ordinaryReferenceSha256": hashlib.sha256(reference_path.read_bytes()).hexdigest(),
            }
            write_json(definition_path, definition)

            environment = write_receipt_inputs(
                root, definition, pair=1, closed_obligations=proof["closedObligations"], artifacts=proof["proofFiles"],
            )
            command = [sys.executable, "-OB", str(RECEIPT_SCRIPT), str(root), str(definition_path)]
            receipt = subprocess.run(command, env=environment, capture_output=True, text=True, timeout=10)
            self.assertEqual(0, receipt.returncode, receipt.stderr)
            sample_path = root / "sample.json"
            self.assertTrue(sample_path.exists())
            sample_path.unlink()

            for artifacts in (
                proof["proofFiles"][:-1],
                [*proof["proofFiles"][:-1], {**proof["proofFiles"][-1], "RelativePath": "proof/renamed.txt"}],
            ):
                with self.subTest(artifacts=artifacts):
                    write_receipt_inputs(
                        root, definition, pair=1, closed_obligations=proof["closedObligations"], artifacts=artifacts,
                    )
                    rejected = subprocess.run(command, env=environment, capture_output=True, text=True, timeout=10)
                    self.assertNotEqual(0, rejected.returncode)
                    self.assertIn("study-receipt-package-checks-artifacts", rejected.stderr)
                    self.assertFalse(sample_path.exists())


if __name__ == "__main__":
    unittest.main(verbosity=2)
