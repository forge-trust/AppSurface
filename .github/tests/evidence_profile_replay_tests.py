from contextlib import contextmanager
import copy
import hashlib
from io import BytesIO
import json
from pathlib import Path
import runpy
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch
from zipfile import ZipFile

SCRIPTS = Path(__file__).resolve().parents[1] / "scripts"
if str(SCRIPTS) not in sys.path:
    sys.path.insert(0, str(SCRIPTS))

VERIFIER = runpy.run_path(str(SCRIPTS / "verify_evidence_profile_replay.py"))


class ReplayParityTests(unittest.TestCase):
    def setUp(self):
        self.steps = [{"name": "Run and verify scoped package evidence", "conclusion": "success"}]
        self.job = {"labels": ["ubuntu-latest"], "conclusion": "success", "steps": self.steps + [
            {"name": name, "conclusion": "success"} for name in VERIFIER["REPLAY_ONLY_STEPS"]
        ]}
        self.original = {
            "scope": "packages",
            "jobs": [{**self.job, "steps": self.steps}],
            "proofs": [{
                "claim": "TargetedComplete", "planDigest": "package-plan",
                "closedObligations": ["packages"],
                "proofFiles": [{"LogicalName": "result", "RelativePath": "proof/result.json"}],
            }],
        }
        self.reference = {
            "selectionMergeBase": "base", "head": "head", "normalizedChangeDigest": "paths",
            "fixturePaths": ["packages/ci-evidence.md"],
            "ordinaryWorkflows": [
                self.original,
                *[{"scope": scope, "proofs": [{"claim": "NoEvidenceRequired", "planDigest": scope}]}
                  for scope in ("coverage", "native")],
            ],
        }
        facts = {
            "runnerImage": {"name": "ubuntu", "version": "1"}, "checkout": "head",
            "toolchain": {"dotnet": "10.0.402"}, "pnpmCache": {"outcome": "hit", "key": "same"},
            "verification": {"claim": "TargetedComplete", "planDigest": "package-plan"},
        }
        self.observed = {"ordinary": facts, "replay": copy.deepcopy(facts)}
        flags = {
            "requiresCoverage": False, "requiresNativeCoverage": False,
            "requiresPackageChecks": False,
        }
        self.package = {
            "source": {"baseCommit": "base", "headCommit": "head", "sourceDigest": "paths",
                       "paths": [{"path": "packages/ci-evidence.md"}]},
            "selection": {**flags, "profileId": "packages", "producerIds": ["package-checks"],
                          "requiresPackageChecks": True},
            "claim": "TargetedComplete", "planDigest": "package-plan",
            "selectedObligations": ["packages"], "closedObligations": ["packages"],
            "proofFiles": [{"LogicalName": "result", "RelativePath": "proof/result.json",
                            "LengthBytes": 3, "Sha256": "a" * 64}],
            "commands": (("gate", 0), ("verify", 0), ("verify-packages", 0)),
        }
        self.projections = {
            scope: ({"PlanDigest": scope}, {**flags, "producerIds": []}) for scope in ("coverage", "native")
        }

    def differences(self):
        return VERIFIER["compare"](self.reference, self.original, self.job, self.observed, self.package, self.projections)

    def test_api_preserves_json_and_binary_fetch_bounds(self):
        calls = []

        def fetch_bytes(repository, endpoint, **options):
            calls.append((repository, endpoint, options))
            return b'{"status":"ok"}' if not options["allow_escape_sequences"] else b"log bytes"

        with patch.dict(VERIFIER["api"].__globals__, {"fetch_bytes": fetch_bytes}):
            self.assertEqual(
                {"status": "ok"},
                VERIFIER["api"]("runs/1", limit=VERIFIER["MAX_ARCHIVE"]),
            )
            self.assertEqual(
                b"log bytes",
                VERIFIER["api"]("jobs/2/logs", binary=True, limit=VERIFIER["MAX_LOG"]),
            )

        self.assertEqual(
            [
                (
                    "forge-trust/AppSurface",
                    "runs/1",
                    {
                        "limit": VERIFIER["MAX_ARCHIVE"],
                        "timeout": 30,
                        "allow_escape_sequences": False,
                    },
                ),
                (
                    "forge-trust/AppSurface",
                    "jobs/2/logs",
                    {
                        "limit": VERIFIER["MAX_LOG"],
                        "timeout": 30,
                        "allow_escape_sequences": True,
                    },
                ),
            ],
            calls,
        )

    def test_json_archive_members_are_bounded_before_reading(self):
        limit = 256 * 1024
        payload = b'{"schemaVersion":1}'.ljust(limit)
        archive_bytes = BytesIO()
        with ZipFile(archive_bytes, "w") as archive:
            archive.writestr("identity.json", payload)
            archive.writestr("oversized.json", payload + b" ")
        with ZipFile(archive_bytes) as archive:
            self.assertEqual({"schemaVersion": 1}, VERIFIER["member_json"](archive, "identity.json"))
            with self.assertRaisesRegex(VERIFIER["InvalidEvidence"], "json-member-size"):
                VERIFIER["member_json"](archive, "oversized.json")

    def test_matching_execution_accepts_only_parity(self):
        self.assertEqual([], self.differences())

    def test_skipped_package_step_in_a_successful_job_is_a_mismatch(self):
        self.job["steps"][0] = {**self.steps[0], "conclusion": "skipped"}
        self.assertEqual(["package-steps"], [d["field"] for d in self.differences()])

    def test_verifier_rejects_ordinary_job_facts_that_disagree_with_the_provider(self):
        verify = VERIFIER["verify"]
        success = {"name": "Run and verify scoped package evidence", "conclusion": "success"}
        upload = {"name": "Upload package validation diagnostics", "conclusion": "success"}
        cases = (
            ("labels", {"labels": ["different-runner"]}, {}),
            ("conclusion", {"conclusion": "skipped"}, {}),
            ("steps", {}, {"steps": [{**success, "conclusion": "skipped"}, upload]}),
            ("steps", {}, {"steps": [upload, success]}),
        )
        ordinary_run = {"id": 42, "run_attempt": 1}
        for field, reference_patch, provider_patch in cases:
            with self.subTest(field=field, reference_patch=reference_patch, provider_patch=provider_patch):
                job = {"id": 17, "labels": ["ubuntu-latest"], "conclusion": "success", "steps": [success, upload]}
                recorded = {**self.original, "jobs": [{**job, **reference_patch}]}
                reference = {
                    **self.reference,
                    "ordinaryWorkflows": [recorded, *self.reference["ordinaryWorkflows"][1:]],
                }
                get_job = Mock(return_value={**job, **provider_patch})
                with patch.dict(verify.__globals__, {
                    "completed_run": lambda *_args: {"id": 43, "run_attempt": 1},
                    "verify_reference_archives": lambda _reference: {"packages": ordinary_run},
                    "package_job": get_job,
                }):
                    with self.assertRaisesRegex(VERIFIER["InvalidEvidence"], f"ordinary-job-{field}-binding"):
                        verify(reference, 43, 1, "a" * 40)
                get_job.assert_called_once_with(ordinary_run)

    def test_ordinary_reference_proof_must_match_the_downloaded_archive(self):
        ordinary_run = {"id": 42, "run_number": 7, "run_attempt": 1}
        package_archive = {
            "id": 17,
            "name": "appsurface-package-gate-validation-diagnostics-7",
            "digest": "sha256:" + "a" * 64,
        }
        def make_archive(commands):
            result_bytes = json.dumps({
                "completed": True,
                "commands": [{"Stage": stage, "ExitCode": code} for stage, code in commands],
            }).encode()
            file = {
                "LogicalName": "result", "RelativePath": "proof/result.json",
                "LengthBytes": len(result_bytes), "Sha256": hashlib.sha256(result_bytes).hexdigest(),
            }
            proof = {
                "claim": "TargetedComplete", "planDigest": "plan", "manifestDigest": "manifest",
                "closedObligations": ["packages"], "proofFiles": [file],
            }
            paths = [{"Kind": "added", "Path": "packages/ci-evidence.md", "PreviousPath": None}]
            source_state = {"paths": [{"kind": "added", "path": "packages/ci-evidence.md", "previousPath": None}]}
            manifest = {
                "ExecutionVerdict": "Passed", "Eligibility": "PullRequestGate",
                "Metrics": {"CleanupCompleted": True}, "PlanDigest": "plan", "ManifestDigest": "manifest",
                "ClaimKind": "TargetedComplete",
                "SelectedObligationIds": ["packages"], "ClosedObligationIds": ["packages"],
                "ProducerResults": [{
                    "ProducerId": "package-checks", "Outcome": "Passed",
                    "Artifacts": [{**file, "MediaType": "application/json"}],
                }],
            }
            data = BytesIO()
            with ZipFile(data, "w") as archive:
                archive.writestr("package-plan-42-1/changes/source-state.json", json.dumps(source_state))
                archive.writestr("package-plan-42-1/changes/changed-paths.json", json.dumps(paths))
                archive.writestr("package-plan-42-1/plan/evidence-plan.json",
                                 json.dumps({"PlanDigest": "plan", "ChangedPaths": paths}))
                archive.writestr("package-plan-42-1/plan/selection.json", "{}")
                archive.writestr("package-evidence-42-1/evidence-manifest.json", json.dumps(manifest))
                archive.writestr("package-evidence-42-1/artifacts/package-checks/proof/result.json", result_bytes)
            return data, proof

        commands = (("gate", 0), ("verify", 0), ("verify-packages", 0))
        archive_bytes, proof = make_archive(commands)
        [file] = proof["proofFiles"]

        @contextmanager
        def download(_run, _name):
            with ZipFile(archive_bytes) as archive:
                yield archive, package_archive

        lane = {"scope": "packages", "run": 42, "attempt": 1,
                "path": ".github/workflows/package-gate.yml", "workflowBlob": "blob", "archives": [package_archive]}

        def reference(expected_proof):
            return {"head": "head", "testMerge": "merge", "ordinaryWorkflows": [{**lane, "proofs": [expected_proof]}]}

        verify = VERIFIER["verify_reference_archives"]
        with patch.dict(verify.__globals__, {
            "completed_run": lambda *_args: ordinary_run,
            "api": lambda _endpoint: {"sha": "blob"},
            "download": download,
        }):
            self.assertEqual({"packages": ordinary_run}, verify(reference(proof)))
            cases = (
                ({**proof, "manifestDigest": "stale"}, "ordinary-package-manifest-binding"),
                ({**proof, "planDigest": "stale"}, "ordinary-package-plan-binding"),
                ({**proof, "closedObligations": []}, "ordinary-package-obligations-binding"),
                ({**proof, "proofFiles": [{**file, "LengthBytes": file["LengthBytes"] + 1}]},
                 "ordinary-package-proof-files-binding"),
                ({**proof, "proofFiles": [{**file, "Sha256": "0" * 64}]}, "ordinary-package-proof-files-binding"),
            )
            for expected_proof, reason in cases:
                with self.subTest(proof=expected_proof):
                    with self.assertRaisesRegex(VERIFIER["InvalidEvidence"], reason):
                        verify(reference(expected_proof))

            stage_cases = (
                (commands[:-1], "ordinary-package-proof-stages"),
                ((*commands[:-1], ("verify-packages", 1)), "ordinary-package-proof-stages"),
                (commands[::-1], "ordinary-package-proof-stages"),
                ((*commands[:-1], ("verify-packages", False)), "package-proof-stage-shape"),
            )
            for stages, reason in stage_cases:
                with self.subTest(stages=stages):
                    archive_bytes, stage_proof = make_archive(stages)
                    with self.assertRaisesRegex(VERIFIER["InvalidEvidence"], reason):
                        verify(reference(stage_proof))

    def test_replay_rejects_a_missing_package_stage(self):
        self.package["commands"] = self.package["commands"][:-1]
        self.assertEqual(["package-proof-stages"], [item["field"] for item in self.differences()])

    def test_runner_and_cache_drift_are_both_reported(self):
        self.observed["replay"]["runnerImage"]["version"] = "2"
        self.observed["replay"]["pnpmCache"] = {"outcome": "miss", "key": None}
        self.assertEqual(["runnerImage", "pnpmCache"], [d["field"] for d in self.differences()])

    def test_sibling_plan_cannot_change_without_a_mismatch(self):
        self.projections["coverage"][1]["producerIds"] = ["solution-coverage"]
        self.assertEqual(["coverage-selection"], [d["field"] for d in self.differences()])

    def test_incomplete_obligations_fail_even_if_reported_claim_matches(self):
        self.package["closedObligations"] = []
        self.assertEqual(["closed-obligations"], [d["field"] for d in self.differences()])

    def test_untimed_workflow_pins_match_the_checked_in_reference(self):
        github = SCRIPTS.parent
        study = github / "studies" / "issue-780"
        definition = json.loads((study / "definition.json").read_bytes())
        reference = VERIFIER["read_reference"](study / "ordinary-reference.json", definition["ordinaryReferenceSha256"])
        [ordinary] = [workflow for workflow in reference["ordinaryWorkflows"] if workflow["scope"] == "packages"]
        expected = {
            "FIXTURE_BASE": reference["targetBase"],
            "FIXTURE_HEAD": reference["head"],
            "FIXTURE_MERGE": reference["testMerge"],
            "FIXTURE_TREE": reference["checkoutTree"],
            "ORDINARY_PACKAGE_RUN": str(ordinary["run"]),
            "ORDINARY_PACKAGE_ATTEMPT": str(ordinary["attempt"]),
            "ORDINARY_PACKAGE_WORKFLOW": ordinary["workflowBlob"],
            "ORDINARY_POLICY": reference["sharedPolicyBlob"],
        }
        workflow = (github / "workflows" / "evidence-profile-replay.yml").read_text()
        block = workflow.split("\nenv:\n", 1)[1].split("\n\n", 1)[0]
        entries = (line.strip().split(": ", 1) for line in block.splitlines())
        pins = {key: value.strip("'") for key, value in entries}
        self.assertEqual(expected, pins)
        self.assertEqual(reference["head"], definition["head"])

    def test_replay_cli_checks_the_expected_ordinary_pr(self):
        reference = {
            "schemaVersion": 1, "repository": "forge-trust/AppSurface", "issue": 780,
            "pullRequest": 961, "ordinaryReferenceQualified": True,
            "untimedReplayVerified": False, "timingSamplesAdmitted": 0,
        }
        payload = json.dumps(reference).encode()
        revision = "a" * 40
        main = VERIFIER["main"]
        cases = (
            ("matching", ["--ordinary-pr", "961"], 0, None),
            ("mismatched", ["--ordinary-pr", "962"], 1, "ordinary-reference-identity"),
            ("pilot-default", [], 1, "ordinary-reference-identity"),
            ("invalid", ["--ordinary-pr", "0"], 1, "ordinary-pr"),
        )
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            reference_path = root / "ordinary.json"
            reference_path.write_bytes(payload)
            for case, options, expected_exit, expected_error in cases:
                with self.subTest(case=case):
                    verify = Mock(return_value={"parityVerified": True, "mismatches": []})
                    output = root / f"{case}.json"
                    with patch.dict(main.__globals__, {"verify": verify}):
                        exit_code = main([
                            "--ordinary-reference", str(reference_path),
                            "--ordinary-sha256", hashlib.sha256(payload).hexdigest(),
                            "--run", "23", "--attempt", "1", "--workflow-sha", revision,
                            "--report", str(output), *options,
                        ])
                    self.assertEqual(expected_exit, exit_code)
                    report = json.loads(output.read_bytes())
                    self.assertEqual(expected_error, report.get("error"))
                    self.assertEqual(2, report["schemaVersion"])
                    self.assertEqual(0, report["timingSamplesAdmitted"])
                    self.assertIs(report["parityVerified"], expected_exit == 0)
                    if expected_error is None:
                        self.assertEqual(hashlib.sha256(payload).hexdigest(), report["ordinaryReferenceSha256"])
                        verify.assert_called_once_with(reference, 23, 1, revision)
                    else:
                        self.assertNotIn("ordinaryReferenceSha256", report)
                        verify.assert_not_called()

    def test_a_reference_cannot_be_modified_after_qualification(self):
        data = {"schemaVersion": 1, "repository": "forge-trust/AppSurface", "issue": 780,
                "pullRequest": 960, "ordinaryReferenceQualified": True,
                "untimedReplayVerified": False, "timingSamplesAdmitted": 0}
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "ordinary.json"
            path.write_text(json.dumps(data))
            digest = hashlib.sha256(path.read_bytes()).hexdigest()
            self.assertEqual(data, VERIFIER["read_reference"](path, digest))
            path.write_text(json.dumps({**data, "timingSamplesAdmitted": 1}))
            with self.assertRaisesRegex(ValueError, "ordinary-reference-digest"):
                VERIFIER["read_reference"](path, digest)


if __name__ == "__main__":
    unittest.main()
