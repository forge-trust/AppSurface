from base64 import b64encode
from dataclasses import replace
from hashlib import sha1, sha256
from io import BytesIO, StringIO
import json
from pathlib import Path
import runpy
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch
from zipfile import ZipFile

GITHUB = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(GITHUB / "scripts"))
REPORTER = runpy.run_path(str(GITHUB / "scripts/report_evidence_profile_study.py"))
STUDY_FILES = GITHUB / "studies" / "issue-780"
DEFINITION = json.loads((STUDY_FILES / "definition.json").read_bytes())
ARCHIVED_STEPS = REPORTER["parse_job_steps"](json.loads(
    (STUDY_FILES / "pr-960-job-steps.json").read_bytes()
))
STUDY = REPORTER["StudyAttempt"](
    46171759317, 1, "747b30b762adc6b7b58f4c82e081c6b98a22049f", "a" * 64, DEFINITION,
    REPORTER["parse_schedule"](DEFINITION), ARCHIVED_STEPS,
)


def make_qualification(resource_proof_passed=False):
    return {
        "schemaVersion": 1,
        "run": 46171759317,
        "attempt": 1,
        "studySha": "747b30b762adc6b7b58f4c82e081c6b98a22049f",
        "definitionSha256": "a" * 64,
        "baselinePolicySha256": DEFINITION["baselinePolicySha256"],
        "candidatePolicySha256": DEFINITION["candidatePolicySha256"],
        "candidatePlanDigest": "b" * 64,
        "warmSeedSha256": "c" * 64,
        "parityVerified": True,
        "selectionQuality": {
            "reviews": [
                {"case": "PR #960", "requiredRisks": ["docs-export", "release-contract"],
                 "allowedPackageChecks": [], "baselinePackageChecks": ["package-checks"],
                 "candidatePackageChecks": []},
                {"case": "package-index", "requiredRisks": ["package/manifest@1", "package/generated-docs@1", "package/archives-and-consumers@1"],
                 "allowedPackageChecks": ["package-checks"], "baselinePackageChecks": ["package-checks"],
                 "candidatePackageChecks": ["package-checks"]},
                {"case": "mixed", "requiredRisks": ["package/manifest@1", "package/generated-docs@1", "package/archives-and-consumers@1"],
                 "allowedPackageChecks": ["package-checks"], "baselinePackageChecks": ["package-checks"],
                 "candidatePackageChecks": ["package-checks"]},
                {"case": "fallback", "requiredRisks": ["package/manifest@1", "package/generated-docs@1", "package/archives-and-consumers@1"],
                 "allowedPackageChecks": ["package-checks"], "baselinePackageChecks": ["package-checks"],
                 "candidatePackageChecks": ["package-checks"]},
                {"case": "no-evidence", "requiredRisks": [], "allowedPackageChecks": [],
                 "baselinePackageChecks": [], "candidatePackageChecks": []},
            ],
            "baselineMissedRisks": 0,
            "candidateMissedRisks": 0,
            "requiredRisks": 11,
            "baselineSelectedChecks": 4,
            "baselineUnnecessarySelections": 1,
            "candidateSelectedChecks": 3,
            "candidateUnnecessarySelections": 0,
            "knownRegression": DEFINITION["knownRegression"],
            "retainedChecks": {"docsExportOrdinaryRun": 46167211798, "releaseContractPassed": True},
        },
        "resourceProofPassed": resource_proof_passed,
    }


def make_sample(state="warm", arm="baseline", pair=1):
    return {
        "schemaVersion": 1,
        "run": 46171759317,
        "attempt": 1,
        "studySha": "747b30b762adc6b7b58f4c82e081c6b98a22049f",
        "head": DEFINITION["head"],
        "base": DEFINITION["base"],
        "arm": arm,
        "pair": pair,
        "state": state,
        "sourceDigest": DEFINITION["sourceDigest"],
        "policySha256": DEFINITION["baselinePolicySha256"] if arm == "baseline" else DEFINITION["candidatePolicySha256"],
        "planDigest": DEFINITION["baselinePlanDigest"] if arm == "baseline" else "b" * 64,
        "claim": "TargetedComplete" if arm == "baseline" else "NoEvidenceRequired",
        "resources": 0,
        "cleanupMs": 12.5,
        "resourceStartupMs": 0,
        "plannerMs": 1500,
        "manifestMs": 20,
        "cacheSeedSha256": "c" * 64 if state == "warm" else None,
        "runnerImage": DEFINITION["runner"]["image"],
        "runnerImageVersion": DEFINITION["runner"]["build"],
        "sdk": DEFINITION["runner"]["sdk"],
        "selection": arm == "baseline",
        "node": DEFINITION["runner"]["node"] if arm == "baseline" else None,
        "pnpm": DEFINITION["runner"]["pnpm"] if arm == "baseline" else None,
        "aspire": DEFINITION["runner"]["aspire"] if arm == "baseline" else None,
    }


