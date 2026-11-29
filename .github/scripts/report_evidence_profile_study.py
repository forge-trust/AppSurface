#!/usr/bin/env python3
"""Report the bounded, paired observations from the Issue #780 hosted study."""

import argparse
from base64 import b64decode
from binascii import Error as Base64Error
from collections import Counter
from dataclasses import dataclass, field
from datetime import datetime
from hashlib import sha256
from io import BytesIO
import json
import math
import os
from pathlib import Path, PurePosixPath
import re
from zipfile import BadZipFile, ZipFile

from evidence_ci_artifacts import InvalidEvidence, fetch_bytes, require, require_sha256
from evidence_study_quality import validate_quality

REPOSITORY = "forge-trust/AppSurface"
REPOSITORY_ID = 1035215851
WORKFLOW_PATH = ".github/workflows/evidence-profile-study.yml"
REPORT_SCHEMA = "forge-trust.appsurface.issue-780.evidence-profile-study-report.v1"
RESOURCE_PROOF_SCHEMA = "forge-trust.appsurface.issue-780.resource-proof.v1"
DEFINITION_PATH = ".github/studies/issue-780/definition.json"
HISTORICAL_STUDY_SHA = "747b30b762adc6b7b58f4c82e081c6b98a22049f"
HISTORICAL_DEFINITION_SHA256 = "9543bffcad6329731e7bf8f05365345a193dca08c5ca21ec2db65039e76bbdde"
HISTORICAL_QUALITY = "pr-960-reviewed-quality.json"
STATES = ("warm", "cold")
ARMS = ("baseline", "candidate")
MAX_JSON = 256 * 1024
MAX_PROVIDER_JSON = 8 * 1024 * 1024
MAX_ARCHIVE = 4 * 1024 * 1024
MAX_RESOURCE_PROOF = 64 * 1024
MAX_PAGINATION_PAGES = 100
MAX_RETAINED_BYTES = 8 * 1024 * 1024

SAMPLE_FIELDS = {
    "schemaVersion", "run", "attempt", "studySha", "head", "base", "arm", "pair", "state",
    "sourceDigest", "policySha256", "planDigest", "claim", "resources", "cleanupMs",
    "resourceStartupMs", "plannerMs", "manifestMs", "cacheSeedSha256", "runnerImage",
    "runnerImageVersion", "sdk", "selection", "node", "pnpm", "aspire",
}
JOB_STEP_NAMES = [
    "Checkout study definition",
    "Checkout code",
    "Setup .NET SDK",
    "Verify immutable source and empty caches",
    "Download frozen warm seed",
    "Establish assigned restore state",
    "Build validation tool and collect and plan package checks",
    "Setup pnpm",
    "Setup Node.js",
    "Verify web assets",
    "Prepare pinned Aspire CLI bundle",
    "Run and verify scoped package evidence",
    "Record verified observation",
    "Upload bounded observation",
    "Upload untimed qualification",
]
GITHUB_PREFIX_STEPS = ["Set up job"]
GITHUB_POST_STEPS = [
    "Post Setup Node.js",
    "Post Setup pnpm",
    "Post Setup .NET SDK",
    "Post Checkout code",
    "Post Checkout study definition",
    "Complete job",
]
JOB_SUFFIX = re.compile(r"(?:^|[/ ])sample (warm|cold) ([0-9]+) (baseline|candidate)$")
HEX_64 = re.compile(r"[0-9a-f]{64}\Z")


@dataclass(frozen=True)
class StudyAttempt:
    run_id: int
    attempt: int
    workflow_sha: str
    definition_sha256: str
    definition: dict

    @property
    def pairs_per_state(self):
        return self.definition["pairsPerState"]

    @property
    def minimum_pairs(self):
        return self.definition["minimumSuccessfulPairsPerState"]


@dataclass
class AttemptEvidence:
    qualification: dict = None
    qualification_artifact: dict = None
    resource_proof: dict = None
    resource_error: str = None
    admitted: dict = field(default_factory=lambda: {state: [] for state in STATES})
    attempts: Counter = field(default_factory=lambda: Counter(dict.fromkeys(STATES, 0)))
    reasons: Counter = field(default_factory=Counter)
    exclusions: dict = field(default_factory=lambda: {state: Counter() for state in STATES})
    candidate_failures: list = field(default_factory=list)

    def exclude(self, state, reason):
        self.reasons[reason] += 1
        self.exclusions[state][reason] += 1


def is_integer(value):
    return isinstance(value, int) and not isinstance(value, bool)


def finite_number(value):
    return isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value)


def _unique_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "duplicate-json-key")
        result[key] = value
    return result


def _reject_json_constant(_value):
    raise InvalidEvidence("non-finite-json-number")


def parse_json(data):
    try:
        return json.loads(data, object_pairs_hook=_unique_object, parse_constant=_reject_json_constant)
    except InvalidEvidence:
        raise
    except (UnicodeDecodeError, json.JSONDecodeError, TypeError) as error:
        raise InvalidEvidence("invalid-json") from error


def api(endpoint, *, binary=False, limit=MAX_PROVIDER_JSON):
    data = fetch_bytes(REPOSITORY, endpoint, limit=limit, timeout=60, allow_escape_sequences=binary)
    return data if binary else parse_json(data)


