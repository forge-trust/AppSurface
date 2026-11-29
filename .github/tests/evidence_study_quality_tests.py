import copy
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


SCRIPTS = Path(__file__).resolve().parents[1] / "scripts"
sys.path.insert(0, str(SCRIPTS))

from evidence_ci_artifacts import InvalidEvidence
from evidence_study_quality import build_pair_matrix, build_quality, validate_quality


DEFINITION_PATH = Path(__file__).resolve().parents[1] / "studies" / "issue-780" / "definition.json"


def observations(first_case, package_cases):
    return {
        "PR #960": first_case,
        "package-index": list(package_cases),
        "mixed": list(package_cases),
        "fallback": list(package_cases),
        "no-evidence": [],
    }


class EvidenceStudyQualityTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.definition = json.loads(DEFINITION_PATH.read_text())

    def build_quality(self):
        return build_quality(
            self.definition,
            observations(["package-checks"], ["package-checks"]),
            observations([], ["package-checks"]),
        )

    def test_quality_preserves_review_wire_shape_and_derives_counts(self):
        quality = self.build_quality()

        self.assertEqual(11, quality["requiredRisks"])
        self.assertEqual(0, quality["baselineMissedRisks"])
        self.assertEqual(0, quality["candidateMissedRisks"])
        self.assertEqual(1, quality["baselineUnnecessarySelections"])
        self.assertEqual(4, quality["baselineSelectedChecks"])
        self.assertEqual(0, quality["candidateUnnecessarySelections"])
        self.assertEqual(3, quality["candidateSelectedChecks"])
        self.assertEqual(
            {
                "case", "requiredRisks", "allowedPackageChecks", "baselinePackageChecks",
                "candidatePackageChecks",
            },
            set(quality["reviews"][0]),
        )
        self.assertEqual([], quality["reviews"][0]["candidatePackageChecks"])
        self.assertEqual(self.definition["knownRegression"], quality["knownRegression"])
        self.assertEqual(
            self.definition["selectionQuality"]["retainedChecks"], quality["retainedChecks"]
        )
        self.assertEqual(quality, validate_quality(quality, self.definition))

    def test_missing_package_selection_counts_all_three_assertion_risks(self):
        quality = build_quality(
            self.definition,
            observations(["package-checks"], ["package-checks"]),
            observations([], []),
        )

        self.assertEqual(9, quality["candidateMissedRisks"])
        self.assertEqual(0, quality["candidateSelectedChecks"])
        self.assertEqual(0, quality["candidateUnnecessarySelections"])

    def test_unreviewed_selected_family_is_unnecessary_and_does_not_cover_risks(self):
        quality = build_quality(
            self.definition,
            observations([], ["package-checks"]),
            observations([], ["alternate-check"]),
        )

        self.assertEqual(9, quality["candidateMissedRisks"])
        self.assertEqual(3, quality["candidateUnnecessarySelections"])
        self.assertEqual(3, quality["candidateSelectedChecks"])

    def test_rejects_changed_review_metadata_and_inconsistent_counts(self):
        quality = self.build_quality()
        changed_review = copy.deepcopy(quality)
        changed_review["reviews"][1]["requiredRisks"].pop()
        with self.assertRaises(InvalidEvidence):
            validate_quality(changed_review, self.definition)

        changed_count = copy.deepcopy(quality)
        changed_count["candidateSelectedChecks"] += 1
        with self.assertRaises(InvalidEvidence):
            validate_quality(changed_count, self.definition)

    def test_rejects_duplicate_observations_and_missing_retained_evidence(self):
        duplicate = observations([], ["package-checks"])
        duplicate["fallback"] = ["package-checks", "package-checks"]
        with self.assertRaises(InvalidEvidence):
            build_quality(
                self.definition,
                observations([], ["package-checks"]),
                duplicate,
            )

        definition = copy.deepcopy(self.definition)
        definition["selectionQuality"]["retainedChecks"]["releaseContractPassed"] = False
        with self.assertRaises(InvalidEvidence):
            build_quality(
                definition,
                observations([], ["package-checks"]),
                observations([], ["package-checks"]),
            )

    def test_paired_matrix_uses_definition_states_count_and_alternating_order(self):
        matrix = build_pair_matrix(self.definition)

        self.assertEqual(48, len(matrix))
        self.assertEqual(
            [
                {"state": "warm", "pair": 1, "first": "baseline", "second": "candidate"},
                {"state": "warm", "pair": 2, "first": "candidate", "second": "baseline"},
                {"state": "warm", "pair": 3, "first": "baseline", "second": "candidate"},
            ],
            matrix[:3],
        )
        self.assertEqual("cold", matrix[24]["state"])

    def test_fallback_review_pins_conservative_profile_and_native_coverage(self):
        fallback = next(
            case for case in self.definition["selectionQuality"]["cases"] if case["case"] == "fallback"
        )

        self.assertEqual("native-acceptance", fallback["expectedProfileId"])
        self.assertTrue(fallback["expectedRequiresNativeCoverage"])

    def test_qualification_accepts_real_fallback_native_coverage_and_emits_matrix(self):
        with tempfile.TemporaryDirectory(prefix="issue-780-qualification-") as temporary_directory:
            root = Path(temporary_directory)
            probes = root / "probes"
            probes.mkdir()
            output = root / "qualification.json"
            github_output = root / "github-output"
            github_output.write_text("")
            run_id = "46171759317"
            attempt = "1"
            study_sha = "747b30b762adc6b7b58f4c82e081c6b98a22049f"
            seed_sha = "c" * 64

            for state in self.definition["states"]:
                for arm in ("baseline", "candidate"):
                    probe = probes / f"probe-{state}-{arm}-{attempt}"
                    probe.mkdir()
                    plan_digest = self.definition["baselinePlanDigest"] if arm == "baseline" else "b" * 64
                    sample = {
                        "qualificationOnly": True,
                        "pair": 0,
                        "arm": arm,
                        "state": state,
                        "run": int(run_id),
                        "attempt": int(attempt),
                        "studySha": study_sha,
                        "cacheSeedSha256": seed_sha if state == "warm" else None,
                        "head": self.definition["head"],
                        "base": self.definition["base"],
                        "sourceDigest": self.definition["sourceDigest"],
                        "runnerImageVersion": self.definition["runner"]["build"],
                        "sdk": self.definition["runner"]["sdk"],
                        "policySha256": self.definition["baselinePolicySha256"] if arm == "baseline" else "a" * 64,
                        "planDigest": plan_digest,
                        "claim": "TargetedComplete" if arm == "baseline" else "NoEvidenceRequired",
                        "selection": arm == "baseline",
                    }
                    (probe / "sample.json").write_text(json.dumps(sample))
                    selections = []
                    for case in self.definition["selectionQuality"]["cases"]:
                        case_name = case["case"]
                        selected = (
                            ["package-checks"]
                            if case_name in {"package-index", "mixed", "fallback"}
                            or (case_name == "PR #960" and arm == "baseline")
                            else []
                        )
                        selections.append({
                            "case": case_name,
                            "scope": "packages",
                            "profileId": case.get("expectedProfileId", "reviewed-profile"),
                            "requiresPackage": False,
                            "hasProducers": bool(selected),
                            "requiresCoverage": False,
                            "requiresNativeCoverage": case_name == "fallback",
                            "requiresPackageChecks": "package-checks" in selected,
                            "producerIds": selected,
                        })
                    (probe / "quality.json").write_text(
                        json.dumps({"planDigest": plan_digest, "selections": selections})
                    )

            qualify_path = Path(__file__).resolve().parents[1] / "studies" / "issue-780" / "qualify.py"
            completed = subprocess.run(
                [sys.executable, str(qualify_path), str(probes), str(output)],
                check=False,
                capture_output=True,
                text=True,
                env={
                    **os.environ,
                    "GITHUB_RUN_ID": run_id,
                    "GITHUB_RUN_ATTEMPT": attempt,
                    "GITHUB_SHA": study_sha,
                    "SEED_SHA": seed_sha,
                    "GITHUB_OUTPUT": str(github_output),
                },
            )
            self.assertEqual(0, completed.returncode, completed.stderr)
            qualification = json.loads(output.read_text())
            quality = qualification["selectionQuality"]
            self.assertEqual(11, quality["requiredRisks"])
            self.assertEqual(1, quality["baselineUnnecessarySelections"])
            self.assertEqual(4, quality["baselineSelectedChecks"])
            self.assertEqual(3, quality["candidateSelectedChecks"])
            self.assertEqual(0, quality["candidateMissedRisks"])
            matrix_line = next(
                line for line in github_output.read_text().splitlines() if line.startswith("matrix=")
            )
            matrix = json.loads(matrix_line.removeprefix("matrix="))
            self.assertEqual(48, len(matrix))
            self.assertEqual("baseline", matrix[0]["first"])
            self.assertEqual("candidate", matrix[1]["first"])

            fallback_quality = probes / f"probe-warm-baseline-{attempt}" / "quality.json"
            fallback = json.loads(fallback_quality.read_text())
            fallback_row = next(
                row for row in fallback["selections"] if row["case"] == "fallback"
            )
            fallback_row["requiresNativeCoverage"] = False
            fallback_quality.write_text(json.dumps(fallback))
            rejected = subprocess.run(
                [sys.executable, str(qualify_path), str(probes), str(output)],
                check=False,
                capture_output=True,
                text=True,
                env={
                    **os.environ,
                    "GITHUB_RUN_ID": run_id,
                    "GITHUB_RUN_ATTEMPT": attempt,
                    "GITHUB_SHA": study_sha,
                    "SEED_SHA": seed_sha,
                    "GITHUB_OUTPUT": str(github_output),
                },
            )
            self.assertNotEqual(0, rejected.returncode)
            self.assertIn("selection-quality-observation-selection", rejected.stderr)


if __name__ == "__main__":
    unittest.main()
