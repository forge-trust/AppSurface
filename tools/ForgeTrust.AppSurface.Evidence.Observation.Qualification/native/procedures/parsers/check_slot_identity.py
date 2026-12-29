"""Check detached protected allocation descriptor, worker and kernel data; never confer authority."""

from datetime import datetime
import hashlib
import json
import re


MAX_DESCRIPTOR_BYTES = 64 * 1024
MAX_KERNEL_BYTES = 4096
MAX_STREAM_BYTES = 1024 * 1024
MAX_RECEIVED_LIMIT = 16 * 1024 * 1024
UINT32_MAX = (1 << 32) - 1
UINT64_MAX = (1 << 64) - 1
MAX_PID = (1 << 31) - 1
FIXTURE_STAGE = "/var/lib/appsurface-evidence-fixture/"
FIXTURE_SECONDS = {
    "admission_seconds": 10,
    "start_seconds": 30,
    "collection_seconds": 10,
    "cleanup_seconds": 60,
    "stopping_seconds": 5,
}
FIXTURE_LISTS = {
    "observation_profile_ids": ["empty"],
    "observation_producer_ids": [],
    "paths": ["docs/designs/issue-779-csharp-supervision-core.md"],
}
NULL_FIELDS = ("diff_file", "diff_sha256", "solution")
DESCRIPTOR_TEXT = frozenset((
    "schema", "run_id", "unit", "cgroup", "job_deadline_utc", "tool_root",
    "subject_root", "output_parent", "output_slot", "dotnet_path", "test_output_root",
    "policy_file", "mode", "socket_path", "descriptor_path", "entry_sha256",
    "policy_sha256", "base_revision", "subject_revision", "workflow_identity", "provider", "platform",
))
DESCRIPTOR_KEYS = DESCRIPTOR_TEXT.union(FIXTURE_SECONDS, FIXTURE_LISTS, NULL_FIELDS, (
    "worker_pid", "broker_pid", "worker_uid", "worker_gid", "subject_uid", "subject_gid",
    "proof_digest", "output_parent_identity",
))
PARENT_KEYS = frozenset(("device_major", "device_minor", "inode", "uid", "gid", "mode", "links", "length"))
KERNEL_KEYS = frozenset((
    "schema", "generation", "worker_unit", "process", "ready", "terminal", "cgroup", "pumps",
    "joins", "observation_only", "native_authority", "native_acceptance",
))


def _reject():
    raise ValueError("slot-identity-data-rejected")


def _require(value):
    if not value:
        _reject()


def _uint(value, low, high):
    _require(type(value) is int and low <= value <= high)


def _digest(value):
    _require(type(value) is str and re.fullmatch(r"[0-9a-f]{64}", value) is not None)


def _text(value, maximum_bytes):
    _require(type(value) is str and bool(value)
             and not any(ord(char) < 0x20 or ord(char) == 0x7f for char in value)
             and len(value.encode("utf-8", errors="strict")) <= maximum_bytes)


def _object(value, keys):
    _require(type(value) is dict and set(value) == set(keys))


def _pairs(rows):
    result = {}
    folded = set()
    for key, value in rows:
        _require(type(key) is str and key.casefold() not in folded)
        folded.add(key.casefold())
        result[key] = value
    return result


def _invalid_constant(_):
    _reject()


def _decode(raw, *, maximum, terminal_lf):
    _require(type(raw) is bytes and 0 < len(raw) <= maximum + int(terminal_lf))
    if terminal_lf:
        _require(raw.endswith(b"\n") and raw.count(b"\n") == 1 and b"\r" not in raw)
        body = raw[:-1]
    else:
        _require(b"\n" not in raw and b"\r" not in raw)
        body = raw
    _require(0 < len(body) <= maximum and body.startswith(b"{") and body.endswith(b"}"))
    return json.loads(body.decode("utf-8", errors="strict"), object_pairs_hook=_pairs,
                      parse_constant=_invalid_constant)