def load_study_attempt(run_id, attempt, revision):
    response = api(f"contents/{DEFINITION_PATH}?ref={revision}")
    require(isinstance(response, dict) and response.get("encoding") == "base64"
            and isinstance(response.get("content"), str), "study-definition-content")
    try:
        raw = b64decode(response["content"].replace("\n", ""), validate=True)
    except (Base64Error, ValueError) as error:
        raise InvalidEvidence("study-definition-content") from error
    require(0 < len(raw) <= MAX_JSON, "study-definition-size")
    definition = parse_json(raw)
    require(isinstance(definition, dict) and definition.get("issue") == 780
            and definition.get("states") == list(STATES), "study-definition-identity")
    pairs = definition.get("pairsPerState")
    minimum = definition.get("minimumSuccessfulPairsPerState")
    require(is_integer(pairs) and is_integer(minimum) and 20 <= minimum <= pairs <= 128,
            "study-definition-schedule")
    for name, length in (
        ("head", 40), ("base", 40), ("sourceDigest", 64), ("baselinePolicySha256", 64),
        ("candidatePolicySha256", 64), ("baselinePlanDigest", 64),
    ):
        digest = definition.get(name)
        require(isinstance(digest, str) and re.fullmatch(rf"[0-9a-f]{{{length}}}", digest),
                "study-definition-digests")
    runner = definition.get("runner")
    require(isinstance(runner, dict) and all(isinstance(runner.get(name), str) and runner[name]
            for name in ("image", "build", "sdk", "node", "pnpm", "aspire")), "study-definition-runner")

    digest = sha256(raw).hexdigest()
    if revision == HISTORICAL_STUDY_SHA:
        require(digest == HISTORICAL_DEFINITION_SHA256, "historical-definition-digest")
        # The original definition predates reviewed case data. Its historical case
        # review is committed separately so future cohorts cannot change this audit.
        review = Path(__file__).resolve().parents[1] / "studies/issue-780" / HISTORICAL_QUALITY
        with review.open("rb") as stream:
            review_bytes = stream.read(MAX_JSON + 1)
        require(0 < len(review_bytes) <= MAX_JSON, "historical-quality-review-size")
        definition["selectionQuality"] = parse_json(review_bytes)
        definition["pairOrder"] = {"odd": "baseline", "even": "candidate"}
    order = definition.get("pairOrder")
    require(isinstance(order, dict) and set(order) == {"odd", "even"}
            and all(arm in ARMS for arm in order.values()) and order["odd"] != order["even"],
            "study-definition-order")
    quality = definition.get("selectionQuality")
    require(isinstance(quality, dict) and isinstance(quality.get("cases"), list),
            "study-definition-quality-cases")
    return StudyAttempt(run_id, attempt, revision, digest, definition)


def paginated(endpoint, collection):
    rows = []
    expected_count = None
    seen_ids = set()
    for page_number in range(1, MAX_PAGINATION_PAGES + 1):
        page = api(f"{endpoint}?per_page=25&page={page_number}")
        require(isinstance(page, dict) and isinstance(page.get(collection), list), "provider-pagination-shape")
        count = page.get("total_count")
        require(is_integer(count) and count >= 0, "provider-pagination-count")
        if expected_count is None:
            expected_count = count
        require(count == expected_count, "provider-pagination-count-changed")
        batch = page[collection]
        require(len(batch) <= 25, "provider-pagination-page-size")
        for row in batch:
            identifier = row.get("id") if isinstance(row, dict) else None
            require(is_integer(identifier) and identifier not in seen_ids, "provider-pagination-duplicate")
            seen_ids.add(identifier)
        rows.extend(batch)
        if len(rows) >= expected_count:
            break
        require(batch, "provider-pagination-truncated")
    require(expected_count is not None and len(rows) == expected_count, "provider-pagination-truncated")
    return rows


def parse_time(value, reason):
    require(isinstance(value, str), reason)
    try:
        result = datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError as error:
        raise InvalidEvidence(reason) from error
    require(result.tzinfo is not None, reason)
    return result


def validate_run(run, run_id, attempt, workflow_sha):
    require(isinstance(run, dict), "provider-run-shape")
    repo = run.get("repository") or {}
    head_repo = run.get("head_repository") or {}
    require(
        is_integer(run.get("id")) and run.get("id") == run_id
        and is_integer(run.get("run_attempt")) and run.get("run_attempt") == attempt
        and run.get("head_sha") == workflow_sha and run.get("path") == WORKFLOW_PATH
        and run.get("event") in {"push", "workflow_dispatch"}
        and repo.get("id") == REPOSITORY_ID and repo.get("full_name") == REPOSITORY
        and head_repo.get("id") == REPOSITORY_ID and head_repo.get("full_name") == REPOSITORY,
        "provider-run-identity",
    )
    require(run.get("status") == "completed", "workflow-not-terminal")
    started = parse_time(run.get("run_started_at"), "provider-run-time")
    completed_text = run.get("updated_at") or run.get("completed_at")
    completed = parse_time(completed_text, "provider-run-time")
    require(completed >= started, "provider-run-time")
    return started, completed


