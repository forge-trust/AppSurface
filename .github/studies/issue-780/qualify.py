"""Gate the pair matrix on complete matched untimed replays."""

from hashlib import sha256
import json
import os
from pathlib import Path
import re
import sys


here = Path(__file__).parent
scripts = here.parents[1] / "scripts"
sys.path.insert(0, str(scripts))
from evidence_ci_artifacts import InvalidEvidence, parse_json, require
from evidence_study_observation import PROBE_FIELDS, validate_observation
from evidence_study_quality import build_quality
from evidence_study_replay import require_study_replay
from evidence_study_schedule import ARMS, parse_schedule


def read(path):
    return parse_json(path.read_bytes())


def observations_from_quality(value, definition, plan_digest):
    if not isinstance(value, dict) or set(value) != {"planDigest", "selections"}:
        raise InvalidEvidence("selection-quality-observation-shape")
    if value["planDigest"] != plan_digest:
        raise InvalidEvidence("selection-quality-observation-plan")
    rows = value["selections"]
    cases = definition["selectionQuality"]["cases"]
    if not isinstance(rows, list) or len(rows) != len(cases):
        raise InvalidEvidence("selection-quality-observation-cases")

    observations = {}
    for case, row in zip(cases, rows):
        if not isinstance(row, dict) or set(row) != {
            "case", "scope", "profileId", "requiresPackage", "hasProducers", "requiresCoverage",
            "requiresNativeCoverage", "requiresPackageChecks", "producerIds",
        }:
            raise InvalidEvidence("selection-quality-observation-row")
        producer_ids = row["producerIds"]
        if (
            row["case"] != case["case"] or row["scope"] != "packages"
            or not isinstance(row["profileId"], str) or not row["profileId"]
            or ("expectedProfileId" in case and row["profileId"] != case["expectedProfileId"])
            or not isinstance(producer_ids, list)
            or any(not isinstance(producer, str) or not producer for producer in producer_ids)
            or len(producer_ids) != len(set(producer_ids))
            or type(row["requiresPackage"]) is not bool
            or row["hasProducers"] is not bool(producer_ids)
            or row["requiresPackageChecks"] is not ("package-checks" in producer_ids)
            or type(row["requiresCoverage"]) is not bool
            or type(row["requiresNativeCoverage"]) is not bool
            or ("expectedRequiresCoverage" in case
                and row["requiresCoverage"] is not case["expectedRequiresCoverage"])
            or ("expectedRequiresNativeCoverage" in case
                and row["requiresNativeCoverage"] is not case["expectedRequiresNativeCoverage"])
        ):
            raise InvalidEvidence("selection-quality-observation-selection")
        observations[case["case"]] = producer_ids
    return observations


definition_path = here / "definition.json"
definition_bytes = definition_path.read_bytes()
definition = parse_json(definition_bytes)
require_study_replay(definition_path, definition, here.parents[1] / "workflows/evidence-profile-replay.yml")
schedule = parse_schedule(definition)
pair_matrix = schedule.matrix()
env = os.environ
run = int(env["GITHUB_RUN_ID"])
attempt = int(env["GITHUB_RUN_ATTEMPT"])
study_sha = env["GITHUB_SHA"]
seed = env["SEED_SHA"]
require(re.fullmatch(r"[0-9a-f]{64}", seed), "qualification-warm-seed-digest")
probes = Path(sys.argv[1])
require(len(list(probes.iterdir())) == len(schedule.states) * len(ARMS), "qualification-probe-count")
candidate_policy = definition["candidatePolicySha256"]
candidate_plan = None
quality_observations = {}
for state in schedule.states:
    for arm in ARMS:
        probe = probes / f"probe-{state}-{arm}-{attempt}"
        sample = read(probe / "sample.json")
        require(isinstance(sample, dict) and set(sample) == PROBE_FIELDS, "qualification-probe-shape")
        require(sample["qualificationOnly"] is True, "qualification-probe-mode")
        validate_observation(
            sample, definition, run_identity=(run, attempt, study_sha),
            state=state, pair=0, arm=arm, warm_seed=seed,
        )
        quality_value = read(probe / "quality.json")
        observations = observations_from_quality(quality_value, definition, sample["planDigest"])
        if arm in quality_observations:
            require(quality_observations[arm] == observations, "qualification-probe-quality-drift")
        quality_observations[arm] = observations
        if arm == "baseline":
            require(sample["policySha256"] == definition["baselinePolicySha256"], "qualification-baseline-policy")
            require(sample["planDigest"] == definition["baselinePlanDigest"], "qualification-baseline-plan")
            require(sample["claim"] == "TargetedComplete" and sample["selection"] is True, "qualification-baseline-claim")
        else:
            require(sample["claim"] == "NoEvidenceRequired" and sample["selection"] is False, "qualification-candidate-claim")
            require(sample["policySha256"] == candidate_policy, "qualification-candidate-policy")
            plan_digest = sample["planDigest"]
            require(isinstance(plan_digest, str) and re.fullmatch(r"[0-9a-f]{64}", plan_digest),
                    "qualification-candidate-plan")
            if candidate_plan is not None:
                require(candidate_plan == plan_digest, "qualification-candidate-plan-drift")
            candidate_plan = plan_digest

quality = build_quality(definition, quality_observations["baseline"], quality_observations["candidate"])

receipt = {
    "schemaVersion": 1,
    "run": run,
    "attempt": attempt,
    "studySha": study_sha,
    "definitionSha256": sha256(definition_bytes).hexdigest(),
    "baselinePolicySha256": definition["baselinePolicySha256"],
    "candidatePolicySha256": candidate_policy,
    "candidatePlanDigest": candidate_plan,
    "warmSeedSha256": seed,
    "parityVerified": True,
    "selectionQuality": quality,
    "resourceProofPassed": False,
}
Path(sys.argv[2]).write_text(json.dumps(receipt, indent=2) + "\n")
with open(env["GITHUB_OUTPUT"], "a") as stream:
    print(f"policy={candidate_policy}\nplan={candidate_plan}", file=stream)
    print(f"matrix={json.dumps(pair_matrix, separators=(',', ':'))}", file=stream)
