"""Validate the independent untimed replay receipt before a paired study can run."""

import hashlib
import re

from evidence_ci_artifacts import InvalidEvidence, parse_json, require, require_sha256


REPLAY_RECEIPT_FILENAME = "untimed-replay-parity.json"
REPLAY_RECEIPT_SCHEMA = 2
# Schema 1 did not carry its reference digest. Only the archived receipt has
# independent evidence of the exact ordinary reference it compared.
PILOT_RECEIPT_SHA256 = "8c9d877dbf2512024d954dd3bb1df7390ae7cb3a59ece4ff0487a98ad6072ef5"
PILOT_ORDINARY_REFERENCE_SHA256 = "ef83f594244f3b02a757ef67d908f91abb60b2c727a7e6910503145009f3e0be"
MAX_RECEIPT = 64 * 1024
MAX_WORKFLOW = 64 * 1024
# The first hosted replay used a temporary push trigger. The reviewed workflow
# removed that trigger and its equivalent job-level event guard afterward.
PILOT_WORKFLOW_BLOBS = (
    "58f8cf801fc5aa59e7004d69c87319efd6897d7c",
    "0d69d7443e79700afed7abaffef215dbf4dc86d9",
)
# This revision only adds the LikeC4 proof glob to the always-run diagnostics
# upload after package verification. It leaves execution, parity inputs and
# receipt generation unchanged for the archived pilot.
PILOT_UPLOAD_WORKFLOW_BLOB = "1fa06b7ae92354c4c83fd93ecdc61bf8eda16276"


def read_replay_file(path, limit, reason_prefix):
    try:
        with path.open("rb") as stream:
            return stream.read(limit + 1)
    except OSError as error:
        raise InvalidEvidence(f"{reason_prefix}-unavailable") from error


def require_study_replay(definition_path, definition, workflow_path):
    """Read the checked-out receipt beside the definition and verify its replay.

    Both files are limited to 64 KiB. Missing or unreadable files raise
    ``InvalidEvidence`` with a file-specific reason.
    """

    receipt = read_replay_file(
        definition_path.with_name(REPLAY_RECEIPT_FILENAME), MAX_RECEIPT, "study-replay-receipt",
    )
    workflow = read_replay_file(workflow_path, MAX_WORKFLOW, "study-replay-workflow")
    validate_study_replay(definition, receipt, workflow)


def validate_study_replay(definition, data, workflow):
    """Validate bounded receipt and replay workflow bytes against the definition.

    Schema 2 binds the exact ordinary reference digest. Schema 1 is accepted
    only for the archived pilot receipt with its original reference digest.
    Both formats check the workflow blob and the frozen fixture, run, plan,
    and runner identities. Mismatches raise ``InvalidEvidence``.
    """

    digest = definition.get("priorUntimedReplayReportSha256")
    require(isinstance(digest, str) and re.fullmatch(r"[a-f0-9]{64}", digest), "study-replay-receipt-pin")
    require(0 < len(data) <= MAX_RECEIPT, "study-replay-receipt-size")
    require_sha256(data, digest, "study-replay-receipt-digest")
    try:
        receipt = parse_json(data)
    except InvalidEvidence as error:
        if error.reason == "invalid-json":
            raise InvalidEvidence("study-replay-receipt-shape") from error
        raise
    require(
        isinstance(receipt, dict) and type(receipt.get("schemaVersion")) is int
        and receipt["schemaVersion"] in (1, REPLAY_RECEIPT_SCHEMA)
        and receipt.get("mode") == "untimed" and type(receipt.get("timingSamplesAdmitted")) is int
        and receipt["timingSamplesAdmitted"] == 0 and receipt.get("timingAdmission") == "blocked",
        "study-replay-receipt-shape",
    )
    reference_digest = definition.get("ordinaryReferenceSha256")
    require(isinstance(reference_digest, str) and re.fullmatch(r"[a-f0-9]{64}", reference_digest),
            "study-replay-reference-digest")
    if receipt["schemaVersion"] == 1:
        require(digest == PILOT_RECEIPT_SHA256 and reference_digest == PILOT_ORDINARY_REFERENCE_SHA256,
                "study-replay-reference-digest")
    else:
        require(receipt.get("ordinaryReferenceSha256") == reference_digest, "study-replay-reference-digest")

    require(receipt.get("parityVerified") is True and receipt.get("mismatches") == [], "study-replay-parity")
    for receipt_field, definition_field in (
        ("ordinaryRun", "ordinaryPackageRun"),
        ("ordinaryAttempt", "ordinaryPackageAttempt"),
        ("replayRun", "priorUntimedReplayRun"),
        ("replayAttempt", "priorUntimedReplayAttempt"),
    ):
        value = receipt.get(receipt_field)
        require(type(value) is int and value > 0 and value == definition.get(definition_field),
                "study-replay-attempt")
    require(
        (receipt.get("fixtureHead"), receipt.get("fixtureBase")) == (definition["head"], definition["base"]),
        "study-replay-fixture",
    )
    plans = {name: definition.get(field) for name, field in (
        ("package", "baselinePlanDigest"), ("coverage", "coveragePlanDigest"), ("native", "nativePlanDigest"),
    )}
    require(
        all(isinstance(digest, str) and re.fullmatch(r"[a-f0-9]{64}", digest) for digest in plans.values())
        and receipt.get("replayPackagePlan") == plans["package"]
        and receipt.get("siblingPlans") == {"coverage": plans["coverage"], "native": plans["native"]},
        "study-replay-plans",
    )

    runner = definition.get("runner")
    require(
        isinstance(runner, dict) and all(isinstance(runner.get(name), str) and runner[name]
                                        for name in ("image", "build", "sdk", "arch", "node", "pnpm", "aspire")),
        "study-replay-runner",
    )
    expected_image = {"name": runner["image"], "version": runner["build"]}
    expected_tools = {
        "dotnet": runner["sdk"], "architecture": runner["arch"].lower(),
        "node": runner["node"], "pnpm": runner["pnpm"], "aspire": runner["aspire"],
    }
    facts = receipt.get("runnerFacts")
    require(isinstance(facts, dict), "study-replay-runner")
    for arm in ("ordinary", "replay"):
        observed = facts.get(arm)
        require(
            isinstance(observed, dict) and observed.get("runnerImage") == expected_image
            and observed.get("toolchain") == expected_tools and observed.get("checkout") == definition["head"],
            "study-replay-runner",
        )

    require(0 < len(workflow) <= MAX_WORKFLOW, "study-replay-workflow-size")
    current_blob = hashlib.sha1(f"blob {len(workflow)}\0".encode() + workflow).hexdigest()
    replay_blob = receipt.get("replayWorkflowBlob")
    pilot_transition = (
        (
            (replay_blob, current_blob) == PILOT_WORKFLOW_BLOBS
            or (
                digest == PILOT_RECEIPT_SHA256
                and (replay_blob, current_blob) == (PILOT_WORKFLOW_BLOBS[0], PILOT_UPLOAD_WORKFLOW_BLOB)
            )
        )
        and receipt["replayRun"] == 46169069579 and receipt["replayAttempt"] == 1
    )
    require(replay_blob == current_blob or pilot_transition, "study-replay-workflow")