def make_resource_proof():
    return {
        "schema": REPORTER["RESOURCE_PROOF_SCHEMA"],
        "test": "EvidenceReadinessMeasurementIntegrationTests.ResourceBackedHost_ReportsMonotonicStartupAndOwnedCleanupMeasurements",
        "monotonic_clock": "System.Diagnostics.Stopwatch",
        "stopwatch_frequency": 1000,
        "resource_kind": "loopback_tcp_http",
        "resource_startup": {
            "factory_invocation_timestamp_ticks": 100,
            "ready_timestamp_ticks": 600,
            "elapsed_ticks": 500,
            "elapsed_milliseconds": 500.0,
            "evidence_host_readiness_milliseconds": 490.0,
            "outcome": "Ready",
        },
        "owned_cleanup": {
            "started_timestamp_ticks": 700,
            "settled_timestamp_ticks": 950,
            "elapsed_ticks": 250,
            "elapsed_milliseconds": 250.0,
            "evidence_host_cleanup_milliseconds": 249.0,
            "completed": True,
            "resource_disposals": 1,
        },
        "test_evidence": {
            "producer_outcome": "Passed",
            "claim_kind": "TargetedComplete",
            "producer_runs": 1,
            "http_requests_served": 1,
        },
    }


def make_job(state="warm", arm="baseline", pair=1, runner_id=100):
    conclusions = ARCHIVED_STEPS.expected_conclusions(state, arm, timed=True)
    steps = [
        {"name": "Set up job", "conclusion": "success"},
        *[
            {"name": name, "conclusion": conclusion}
            for name, conclusion in zip(ARCHIVED_STEPS.workflow_names, conclusions)
        ],
    ]
    if arm == "baseline":
        posts = ARCHIVED_STEPS.post_names
        steps.extend({"name": name, "conclusion": "success"} for name in posts)
    else:
        steps.extend(
            [
                {"name": "Post Setup .NET SDK", "conclusion": "success"},
                {"name": "Post Checkout code", "conclusion": "success"},
                {"name": "Post Checkout study definition", "conclusion": "success"},
                {"name": "Complete job", "conclusion": "success"},
            ]
        )
    return {
        "name": f"pairs ({state}, {pair}) / {'first' if pair % 2 else 'second'} / sample {state} {pair} {arm}",
        "id": 500 + pair * 2 + (arm == "candidate"),
        "run_id": 46171759317,
        "run_attempt": 1,
        "head_sha": "747b30b762adc6b7b58f4c82e081c6b98a22049f",
        "status": "completed",
        "conclusion": "success",
        "labels": ["ubuntu-latest"],
        "runner_id": runner_id,
        "started_at": "2026-11-28T18:00:00Z",
        "completed_at": "2026-11-28T18:00:30Z",
        "steps": steps,
    }


def make_admitted_arm(state, arm, pair, job_id):
    return {
        "receipt": make_sample(state, arm, pair),
        "jobSeconds": 60.0,
        "jobId": job_id,
        "runnerId": job_id + 10000,
        "startedAt": "2026-11-28T18:00:00Z",
        "completedAt": "2026-11-28T18:01:00Z",
        "artifact": {
            "id": job_id + 20000,
            "name": f"sample-{state}-{pair}-{arm}-1",
            "archiveSha256": "d" * 64,
        },
    }