def _identity(value):
    _object(value, PARENT_KEYS)
    for key in ("device_major", "device_minor"):
        _uint(value[key], 0, UINT32_MAX)
    _uint(value["inode"], 1, UINT64_MAX)
    for key in ("uid", "gid"):
        _uint(value[key], 1, UINT32_MAX - 1)
    _uint(value["mode"], 0, UINT32_MAX)
    _uint(value["links"], 1, UINT32_MAX)
    _uint(value["length"], 0, UINT64_MAX)


def require_worker_descriptor(raw, generation, policy_sha256, account_ids):
    """Check the sealed descriptor against the original run, policy and selected accounts."""
    value = _decode(raw, maximum=MAX_DESCRIPTOR_BYTES, terminal_lf=False)
    _object(value, DESCRIPTOR_KEYS)
    worker_uid, worker_gid, subject_uid, subject_gid, _results_gid = account_ids
    unit = "appsurface-evidence-worker-" + generation + ".service"
    _require(value["schema"] == "evidence-worker-linux-v1" and value["run_id"] == "csharp/" + generation)
    _uint(value["worker_pid"], 1, MAX_PID)
    _uint(value["broker_pid"], 1, MAX_PID)
    _require(value["worker_pid"] != value["broker_pid"])
    for key, expected in (("worker_uid", worker_uid), ("worker_gid", worker_gid),
                          ("subject_uid", subject_uid), ("subject_gid", subject_gid)):
        _uint(value[key], 1, UINT32_MAX - 1)
        _require(value[key] == expected)
    _require(value["unit"] == unit and value["cgroup"] == "/system.slice/" + unit
             and value["output_slot"] == "evidence" and value["mode"] == "observation"
             and value["provider"] == "github-actions" and value["platform"] == "linux-x64"
             and value["proof_digest"] == "")
    _request(value, generation, policy_sha256)
    _output_parent(value["output_parent_identity"], worker_uid, worker_gid)
    return value


def _request(value, generation, policy_sha256):
    for key in DESCRIPTOR_TEXT:
        _text(value[key], 4095)
    for key, expected in FIXTURE_LISTS.items():
        _require(type(value[key]) is list and value[key] == expected)
        for item in value[key]:
            _text(item, 4095)
    for key, expected in FIXTURE_SECONDS.items():
        _uint(value[key], expected, expected)
    _require(all(value[key] is None for key in NULL_FIELDS))
    _digest(value["entry_sha256"])
    _digest(value["policy_sha256"])
    _require(value["policy_sha256"] == policy_sha256)
    _require(re.fullmatch(r"[0-9a-f]{40}", value["base_revision"]) is not None
             and re.fullmatch(r"[0-9a-f]{40}", value["subject_revision"]) is not None
             and re.fullmatch(r"[A-Za-z0-9/._:@-]{1,256}", value["workflow_identity"]) is not None)
    # EvidenceWorkerDescriptorData serializes DateTimeOffset with +00:00, even when the request uses Z.
    deadline = value["job_deadline_utc"]
    _require(deadline.endswith("+00:00") and datetime.fromisoformat(deadline).isoformat(timespec="seconds") == deadline)
    run_root = "/run/appsurface-evidence-" + generation
    stage_root = FIXTURE_STAGE + generation
    _require(value["tool_root"] == stage_root + "/tool"
             and value["subject_root"] == stage_root + "/subject"
             and value["dotnet_path"] == stage_root + "/runtime/dotnet"
             and value["policy_file"] == value["tool_root"] + "/fixture-policy.json"
             and value["output_parent"] == run_root + "/output"
             and value["test_output_root"] == run_root + "/raw-results"
             and value["socket_path"] == run_root + "/worker/broker/control.sock"
             and value["descriptor_path"] == run_root + "/worker/worker-control.json")


