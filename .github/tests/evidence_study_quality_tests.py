import copy
from dataclasses import FrozenInstanceError
from hashlib import sha1, sha256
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
from evidence_study_quality import build_quality, validate_quality
from evidence_study_replay import (
    PILOT_UPLOAD_WORKFLOW_BLOB, PILOT_WORKFLOW_BLOBS, validate_study_replay,
)
from evidence_study_schedule import ARMS, STATES, parse_schedule


DEFINITION_PATH = Path(__file__).resolve().parents[1] / "studies" / "issue-780" / "definition.json"


def observations(first_case, package_cases):
    return {
        "PR #960": first_case,
        "package-index": list(package_cases),
        "mixed": list(package_cases),
        "fallback": list(package_cases),
        "no-evidence": [],
    }


def write_qualification_fixture(root, definition):
    probes = root / "probes"
    probes.mkdir()
    output = root / "qualification.json"
    github_output = root / "github-output"
    github_output.write_text("")
    run_id = "46171759317"
    attempt = "1"
    study_sha = "747b30b762adc6b7b58f4c82e081c6b98a22049f"
    seed_sha = "c" * 64

    for state in definition["states"]:
        for arm in ("baseline", "candidate"):
            probe = probes / f"probe-{state}-{arm}-{attempt}"
            probe.mkdir()
            plan_digest = definition["baselinePlanDigest"] if arm == "baseline" else "b" * 64
            sample = {
                "schemaVersion": 1,
                "qualificationOnly": True,
                "pair": 0,
                "arm": arm,
                "state": state,
                "run": int(run_id),
                "attempt": int(attempt),
                "studySha": study_sha,
                "cacheSeedSha256": seed_sha if state == "warm" else None,
                "head": definition["head"],
                "base": definition["base"],
                "sourceDigest": definition["sourceDigest"],
                "resources": 0,
                "runnerImage": definition["runner"]["image"],
                "runnerImageVersion": definition["runner"]["build"],
                "sdk": definition["runner"]["sdk"],
                **{tool: definition["runner"][tool] if arm == "baseline" else None
                   for tool in ("node", "pnpm", "aspire")},
                "policySha256": definition[f"{arm}PolicySha256"],
                "planDigest": plan_digest,
                "claim": "TargetedComplete" if arm == "baseline" else "NoEvidenceRequired",
                "selection": arm == "baseline",
            }
            (probe / "sample.json").write_text(json.dumps(sample))
            selections = []
            for case in definition["selectionQuality"]["cases"]:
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

    env = {
        **os.environ,
        "GITHUB_RUN_ID": run_id,
        "GITHUB_RUN_ATTEMPT": attempt,
        "GITHUB_SHA": study_sha,
        "SEED_SHA": seed_sha,
        "GITHUB_OUTPUT": str(github_output),
    }
    return probes, output, github_output, env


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

    def test_schedule_builds_existing_matrix_shape_with_ordered_domain(self):
        definition = copy.deepcopy(self.definition)
        definition["pairsPerState"] = 20
        definition["minimumSuccessfulPairsPerState"] = 20
        schedule = parse_schedule(definition)
        matrix = schedule.matrix()

        self.assertEqual(STATES, schedule.states)
        self.assertEqual(20, schedule.pairs_per_state)
        self.assertEqual(20, schedule.minimum_pairs)
        self.assertEqual(40, len(matrix))
        self.assertEqual(
            [
                {"state": "warm", "pair": 1, "first": "baseline", "second": "candidate"},
                {"state": "warm", "pair": 2, "first": "candidate", "second": "baseline"},
                {"state": "warm", "pair": 3, "first": "baseline", "second": "candidate"},
            ],
            matrix[:3],
        )
        self.assertEqual("cold", matrix[20]["state"])
        self.assertEqual(("baseline", "candidate"), schedule.arms_for(1))
        self.assertEqual(("candidate", "baseline"), schedule.arms_for(2))
        with self.assertRaises(FrozenInstanceError):
            schedule.pairs_per_state = 24

    def test_schedule_rejects_invalid_states_counts_and_pair_order(self):
        invalid_definitions = []
        for states in (["cold", "warm"], ["warm", "warm"], ["warm", True, "cold"]):
            definition = copy.deepcopy(self.definition)
            definition["states"] = states
            invalid_definitions.append(definition)
        for pair_count in (19, 129, True, 20.0):
            definition = copy.deepcopy(self.definition)
            definition["pairsPerState"] = pair_count
            invalid_definitions.append(definition)
        for minimum_pairs in (19, 25, True, 20.0):
            definition = copy.deepcopy(self.definition)
            definition["pairsPerState"] = 24
            definition["minimumSuccessfulPairsPerState"] = minimum_pairs
            invalid_definitions.append(definition)
        for pair_order in (
            {"odd": "baseline", "even": "baseline"},
            {"odd": "baseline", "even": "candidate", "extra": "baseline"},
            {"odd": True, "even": "candidate"},
        ):
            definition = copy.deepcopy(self.definition)
            definition["pairOrder"] = pair_order
            invalid_definitions.append(definition)

        for definition in invalid_definitions:
            with self.subTest(definition=definition):
                with self.assertRaises(InvalidEvidence):
                    parse_schedule(definition)

    def test_schedule_rejects_unsafe_pair_positions_and_supports_reversed_order(self):
        definition = copy.deepcopy(self.definition)
        definition["pairOrder"] = {"odd": "candidate", "even": "baseline"}
        schedule = parse_schedule(definition)

        self.assertEqual(("candidate", "baseline"), schedule.arms_for(1))
        self.assertEqual(("baseline", "candidate"), ARMS)
        for position in (True, 0, -1, 25, 1.0, "1", None):
            with self.subTest(position=position):
                with self.assertRaises(InvalidEvidence):
                    schedule.arms_for(position)

    def test_fallback_review_pins_conservative_profile_and_native_coverage(self):
        fallback = next(
            case for case in self.definition["selectionQuality"]["cases"] if case["case"] == "fallback"
        )

        self.assertEqual("native-acceptance", fallback["expectedProfileId"])
        self.assertTrue(fallback["expectedRequiresNativeCoverage"])

    def test_qualification_accepts_real_fallback_native_coverage_and_emits_matrix(self):
        with tempfile.TemporaryDirectory(prefix="issue-780-qualification-") as temporary_directory:
            probes, output, github_output, env = write_qualification_fixture(
                Path(temporary_directory), self.definition
            )
            command = [sys.executable, "-B", str(DEFINITION_PATH.with_name("qualify.py")), str(probes), str(output)]
            completed = subprocess.run(command, check=False, capture_output=True, text=True, env=env)
            self.assertEqual(0, completed.returncode, completed.stderr)
            qualification = json.loads(output.read_text())
            self.assertEqual(self.definition["candidatePolicySha256"], qualification["candidatePolicySha256"])
            self.assertIn(f"policy={self.definition['candidatePolicySha256']}", github_output.read_text().splitlines())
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

            fallback_quality = probes / f"probe-warm-baseline-{env['GITHUB_RUN_ATTEMPT']}" / "quality.json"
            fallback = json.loads(fallback_quality.read_text())
            fallback_row = next(
                row for row in fallback["selections"] if row["case"] == "fallback"
            )
            fallback_row["requiresNativeCoverage"] = False
            fallback_quality.write_text(json.dumps(fallback))
            rejected = subprocess.run(command, check=False, capture_output=True, text=True, env=env)
            self.assertNotEqual(0, rejected.returncode)
            self.assertIn("selection-quality-observation-selection", rejected.stderr)

    def test_qualification_rejects_a_duplicate_probe_field_before_emitting_a_matrix(self):
        with tempfile.TemporaryDirectory(prefix="issue-780-qualification-") as temporary:
            probes, output, github_output, env = write_qualification_fixture(Path(temporary), self.definition)
            sample_path = probes / "probe-warm-baseline-1/sample.json"
            original = sample_path.read_text()
            duplicate = original.replace('"node":', '"node": "0.0.0", "node":', 1)
            self.assertNotEqual(original, duplicate)
            sample_path.write_text(duplicate)

            completed = subprocess.run(
                [sys.executable, "-OB", str(DEFINITION_PATH.with_name("qualify.py")), str(probes), str(output)],
                env=env, capture_output=True, text=True, timeout=10,
            )

            self.assertNotEqual(0, completed.returncode)
            self.assertIn("duplicate-json-key", completed.stderr)
            self.assertFalse(output.exists())
            self.assertEqual("", github_output.read_text())

    def test_optimized_qualification_rejects_mismatched_probe_without_emitting_receipt_or_matrix(self):
        mutations = (
            ("schemaVersion", True, "qualification-probe-schema-version"),
            ("schemaVersion", 2, "qualification-probe-schema-version"),
            ("qualificationOnly", False, "qualification-probe-mode"),
            ("pair", False, "qualification-probe-mode"),
            ("arm", "candidate", "qualification-probe-arm-state"),
            ("run", 0, "qualification-probe-attempt"),
            ("cacheSeedSha256", None, "qualification-probe-cache-seed"),
            ("head", "0" * 40, "qualification-probe-revision"),
            ("sourceDigest", "0" * 64, "qualification-probe-source"),
            ("resources", 1, "qualification-probe-resources"),
            ("runnerImage", "other-image", "qualification-probe-runner"),
            ("runnerImageVersion", "other-runner", "qualification-probe-runner"),
            ("sdk", "0.0.0", "qualification-probe-sdk"),
            ("node", "0.0.0", "qualification-probe-baseline-toolchain"),
            ("policySha256", "0" * 64, "qualification-baseline-policy"),
            ("planDigest", "0" * 64, "qualification-baseline-plan"),
            ("claim", "NoEvidenceRequired", "qualification-baseline-claim"),
        )
        with tempfile.TemporaryDirectory(prefix="issue-780-qualification-") as temporary_directory:
            probes, output, github_output, env = write_qualification_fixture(
                Path(temporary_directory), self.definition
            )
            sample_path = probes / f"probe-warm-baseline-{env['GITHUB_RUN_ATTEMPT']}" / "sample.json"
            sample = json.loads(sample_path.read_text())
            quality_path = sample_path.with_name("quality.json")
            quality = json.loads(quality_path.read_text())
            command = [sys.executable, "-OB", str(DEFINITION_PATH.with_name("qualify.py")), str(probes), str(output)]

            for key, value, reason in mutations:
                with self.subTest(key=key):
                    probe = {**sample, key: value}
                    sample_path.write_text(json.dumps(probe))
                    quality_path.write_text(json.dumps({**quality, "planDigest": probe["planDigest"]}))
                    rejected = subprocess.run(command, check=False, capture_output=True, text=True, env=env)
                    self.assertNotEqual(0, rejected.returncode)
                    self.assertIn(reason, rejected.stderr)
                    self.assertFalse(output.exists())
                    self.assertEqual("", github_output.read_text())


    def test_qualification_rejects_matching_candidate_probes_with_unpinned_policy(self):
        with tempfile.TemporaryDirectory(prefix="issue-780-qualification-") as temporary_directory:
            probes, output, github_output, env = write_qualification_fixture(
                Path(temporary_directory), self.definition
            )
            for state in STATES:
                sample_path = probes / f"probe-{state}-candidate-{env['GITHUB_RUN_ATTEMPT']}" / "sample.json"
                sample = json.loads(sample_path.read_text())
                sample["policySha256"] = "0" * 64
                sample_path.write_text(json.dumps(sample))

            command = [sys.executable, "-OB", str(DEFINITION_PATH.with_name("qualify.py")), str(probes), str(output)]
            rejected = subprocess.run(command, check=False, capture_output=True, text=True, env=env)
            self.assertNotEqual(0, rejected.returncode)
            self.assertIn("qualification-candidate-policy", rejected.stderr)
            self.assertFalse(output.exists())
            self.assertEqual("", github_output.read_text())


    def test_qualification_rejects_invalid_or_drifting_candidate_plan(self):
        for plan, reason in (
            ("not-a-digest", "qualification-candidate-plan"),
            ("d" * 64, "qualification-candidate-plan-drift"),
        ):
            with self.subTest(plan=plan), tempfile.TemporaryDirectory(
                prefix="issue-780-qualification-"
            ) as temporary_directory:
                probes, output, github_output, env = write_qualification_fixture(
                    Path(temporary_directory), self.definition
                )
                probe = probes / f"probe-cold-candidate-{env['GITHUB_RUN_ATTEMPT']}"
                for file_name in ("sample.json", "quality.json"):
                    path = probe / file_name
                    value = json.loads(path.read_text())
                    path.write_text(json.dumps({**value, "planDigest": plan}))

                command = [sys.executable, "-OB", str(DEFINITION_PATH.with_name("qualify.py")), str(probes), str(output)]
                rejected = subprocess.run(command, check=False, capture_output=True, text=True, env=env)
                self.assertNotEqual(0, rejected.returncode)
                self.assertTrue(rejected.stderr.rstrip().endswith(f": {reason}"), rejected.stderr)
                self.assertFalse(output.exists())
                self.assertEqual("", github_output.read_text())


    def test_pilot_workflow_upload_is_the_only_reviewed_change(self):
        workflow = (SCRIPTS.parent / "workflows/evidence-profile-replay.yml").read_bytes()
        upload_line = (
            b"            ${{ runner.temp }}/package-evidence-*/package-checks/artifacts/"
            b"docs-package-consumer-proof.likec4.*\n"
        )

        def workflow_blob(data):
            return sha1(f"blob {len(data)}\0".encode() + data).hexdigest()

        self.assertEqual(1, workflow.count(upload_line))
        previous = workflow.replace(upload_line, b"", 1)
        self.assertEqual(PILOT_WORKFLOW_BLOBS[1], workflow_blob(previous))
        self.assertEqual(PILOT_UPLOAD_WORKFLOW_BLOB, workflow_blob(workflow))

        receipt_bytes = DEFINITION_PATH.with_name("untimed-replay-parity.json").read_bytes()
        validate_study_replay(self.definition, receipt_bytes, previous)
        validate_study_replay(self.definition, receipt_bytes, workflow)
        for altered in (workflow + b"\n# unrelated change\n", previous + upload_line):
            with self.subTest(blob=workflow_blob(altered)):
                with self.assertRaisesRegex(InvalidEvidence, "study-replay-workflow"):
                    validate_study_replay(self.definition, receipt_bytes, altered)

    def test_pilot_workflow_transition_requires_original_run_and_attempt(self):
        workflow = (SCRIPTS.parent / "workflows/evidence-profile-replay.yml").read_bytes()
        upload_line = (
            b"            ${{ runner.temp }}/package-evidence-*/package-checks/artifacts/"
            b"docs-package-consumer-proof.likec4.*\n"
        )
        receipt = json.loads(DEFINITION_PATH.with_name("untimed-replay-parity.json").read_bytes())
        for field, value in (("replayRun", 46169069580), ("replayAttempt", 2)):
            for candidate in (workflow, workflow.replace(upload_line, b"", 1)):
                with self.subTest(field=field, current_blob=sha1(candidate).hexdigest()):
                    definition = copy.deepcopy(self.definition)
                    definition["priorUntimedReplayRun" if field == "replayRun" else "priorUntimedReplayAttempt"] = value
                    changed = {
                        **receipt, "schemaVersion": 2, field: value,
                        "ordinaryReferenceSha256": definition["ordinaryReferenceSha256"],
                    }
                    receipt_bytes = json.dumps(changed).encode()
                    definition["priorUntimedReplayReportSha256"] = sha256(receipt_bytes).hexdigest()
                    with self.assertRaisesRegex(InvalidEvidence, "study-replay-workflow"):
                        validate_study_replay(definition, receipt_bytes, candidate)

    def test_upload_transition_requires_archived_receipt_digest(self):
        workflow = (SCRIPTS.parent / "workflows/evidence-profile-replay.yml").read_bytes()
        receipt = json.loads(DEFINITION_PATH.with_name("untimed-replay-parity.json").read_bytes())
        definition = copy.deepcopy(self.definition)
        receipt["schemaVersion"] = 2
        receipt["ordinaryReferenceSha256"] = definition["ordinaryReferenceSha256"]
        receipt_bytes = json.dumps(receipt).encode()
        definition["priorUntimedReplayReportSha256"] = sha256(receipt_bytes).hexdigest()
        with self.assertRaisesRegex(InvalidEvidence, "study-replay-workflow"):
            validate_study_replay(definition, receipt_bytes, workflow)
        upload_line = (
            b"            ${{ runner.temp }}/package-evidence-*/package-checks/artifacts/"
            b"docs-package-consumer-proof.likec4.*\n"
        )
        validate_study_replay(definition, receipt_bytes, workflow.replace(upload_line, b"", 1))

    def test_qualification_requires_a_current_digest_pinned_replay_receipt(self):
        reference = DEFINITION_PATH.with_name("untimed-replay-parity.json")
        cases = (
            ("archived-pilot", None, None),
            ("current-workflow", None, None),
            ("legacy-reference-changed", "study-replay-reference-digest", None),
            ("legacy-repinned", "study-replay-reference-digest", {"schemaVersion": 1}),
            ("reference-changed", "study-replay-reference-digest", None),
            ("reference-missing", "study-replay-reference-digest", {"ordinaryReferenceSha256": None}),
            ("missing", "study-replay-receipt-unavailable", None),
            ("bytes", "study-replay-receipt-digest", None),
            ("missing-pin", "study-replay-receipt-pin", None),
            ("ordinary-attempt", "study-replay-attempt", {"ordinaryAttempt": 2}),
            ("replay-attempt", "study-replay-attempt", {"replayAttempt": 2}),
            ("fixture", "study-replay-fixture", {"fixtureHead": "0" * 40}),
            ("package-plan", "study-replay-plans", {"replayPackagePlan": "0" * 64}),
            ("sibling-plan", "study-replay-plans", {"siblingPlans": {}}),
            ("runner", "study-replay-runner", {"runnerFacts": {}}),
            ("mismatch", "study-replay-parity", {"mismatches": [{"field": "package-plan"}]}),
            ("failed", "study-replay-parity", {"parityVerified": False}),
            ("timed", "study-replay-receipt-shape", {"timingSamplesAdmitted": 1}),
            ("schema-bool", "study-replay-receipt-shape", {"schemaVersion": True}),
            ("duplicate-parity", "duplicate-json-key", {}),
            ("invalid-json", "study-replay-receipt-shape", None),
            ("missing-workflow", "study-replay-workflow-unavailable", None),
            ("workflow", "study-replay-workflow", None),
        )
        for case, reason, update in cases:
            with self.subTest(case=case), tempfile.TemporaryDirectory(prefix="issue-780-replay-gate-") as directory:
                root = Path(directory)
                github = root / ".github"
                study = github / "studies/issue-780"
                study.mkdir(parents=True)
                (github / "scripts").symlink_to(SCRIPTS, target_is_directory=True)
                (github / "workflows").mkdir()
                workflow = github / "workflows/evidence-profile-replay.yml"
                workflow_bytes = (SCRIPTS.parent / "workflows" / workflow.name).read_bytes()
                if case == "workflow":
                    workflow_bytes += b"\n# altered replay workflow\n"
                if case != "missing-workflow":
                    workflow.write_bytes(workflow_bytes)
                qualifier = study / "qualify.py"
                qualifier.write_bytes(DEFINITION_PATH.with_name("qualify.py").read_bytes())

                definition = copy.deepcopy(self.definition)
                receipt_bytes = reference.read_bytes()
                if case == "bytes":
                    receipt_bytes += b" "
                elif case == "missing-pin":
                    del definition["priorUntimedReplayReportSha256"]
                elif case == "invalid-json":
                    receipt_bytes = b'{"parityVerified":'
                    definition["priorUntimedReplayReportSha256"] = sha256(receipt_bytes).hexdigest()
                elif case in {"current-workflow", "reference-changed"} or update is not None:
                    blob = sha1(f"blob {len(workflow_bytes)}\0".encode() + workflow_bytes).hexdigest()
                    receipt = {
                        **json.loads(receipt_bytes), "schemaVersion": 2, "replayWorkflowBlob": blob,
                        "ordinaryReferenceSha256": definition["ordinaryReferenceSha256"], **(update or {}),
                    }
                    if case == "legacy-repinned":
                        del receipt["ordinaryReferenceSha256"]
                    receipt_bytes = json.dumps(receipt).encode()
                    if case == "duplicate-parity":
                        receipt_bytes = receipt_bytes.replace(
                            b'"parityVerified": true', b'"parityVerified": false, "parityVerified": true',
                        )
                    definition["priorUntimedReplayReportSha256"] = sha256(receipt_bytes).hexdigest()
                if case in {"legacy-reference-changed", "reference-changed"}:
                    definition["ordinaryReferenceSha256"] = "0" * 64

                (study / "definition.json").write_text(json.dumps(definition))
                if case != "missing":
                    (study / reference.name).write_bytes(receipt_bytes)
                probes, output, github_output, env = write_qualification_fixture(root, definition)
                completed = subprocess.run(
                    [sys.executable, "-OB", str(qualifier), str(probes), str(output)],
                    env=env, capture_output=True, text=True, timeout=10,
                )
                if reason is None:
                    self.assertEqual(0, completed.returncode, completed.stderr)
                    self.assertTrue(json.loads(output.read_bytes())["parityVerified"])
                    self.assertIn("matrix=", github_output.read_text())
                else:
                    self.assertNotEqual(0, completed.returncode)
                    self.assertTrue(completed.stderr.rstrip().endswith(f": {reason}"), completed.stderr)
                    self.assertFalse(output.exists())
                    self.assertEqual("", github_output.read_text())


if __name__ == "__main__":
    unittest.main()
