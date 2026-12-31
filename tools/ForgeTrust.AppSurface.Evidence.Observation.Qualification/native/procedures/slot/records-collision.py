"""Verify a selected worker failure against the original joined output."""

import base64
import hashlib
import json
import re

from baseline_records import decode, require
from check_slot_identity import require_slot_identity
from private_records import (ARCHIVE_NAMES, FIX, ROOT_ERROR, ROOT_FAILURE, require_descriptor_source,
                             require_fixture_result)

__all__ = ("ARCHIVE_NAMES", "validate")

SENTINEL = b"issue779-owned-slot-sentinel\n"
SENTINEL_HASH = hashlib.sha256(SENTINEL).hexdigest()
MARKER = b"ASEVDOBS:Allocate:Io\n"
CANCEL_MARKER = b"ASEVDOBS:Allocate:Cancelled\n"
BROKER_MARKER = b"ASEVDOBS:Cleanup:Admission\n"
COLLISIONS = ("N05", "N06")
CANCELLATIONS = {"N08": ("BeforeAllocation", "None"), "N09": ("BeforeActivation", "Completed")}
EXPECTED_MARKERS = {
    "N04": BROKER_MARKER,
    **dict.fromkeys(COLLISIONS, MARKER),
    "N07": MARKER,
    **dict.fromkeys(CANCELLATIONS, CANCEL_MARKER),
}
WORKER_ERROR = b"ASEVD409: Fresh output allocation or activation failed." + FIX
ALLOCATION = {"schema": "evidence-allocation-failure-v1", "phase": "Allocation", "operation": "CreateSlot",
              "stageOutcome": "Failed", "terminalCode": "StageFailed", "errorClass": "Io", "nativeErrno": 17}


def _metadata(value, uid, gid, mode):
    require(type(value) is dict and set(value) == {"device_major", "device_minor", "inode", "uid", "gid",
                                                 "mode", "links", "length"}
            and all(type(v) is int and 0 <= v < 2**64 for v in value.values())
            and max(value["device_major"], value["device_minor"]) < 2**32
            and value["inode"] and 0 < value["links"] < 2**32
            and (value["uid"], value["gid"], value["mode"]) == (uid, gid, mode), "slot-metadata")


def _inspection(case, before, after, ids):
    uid, gid, subject, _, results = ids
    symlink = case == "N06"
    names = {"parent", "sentinel"} | ({"link", "target"} if symlink else {"slot"})
    fields = names | {"schema", "phase", "sha256"} | ({"target_sha256"} if symlink else set())
    schema = "issue779-n06-symlink-inspection-v1" if symlink else "issue779-n05-slot-inspection-v1"
    for record, phase in ((before, "setup"), (after, "post_join")):
        require(type(record) is dict and set(record) == fields and record["schema"] == schema
                and record["phase"] == phase and record["sha256"] == SENTINEL_HASH, "slot-inspection")
        _metadata(record["parent"], uid, gid, 0o40700)
        sentinel = record["sentinel"]
        _metadata(sentinel, 0 if symlink else uid, 0 if symlink else gid, 0o100600)
        require(sentinel["links"] == 1 and sentinel["length"] == len(SENTINEL), "slot-sentinel")
        if symlink:
            _metadata(record["target"], subject, results, 0o40710)
            _metadata(record["link"], 0, 0, 0o120777)
            require(record["target_sha256"] == SENTINEL_HASH and record["link"]["links"] == 1
                    and record["link"]["length"] == len(b"../raw-results"), "slot-link")
        else:
            _metadata(record["slot"], uid, gid, 0o40700)
        require(len({(record[k]["device_major"], record[k]["device_minor"]) for k in names}) == 1
                and len({record[k]["inode"] for k in names}) == len(names), "slot-identity")
    require(after == dict(before, phase="post_join"), "slot-substitution")


def _checkpoint(case, before, after, ids):
    fields = {"schema", "control", "phase", "accounts", "parent", "replacement", "slot", "signal"}
    signal = 2 if case in CANCELLATIONS else 0
    for record, phase, expected_signal in ((before, "setup", 0), (after, "post_join", signal)):
        require(type(record) is dict and set(record) == fields
                and record["schema"] == "issue779-slot-lifecycle-inspection-v1"
                and record["phase"] == phase and record["control"] == case
                and type(record["signal"]) is int and record["signal"] == expected_signal
                and record["accounts"] == list(ids) and all(type(n) is int for n in record["accounts"]),
                "slot-checkpoint")
        parent = record["parent"]
        _metadata(parent, ids[0], ids[1], 0o40700)
        for name, selected in (("replacement", "N07"), ("slot", "N09")):
            other = record[name]
            if case != selected:
                require(other is None, "slot-unexpected-directory")
                continue
            _metadata(other, ids[0], ids[1], 0o40700)
            require(other["inode"] != parent["inode"]
                    and all(other[k] == parent[k] for k in ("device_major", "device_minor")), "slot-identity")
    require(after == dict(before, phase="post_join", signal=signal), "slot-substitution")


def _worker_stderr(raw, case):
    data = decode(raw)
    require(type(data) is dict and set(data) == {"schema", "stdout_base64", "stderr_base64", "stdout_bytes",
                                                "stderr_bytes", "native_authority"}
            and data["schema"] == f"issue779-{case.lower()}-joined-worker-raw-v1"
            and data["native_authority"] is False and data["stdout_base64"] == ""
            and type(data["stdout_bytes"]) is int and data["stdout_bytes"] == 0
            and type(data["stderr_bytes"]) is int and 0 < data["stderr_bytes"] <= 2048, "slot-worker-streams")
    stderr = base64.b64decode(data["stderr_base64"], validate=True)
    require(base64.b64encode(stderr).decode("ascii") == data["stderr_base64"]
            and len(stderr) == data["stderr_bytes"], "slot-worker-encoding")
    return stderr