def _output_parent(descriptor_parent, worker_uid, worker_gid):
    _object(descriptor_parent, ("device_major", "device_minor", "inode", "uid", "gid"))
    for key in ("device_major", "device_minor"):
        _uint(descriptor_parent[key], 0, UINT32_MAX)
    _uint(descriptor_parent["inode"], 1, UINT64_MAX)
    for key in ("uid", "gid"):
        _uint(descriptor_parent[key], 1, UINT32_MAX - 1)
    _require(descriptor_parent["uid"] == worker_uid and descriptor_parent["gid"] == worker_gid)


def _stream(value, raw):
    _object(value, ("received_bytes", "retained_bytes", "discarded_bytes", "eof", "failure", "sha256"))
    _uint(value["received_bytes"], 0, MAX_STREAM_BYTES)
    _uint(value["retained_bytes"], 0, MAX_STREAM_BYTES)
    _uint(value["discarded_bytes"], 0, 0)
    _require(value["received_bytes"] == value["retained_bytes"] == len(raw)
             and value["eof"] is True and value["failure"] == "None")
    _digest(value["sha256"])
    _require(value["sha256"] == hashlib.sha256(raw).hexdigest())


def _worker_process(process, live, descriptor):
    """Match both independent observations to the same worker and start time."""
    pid = descriptor["worker_pid"]
    group = descriptor["cgroup"]
    worker_uid, worker_gid = descriptor["worker_uid"], descriptor["worker_gid"]
    _object(process, ("pid", "starttime_ticks", "uid4", "gid4", "control_group"))
    _uint(process["pid"], 1, MAX_PID)
    _uint(process["starttime_ticks"], 1, UINT64_MAX)
    _require(process["pid"] == pid and process["control_group"] == group)
    for key, expected in (("uid4", worker_uid), ("gid4", worker_gid)):
        _require(type(process[key]) is list and len(process[key]) == 4)
        for number in process[key]:
            _uint(number, 1, UINT32_MAX - 1)
            _require(number == expected)

    require_live_worker(live, pid=pid, ticks=process["starttime_ticks"], group=group,
                        worker_uid=worker_uid, worker_gid=worker_gid)


def require_live_worker(live, *, pid, ticks, group, worker_uid, worker_gid):
    """Match the independent post-exec sample to the retained worker identity."""
    _object(live, ("pid", "uid4", "gid4", "cgroup", "start_time_ticks", "post_exec_image_pinned",
                   "exact_worker_arguments", "ready_protocol_observed"))
    _require(live["pid"] == pid and type(live["pid"]) is int
             and live["cgroup"] == "0::" + group
             and live["post_exec_image_pinned"] is True and live["exact_worker_arguments"] is True
             and live["ready_protocol_observed"] is False)
    _require(type(live["start_time_ticks"]) is str
             and re.fullmatch(r"[1-9][0-9]{0,19}", live["start_time_ticks"]) is not None
             and int(live["start_time_ticks"]) == ticks)
    for key, expected in (("uid4", worker_uid), ("gid4", worker_gid)):
        _require(type(live[key]) is str and re.fullmatch(r"[1-9][0-9]{0,9}(?::[1-9][0-9]{0,9}){3}", live[key]) is not None)
        ids = tuple(int(item) for item in live[key].split(":"))
        _require(all(item <= UINT32_MAX - 1 for item in ids) and ids == (expected,) * 4)


def _settlement(terminal, cgroup, pid):
    _object(terminal, ("exec_main_pid", "exec_main_code", "exec_main_status", "active_state", "sub_state"))
    _uint(terminal["exec_main_pid"], 1, MAX_PID)
    _uint(terminal["exec_main_code"], 1, 1)
    _uint(terminal["exec_main_status"], 1, 1)
    _require(terminal["exec_main_pid"] == pid
             and (terminal["active_state"], terminal["sub_state"]) in
             (("active", "exited"), ("inactive", "dead"), ("failed", "failed")))
    _object(cgroup, ("exists", "populated", "frozen", "device_major", "device_minor", "inode"))
    _require(type(cgroup["exists"]) is bool)
    if cgroup["exists"]:
        _require(cgroup["populated"] is False and cgroup["frozen"] is False)
        _uint(cgroup["device_major"], 0, UINT32_MAX)
        _uint(cgroup["device_minor"], 0, UINT32_MAX)
        _uint(cgroup["inode"], 1, UINT64_MAX)
    else:
        _require(all(cgroup[key] is None for key in ("populated", "frozen", "device_major", "device_minor", "inode")))


