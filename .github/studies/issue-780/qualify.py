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
from evidence_study_quality import InvalidEvidence, build_pair_matrix, build_quality


def read(path):
    return json.loads(path.read_bytes())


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


definition = read(here / "definition.json")
env = os.environ
run = int(env["GITHUB_RUN_ID"])
attempt = int(env["GITHUB_RUN_ATTEMPT"])
study_sha = env["GITHUB_SHA"]
seed = env["SEED_SHA"]
assert re.fullmatch(r"[0-9a-f]{64}", seed)
probes = Path(sys.argv[1])
assert len(list(probes.iterdir())) == len(definition["states"]) * 2
candidate_policy = candidate_plan = None
quality_observations = {}
for state in definition["states"]:
    for arm in ("baseline", "candidate"):
        probe = probes / f"probe-{state}-{arm}-{attempt}"
        sample = read(probe / "sample.json")
        assert sample["qualificationOnly"] and sample["pair"] == 0
        assert (sample["arm"], sample["state"]) == (arm, state)
        assert (sample["run"], sample["attempt"], sample["studySha"]) == (run, attempt, study_sha)
        assert sample["cacheSeedSha256"] == (seed if state == "warm" else None)
        assert sample["head"] == definition["head"] and sample["base"] == definition["base"]
        assert sample["sourceDigest"] == definition["sourceDigest"]
        assert sample["runnerImageVersion"] == definition["runner"]["build"]
        assert sample["sdk"] == definition["runner"]["sdk"]
        quality_value = read(probe / "quality.json")
        observations = observations_from_quality(quality_value, definition, sample["planDigest"])
        if arm in quality_observations:
            assert quality_observations[arm] == observations
        quality_observations[arm] = observations
        if arm == "baseline":
            assert sample["policySha256"] == definition["baselinePolicySha256"]
            assert sample["planDigest"] == definition["baselinePlanDigest"]
            assert sample["claim"] == "TargetedComplete" and sample["selection"]
        else:
            assert sample["claim"] == "NoEvidenceRequired" and not sample["selection"]
            if candidate_policy is not None:
                assert (candidate_policy, candidate_plan) == (sample["policySha256"], sample["planDigest"])
            candidate_policy, candidate_plan = sample["policySha256"], sample["planDigest"]

quality = build_quality(definition, quality_observations["baseline"], quality_observations["candidate"])
pair_matrix = build_pair_matrix(definition)

receipt = {
    "schemaVersion": 1,
    "run": run,
    "attempt": attempt,
    "studySha": study_sha,
    "definitionSha256": sha256((here / "definition.json").read_bytes()).hexdigest(),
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