class StudyReportTests(unittest.TestCase):
    def test_resource_proof_accepts_both_monotonic_tick_equations_and_returns_digest(self):
        encoded = json.dumps(make_resource_proof(), separators=(",", ":")).encode()
        proof = REPORTER["validate_resource_proof_bytes"](encoded)
        self.assertEqual(sha256(encoded).hexdigest(), proof["digest"])
        self.assertEqual(500, proof["metrics"]["startupElapsedTicks"])
        self.assertEqual(250, proof["metrics"]["cleanupElapsedTicks"])
        self.assertEqual(500.0, proof["metrics"]["startupElapsedMilliseconds"])

    def test_resource_proof_rejects_tick_mismatch_frequency_and_failed_outcomes(self):
        mutations = (
            ("resource_startup", "ready_timestamp_ticks", 601, "resource-proof-monotonic-ticks"),
            ("owned_cleanup", "elapsed_ticks", 249, "resource-proof-monotonic-ticks"),
            (None, "stopwatch_frequency", 0, "resource-proof-frequency"),
            ("resource_startup", "outcome", "Failed", "resource-proof-outcome"),
            ("owned_cleanup", "completed", False, "resource-proof-outcome"),
            ("test_evidence", "producer_runs", True, "resource-proof-outcome"),
            ("test_evidence", "producer_outcome", "Failed", "resource-proof-outcome"),
        )
        for section, key, value, reason in mutations:
            with self.subTest(key=key):
                proof = make_resource_proof()
                (proof if section is None else proof[section])[key] = value
                with self.assertRaisesRegex(REPORTER["InvalidEvidence"], reason):
                    REPORTER["validate_resource_proof_bytes"](json.dumps(proof).encode())

    def test_resource_proof_requires_cleanup_at_or_after_readiness(self):
        proof = make_resource_proof()
        cleanup = proof["owned_cleanup"]
        ready = proof["resource_startup"]["ready_timestamp_ticks"]
        cleanup["started_timestamp_ticks"] = ready
        cleanup["settled_timestamp_ticks"] = ready + cleanup["elapsed_ticks"]
        REPORTER["validate_resource_proof_bytes"](json.dumps(proof).encode())

        cleanup["started_timestamp_ticks"] -= 1
        cleanup["settled_timestamp_ticks"] -= 1
        with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "resource-proof-monotonic-ticks"):
            REPORTER["validate_resource_proof_bytes"](json.dumps(proof).encode())

    def test_resource_proof_rejects_zero_host_readiness_or_cleanup(self):
        for section, metric in (
            ("resource_startup", "evidence_host_readiness_milliseconds"),
            ("owned_cleanup", "evidence_host_cleanup_milliseconds"),
        ):
            with self.subTest(metric=metric):
                proof = make_resource_proof()
                proof[section][metric] = 0
                with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "resource-proof-metric"):
                    REPORTER["validate_resource_proof_bytes"](json.dumps(proof).encode())

    def test_cli_preserves_retention_error_when_removing_the_report_fails(self):
        unlink = Path.unlink
        main = REPORTER["main"]
        for rollback_fails in (False, True):
            with self.subTest(rollback_fails=rollback_fails), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                output = root / "report.json"
                retained = root / "observations"
                retained.mkdir()
                existing = retained / "warm-01-baseline.json"
                existing.write_text("existing receipt", encoding="utf-8")
                evidence = REPORTER["AttemptEvidence"]()
                evidence.admitted["warm"].append({"pair": 1, "baseline": {"receipt": {}}, "candidate": {"receipt": {}}})

                def remove(path, *, missing_ok=False):
                    if rollback_fails and path == output:
                        raise PermissionError("simulated rollback failure")
                    return unlink(path, missing_ok=missing_ok)

                with patch.dict(main.__globals__, {
                    "load_study_attempt": Mock(return_value=STUDY),
                    "collect_attempt": Mock(return_value=evidence),
                    "build_report": Mock(return_value={}),
                }), patch.object(Path, "unlink", remove), patch("sys.stderr", new_callable=StringIO) as stderr, \
                     self.assertRaises(SystemExit) as failure:
                    main(["--run", str(STUDY.run_id), "--attempt", "1", "--workflow-sha", STUDY.workflow_sha,
                          "--output", str(output), "--retained-dir", str(retained)])

                self.assertEqual(2, failure.exception.code)
                self.assertTrue(stderr.getvalue().rstrip().endswith(": retained-observations-exist"), stderr.getvalue())
                self.assertEqual(rollback_fails, "output file may remain" in stderr.getvalue())
                self.assertEqual(rollback_fails, output.exists())
                self.assertEqual("existing receipt", existing.read_text(encoding="utf-8"))

    def test_job_validation_accepts_github_bookends_and_exact_arm_steps(self):
        for state in ("warm", "cold"):
            for arm in ("baseline", "candidate"):
                with self.subTest(state=state, arm=arm):
                    facts = REPORTER["validate_job"](
                        make_job(state, arm), STUDY, state, arm,
                    )
                    self.assertEqual(30.0, facts["jobSeconds"])

    def test_job_step_conditions_derive_conclusions_for_each_workflow_mode(self):
        current = REPORTER["parse_job_steps"](DEFINITION["jobSteps"])
        for contract in (current, ARCHIVED_STEPS):
            for state in ("warm", "cold"):
                for arm in ("baseline", "candidate"):
                    for timed in (True, False):
                        with self.subTest(contract=contract, state=state, arm=arm, timed=timed):
                            skipped = {"Upload untimed qualification" if timed else "Upload bounded observation"}
                            if state == "cold":
                                skipped.add("Download frozen warm seed")
                            if arm == "candidate":
                                skipped.update(("Setup pnpm", "Setup Node.js", "Verify web assets",
                                                "Prepare pinned Aspire CLI bundle"))
                            conclusions = contract.expected_conclusions(state, arm, timed=timed)
                            self.assertEqual(
                                ["skipped" if name in skipped else "success" for name in contract.workflow_names],
                                conclusions,
                            )

    def test_job_steps_accept_reordered_exclusive_uploads_and_reject_unknown_conditions(self):
        inventory = DEFINITION["jobSteps"]
        reordered = [*inventory["workflowSteps"][:-2], *reversed(inventory["workflowSteps"][-2:])]
        contract = REPORTER["parse_job_steps"]({**inventory, "workflowSteps": reordered})
        self.assertEqual(("Upload untimed qualification", "Upload bounded observation"), contract.workflow_names[-2:])
        self.assertEqual(["skipped", "success"], contract.expected_conclusions("warm", "baseline", timed=True)[-2:])

        for condition in ("inputs.pair > 0", []):
            with self.subTest(condition=condition):
                altered = [*reordered[:-1], {**reordered[-1], "if": condition}]
                with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "study-job-workflow-step-condition"):
                    REPORTER["parse_job_steps"]({**inventory, "workflowSteps": altered})

    def test_candidate_generated_post_steps_may_be_skipped_but_unknown_steps_fail(self):
        job = make_job(arm="candidate")
        position = next(i for i, step in enumerate(job["steps"]) if step["name"] == "Post Setup .NET SDK")
        job["steps"][position:position] = [
            {"name": "Post Setup Node.js", "conclusion": "skipped"},
            {"name": "Post Setup pnpm", "conclusion": "skipped"},
        ]
        REPORTER["validate_job"](
            job, STUDY, "warm", "candidate"
        )
        job["steps"].insert(-1, {"name": "Unrecognized provider step", "conclusion": "success"})
        with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "sample-job-provider-post-steps"):
            REPORTER["validate_job"](
                job, STUDY, "warm", "candidate"
            )
        job = make_job(arm="candidate")
        position = next(i for i, step in enumerate(job["steps"]) if step["name"] == "Post Setup .NET SDK")
        job["steps"].insert(position, {"name": "Post Setup pnpm", "conclusion": None})
        with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "sample-job-provider-step-conclusions"):
            REPORTER["validate_job"](
                job, STUDY, "warm", "candidate"
            )

    def test_repeated_candidate_evidence_step_failures_are_counted_separately(self):
        job = make_job(arm="candidate", pair=4)
        job["conclusion"] = "failure"
        step = next(step for step in job["steps"]
                    if step["name"] == "Run and verify scoped package evidence")
        step["conclusion"] = "failure"
        failure = REPORTER["candidate_evidence_step_failure"](
            job, STUDY
        )
        self.assertEqual({"state": "warm", "pair": 4, "jobId": job["id"]}, failure)
        job["name"] = "pairs (warm, 4) / first / sample warm 4 baseline"
        self.assertIsNone(REPORTER["candidate_evidence_step_failure"](
            job, STUDY
        ))

    def test_job_validation_rejects_missing_workflow_step_and_wrong_conclusion(self):
        job = make_job(state="cold", arm="candidate")
        job["steps"] = [step for step in job["steps"] if step["name"] != "Upload untimed qualification"]
        with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "sample-job-step-inventory"):
            REPORTER["validate_job"](
                job, STUDY, "cold", "candidate"
            )
        job = make_job(state="cold", arm="candidate")
        step = next(step for step in job["steps"] if step["name"] == "Download frozen warm seed")
        step["conclusion"] = "success"
        with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "sample-job-step-conclusions"):
            REPORTER["validate_job"](
                job, STUDY, "cold", "candidate"
            )

    def test_resource_proof_rejects_durations_that_overflow_tick_conversion(self):
        proof = make_resource_proof()
        ready = 10 ** 400 + 100
        proof["resource_startup"].update(ready_timestamp_ticks=ready, elapsed_ticks=10 ** 400)
        cleanup = proof["owned_cleanup"]
        cleanup.update(started_timestamp_ticks=ready, settled_timestamp_ticks=ready + cleanup["elapsed_ticks"])
        with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "resource-proof-metric-ticks-mismatch"):
            REPORTER["validate_resource_proof_bytes"](json.dumps(proof).encode())

    def test_sample_validation_checks_warm_and_cold_identity_and_candidate_toolchain(self):
        qualification = REPORTER["validate_qualification"](
            make_qualification(), STUDY
        )
        for state in ("warm", "cold"):
            for arm in ("baseline", "candidate"):
                with self.subTest(state=state, arm=arm):
                    sample = make_sample(state, arm)
                    REPORTER["validate_sample"](
                        sample, study=STUDY,
                        qualification=qualification, state=state, pair=1, arm=arm,
                    )
        invalid = make_sample("cold", "candidate")
        invalid["node"] = "24.22.3"
        with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "sample-candidate-toolchain"):
            REPORTER["validate_sample"](
                invalid, study=STUDY,
                qualification=qualification, state="cold", pair=1, arm="candidate",
            )

    def test_sample_validation_rejects_a_mismatched_baseline_toolchain(self):
        sample = make_sample()
        sample["node"] = "0.0.0"
        with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "sample-baseline-toolchain"):
            REPORTER["validate_sample"](
                sample, study=STUDY, qualification=make_qualification(), state="warm", pair=1, arm="baseline",
            )

    def test_artifact_verification_binds_origin_archive_digest_and_single_member(self):
        buffer = BytesIO()
        with ZipFile(buffer, "w") as archive:
            archive.writestr("sample.json", json.dumps(make_sample()))
        archive_bytes = buffer.getvalue()
        artifact = {
            "id": 85,
            "name": "sample-warm-1-baseline-1",
            "expired": False,
            "size_in_bytes": len(archive_bytes),
            "digest": "sha256:" + sha256(archive_bytes).hexdigest(),
            "created_at": "2026-11-28T18:00:15Z",
            "workflow_run": {
                "id": 46171759317,
                "head_sha": "747b30b762adc6b7b58f4c82e081c6b98a22049f",
                "repository_id": REPORTER["REPOSITORY_ID"],
                "head_repository_id": REPORTER["REPOSITORY_ID"],
                "run_attempt": 1,
            },
        }
        run = {"id": 46171759317, "head_sha": "747b30b762adc6b7b58f4c82e081c6b98a22049f", "run_attempt": 1}
        with patch.dict(REPORTER["verify_artifact"].__globals__, {"api": lambda *_args, **_kwargs: archive_bytes}):
            receipt, metadata = REPORTER["verify_artifact"](
                artifact, run, expected_name="sample-warm-1-baseline-1", member_name="sample.json",
                start=REPORTER["parse_time"]("2026-11-28T18:00:00Z", "test"),
                end=REPORTER["parse_time"]("2026-11-28T18:00:30Z", "test"),
            )
        self.assertEqual(make_sample(), receipt)
        self.assertEqual(sha256(archive_bytes).hexdigest(), metadata["archiveSha256"])
        artifact["digest"] = "sha256:" + "0" * 64
        with patch.dict(REPORTER["verify_artifact"].__globals__, {"api": lambda *_args, **_kwargs: archive_bytes}):
            with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "artifact-archive-digest"):
                REPORTER["verify_artifact"](
                    artifact, run, expected_name="sample-warm-1-baseline-1", member_name="sample.json",
                    start=REPORTER["parse_time"]("2026-11-28T18:00:00Z", "test"),
                    end=REPORTER["parse_time"]("2026-11-28T18:00:30Z", "test"),
                )

    def test_pagination_uses_bounded_pages_and_requires_exact_count(self):
        calls = []

        def fake_api(endpoint):
            calls.append(endpoint)
            page = int(endpoint.rsplit("page=", 1)[1])
            ids = list(range((page - 1) * 25 + 1, min(page * 25, 31) + 1))
            return {"total_count": 31, "jobs": [{"id": value} for value in ids]}

        with patch.dict(REPORTER["paginated"].__globals__, {"api": fake_api}):
            rows = REPORTER["paginated"]("jobs", "jobs")
        self.assertEqual(31, len(rows))
        self.assertEqual(2, len(calls))
        self.assertIn("per_page=25", calls[0])

    def test_nearest_rank_and_minimum_sample_reporting(self):
        self.assertEqual(10, REPORTER["nearest_rank"](list(range(1, 21)), 0.50))
        self.assertEqual(19, REPORTER["nearest_rank"](list(range(1, 21)), 0.95))
        self.assertEqual({"admittedPairs": 19, "reported": False}, REPORTER["summarize_state"]([{}] * 19, STUDY.schedule.minimum_pairs))

    def test_study_definition_and_replay_use_bytes_at_the_requested_revision(self):
        old_name = "Checkout study definition"
        new_name = "Checkout reviewed definition"
        new_label = "ubuntu-26.04"
        definition = json.loads((STUDY_FILES / "definition.json").read_bytes())
        definition["jobSteps"]["runnerLabel"] = new_label
        workflow = (GITHUB / "workflows/evidence-profile-replay.yml").read_bytes() + b"\n# Requested revision\n"
        receipt = json.loads((STUDY_FILES / "untimed-replay-parity.json").read_bytes())
        receipt.update(schemaVersion=2, ordinaryReferenceSha256=definition["ordinaryReferenceSha256"])
        receipt["replayWorkflowBlob"] = sha1(f"blob {len(workflow)}\0".encode() + workflow).hexdigest()
        receipt_bytes = json.dumps(receipt).encode()
        definition["priorUntimedReplayReportSha256"] = sha256(receipt_bytes).hexdigest()
        raw = json.dumps(definition).encode().replace(old_name.encode(), new_name.encode())
        revision = "1" * 40
        files = {
            f"contents/.github/studies/issue-780/definition.json?ref={revision}": raw,
            f"contents/.github/studies/issue-780/untimed-replay-parity.json?ref={revision}": receipt_bytes,
            f"contents/.github/workflows/evidence-profile-replay.yml?ref={revision}": workflow,
        }
        calls = []

        def fetch(endpoint, *, limit):
            calls.append((endpoint, limit))
            return {"content": b64encode(files[endpoint]).decode("ascii"), "encoding": "base64"}

        with patch.dict(REPORTER["load_study_attempt"].__globals__, {"api": fetch}):
            study = REPORTER["load_study_attempt"](STUDY.run_id, STUDY.attempt, revision)
        self.assertEqual(list(files), [endpoint for endpoint, _ in calls])
        definition_limit, receipt_limit, workflow_limit = (limit for _, limit in calls)
        self.assertLess(definition_limit, REPORTER["MAX_PROVIDER_JSON"])
        self.assertEqual(2 * 64 * 1024 + 4096, receipt_limit)
        self.assertEqual(receipt_limit, workflow_limit)
        self.assertEqual(sha256(raw).hexdigest(), study.definition_sha256)
        self.assertEqual(24, study.schedule.pairs_per_state)
        self.assertIn(new_name, study.job_steps.workflow_names)
        self.assertEqual(new_label, study.job_steps.runner_label)
        job = make_job()
        job["head_sha"] = revision
        with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "sample-runner-labels"):
            REPORTER["validate_job"](job, study, "warm", "baseline")
        job["labels"] = [new_label]
        with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "sample-job-step-inventory"):
            REPORTER["validate_job"](job, study, "warm", "baseline")
        for step in job["steps"]:
            step["name"] = step["name"].replace(old_name, new_name)
        self.assertEqual(30.0, REPORTER["validate_job"](job, study, "warm", "baseline")["jobSeconds"])

    def test_reporter_blocks_missing_or_stale_replay_before_collecting_samples(self):
        revision = "1" * 40
        receipt = (STUDY_FILES / "untimed-replay-parity.json").read_bytes()
        workflow = (GITHUB / "workflows/evidence-profile-replay.yml").read_bytes()
        cases = (
            ("missing-receipt", "study-replay-receipt-unavailable"),
            ("oversized-receipt", "study-replay-receipt-size"),
            ("stale-receipt", "study-replay-receipt-digest"),
            ("missing-pins", "study-replay-receipt-pin"),
            ("stale-ordinary-reference", "study-replay-reference-digest"),
            ("missing-coverage-plan", "study-replay-plans"),
            ("missing-arch", "study-replay-runner"),
            ("missing-workflow", "study-replay-workflow-unavailable"),
            ("oversized-workflow", "study-replay-workflow-size"),
            ("stale-workflow", "study-replay-workflow"),
        )
        for case, reason in cases:
            with self.subTest(case=case), tempfile.TemporaryDirectory() as directory:
                definition = json.loads((STUDY_FILES / "definition.json").read_bytes())
                raw_receipt = receipt
                raw_workflow = workflow
                if case == "missing-receipt":
                    raw_receipt = None
                elif case == "oversized-receipt":
                    raw_receipt = b" " * (64 * 1024 + 1)
                elif case == "stale-receipt":
                    raw_receipt += b" "
                elif case == "missing-pins":
                    for key in ("priorUntimedReplayReportSha256", "priorUntimedReplayRun", "priorUntimedReplayAttempt"):
                        del definition[key]
                elif case == "stale-ordinary-reference":
                    definition["ordinaryReferenceSha256"] = "0" * 64
                elif case == "missing-coverage-plan":
                    del definition["coveragePlanDigest"]
                elif case == "missing-arch":
                    del definition["runner"]["arch"]
                elif case == "missing-workflow":
                    raw_workflow = None
                elif case == "oversized-workflow":
                    raw_workflow = b" " * (64 * 1024 + 1)
                elif case == "stale-workflow":
                    raw_workflow += b"\n# Unverified change\n"
                files = {
                    f"contents/.github/studies/issue-780/definition.json?ref={revision}": json.dumps(definition).encode(),
                    f"contents/.github/studies/issue-780/untimed-replay-parity.json?ref={revision}": raw_receipt,
                    f"contents/.github/workflows/evidence-profile-replay.yml?ref={revision}": raw_workflow,
                }

                def fetch(endpoint, *, limit):
                    raw = files[endpoint]
                    if raw is None:
                        raise REPORTER["InvalidEvidence"]("provider-response-unavailable")
                    return {"content": b64encode(raw).decode("ascii"), "encoding": "base64"}

                output = Path(directory) / "report.json"
                collect = Mock()
                main = REPORTER["main"]
                with patch.dict(main.__globals__, {"api": fetch, "collect_attempt": collect}), \
                     patch("sys.stderr", new_callable=StringIO) as stderr, \
                     self.assertRaises(SystemExit) as failure:
                    main(["--run", str(STUDY.run_id), "--attempt", "1", "--workflow-sha", revision,
                          "--output", str(output)])
                self.assertEqual(2, failure.exception.code)
                self.assertTrue(stderr.getvalue().rstrip().endswith(f": {reason}"), stderr.getvalue())
                collect.assert_not_called()
                self.assertFalse(output.exists())

    def test_job_contract_rejects_invalid_runner_label(self):
        for label in (None, "", " ubuntu-latest ", ["ubuntu-latest"]):
            with self.subTest(label=label):
                with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "study-job-runner-label"):
                    REPORTER["parse_job_steps"]({**DEFINITION["jobSteps"], "runnerLabel": label})

    def test_archived_study_rejects_modified_compatibility_fixtures(self):
        definition = {key: value for key, value in DEFINITION.items()
                      if key not in {"selectionQuality", "jobSteps", "pairOrder"}}
        raw = json.dumps(definition).encode()
        response = {"content": b64encode(raw).decode("ascii"), "encoding": "base64"}
        load = REPORTER["load_study_attempt"]
        revision = REPORTER["HISTORICAL_STUDY_SHA"]

        with patch.dict(load.__globals__, {"api": lambda endpoint, *, limit: response,
                                          "HISTORICAL_DEFINITION_SHA256": sha256(raw).hexdigest()}):
            archived = load(STUDY.run_id, STUDY.attempt, revision)
            self.assertEqual(ARCHIVED_STEPS, archived.job_steps)
            self.assertEqual("ubuntu-latest", archived.job_steps.runner_label)
            self.assertIn("cases", archived.definition["selectionQuality"])
            for run_id, attempt in ((STUDY.run_id + 1, STUDY.attempt), (STUDY.run_id, STUDY.attempt + 1)):
                with self.subTest(run_id=run_id, attempt=attempt):
                    with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "historical-study-attempt"):
                        load(run_id, attempt, revision)

            open_file = Path.open
            fixtures = (
                ("pr-960-reviewed-quality.json", b"package-index", b"edited-index", "historical-quality-review-digest"),
                ("pr-960-job-steps.json", b"Download frozen warm seed", b"Download edited seed",
                 "historical-job-steps-digest"),
            )
            for file_name, original, replacement, reason in fixtures:
                with self.subTest(file_name=file_name):
                    fixture_bytes = (STUDY_FILES / file_name).read_bytes()
                    self.assertIn(original, fixture_bytes)
                    modified = fixture_bytes.replace(original, replacement)
                    self.assertIsInstance(json.loads(modified), dict)

                    def open_modified(path, *args, **kwargs):
                        if path.name == file_name:
                            return BytesIO(modified)
                        return open_file(path, *args, **kwargs)

                    with patch.object(Path, "open", open_modified):
                        with self.assertRaisesRegex(REPORTER["InvalidEvidence"], reason):
                            load(STUDY.run_id, STUDY.attempt, revision)

    def test_bad_timing_metrics_exclude_their_pairs_and_preserve_other_observations(self):
        qualification = REPORTER["validate_qualification"](make_qualification(), STUDY)
        parse_time = REPORTER["parse_time"]
        started = parse_time("2026-11-28T17:59:00Z", "fixture")
        completed = parse_time("2026-11-28T18:02:00Z", "fixture")
        jobs = []
        artifacts = {}
        for state, pair in (("warm", 1), ("warm", 2), ("warm", 3), ("cold", 1)):
            for ordinal, arm in enumerate(STUDY.schedule.arms_for(pair)):
                job = make_job(state, arm, pair, runner_id=100 + ordinal)
                job["id"] = 500 + len(jobs)
                job["started_at"] = f"2026-11-28T18:0{ordinal}:00Z"
                job["completed_at"] = f"2026-11-28T18:0{ordinal}:30Z"
                jobs.append(job)
                sample = make_sample(state, arm, pair)
                if (state, pair, arm) == ("warm", 1, "baseline"):
                    sample["plannerMs"] = 10 ** 400
                if (state, pair, arm) == ("warm", 2, "candidate"):
                    sample.update(plannerMs=1.7e308, manifestMs=1.7e308)
                artifact_id = len(artifacts) + 1
                name = f"sample-{state}-{pair}-{arm}-1"
                buffer = BytesIO()
                with ZipFile(buffer, "w") as archive:
                    archive.writestr("sample.json", json.dumps(sample, allow_nan=False))
                archive_bytes = buffer.getvalue()
                artifacts[artifact_id] = ({
                    "id": artifact_id,
                    "name": name,
                    "workflow_run": {
                        "id": STUDY.run_id,
                        "head_sha": STUDY.workflow_sha,
                        "repository_id": REPORTER["REPOSITORY_ID"],
                        "head_repository_id": REPORTER["REPOSITORY_ID"],
                        "run_attempt": STUDY.attempt,
                    },
                    "created_at": job["completed_at"],
                    "size_in_bytes": len(archive_bytes),
                    "digest": f"sha256:{sha256(archive_bytes).hexdigest()}",
                    "expired": False,
                }, archive_bytes)

        def fetch(endpoint, **_options):
            if endpoint.endswith("/zip"):
                return artifacts[int(endpoint.split("/")[-2])][1]
            return {"id": STUDY.run_id, "head_sha": STUDY.workflow_sha, "run_attempt": STUDY.attempt}

        collect = REPORTER["collect_attempt"]
        with patch.dict(collect.__globals__, {
            "api": fetch,
            "validate_run": lambda *_args: (started, completed),
            "paginated": lambda _endpoint, kind: jobs if kind == "jobs" else [row for row, _ in artifacts.values()],
            "collect_qualification": lambda *_args: (
                qualification, {"id": 999, "archiveSha256": "a" * 64}, started,
            ),
        }):
            evidence = collect(STUDY, None)
        report = REPORTER["build_report"](STUDY, evidence)
        self.assertEqual(2, report["reasonCounts"].get("sample-metric"), report["reasonCounts"])
        self.assertEqual(2, report["exclusionCountsByState"]["warm"]["sample-metric"])
        self.assertEqual({"warm": 1, "cold": 1}, report["admittedPairsByState"])
        self.assertEqual([3], [pair["pair"] for pair in report["admittedPairAudit"]["warm"]])
        self.assertEqual([1], [pair["pair"] for pair in report["admittedPairAudit"]["cold"]])

    def test_report_preserves_the_specific_reason_for_failed_qualification(self):
        timestamp = REPORTER["parse_time"]("2026-11-28T18:00:01Z", "test")
        collect = REPORTER["collect_attempt"]
        for reason in ("qualification-definition-digest", "qualification-artifact-missing-or-ambiguous"):
            with self.subTest(reason=reason):
                def reject_qualification(*_args):
                    raise REPORTER["InvalidEvidence"](reason)

                with patch.dict(collect.__globals__, {
                    "api": lambda *_args: {},
                    "validate_run": lambda *_args: (timestamp, timestamp),
                    "paginated": lambda *_args: [],
                    "collect_qualification": reject_qualification,
                }):
                    evidence = collect(STUDY, None)
                report = REPORTER["build_report"](STUDY, evidence)
                self.assertEqual("insufficient-evidence", report["verdict"])
                self.assertEqual(1, report["reasonCounts"]["qualification-invalid"])
                self.assertEqual(1, report["reasonCounts"][reason])

    def test_qualification_rejects_a_definition_other_than_the_run_revision(self):
        receipt = make_qualification()
        receipt["definitionSha256"] = "0" * 64
        with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "qualification-definition-digest"):
            REPORTER["validate_qualification"](receipt, STUDY)

    def test_qualification_rejects_invalid_quality_cases_and_totals(self):
        for mutation in ("non-object-review", "contradictory-counts"):
            with self.subTest(mutation=mutation):
                receipt = make_qualification()
                reviews = receipt["selectionQuality"]["reviews"]
                if mutation == "non-object-review":
                    reviews.append("not a case")
                else:
                    reviews[1]["candidatePackageChecks"] = []
                with self.assertRaises(REPORTER["InvalidEvidence"]):
                    REPORTER["validate_qualification"](receipt, STUDY)

    def test_threshold_uses_strict_time_and_inclusive_runner_delta(self):
        pairs = [
            {"pair": number, **{
                arm: make_admitted_arm("warm", arm, number, 1000 + number * 2 + ordinal)
                for ordinal, arm in enumerate(("baseline", "candidate"))
            }}
            for number in range(1, 21)
        ]
        for pair in pairs:
            pair["candidate"]["jobSeconds"] = 66.0
            pair["candidate"]["receipt"]["plannerMs"] = 29_980
        summary = REPORTER["summarize_state"](pairs, STUDY.schedule.minimum_pairs)
        self.assertEqual(30_000, summary["arms"]["candidate"]["metrics"]["plannerManifestMs"]["p95"])
        self.assertFalse(summary["candidatePlannerManifestP95Under30Seconds"])
        self.assertTrue(summary["candidateRunnerDeltaWithin10Percent"])

    def test_job_before_qualification_cannot_be_admitted(self):
        first = make_job("warm", "baseline", 1, runner_id=101)
        second = make_job("warm", "candidate", 1, runner_id=102)
        second["started_at"] = "2026-11-28T18:00:30Z"
        second["completed_at"] = "2026-11-28T18:01:00Z"
        qualified_at = REPORTER["parse_time"]("2026-11-28T18:00:01Z", "test")
        jobs = {(1, "baseline"): first, (1, "candidate"): second}
        with self.assertRaisesRegex(REPORTER["InvalidEvidence"], "sample-job-chronology"):
            REPORTER["admit_pair"](STUDY, {}, [], "warm", 1, jobs, make_qualification(), qualified_at)

    def test_report_preserves_quality_counts_and_only_promotes_with_resource_proof(self):
        qualification = REPORTER["validate_qualification"](make_qualification(), STUDY)
        admitted = {
            state: [
                {"pair": number, **{
                    arm: make_admitted_arm(state, arm, number, offset + number * 2 + ordinal)
                    for ordinal, arm in enumerate(("baseline", "candidate"))
                }}
                for number in range(1, 21)
            ]
            for state, offset in (("warm", 1000), ("cold", 2000))
        }
        proof = REPORTER["validate_resource_proof_bytes"](json.dumps(make_resource_proof()).encode())
        evidence = REPORTER["AttemptEvidence"](
            qualification=qualification,
            qualification_artifact={"id": 1, "archiveSha256": "d" * 64},
            resource_proof=proof,
            admitted=admitted,
        )
        evidence.attempts.update({"warm": 48, "cold": 48})
        report = REPORTER["build_report"](STUDY, evidence)
        self.assertEqual("eligible-for-maintainer-review", report["verdict"])
        self.assertEqual(11, report["qualification"]["selectionQualityCounts"]["requiredRisks"])
        self.assertEqual(2, report["qualification"]["selectionQualityCases"][0]["requiredRisksCount"])
        self.assertEqual(20, len(report["admittedPairAudit"]["warm"]))
        self.assertEqual(60.0, report["admittedPairAudit"]["warm"][0]["baseline"]["jobSeconds"])

        failure = {"state": "warm", "pair": 2, "jobId": 102}
        single_failure = REPORTER["build_report"](STUDY, replace(evidence, candidate_failures=[failure]))
        self.assertEqual("eligible-for-maintainer-review", single_failure["verdict"])
        self.assertFalse(single_failure["candidateEvidenceStepFailures"]["promotionBlocked"])

        repeated = {"state": "cold", "pair": 3, "jobId": 103}
        blocked = REPORTER["build_report"](STUDY, replace(evidence, candidate_failures=[failure, repeated]))
        self.assertEqual("keep-opt-in", blocked["verdict"])
        self.assertTrue(blocked["candidateEvidenceStepFailures"]["promotionBlocked"])
        self.assertEqual(2, blocked["reasonCounts"]["candidate-evidence-step-failures"])
        self.assertEqual({}, evidence.reasons)

        qualification_with_flag = REPORTER["validate_qualification"](make_qualification(True), STUDY)
        for qualification in (evidence.qualification, qualification_with_flag):
            with self.subTest(qualification_flag=qualification["resourceProofPassed"]):
                without_proof = REPORTER["build_report"](
                    STUDY, replace(evidence, qualification=qualification, resource_proof=None)
                )
                self.assertEqual("keep-opt-in", without_proof["verdict"])
                self.assertEqual({"external-resource-proof-required": 1}, without_proof["reasonCounts"])
                self.assertEqual(qualification["resourceProofPassed"], without_proof["resourceProof"]["qualificationPassed"])
                self.assertFalse(without_proof["resourceProof"]["effectivePassed"])


if __name__ == "__main__":
    unittest.main()