def parse_job_suffix(name):
    if not isinstance(name, str):
        return None
    match = JOB_SUFFIX.search(name)
    if match is None:
        return None
    return match.group(1), int(match.group(2)), match.group(3)


def candidate_evidence_step_failure(job, study):
    identity = parse_job_suffix(job.get("name"))
    if identity is None or identity[2] != "candidate" or not 1 <= identity[1] <= study.pairs_per_state:
        return None
    if (job.get("run_id") != study.run_id or not is_integer(job.get("run_attempt"))
            or job.get("run_attempt") != study.attempt or job.get("head_sha") != study.workflow_sha
            or job.get("status") != "completed" or job.get("conclusion") != "failure"
            or not is_integer(job.get("id"))):
        return None
    steps = job.get("steps")
    if not isinstance(steps, list):
        return None
    matches = [
        step for step in steps
        if isinstance(step, dict) and step.get("name") == "Run and verify scoped package evidence"
    ]
    if len(matches) != 1 or matches[0].get("conclusion") != "failure":
        return None
    return {"state": identity[0], "pair": identity[1], "jobId": job["id"]}


def expected_steps(state, arm):
    skipped = {"Upload untimed qualification"}
    if state == "cold":
        skipped.add("Download frozen warm seed")
    if arm == "candidate":
        skipped.update({
            "Setup pnpm", "Setup Node.js", "Verify web assets", "Prepare pinned Aspire CLI bundle",
        })
    return ["skipped" if name in skipped else "success" for name in JOB_STEP_NAMES]


def validate_job(job, run_id, attempt, workflow_sha, state, pair, arm):
    require(
        job.get("run_id") == run_id and is_integer(job.get("run_attempt")) and job.get("run_attempt") == attempt
        and job.get("head_sha") == workflow_sha and job.get("conclusion") == "success"
        and job.get("status") == "completed",
        "sample-job-identity-or-conclusion",
    )
    require(job.get("labels") == ["ubuntu-latest"], "sample-runner-labels")
    runner_id = job.get("runner_id")
    require(is_integer(runner_id) and runner_id > 0, "sample-runner-id")
    job_id = job.get("id")
    require(is_integer(job_id) and job_id > 0, "sample-job-id")
    steps = job.get("steps")
    require(isinstance(steps, list) and all(isinstance(step, dict) for step in steps),
            "sample-job-step-inventory")
    workflow_indexes = [index for index, step in enumerate(steps) if step.get("name") in JOB_STEP_NAMES]
    require(len(workflow_indexes) == len(JOB_STEP_NAMES), "sample-job-step-inventory")
    first_workflow = workflow_indexes[0]
    last_workflow = workflow_indexes[-1]
    prefix = steps[:first_workflow]
    workflow_steps = steps[first_workflow:last_workflow + 1]
    suffix = steps[last_workflow + 1:]
    require([step.get("name") for step in prefix] == GITHUB_PREFIX_STEPS,
            "sample-job-provider-prefix")
    require([step.get("name") for step in workflow_steps] == JOB_STEP_NAMES,
            "sample-job-step-inventory")
    suffix_names = [step.get("name") for step in suffix]
    require(
        all(name in GITHUB_POST_STEPS for name in suffix_names)
        and suffix_names == [name for name in GITHUB_POST_STEPS if name in suffix_names],
        "sample-job-provider-post-steps",
    )
    mandatory_posts = GITHUB_POST_STEPS[2:]
    require(all(name in suffix_names for name in mandatory_posts), "sample-job-provider-post-steps")
    if arm == "baseline":
        require(suffix_names == GITHUB_POST_STEPS, "sample-job-provider-post-steps")
    post_conclusions = {step["name"]: step.get("conclusion") for step in suffix}
    optional_post_conclusions = {"success"} if arm == "baseline" else {"skipped", "absent"}
    require(
        post_conclusions.get("Post Setup Node.js", "absent") in optional_post_conclusions
        and post_conclusions.get("Post Setup pnpm", "absent") in optional_post_conclusions
        and all(post_conclusions.get(name) == "success" for name in mandatory_posts)
        and prefix[0].get("conclusion") == "success",
        "sample-job-provider-step-conclusions",
    )
    actual_conclusions = [step.get("conclusion") for step in workflow_steps]
    require(actual_conclusions == expected_steps(state, arm), "sample-job-step-conclusions")
    started = parse_time(job.get("started_at"), "sample-job-time")
    completed = parse_time(job.get("completed_at"), "sample-job-time")
    require(completed > started, "sample-job-time")
    return {
        "jobId": job_id,
        "runnerId": runner_id,
        "started": started,
        "completed": completed,
        "startedAt": job["started_at"],
        "completedAt": job["completed_at"],
        "jobSeconds": (completed - started).total_seconds(),
    }


