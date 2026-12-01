"""Emit one bounded observation after the repository gate verifies it."""

import hashlib
import json
import os
from pathlib import Path
import sys

here = Path(__file__).parent
scripts = here.parents[1] / "scripts"
sys.path.insert(0, str(scripts))
from evidence_ci_artifacts import require
from evidence_ordinary_reference import (
    PACKAGE_PROOF_STAGES,
    package_proof_files,
    package_stage_outcomes,
    read_study_baseline_proof,
)
from evidence_study_observation import DURATION_FIELDS, OBSERVATION_SCHEMA, TOOLCHAIN_FIELDS
from timing import read_phase_totals


def read(path):
    return json.loads(path.read_bytes())


root = Path(sys.argv[1])
definition_path = Path(sys.argv[2])
definition = read(definition_path)
env = os.environ
arm = env["ARM"]
pair = int(env["PAIR"])
state = env["STATE"]
require(arm in {"baseline", "candidate"} and state in definition["states"], "study-receipt-arm-state")
require(0 <= pair <= definition["pairsPerState"], "study-receipt-pair-range")
plan = read(root / "plan/evidence-plan.json")
selection = read(root / "plan/selection.json")
manifest = read(root / "proof/evidence-manifest.json")
metrics = manifest["Metrics"]
claim = "TargetedComplete" if arm == "baseline" else "NoEvidenceRequired"
require(manifest["PlanDigest"] == plan["PlanDigest"], "study-receipt-plan-digest")
require(
    selection["producerIds"] == (["package-checks"] if arm == "baseline" else []),
    "study-receipt-selected-producers",
)
require(
    selection["requiresPackageChecks"] is (arm == "baseline"),
    "study-receipt-package-checks-selection",
)
require(
    selection["requiresCoverage"] is False and selection["requiresNativeCoverage"] is False,
    "study-receipt-coverage-selection",
)
require(manifest["ClaimKind"] == claim, "study-receipt-claim")
require(manifest["ExecutionVerdict"] == "Passed", "study-receipt-execution-verdict")
require(manifest["Eligibility"] == "PullRequestGate", "study-receipt-eligibility")
require(
    manifest["SelectedObligationIds"] == manifest["ClosedObligationIds"],
    "study-receipt-obligation-closure",
)
require(manifest["UnmediatedObligationIds"] == [], "study-receipt-unmediated-obligations")
require(manifest.get("ReuseCount", 0) == 0, "study-receipt-reuse-count")
require(metrics["CleanupCompleted"] is True, "study-receipt-cleanup-completion")
require(metrics["ResourceReadinessMilliseconds"] == 0, "study-receipt-resource-readiness")
require(manifest["ResourceResults"] == [], "study-receipt-resource-results")
if arm == "baseline":
    ordinary_proof = read_study_baseline_proof(definition_path, definition)
    require(plan["PlanDigest"] == ordinary_proof["planDigest"], "study-receipt-baseline-plan-digest")
    require(
        sorted(manifest["ClosedObligationIds"]) == sorted(ordinary_proof["closedObligations"]),
        "study-receipt-package-checks-obligations",
    )
    [producer] = manifest["ProducerResults"]
    require(producer["ProducerId"] == "package-checks", "study-receipt-package-checks-producer")
    require(
        package_proof_files(producer["Artifacts"]) == package_proof_files(ordinary_proof["proofFiles"]),
        "study-receipt-package-checks-artifacts",
    )
    transcript = next(item for item in producer["Artifacts"] if item["LogicalName"] == "transcript")
    stages = read(root / "proof/artifacts/package-checks" / transcript["RelativePath"])
    require(
        package_stage_outcomes(stages) == PACKAGE_PROOF_STAGES,
        "study-receipt-package-checks-transcript",
    )
else:
    require(
        manifest["ClosedObligationIds"] == [] and manifest["ProducerResults"] == [],
        "study-receipt-candidate-empty-evidence",
    )

phases = read_phase_totals(root / "phases")
runner = definition["runner"]
result = {
    "schemaVersion": OBSERVATION_SCHEMA, "run": int(env["GITHUB_RUN_ID"]), "attempt": int(env["GITHUB_RUN_ATTEMPT"]),
    "studySha": env["GITHUB_SHA"], "head": definition["head"], "base": definition["base"],
    "arm": arm, "pair": pair, "state": state, "sourceDigest": read(root / "changes/source-state.json")["sourceDigest"],
    "policySha256": hashlib.sha256((root / "policy.json").read_bytes()).hexdigest(),
    "planDigest": plan["PlanDigest"], "claim": claim, "resources": 0,
    "cleanupMs": metrics["CleanupMilliseconds"], "resourceStartupMs": 0,
    "plannerMs": phases["planner"], "manifestMs": phases["manifest"],
    "cacheSeedSha256": env["WARM_SEED_SHA"] if state == "warm" else None,
    "runnerImage": runner["image"], "runnerImageVersion": env["ImageVersion"],
    "sdk": runner["sdk"], "selection": bool(selection["producerIds"]),
}
for tool in TOOLCHAIN_FIELDS:
    result[tool] = runner[tool] if arm == "baseline" else None
if pair == 0:
    result["qualificationOnly"] = True
    for key in DURATION_FIELDS:
        del result[key]
(root / "sample.json").write_text(json.dumps(result, indent=2) + "\n")