def _require_allocation_output(stderr, case):
    body, terminal, expected = stderr, MARKER + WORKER_ERROR, ALLOCATION
    if case == "N07":
        expected = dict(ALLOCATION, operation="CheckParentIdentity", nativeErrno=None)
    elif case in CANCELLATIONS:
        phase, operation = CANCELLATIONS[case]
        frame = {"schema": "issue779-cancellation-phase-v1", "case": case, "phase": phase, "native_authority": False}
        first, _, body = stderr.partition(b"\n")
        require(first == json.dumps(frame, separators=(",", ":")).encode(), "slot-worker-phase")
        expected = dict(ALLOCATION, phase=phase, operation=operation, stageOutcome="Cancelled",
                        terminalCode="CallerCancelled", errorClass="Cancelled", nativeErrno=None)
        terminal = CANCEL_MARKER + f"ASEVDOBS-CLOSED:{case}\n".encode() + WORKER_ERROR
    failure, newline, tail = body.partition(b"\n")
    require(0 < len(failure) < 1024 and b"\r" not in failure and newline and tail == terminal,
            "slot-worker-terminal")
    allocation = decode(failure)
    require(allocation == expected and type(allocation["nativeErrno"]) is type(expected["nativeErrno"]),
            "slot-worker-allocation")


def _broker_pid(stderr):
    match = re.fullmatch(rb"ASEVDOBS-READY:N04\nASEVDOBS-PEER:([1-9][0-9]{0,9})\n"
                         + re.escape(BROKER_MARKER + b"ASEVD402: The protected broker identity changed." + FIX), stderr)
    require(match is not None, "slot-broker-worker")
    pid = int(match[1])
    require(pid <= 2**31 - 1, "slot-broker-worker")
    return pid


def _broker_observer(members, run, descriptor, stderr):
    """Match the PID on the worker's next connection with the observer that saw EOF."""
    raw = members["logs/observer.stdout"]
    require(type(raw) is bytes and 0 < len(raw) <= 1024 and raw.endswith(b"\n")
            and raw.count(b"\n") == 1 and b"\r" not in raw
            and members["logs/observer.stderr"] == b"", "slot-broker-observer")
    value = decode(raw)
    fields = {"schema", "generation", "broker_pid", "broker_uid", "peer_pid", "peer_uid", "peer_gid",
              "original_inode", "replacement_inode", "request_bytes", "sent_bytes", "eof"}
    require(type(value) is dict and set(value) == fields
            and value["schema"] == "issue779-n04-peer-v1" and value["generation"] == run
            and all(type(value[key]) is int for key in fields - {"schema", "generation", "eof"})
            and value["eof"] is True, "slot-broker-observer")
    require(value["broker_pid"] == _broker_pid(stderr)
            and value["broker_pid"] not in (descriptor["broker_pid"], descriptor["worker_pid"])
            and value["broker_uid"] == 0 and value["peer_pid"] == descriptor["worker_pid"]
            and value["peer_uid"] == descriptor["worker_uid"] and value["peer_gid"] == descriptor["worker_gid"]
            and 0 < value["original_inode"] < 2**64 and 0 < value["replacement_inode"] < 2**64
            and value["original_inode"] != value["replacement_inode"]
            and value["request_bytes"] == value["sent_bytes"] == 0, "slot-broker-identity")


def _root_frames(raw, expected_marker):
    require(len(raw) <= 14336 and b"\r" not in raw, "slot-root-bound")
    lines = raw.splitlines(keepends=True)
    require(len(lines) == 7 and all(line.endswith(b"\n") and len(line) <= cap for line, cap in
            zip(lines, (1025, 1025, 4097, 4097, 64, 1024, 512))), "slot-root-framing")
    setup, joined, kernel, worker, marker, failure, error = lines
    require(marker == expected_marker and decode(failure) == ROOT_FAILURE and error == ROOT_ERROR, "slot-root-terminal")
    return decode(setup), decode(joined), kernel, worker


def validate(members, *, source, base, generation, case, workflow, entry_sha256):
    """Require the original private fixture, account, worker and terminal facts to agree."""
    try:
        require(case in EXPECTED_MARKERS, "slot-case")
        run, policy, ids, _ = require_fixture_result(
            members, source=source, base=base, generation=generation, case=case)
        before, after, kernel, worker = _root_frames(members["logs/n01.stderr"], EXPECTED_MARKERS[case])
        if case in COLLISIONS:
            _inspection(case, before, after, ids)
        else:
            _checkpoint(case, before, after, ids)
        live = members["worker-live.json"]
        require(len(live) <= 4096, "slot-identity-bound")
        stderr = _worker_stderr(worker, case)
        if case != "N04":
            _require_allocation_output(stderr, case)
        descriptor = require_slot_identity(
            descriptor_raw=members["negative-descriptor.json"], kernel_raw=kernel, generation=run,
            policy_sha256=policy, account_ids=ids, parent=before["parent"], stdout=b"",
            stderr=stderr, live=decode(live))
        require_descriptor_source(descriptor, source=source, base=base, workflow=workflow,
                                  entry_sha256=entry_sha256, category="slot-source-identity")
        if case == "N04":
            _broker_observer(members, run, descriptor, stderr)
    except (KeyError, TypeError, AttributeError, OverflowError, RecursionError, json.JSONDecodeError, UnicodeError):
        raise ValueError("slot-invalid-record") from None