def verify_artifact(artifact, run, *, expected_name, member_name, start, end):
    require(isinstance(artifact, dict), "artifact-metadata")
    origin = artifact.get("workflow_run") or {}
    require(
        artifact.get("name") == expected_name and artifact.get("expired") is False
        and origin.get("id") == run["id"] and origin.get("head_sha") == run["head_sha"]
        and origin.get("repository_id") == REPOSITORY_ID
        and origin.get("head_repository_id") == REPOSITORY_ID
        and origin.get("run_attempt", run["run_attempt"]) == run["run_attempt"],
        "artifact-origin-or-identity",
    )
    created = parse_time(artifact.get("created_at"), "artifact-created-at")
    require(start <= created <= end, "artifact-created-at")
    size = artifact.get("size_in_bytes")
    require(is_integer(size) and 0 < size <= MAX_ARCHIVE, "artifact-size")
    artifact_id = artifact.get("id")
    digest = artifact.get("digest")
    require(is_integer(artifact_id) and artifact_id > 0 and isinstance(digest, str)
            and re.fullmatch(r"sha256:[0-9a-f]{64}", digest), "artifact-digest-metadata")
    archive_bytes = api(f"actions/artifacts/{artifact_id}/zip", binary=True, limit=MAX_ARCHIVE)
    require_sha256(archive_bytes, digest)
    try:
        with ZipFile(BytesIO(archive_bytes)) as archive:
            members = archive.infolist()
            require(len(members) == 1 and archive.namelist() == [member_name], "artifact-archive-members")
            member = members[0]
            path = PurePosixPath(member.filename)
            require(not path.is_absolute() and ".." not in path.parts and "\\" not in member.filename,
                    "artifact-member-path")
            require(0 < member.file_size <= MAX_JSON, "artifact-json-size")
            data = archive.read(member)
    except (BadZipFile, OSError, KeyError) as error:
        raise InvalidEvidence("artifact-invalid-zip") from error
    return parse_json(data), {
        "id": artifact_id,
        "name": expected_name,
        "archiveSha256": digest.removeprefix("sha256:"),
        "sizeInBytes": size,
        "createdAt": artifact["created_at"],
    }


def only(rows, predicate, reason):
    matches = [row for row in rows if predicate(row)]
    require(len(matches) == 1, reason)
    return matches[0]


def validate_qualification(value, study):
    definition = study.definition
    expected = {
        "schemaVersion", "run", "attempt", "studySha", "definitionSha256", "baselinePolicySha256",
        "candidatePolicySha256", "candidatePlanDigest", "warmSeedSha256", "parityVerified",
        "selectionQuality", "resourceProofPassed",
    }
    require(isinstance(value, dict) and set(value) == expected, "qualification-shape")
    require(
        is_integer(value["schemaVersion"]) and value["schemaVersion"] == 1
        and is_integer(value["run"]) and value["run"] == study.run_id
        and is_integer(value["attempt"]) and value["attempt"] == study.attempt
        and value["studySha"] == study.workflow_sha
        and value["baselinePolicySha256"] == definition["baselinePolicySha256"]
        and value["candidatePolicySha256"] == definition["candidatePolicySha256"]
        and value["parityVerified"] is True,
        "qualification-identity-or-parity",
    )
    require(value["definitionSha256"] == study.definition_sha256, "qualification-definition-digest")
    require(isinstance(value["candidatePlanDigest"], str) and HEX_64.fullmatch(value["candidatePlanDigest"]),
            "qualification-candidate-plan")
    require(isinstance(value["warmSeedSha256"], str) and HEX_64.fullmatch(value["warmSeedSha256"]),
            "qualification-warm-seed")
    require(type(value["resourceProofPassed"]) is bool, "qualification-resource-proof-flag")
    quality = validate_quality(value["selectionQuality"], definition)
    return {**value, "selectionQuality": quality}


def validate_sample(value, *, study, qualification, state, pair, arm):
    definition = study.definition
    runner = definition["runner"]
    require(isinstance(value, dict) and set(value) == SAMPLE_FIELDS, "sample-shape")
    require(
        is_integer(value["schemaVersion"]) and value["schemaVersion"] == 1
        and is_integer(value["run"]) and value["run"] == study.run_id
        and is_integer(value["attempt"]) and value["attempt"] == study.attempt
        and is_integer(value["pair"]) and value["pair"] == pair
        and value["studySha"] == study.workflow_sha and value["head"] == definition["head"]
        and value["base"] == definition["base"] and value["sourceDigest"] == definition["sourceDigest"]
        and value["arm"] == arm and value["state"] == state,
        "sample-identity",
    )
    expected_policy = definition["baselinePolicySha256" if arm == "baseline" else "candidatePolicySha256"]
    expected_plan = definition["baselinePlanDigest"] if arm == "baseline" else qualification["candidatePlanDigest"]
    expected_claim = "TargetedComplete" if arm == "baseline" else "NoEvidenceRequired"
    require(
        value["policySha256"] == expected_policy and value["planDigest"] == expected_plan
        and value["claim"] == expected_claim and value["selection"] is (arm == "baseline"),
        "sample-policy-plan-claim",
    )
    require(is_integer(value["resources"]) and value["resources"] == 0 and value["resourceStartupMs"] == 0,
            "sample-resources")
    for name in ("cleanupMs", "resourceStartupMs", "plannerMs", "manifestMs"):
        require(finite_number(value[name]) and value[name] >= 0, "sample-metric")
    require(
        value["cacheSeedSha256"] == (qualification["warmSeedSha256"] if state == "warm" else None),
        "sample-cache-seed",
    )
    require(
        value["runnerImage"] == runner["image"] and value["runnerImageVersion"] == runner["build"]
        and value["sdk"] == runner["sdk"],
        "sample-runner-image-or-sdk",
    )
    if arm == "baseline":
        require(
            value["node"] == runner["node"] and value["pnpm"] == runner["pnpm"]
            and value["aspire"] == runner["aspire"],
            "sample-baseline-toolchain",
        )
    else:
        require(value["node"] is None and value["pnpm"] is None and value["aspire"] is None,
                "sample-candidate-toolchain")
    return value