def _pumps(pumps, stdout, stderr):
    _object(pumps, ("stdout", "stderr", "received_bytes", "received_byte_limit", "failure", "discarded_bytes"))
    _stream(pumps["stdout"], stdout)
    _stream(pumps["stderr"], stderr)
    _uint(pumps["received_bytes"], 0, MAX_RECEIVED_LIMIT)
    _uint(pumps["received_byte_limit"], 1, MAX_RECEIVED_LIMIT)
    _uint(pumps["discarded_bytes"], 0, 0)
    _require(pumps["received_bytes"] == len(stdout) + len(stderr)
             and pumps["received_bytes"] <= pumps["received_byte_limit"] and pumps["failure"] == "None")


def _kernel(raw, *, generation, descriptor, descriptor_raw, stdout, stderr, live):
    value = _decode(raw, maximum=MAX_KERNEL_BYTES, terminal_lf=True)
    _object(value, KERNEL_KEYS)
    _require(value["schema"] == "issue779-negative-kernel-observation-v1"
             and value["generation"] == generation and value["worker_unit"] == descriptor["unit"])
    _worker_process(value["process"], live, descriptor)
    ready = value["ready"]
    _object(ready, ("committed", "descriptor_sha256"))
    _require(ready["committed"] is True)
    _digest(ready["descriptor_sha256"])
    _require(ready["descriptor_sha256"] == hashlib.sha256(descriptor_raw).hexdigest())
    _settlement(value["terminal"], value["cgroup"], descriptor["worker_pid"])
    _pumps(value["pumps"], stdout, stderr)
    joins = value["joins"]
    _object(joins, ("startup", "pending_stop", "monitor", "server", "pumps"))
    _require(all(flag is True for flag in joins.values()))
    _require(value["observation_only"] is True and value["native_authority"] is False
             and value["native_acceptance"] is False)


def require_slot_identity(*, descriptor_raw, kernel_raw, generation, policy_sha256, account_ids,
                          parent, stdout, stderr, live):
    """Return the strictly decoded descriptor after checking protected allocation identity and settlement.

    This validates exact data copied from the worker descriptor, kernel observation, joined
    stdout/stderr, setup parent inspection and live process sample. It starts no process or
    filesystem operation and cannot establish provenance, custody, Trusted status or acceptance.
    """
    try:
        _require(type(generation) is str and re.fullmatch(r"[0-9a-f]{32}", generation) is not None
                 and generation != "0" * 32)
        _digest(policy_sha256)
        _require(type(account_ids) is tuple and len(account_ids) == 5)
        for value in account_ids:
            _uint(value, 1, UINT32_MAX - 1)
        worker_uid, worker_gid, subject_uid, subject_gid, results_gid = account_ids
        _require(worker_uid != subject_uid and worker_gid != subject_gid
                 and results_gid not in (worker_gid, subject_gid))
        _identity(parent)
        _require(type(stdout) is bytes and type(stderr) is bytes
                 and stdout == b"" and 0 < len(stderr) <= 2048)
        descriptor = require_worker_descriptor(descriptor_raw, generation, policy_sha256, account_ids)
        descriptor_parent = descriptor["output_parent_identity"]
        _require(parent["mode"] == 0x41C0 and parent["uid"] == worker_uid and parent["gid"] == worker_gid)
        _require(all(parent[key] == descriptor_parent[key]
                     for key in ("device_major", "device_minor", "inode", "uid", "gid")))
        _kernel(kernel_raw, generation=generation, descriptor=descriptor, descriptor_raw=descriptor_raw,
                stdout=stdout, stderr=stderr, live=live)
        return descriptor
    except (ValueError, TypeError, KeyError, OverflowError, RecursionError, UnicodeError):
        raise ValueError("slot-identity-data-rejected") from None
