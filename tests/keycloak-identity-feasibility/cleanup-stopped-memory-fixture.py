#!/usr/bin/env python3
"""Remove only the exact stopped resources of an injected failed anchor fixture; retain its failed active marker.

This is fixture-owned cleanup, not the product recovery API. It never starts or stops a workload, never clears
active state, and refuses other failed-run kinds. An independent stopped observer must accept all resources first.
"""

import argparse
import hashlib
import json
import os
from pathlib import Path
import sys
import time
import uuid

import memory_fixture as boundary
from replay_environment import read_json_receipt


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
            or not root.name.startswith("i888-memory-run-") or root.stat().st_uid != os.getuid()):
        raise ValueError("unqualified private fixture root")
    observation = json.loads((root / "stopped-observation.json").read_text())
    config = observation["config"]
    resources = observation["resources"]
    if (not observation["injectObserverFailure"] or config["root"] != str(root)
            or config["privateInput"] != str(root / "private-input.json")
            or config["name"] != "appsurface-issue888-memory-" + config["runId"]
            or config["daemonId"] != failed["daemonId"] or len(resources) != 4):
        raise ValueError("fixture identity changed")
    names = {config["name"] + suffix for suffix in ("", "-worker", "-web", "-foreign")}
    if {member["name"] for member, _ in resources} != names:
        raise ValueError("unexpected fixture resources")
    for member, _ in resources:
        if any(member[key] != config[key] for key in ("root", "runId", "daemonId", "imageId")):
            raise ValueError("foreign fixture resource")
    args.evidence.mkdir(parents=True, exist_ok=False)
    docker = boundary.Docker()
    expected = {"ownerId": config["runId"], "daemonId": config["daemonId"], "name": config["name"]}
    started = time.monotonic()
    deadline = started + boundary.STOP_LIMIT
    active = root / "active.json"
    private_input = Path(config["privateInput"])
    with boundary.held_lock(root):
        marker_before = active.read_bytes()
        if json.loads(marker_before) != expected or not private_input.is_file():
            raise RuntimeError("failure did not retain active owner and private input")
        boundary.durable_new(args.evidence / "retained-at-failure.json", {
            "activeOwner": expected, "privateInputExists": True, "originalPassed": failed["passed"],
            "originalFault": failed["fault"], "originalReceiptSha256": original_receipt.sha256})
        # Keep the original injected observation untouched. Only this separate cleanup observation is uninjected.
        observation["injectObserverFailure"] = False
        cleanup_observation = root / ("fixture-cleanup-observation-" + uuid.uuid4().hex + ".json")
        boundary.durable_new(cleanup_observation, observation)
        observed = boundary.run_stopped_observer(cleanup_observation, deadline)
        preclean = boundary.read_stopped_observation(observed, (identifier for _, identifier in resources))
        if preclean is None:
            raise RuntimeError("independent cleanup observation unavailable")
        boundary.durable_new(args.evidence / "preclean.json", preclean)

        source_hashes = {
            name: hashlib.sha256(Path(__file__).with_name(name).read_bytes()).hexdigest()
            for name in ("cleanup-stopped-memory-fixture.py", "memory_fixture.py", "replay_environment.py")
        }
        result = {"schema": 1, "kind": "exact-stopped-fixture-cleanup", "passed": False,
                  "workloadsStarted": False, "workloadsStopped": False, "activeMarkerRetained": None,
                  "retainedMarkerUnchanged": None, "originalFailurePreserved": True,
                  "originalReceiptSha256": original_receipt.sha256, "privateInputRemovedAfterObservation": False,
                  "sourceSha256": source_hashes["cleanup-stopped-memory-fixture.py"],
                  "sourceHashes": source_hashes}
        removed = []
        unconfirmed_removal = None

        def write_receipt():
            result["resourcesRemoved"] = list(reversed(removed))
            result["seconds"] = time.monotonic() - started
            boundary.durable_new(args.evidence / "receipt.json", result)

        try:
            for member, identifier in reversed(resources):
                step = {"operation": "verify-stopped-container", "target": identifier}
                boundary.verify_stopped(docker, member, identifier, deadline)
                step = {"operation": "remove-container", "target": identifier}
                unconfirmed_removal = step
                docker.run("rm", identifier, deadline=deadline)
                if docker.run("ps", "-aq", "--no-trunc", "--filter", "name=^/" + member["name"] + "$",
                              deadline=deadline).stdout.strip():
                    raise RuntimeError("fixture removal unavailable")
                removed.append(identifier)
                unconfirmed_removal = None
            step = {"operation": "remove-private-input", "target": private_input.name}
            boundary.remaining(deadline)
            unconfirmed_removal = step
            private_input.unlink()
            boundary.sync_directory(root)
            result["privateInputRemovedAfterObservation"] = True
            unconfirmed_removal = None
            step = {"operation": "verify-cleanup-completion"}
            if active.read_bytes() != marker_before:
                raise RuntimeError("failed active marker changed")
            boundary.remaining(deadline)
        except Exception as error:
            if removed or unconfirmed_removal is not None:
                result["failure"] = {
                    "step": step, "type": type(error).__name__, "message": str(error)[:240],
                    "unconfirmedRemoval": unconfirmed_removal,
                }
                try:
                    marker_after = active.read_bytes()
                except FileNotFoundError:
                    result.update(activeMarkerRetained=False, retainedMarkerUnchanged=False)
                except OSError:
                    pass
                else:
                    result.update(activeMarkerRetained=True, retainedMarkerUnchanged=marker_after == marker_before)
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
