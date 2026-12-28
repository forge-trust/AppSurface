"""Verify the shared receipt, account identities and N03 prerequisite of a private qualification job."""

import re

from baseline_records import ARCHIVE_NAMES as BASELINE_NAMES, decode, require, validate_n03_archive

ARCHIVE_NAMES = BASELINE_NAMES | {"negative-descriptor.json", "negative-account-ids.tsv"}
# Independent of script rendering. Each row fixes family, account disposition and supervisor exit.
EXPECTED_RESULTS = {
    "N04": ("broker", "quarantined", 1),
    "N05": ("collision", "quarantined", 1),
    "N06": ("collision", "quarantined", 1),
    "N07": ("lifecycle", "quarantined", 1),
    "N08": ("lifecycle", "removed", 1),
    "N09": ("lifecycle", "removed", 1),
    "N10": ("shutdown", "quarantined", 1),
    "N11": ("shutdown", "quarantined", 1),
    "N12": ("shutdown", "removed", 0),
}
FIX = b" Fix: use an explicit mode and supported protected worker. See start-here/evidencehost.md.\n"
ROOT_ERROR = b"ASEVD410: The protected empty Observation execution or final cleanup could not be established." + FIX
# The selected worker must terminate before EXIT with this specific server failure.
CONTROL_FAILURE = {"stage": "WorkerTerminalTaskCompleted", "operation": None,
                   "error_kind": "Unknown", "diagnostic_code": None}
ROOT_FAILURE = {"schema": "evidence-native-observation-failure-v4", "phase": "ServerRun",
                "error_kind": "Admission", "diagnostic_code": "ASEVD410", "account_failure": None,
                "control_failure": CONTROL_FAILURE, "custody_failure": None}


def _accounts(raw):
    require(len(raw) <= 128 and re.fullmatch(rb"[1-9][0-9]{0,9}(?:\t[1-9][0-9]{0,9}){4}\n", raw),
            "slot-account-record")
    ids = tuple(map(int, raw.split()))
    require(max(ids) < 2**32 - 1 and ids[0] != ids[2] and len({ids[1], ids[3], ids[4]}) == 3,
            "slot-account-identities")
    return ids


def require_fixture_result(members, *, source, base, generation, case):
    """Return the original generation, policy digest and five account IDs after fixture checks."""
    require(case in EXPECTED_RESULTS, "slot-case")
    family, disposition, root_exit = EXPECTED_RESULTS[case]
    if root_exit != 0:
        require(members["logs/n01.stdout"] == b""
                and not {"raw-evidence-plan.json", "raw-evidence-manifest.json", "raw-evidence-summary.json",
                         "final-files.sha256"}.intersection(members), "slot-no-publication")
    result = decode(members["fixture-result.json"])
    run, policy = result["generation"], result["policy_sha256"]
    require(re.fullmatch("[0-9a-f]{32}", run) and re.fullmatch("[0-9a-f]{64}", policy)
            and result == {
                "schema": f"issue779-slot-{family}-v1", "control": case, "generation": run,
                "input_generation": generation, "source_revision": source, "base_revision": base,
                "policy_sha256": policy, "owner_unit": f"appsurface-evidence-owner-{run}.service",
                "worker_unit": f"appsurface-evidence-worker-{run}.service", "root_exit": root_exit,
                "n02_exit": 1,
                "n03_exit": 0, "n03_result_sha256": result["n03_result_sha256"], "account_disposition": disposition,
                "owned_process_groups_joined": True, "trusted_enabled": False, "native_acceptance": False,
            } and all(type(result[k]) is int for k in ("root_exit", "n02_exit", "n03_exit"))
            and all(type(result[k]) is bool for k in ("owned_process_groups_joined", "trusted_enabled", "native_acceptance")),
            "slot-result")
    require(members["fixture-stdout.log"].endswith(f"{case}_SLOT_{family.upper()}_TERMINAL\n".encode()),
            "slot-fixture-terminal")
    policy_record = (f"  /run/appsurface-evidence-fixture/{run}/request.json\n"
                     f"{policy}  /var/lib/appsurface-evidence-fixture/{run}/tool/fixture-policy.json\n").encode()
    hashes = members["request-policy.sha256"]
    require(re.fullmatch(rb"[0-9a-f]{64}", hashes[:64]) and hashes[64:] == policy_record, "slot-request-policy")
    validate_n03_archive(members, source=source, expected_hash=result["n03_result_sha256"])
    return run, policy, _accounts(members["negative-account-ids.tsv"])