def validate_resource_proof_bytes(data):
    require(0 < len(data) <= MAX_RESOURCE_PROOF, "resource-proof-size")
    digest = sha256(data).hexdigest()
    value = parse_json(data)
    require(
        isinstance(value, dict) and set(value) == {
            "schema", "test", "resource_kind", "monotonic_clock", "stopwatch_frequency",
            "resource_startup", "owned_cleanup", "test_evidence",
        }
        and value["schema"] == RESOURCE_PROOF_SCHEMA
        and value["test"] == "EvidenceReadinessMeasurementIntegrationTests.ResourceBackedHost_ReportsMonotonicStartupAndOwnedCleanupMeasurements"
        and value["resource_kind"] == "loopback_tcp_http"
        and value["monotonic_clock"] == "System.Diagnostics.Stopwatch",
        "resource-proof-identity",
    )
    frequency = value["stopwatch_frequency"]
    require(is_integer(frequency) and frequency > 0, "resource-proof-frequency")
    resource = value["resource_startup"]
    cleanup = value["owned_cleanup"]
    evidence = value["test_evidence"]
    require(
        isinstance(resource, dict) and set(resource) == {
            "factory_invocation_timestamp_ticks", "ready_timestamp_ticks", "elapsed_ticks",
            "elapsed_milliseconds", "evidence_host_readiness_milliseconds", "outcome",
        }
        and isinstance(cleanup, dict) and set(cleanup) == {
            "started_timestamp_ticks", "settled_timestamp_ticks", "elapsed_ticks", "elapsed_milliseconds",
            "evidence_host_cleanup_milliseconds", "completed", "resource_disposals",
        }
        and isinstance(evidence, dict) and set(evidence) == {
            "producer_outcome", "claim_kind", "producer_runs", "http_requests_served",
        },
        "resource-proof-shape",
    )
    start = resource["factory_invocation_timestamp_ticks"]
    ready = resource["ready_timestamp_ticks"]
    startup = resource["elapsed_ticks"]
    cleanup_start = cleanup["started_timestamp_ticks"]
    cleanup_end = cleanup["settled_timestamp_ticks"]
    cleanup_ticks = cleanup["elapsed_ticks"]
    require(
        all(is_integer(item) for item in (start, ready, startup, cleanup_start, cleanup_end, cleanup_ticks))
        and start >= 0 and ready - start == startup > 0
        and cleanup_start >= 0 and cleanup_end - cleanup_start == cleanup_ticks > 0,
        "resource-proof-monotonic-ticks",
    )
    require(
        resource["outcome"] == "Ready" and cleanup["completed"] is True
        and evidence["producer_outcome"] == "Passed" and evidence["claim_kind"] == "TargetedComplete"
        and is_integer(evidence["producer_runs"]) and evidence["producer_runs"] == 1
        and is_integer(evidence["http_requests_served"]) and evidence["http_requests_served"] == 1
        and is_integer(cleanup["resource_disposals"]) and cleanup["resource_disposals"] == 1,
        "resource-proof-outcome",
    )
    metrics = {
        "resourceKind": value["resource_kind"],
        "stopwatchFrequency": frequency,
        "startupElapsedTicks": startup,
        "startupElapsedMilliseconds": resource["elapsed_milliseconds"],
        "evidenceHostReadinessMilliseconds": resource["evidence_host_readiness_milliseconds"],
        "cleanupElapsedTicks": cleanup_ticks,
        "cleanupElapsedMilliseconds": cleanup["elapsed_milliseconds"],
        "evidenceHostCleanupMilliseconds": cleanup["evidence_host_cleanup_milliseconds"],
        "producerRuns": evidence["producer_runs"],
        "httpRequestsServed": evidence["http_requests_served"],
        "resourceDisposals": cleanup["resource_disposals"],
    }
    for key in (
        "startupElapsedMilliseconds", "evidenceHostReadinessMilliseconds", "cleanupElapsedMilliseconds",
        "evidenceHostCleanupMilliseconds",
    ):
        require(finite_number(metrics[key]) and metrics[key] >= 0, "resource-proof-metric")
    require(
        math.isclose(metrics["startupElapsedMilliseconds"], startup * 1000.0 / frequency,
                     rel_tol=1e-9, abs_tol=0.01)
        and math.isclose(metrics["cleanupElapsedMilliseconds"], cleanup_ticks * 1000.0 / frequency,
                         rel_tol=1e-9, abs_tol=0.01),
        "resource-proof-metric-ticks-mismatch",
    )
    return {"digest": digest, "metrics": metrics}


