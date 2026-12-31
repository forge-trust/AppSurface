"""Read back the original protected shutdown observations. No record grants authority."""

import hashlib
import json
import re

from baseline_records import decode, require
from check_slot_identity import (FIXTURE_SECONDS, MAX_PID, MAX_STREAM_BYTES, UINT64_MAX,
                                 require_live_worker, require_worker_descriptor)
from private_records import (ARCHIVE_NAMES, ROOT_ERROR, ROOT_FAILURE, require_descriptor_source, require_exact,
                             require_fixture_result, require_positive)

__all__ = ("ARCHIVE_NAMES", "validate")


def _digest(raw):
    return hashlib.sha256(raw).hexdigest()


def _publication(members):
    summary = dict(ClaimKind="ObservationOnly", CleanupCompleted=True, Eligibility="Informational",
                   ExecutionVerdict="Passed", Mode="Observation")
    raw = members["logs/n01.stdout"]
    require(0 < len(raw) <= 4096, "shutdown-summary")
    require_exact(decode(raw), summary, "shutdown-summary")
    hashes = b""
    for name in ("evidence-plan.json", "evidence-manifest.json", "evidence-summary.json"):
        raw = members["raw-" + name]
        require(0 < len(raw) <= 20971520, "shutdown-file")
        value = decode(raw)
        require(type(value) is dict, "shutdown-object")
        hashes += f"{_digest(raw)}  {name}\n".encode()
        if name == "evidence-manifest.json":
            require(value["Metrics"]["CleanupCompleted"] is True and value["ResourceResults"] == []
                    and value["ProducerResults"] == []
                    and all(value[key] == summary[key] for key in summary if key != "CleanupCompleted"),
                    "shutdown-manifest")
    require(hashes == members["final-files.sha256"], "shutdown-files")


def _root(members, case):
    raw = members["logs/n01.stderr"]
    frame, lf, tail = raw.partition(b"\n")
    require(len(raw) <= 6144 and 0 < len(frame) <= 4096 and lf and b"\r" not in raw, "shutdown-frame")
    if case in ("N12", "N16"):
        require(not tail, "shutdown-success")
        _publication(members)
    else:
        failure, lf, error = tail.partition(b"\n")
        expected = ROOT_FAILURE if case == "N11" else dict(
            ROOT_FAILURE, phase="WorkerStart", error_kind="Cancelled", diagnostic_code=None, control_failure=None)
        require(lf and error == ROOT_ERROR, "shutdown-error")
        require_exact(decode(failure), expected, "shutdown-reason")
    return decode(frame)


def _observation(case, frame, group):
    observation = frame["observation"]
    code, status = frame["code"], frame["status"]
    length, digest = frame["stderr_bytes"], frame["stderr_sha256"]
    require(type(code) is int and type(status) is int and type(length) is int and 0 <= length <= MAX_STREAM_BYTES
            and re.fullmatch("[0-9a-f]{64}", digest) and (length == 0) == (digest == _digest(b"")),
            "shutdown-terminal")
    if case == "N10":
        job = observation["late_job"]
        require(re.fullmatch(r"/org/freedesktop/systemd1/job/[1-9][0-9]{0,9}", job)
                and (code, status) in ((2, 15), (2, 9), (1, 143)), "shutdown-pending")
        return dict(late_job=job, start_published=False, start_cancelled=True)
    if case == "N11":
        grace = FIXTURE_SECONDS["stopping_seconds"]
        elapsed = observation["ready_to_terminal_ms"]
        minimum = len(b"ASEVDOBS-ENTERED:N11\nOwned Evidence callback or write remained active after its bounded grace.")
        require(code in (2, 3) and status == 6 and length >= minimum
                and type(elapsed) is int and elapsed >= grace * 1000, "shutdown-stall")
        return dict(callback="resolve", grace_seconds=grace, ready_to_terminal_ms=elapsed,
                    wait_committed=True, disposer_invoked=False)
    if case == "N16":
        expected = {
            "accepted_write_committed": True,
            "request_blocked_during_control_overlap": True,
            "original_body_joined": True,
            "original_request_response_committed": True,
            "stop_write_committed": True,
            "positive_wait_write_committed": True,
            "exit_write_committed": True,
            "handlers_joined": True,
            "active_workloads": 0,
            "active_controls": 0,
        }
        require((code, status, length, digest) == (1, 0, 0, _digest(b"")), "shutdown-n16-terminal")
        require_exact(observation, expected, "shutdown-n16-observation")
        return expected
    child = require_positive(observation["child_pid"], MAX_PID)
    ticks = require_positive(observation["child_ticks"], UINT64_MAX)
    inode = require_positive(observation["group_inode"], UINT64_MAX)
    error = f"ASEVDOBS-CHILD:{child}\n".encode()
    require((code, status) == (1, 0) and child != frame["pid"] and ticks >= frame["ticks"]
            and length == len(error) and digest == _digest(error), "shutdown-descendant")
    return dict(child_pid=child, child_ticks=ticks, child_group=group, group_inode=inode,
                populated_after_exit=True, output_joined_at_exit=False)


def validate(members, *, source, base, generation, case, workflow, entry_sha256):
    """Bind shutdown, worker identity, account disposition and the case-specific terminal result."""
    try:
        require(case in ("N10", "N11", "N12", "N16"), "shutdown-case")
        run, policy, ids, _ = require_fixture_result(
            members, source=source, base=base, generation=generation, case=case)
        require(run != "0" * 32, "shutdown-generation")
        frame = _root(members, case)
        unit = f"appsurface-evidence-worker-{run}.service"
        group = "/system.slice/" + unit
        pid = require_positive(frame["pid"], MAX_PID)
        ticks = require_positive(frame["ticks"], UINT64_MAX)
        live = members["worker-live.json"]
        require(0 < len(live) <= 4096, "shutdown-live-size")
        require_live_worker(decode(live), pid=pid, ticks=ticks, group=group, worker_uid=ids[0], worker_gid=ids[1])
        descriptor_hash = None
        if case == "N10":
            require("negative-descriptor.json" not in members, "shutdown-unpublished")
        else:
            raw = members["negative-descriptor.json"]
            descriptor = require_worker_descriptor(raw, run, policy, ids)
            require(descriptor["worker_pid"] == pid, "shutdown-descriptor")
            require_descriptor_source(descriptor, source=source, base=base, workflow=workflow,
                                      entry_sha256=entry_sha256, category="shutdown-descriptor")
            descriptor_hash = _digest(raw)
        require(frame["stopped"] in ("inactive", "failed"), "shutdown-stopped")
        require_exact(frame, dict(schema="issue779-shutdown-v1", control=case, generation=run, source=source, base=base,
                           workflow=workflow, entry_sha256=entry_sha256, policy_sha256=policy,
                           descriptor_sha256=descriptor_hash, accounts=list(ids), pid=pid, ticks=ticks, unit=unit,
                           status=frame["status"], code=frame["code"], stopped=frame["stopped"], stops=2,
                           group_empty=True, stdout_eof=True, stderr_eof=True, stderr_bytes=frame["stderr_bytes"],
                           stderr_sha256=frame["stderr_sha256"], observation=_observation(case, frame, group),
                           native_authority=False), "shutdown-record")
    except (KeyError, TypeError, AttributeError, OverflowError, RecursionError, json.JSONDecodeError, UnicodeError):
        raise ValueError("shutdown-invalid-record") from None
