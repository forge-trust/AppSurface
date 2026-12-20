#!/usr/bin/env python3
"""Remove only the exact stopped resources of an injected failed anchor fixture; retain its failed active marker.

This is fixture-owned cleanup, not the product recovery API. It never starts or stops a workload, never clears
active state, and refuses other failed-run kinds. An independent stopped observer must accept all resources first.
"""

import argparse
import fcntl
import hashlib
import json
import os
from pathlib import Path
import sys
import time
import uuid

import memory_fixture as boundary
from replay_environment import (STOP_BOUND_SECONDS, CleanupProgress, cleanup_failure_marker_fields,
                                read_json_receipt, sync_directory)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--receipt", type=Path, required=True)
    parser.add_argument("--evidence", type=Path, required=True)
    args = parser.parse_args()
    os.umask(0o077)
    original_receipt = read_json_receipt(args.receipt)
    failed = original_receipt.value
    if (failed["passed"] or not failed.get("workerAnchor") or not failed.get("injectedStopObserverFailure")
            or failed["fault"] != "AssertionError: independent-stop-before-clean"
            or failed.get("observerResult") != boundary.INJECTED_STOP_OBSERVER_RESULT
            or failed.get("retainedAtObserverFailure") != {"active": True, "privateInput": True}):
        raise ValueError("not the expected failed observer fixture")
    root = Path(failed["runtimeRoot"])
    if (root.is_symlink() or root.resolve() != root or root.parent != boundary.MEMORY_FIXTURE_ROOT_PARENT
            or not root.name.startswith(boundary.MEMORY_FIXTURE_RUN_PREFIX) or root.stat().st_uid != os.getuid()):
        raise ValueError("unqualified private fixture root")
    observation = json.loads((root / "stopped-observation.json").read_text())
    expected_lock = failed.get("ownerLockIdentity")
    if not isinstance(expected_lock, dict) or observation.get("ownerLockIdentity") != expected_lock:
        raise ValueError("original fixture owner lock identity unavailable or changed")
    config = observation["config"]
    resources = observation["resources"]
    if (not observation["injectObserverFailure"] or config["root"] != str(root)
            or config["privateInput"] != str(root / "private-input.json")
            or config["name"] != boundary.MEMORY_FIXTURE_CONTAINER_PREFIX + config["runId"]
            or config["daemonId"] != failed["daemonId"] or len(resources) != 4):
        raise ValueError("fixture identity changed")
    # Remove dependents before the shared anchor regardless of observation order.
    removal_names = tuple(config["name"] + suffix for suffix in ("-foreign", "-web", "-worker", ""))
    if {member["name"] for member, _ in resources} != set(removal_names):
        raise ValueError("unexpected fixture resources")
    for member, _ in resources:
        if any(member[key] != config[key] for key in ("root", "runId", "daemonId", "imageId")):
            raise ValueError("foreign fixture resource")
    resources_by_name = {member["name"]: (member, identifier) for member, identifier in resources}
    removal_order = [resources_by_name[name] for name in removal_names]
    expected = {"ownerId": config["runId"], "daemonId": config["daemonId"], "name": config["name"]}
    started = time.monotonic()
    deadline = started + STOP_BOUND_SECONDS
    active = root / "active.json"
    private_input = Path(config["privateInput"])
    with boundary.open_existing_owner_lock(root) as owner_lock:
        fcntl.flock(owner_lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        boundary.require_owner_lock(root, owner_lock, expected_lock)
        marker_before = active.read_bytes()
        if json.loads(marker_before) != expected or not private_input.is_file():
            raise RuntimeError("failure did not retain active owner and private input")
        args.evidence.mkdir(parents=True, exist_ok=False)
        docker = boundary.Docker()
        boundary.durable_new(args.evidence / "retained-at-failure.json", {
            "activeOwner": expected, "privateInputExists": True, "originalPassed": failed["passed"],
            "originalFault": failed["fault"], "originalReceiptSha256": original_receipt.sha256})
        # Keep the original injected observation untouched. Only this separate cleanup observation is uninjected.
        observation["injectObserverFailure"] = False
        cleanup_observation = root / ("fixture-cleanup-observation-" + uuid.uuid4().hex + ".json")
        boundary.durable_new(cleanup_observation, observation)
        observed = boundary.run_stopped_observer(cleanup_observation, deadline)
        preclean = boundary.read_stopped_observation(observed, (identifier for _, identifier in resources), expected_lock)
        if preclean is None:
            raise RuntimeError("independent cleanup observation unavailable")
        boundary.require_owner_lock(root, owner_lock, expected_lock)
        boundary.durable_new(args.evidence / "preclean.json", preclean)

        source_hashes = {
            name: hashlib.sha256(Path(__file__).with_name(name).read_bytes()).hexdigest()
            for name in ("cleanup-stopped-memory-fixture.py", "memory_fixture.py", "replay_environment.py")
        }
        result = {"schema": 1, "kind": "exact-stopped-fixture-cleanup", "passed": False,
                  "workloadsStarted": False, "workloadsStopped": False, "activeMarkerRetained": None,
                  "retainedMarkerUnchanged": None, "originalFailurePreserved": True,
                  "originalReceiptSha256": original_receipt.sha256, "privateInputRemovedAfterObservation": False,
                  "ownerLockIdentity": expected_lock,
                  "sourceSha256": source_hashes["cleanup-stopped-memory-fixture.py"],
                  "sourceHashes": source_hashes}

        def require_unchanged_owner():
            boundary.require_unchanged_owner(root, owner_lock, expected_lock, marker_before, deadline)

        progress = CleanupProgress(require_unchanged_owner)

        def remove_container(member, identifier):
            docker.run("rm", identifier, deadline=deadline)
            if boundary.container_ids_by_exact_name(docker, member["name"], deadline=deadline):
                raise RuntimeError("fixture removal unavailable")

        def remove_private_input():
            private_input.unlink()
            sync_directory(root)

        def write_receipt():
            result["resourcesRemoved"] = list(reversed(progress.acknowledged.get("remove-container", ())))
            result["privateInputRemovedAfterObservation"] = bool(progress.acknowledged.get("remove-private-input"))
            result["seconds"] = time.monotonic() - started
            boundary.durable_new(args.evidence / "receipt.json", result)

        try:
            for member, identifier in removal_order:
                progress.step = {"operation": "verify-stopped-container", "target": identifier}
                boundary.verify_stopped(docker, member, identifier, deadline)
                progress.remove("remove-container", identifier, remove_container, member, identifier)
            progress.remove("remove-private-input", private_input.name, remove_private_input)
            progress.step = {"operation": "verify-cleanup-completion"}
            require_unchanged_owner()
        except Exception as error:
            if progress.removal_attempted:
                result["failure"] = progress.failure_record(error)
                try:
                    marker_after = active.read_bytes()
                except FileNotFoundError:
                    result.update(cleanup_failure_marker_fields(marker_before, None))
                except OSError:
                    pass
                else:
                    result.update(cleanup_failure_marker_fields(marker_before, marker_after))
                try:
                    write_receipt()
                except OSError as evidence_error:
                    print(f"fixture cleanup could not write the failure receipt: {evidence_error}", file=sys.stderr)
            raise
        else:
            result.update(passed=True, activeMarkerRetained=True, retainedMarkerUnchanged=True)
            write_receipt()
    print(json.dumps(result))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