def nearest_rank(values, percentile):
    require(values and 0 < percentile <= 1, "percentile-input")
    ordered = sorted(values)
    index = math.ceil(percentile * len(ordered)) - 1
    return ordered[index]


def summarize_state(pairs, minimum_pairs):
    result = {"admittedPairs": len(pairs), "reported": len(pairs) >= minimum_pairs}
    if not result["reported"]:
        return result
    arms = {}
    totals = {}
    for arm in ("baseline", "candidate"):
        samples = [pair[arm] for pair in pairs]
        metric_names = ("cleanupMs", "resourceStartupMs", "plannerMs", "manifestMs")
        metrics = {}
        for name in metric_names:
            values = [sample["receipt"][name] for sample in samples]
            metrics[name] = {"p50": nearest_rank(values, 0.50), "p95": nearest_rank(values, 0.95)}
        combined = [sample["receipt"]["plannerMs"] + sample["receipt"]["manifestMs"] for sample in samples]
        job_times = [sample["jobSeconds"] for sample in samples]
        metrics["plannerManifestMs"] = {
            "p50": nearest_rank(combined, 0.50), "p95": nearest_rank(combined, 0.95)
        }
        metrics["jobSeconds"] = {"p50": nearest_rank(job_times, 0.50), "p95": nearest_rank(job_times, 0.95)}
        total_seconds = sum(job_times)
        totals[arm] = total_seconds
        arms[arm] = {
            "pairs": len(samples), "metrics": metrics,
            "occupiedRunnerMinutes": round(total_seconds / 60.0, 6),
        }
    baseline_seconds = totals["baseline"]
    require(baseline_seconds > 0, "baseline-runner-occupancy-zero")
    delta = (totals["candidate"] - baseline_seconds) / baseline_seconds
    result["arms"] = arms
    result["matchedRunnerDeltaRatio"] = round(delta, 8)
    result["candidatePlannerManifestP95Under30Seconds"] = (
        arms["candidate"]["metrics"]["plannerManifestMs"]["p95"] < 30000
    )
    result["candidateRunnerDeltaWithin10Percent"] = delta <= 0.10
    return result


def selection_quality_counts(qualification):
    if qualification is None:
        return {}, []
    quality = qualification["selectionQuality"]
    counts = {key: value for key, value in quality.items() if is_integer(value)}
    cases = []
    for review in quality["reviews"]:
        cases.append({
            "case": review["case"],
            **{f"{key}Count": len(review[key]) for key in (
                "requiredRisks", "allowedPackageChecks", "baselinePackageChecks", "candidatePackageChecks"
            )},
        })
    return counts, cases


def retain_samples(retained_dir, retained_pairs):
    if retained_dir is None:
        return
    retained_dir.mkdir(parents=True, exist_ok=True)
    total_size = 0
    outputs = []
    for state, pair, arm, receipt in retained_pairs:
        encoded = (json.dumps(receipt, sort_keys=True, separators=(",", ":")) + "\n").encode("utf-8")
        total_size += len(encoded)
        require(total_size <= MAX_RETAINED_BYTES, "retained-observations-size")
        path = retained_dir / f"{state}-{pair:02d}-{arm}.json"
        outputs.append((path, encoded))
    require(all(not path.exists() for path, _ in outputs), "retained-observations-exist")
    created = []
    try:
        for path, encoded in outputs:
            with path.open("xb") as stream:
                created.append(path)
                stream.write(encoded)
    except OSError as error:
        for path in created:
            try:
                path.unlink()
            except OSError:
                pass
        if isinstance(error, FileExistsError):
            raise InvalidEvidence("retained-observations-exist") from error
        raise


def evaluate_promotion(study, evidence, states):
    reasons = evidence.reasons.copy()
    qualification = evidence.qualification
    missed = qualification["selectionQuality"]["candidateMissedRisks"] if qualification else None
    proof_passed = bool(evidence.resource_proof or (qualification and qualification["resourceProofPassed"]))
    repeated_failures = len(evidence.candidate_failures) >= 2
    holds = Counter()
    if missed:
        holds["candidate-missed-risks"] = 1
    if repeated_failures:
        holds["candidate-evidence-step-failures"] = len(evidence.candidate_failures)
    if qualification and not proof_passed:
        reason = "external-resource-proof-invalid" if evidence.resource_error else "external-resource-proof-required"
        holds[reason] = 1

    insufficient = not qualification
    for state, summary in states.items():
        if summary["admittedPairs"] < study.minimum_pairs:
            insufficient = True
            reasons[f"insufficient-pairs-{state}"] += 1
            continue
        if not summary["candidatePlannerManifestP95Under30Seconds"]:
            holds[f"candidate-planner-manifest-p95-{state}"] = 1
        if not summary["candidateRunnerDeltaWithin10Percent"]:
            holds[f"candidate-runner-delta-{state}"] = 1
    reasons |= holds
    if insufficient:
        return "insufficient-evidence", reasons
    return ("keep-opt-in" if holds else "eligible-for-maintainer-review"), reasons


