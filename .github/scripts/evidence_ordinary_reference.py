"""Load the digest-pinned ordinary CI reference shared by the #780 replay and study."""

from hashlib import sha256
import json
from pathlib import PurePosixPath

from evidence_ci_artifacts import require


REPOSITORY = "forge-trust/AppSurface"
MAX_REFERENCE = 256 * 1024
PACKAGE_PROOF_STAGES = (("gate", 0), ("verify", 0), ("verify-packages", 0))


def read_ordinary_reference(path, digest, *, pull_request=None):
    """Read a qualified schema-v1 reference up to 256 KiB, checking its raw SHA-256."""

    with path.open("rb") as stream:
        data = stream.read(MAX_REFERENCE + 1)
    require(0 < len(data) <= MAX_REFERENCE, "ordinary-reference-size")
    require(sha256(data).hexdigest() == digest, "ordinary-reference-digest")
    reference = json.loads(data)
    require(
        isinstance(reference, dict)
        and reference.get("schemaVersion") == 1
        and reference.get("repository") == REPOSITORY
        and reference.get("issue") == 780
        and type(reference.get("pullRequest")) is int and reference["pullRequest"] > 0
        and (pull_request is None or reference["pullRequest"] == pull_request)
        and reference.get("ordinaryReferenceQualified") is True
        and reference.get("untimedReplayVerified") is False
        and reference.get("timingSamplesAdmitted") == 0,
        "ordinary-reference-identity",
    )
    return reference


def read_study_baseline_proof(definition_path, definition):
    """Return the bound package proof after checking all three frozen baseline plans."""

    reference = read_ordinary_reference(
        definition_path.with_name("ordinary-reference.json"), definition["ordinaryReferenceSha256"],
    )
    require(
        (reference.get("head"), reference.get("selectionMergeBase"), reference.get("normalizedChangeDigest"))
        == (definition["head"], definition["base"], definition["sourceDigest"]),
        "study-ordinary-reference-source",
    )
    workflows = reference.get("ordinaryWorkflows")
    require(isinstance(workflows, list) and all(isinstance(lane, dict) for lane in workflows),
            "study-ordinary-reference-package-lane")
    ordinary = _ordinary_lane(workflows, "packages")
    _require_study_sibling_plans(workflows, definition)
    require(
        (ordinary.get("run"), ordinary.get("attempt"), ordinary.get("workflowBlob"))
        == (
            definition["ordinaryPackageRun"], definition["ordinaryPackageAttempt"],
            definition["ordinaryPackageWorkflowBlob"],
        ),
        "study-ordinary-reference-package-run",
    )
    proofs = ordinary.get("proofs")
    require(isinstance(proofs, list) and len(proofs) == 1, "study-ordinary-reference-package-proof")
    proof = proofs[0]
    require(
        isinstance(proof, dict) and proof.get("claim") == "TargetedComplete"
        and proof.get("planDigest") == definition["baselinePlanDigest"],
        "study-ordinary-reference-package-plan",
    )
    obligations = proof.get("closedObligations")
    require(
        isinstance(obligations, list) and obligations
        and all(isinstance(item, str) and item for item in obligations)
        and len(set(obligations)) == len(obligations),
        "study-ordinary-reference-obligations",
    )
    artifacts = proof.get("proofFiles")
    require(
        isinstance(artifacts, list)
        and all(
            isinstance(artifact, dict)
            and all(isinstance(artifact.get(key), str) and artifact[key] for key in ("LogicalName", "RelativePath"))
            for artifact in artifacts
        ),
        "study-ordinary-reference-proof-files",
    )
    files = package_proof_files(artifacts)
    roles = {role for role, _ in files}
    require(
        len(roles) == len(files) and "transcript" in roles
        and all(
            not PurePosixPath(path).is_absolute()
            and ".." not in PurePosixPath(path).parts
            and "\\" not in path
            for _, path in files
        ),
        "study-ordinary-reference-proof-files",
    )
    return proof


def _ordinary_lane(workflows, scope):
    """Return the unique captured lane for the requested scope."""

    lanes = [lane for lane in workflows if lane.get("scope") == scope]
    require(len(lanes) == 1, f"study-ordinary-reference-{scope}-lane")
    return lanes[0]


def _require_study_sibling_plans(workflows, definition):
    """Check the frozen empty coverage and native plans against every ordinary proof."""

    for scope in ("coverage", "native"):
        proofs = _ordinary_lane(workflows, scope).get("proofs")
        expected = definition.get(f"{scope}PlanDigest")
        require(
            isinstance(expected, str) and len(expected) == 64
            and isinstance(proofs, list) and proofs
            and all(
                isinstance(proof, dict) and proof.get("claim") == "NoEvidenceRequired"
                and proof.get("planDigest") == expected
                for proof in proofs
            ),
            f"study-ordinary-reference-{scope}-plan",
        )


def package_proof_files(artifacts):
    """Return ordered logical roles and relative paths for proof inventory comparison."""

    return sorted((artifact["LogicalName"], artifact["RelativePath"]) for artifact in artifacts)


def package_stage_outcomes(stages):
    """Return ordered stage names and integer exit codes from a package proof."""

    require(
        isinstance(stages, list) and all(
            isinstance(stage, dict) and isinstance(stage.get("Stage"), str)
            and type(stage.get("ExitCode")) is int
            for stage in stages
        ),
        "package-proof-stage-shape",
    )
    return tuple((stage["Stage"], stage["ExitCode"]) for stage in stages)