def build_report(study, evidence):
    qualification = evidence.qualification
    proof = evidence.resource_proof
    admitted = evidence.admitted
    candidate_evidence_failures = evidence.candidate_failures
    definition = study.definition
    states = {state: summarize_state(admitted[state], study.minimum_pairs) for state in STATES}
    verdict, reasons = evaluate_promotion(study, evidence, states)
    quality_counts, quality_cases = selection_quality_counts(qualification)
    qualification_flag = bool(qualification and qualification["resourceProofPassed"])
    qualification_artifact = evidence.qualification_artifact
    proof_report = {
        "qualificationPassed": qualification_flag,
        "externalProvided": proof is not None or evidence.resource_error is not None,
        "externalPassed": proof is not None,
        "effectivePassed": qualification_flag or proof is not None,
        "digest": proof["digest"] if proof else None,
        "metrics": proof["metrics"] if proof else None,
    }
    return {
        "schema": REPORT_SCHEMA,
        "repository": REPOSITORY,
        "workflow": WORKFLOW_PATH,
        "run": study.run_id,
        "attempt": study.attempt,
        "workflowSha": study.workflow_sha,
        "baselineHead": definition["head"],
        "base": definition["base"],
        "sourceDigest": definition["sourceDigest"],
        "verdict": verdict,
        "totalAttempts": sum(evidence.attempts.values()),
        "expectedAttempts": len(STATES) * study.pairs_per_state * len(ARMS),
        "attemptsByState": dict(evidence.attempts),
        "admittedPairsByState": {state: len(admitted[state]) for state in STATES},
        "qualification": {
            "valid": qualification is not None,
            "parityVerified": qualification is not None,
            "candidateMissedRisks": quality_counts.get("candidateMissedRisks"),
            "candidatePolicySha256": definition["candidatePolicySha256"] if qualification else None,
            "candidatePlanDigest": qualification["candidatePlanDigest"] if qualification else None,
            "selectionQualityCounts": quality_counts,
            "selectionQualityCases": quality_cases,
            "artifactId": qualification_artifact["id"] if qualification_artifact else None,
            "artifactArchiveSha256": qualification_artifact["archiveSha256"] if qualification_artifact else None,
        },
        "resourceProof": proof_report,
        "states": states,
        "exclusionCountsByState": {
            state: dict(sorted(evidence.exclusions[state].items())) for state in STATES
        },
        "candidateEvidenceStepFailures": {
            "count": len(candidate_evidence_failures),
            "promotionBlocked": len(candidate_evidence_failures) >= 2,
            "byState": {
                state: sum(failure["state"] == state for failure in candidate_evidence_failures)
                for state in STATES
            },
            "jobs": candidate_evidence_failures,
        },
        "admittedPairAudit": {
            state: [
                {
                    "pair": pair["pair"],
                    **{
                        arm: {
                            "jobId": pair[arm]["jobId"],
                            "runnerId": pair[arm]["runnerId"],
                            "startedAt": pair[arm]["startedAt"],
                            "completedAt": pair[arm]["completedAt"],
                            "jobSeconds": round(pair[arm]["jobSeconds"], 6),
                            "artifactId": pair[arm]["artifact"]["id"],
                            "artifactName": pair[arm]["artifact"]["name"],
                            "artifactArchiveSha256": pair[arm]["artifact"]["archiveSha256"],
                        }
                        for arm in ARMS
                    },
                }
                for pair in admitted[state]
            ]
            for state in STATES
        },
        "reasonCounts": dict(sorted(reasons.items())),
    }


def collect_qualification(study, run, jobs, artifacts, run_started, run_completed):
    job = only(jobs, lambda item: item.get("name") == "qualification", "qualification-job-inventory")
    require(
        job.get("run_id") == study.run_id
        and is_integer(job.get("run_attempt")) and job.get("run_attempt") == study.attempt
        and job.get("head_sha") == study.workflow_sha and job.get("status") == "completed"
        and job.get("conclusion") == "success", "qualification-job-identity-or-conclusion",
    )
    started = parse_time(job.get("started_at"), "qualification-job-time")
    completed = parse_time(job.get("completed_at"), "qualification-job-time")
    require(run_started <= started < completed <= run_completed, "qualification-job-time")
    name = f"study-qualification-{study.attempt}"
    artifact = only(artifacts, lambda item: item.get("name") == name, "qualification-artifact-missing-or-ambiguous")
    receipt, artifact_info = verify_artifact(
        artifact, run, expected_name=name, member_name="qualification.json", start=started, end=completed,
    )
    return validate_qualification(receipt, study), artifact_info, completed


def index_sample_jobs(study, jobs, evidence):
    by_state = {state: {} for state in STATES}
    for job in jobs:
        parsed = parse_job_suffix(job.get("name"))
        if parsed is None or parsed[1] == 0:
            continue
        state, pair, arm = parsed
        failure = candidate_evidence_step_failure(job, study)
        if failure is not None:
            evidence.candidate_failures.append(failure)
        evidence.attempts[state] += 1
        if pair > study.pairs_per_state:
            evidence.exclude(state, "unexpected-sample-job")
            continue
        key = (pair, arm)
        index = by_state[state]
        index[key] = None if key in index else job
    return by_state


def admit_pair(study, run, artifacts, state, pair, jobs, qualification, qualified_at):
    require(all(jobs.get((pair, arm)) is not None for arm in ARMS), "missing-or-duplicate-sample-job")
    require(qualification is not None, "qualification-unavailable")
    facts = {
        arm: validate_job(jobs[(pair, arm)], study.run_id, study.attempt, study.workflow_sha, state, pair, arm)
        for arm in ARMS
    }
    order = study.definition["pairOrder"]
    first, second = (order["odd"], order["even"]) if pair % 2 else (order["even"], order["odd"])
    require(
        qualified_at <= facts[first]["started"] and facts[first]["completed"] <= facts[second]["started"],
        "sample-job-chronology",
    )
    require(facts["baseline"]["runnerId"] != facts["candidate"]["runnerId"], "sample-runners-not-separated")
    pair_result = {"pair": pair}
    for arm in ARMS:
        arm_facts = facts[arm]
        name = f"sample-{state}-{pair}-{arm}-{study.attempt}"
        artifact = only(artifacts, lambda item: item.get("name") == name, "sample-artifact-missing-or-ambiguous")
        value, artifact_info = verify_artifact(
            artifact, run, expected_name=name, member_name="sample.json",
            start=arm_facts["started"], end=arm_facts["completed"],
        )
        receipt = validate_sample(value, study=study, qualification=qualification, state=state, pair=pair, arm=arm)
        pair_result[arm] = {**arm_facts, "receipt": receipt, "artifact": artifact_info}
    return pair_result


def collect_attempt(study, resource_proof_path):
    run = api(f"actions/runs/{study.run_id}/attempts/{study.attempt}")
    started, completed = validate_run(run, study.run_id, study.attempt, study.workflow_sha)
    jobs = paginated(f"actions/runs/{study.run_id}/attempts/{study.attempt}/jobs", "jobs")
    artifacts = paginated(f"actions/runs/{study.run_id}/artifacts", "artifacts")
    evidence = AttemptEvidence()
    by_state = index_sample_jobs(study, jobs, evidence)

    qualified_at = None
    try:
        evidence.qualification, evidence.qualification_artifact, qualified_at = collect_qualification(
            study, run, jobs, artifacts, started, completed,
        )
    except InvalidEvidence:
        evidence.reasons["qualification-invalid"] = 1

    if resource_proof_path is not None:
        try:
            with resource_proof_path.open("rb") as stream:
                evidence.resource_proof = validate_resource_proof_bytes(stream.read(MAX_RESOURCE_PROOF + 1))
        except (OSError, InvalidEvidence) as error:
            evidence.resource_error = error.reason if isinstance(error, InvalidEvidence) else "resource-proof-unreadable"
            evidence.reasons["external-resource-proof-invalid"] = 1

    for state in STATES:
        for pair in range(1, study.pairs_per_state + 1):
            try:
                result = admit_pair(
                    study, run, artifacts, state, pair, by_state[state], evidence.qualification, qualified_at,
                )
                evidence.admitted[state].append(result)
            except InvalidEvidence as error:
                evidence.exclude(state, error.reason)
    return evidence


def save_outputs(output, retained_dir, report, evidence):
    write_new_json(output, report)
    try:
        retain_samples(retained_dir, (
            (state, pair["pair"], arm, pair[arm]["receipt"])
            for state, pairs in evidence.admitted.items()
            for pair in pairs
            for arm in ARMS
        ))
    except (InvalidEvidence, OSError):
        output.unlink()
        raise


def write_new_json(path, value):
    payload = (json.dumps(value, indent=2, sort_keys=True, allow_nan=False) + "\n").encode("utf-8")
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL
    descriptor = os.open(path, flags, 0o600)
    try:
        with os.fdopen(descriptor, "wb") as stream:
            stream.write(payload)
    except BaseException:
        try:
            path.unlink()
        except OSError:
            pass
        raise


def positive_int(text):
    try:
        result = int(text)
    except ValueError as error:
        raise argparse.ArgumentTypeError("must be a positive integer") from error
    if result < 1:
        raise argparse.ArgumentTypeError("must be a positive integer")
    return result


def workflow_sha(text):
    if not re.fullmatch(r"[0-9a-fA-F]{40}", text):
        raise argparse.ArgumentTypeError("must be a full 40-character hexadecimal SHA")
    return text.lower()


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run", required=True, type=positive_int)
    parser.add_argument("--attempt", required=True, type=positive_int)
    parser.add_argument("--workflow-sha", required=True, type=workflow_sha)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--retained-dir", type=Path)
    parser.add_argument("--resource-proof", type=Path)
    args = parser.parse_args(argv)
    if args.output.suffix.lower() != ".json":
        parser.error("--output must name a .json path")
    if os.path.lexists(args.output):
        parser.error("--output must be a new path")
    try:
        study = load_study_attempt(args.run, args.attempt, args.workflow_sha)
        evidence = collect_attempt(study, args.resource_proof)
        report = build_report(study, evidence)
        save_outputs(args.output, args.retained_dir, report, evidence)
    except (InvalidEvidence, OSError) as error:
        reason = error.reason if isinstance(error, InvalidEvidence) else "report-write-failed"
        parser.exit(2, f"evidence profile study report failed: {reason}\n")
    print(json.dumps({"output": str(args.output), "verdict": report["verdict"]}, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
