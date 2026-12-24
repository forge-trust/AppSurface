"""Data shared by the detached identity and full slot readback tests."""

import hashlib
import json


GENERATION = "1" * 32
POLICY = "b" * 64
ACCOUNT_IDS = (65010, 65011, 65012, 65013, 65014)
GROUP = "/system.slice/appsurface-evidence-worker-" + GENERATION + ".service"
STAGE = "/var/lib/appsurface-evidence-fixture/" + GENERATION


def digest(raw):
    return hashlib.sha256(raw).hexdigest()


def encode(value, *, lf=False):
    raw = json.dumps(value, separators=(",", ":")).encode("utf-8")
    return raw + (b"\n" if lf else b"")


def slot_identity(stderr=b"slot allocation failed\n"):
    """Build matching detached descriptor, process and pump records for the supplied worker bytes."""
    worker_uid, worker_gid, subject_uid, subject_gid, _results_gid = ACCOUNT_IDS
    parent = {
        "device_major": 0, "device_minor": 41, "inode": 91, "uid": worker_uid, "gid": worker_gid,
        "mode": 0x41C0, "links": 2, "length": 4096,
    }
    descriptor = {
        "schema": "evidence-worker-linux-v1", "run_id": "csharp/" + GENERATION,
        "worker_pid": 123, "broker_pid": 124, "worker_uid": worker_uid, "worker_gid": worker_gid,
        "subject_uid": subject_uid, "subject_gid": subject_gid,
        "unit": "appsurface-evidence-worker-" + GENERATION + ".service", "cgroup": GROUP,
        "job_deadline_utc": "2026-06-28T12:00:00+00:00", "tool_root": STAGE + "/tool",
        "subject_root": STAGE + "/subject", "output_parent": "/run/appsurface-evidence-" + GENERATION + "/output",
        "output_slot": "evidence", "dotnet_path": STAGE + "/runtime/dotnet",
        "test_output_root": "/run/appsurface-evidence-" + GENERATION + "/raw-results",
        "policy_file": STAGE + "/tool/fixture-policy.json", "mode": "observation",
        "socket_path": "/run/appsurface-evidence-" + GENERATION + "/worker/broker/control.sock",
        "descriptor_path": "/run/appsurface-evidence-" + GENERATION + "/worker/worker-control.json",
        "entry_sha256": "a" * 64, "policy_sha256": POLICY, "base_revision": "c" * 40,
        "subject_revision": "d" * 40, "workflow_identity": "workflow-1", "provider": "github-actions",
        "platform": "linux-x64", "proof_digest": "", "output_parent_identity": {
            key: parent[key] for key in ("device_major", "device_minor", "inode", "uid", "gid")
        },
        "observation_profile_ids": ["empty"], "observation_producer_ids": [],
        "paths": ["docs/designs/issue-779-csharp-supervision-core.md"], "admission_seconds": 10, "start_seconds": 30,
        "collection_seconds": 10, "cleanup_seconds": 60, "stopping_seconds": 5,
        "diff_file": None, "diff_sha256": None, "solution": None,
    }
    descriptor_raw = encode(descriptor)
    stdout = b""
    kernel = {
        "schema": "issue779-negative-kernel-observation-v1", "generation": GENERATION,
        "worker_unit": descriptor["unit"], "process": {
            "pid": descriptor["worker_pid"], "starttime_ticks": 987654, "uid4": [worker_uid] * 4,
            "gid4": [worker_gid] * 4, "control_group": GROUP,
        },
        "ready": {"committed": True, "descriptor_sha256": digest(descriptor_raw)},
        "terminal": {"exec_main_pid": descriptor["worker_pid"], "exec_main_code": 1,
                     "exec_main_status": 1, "active_state": "failed", "sub_state": "failed"},
        "cgroup": {"exists": True, "populated": False, "frozen": False,
                   "device_major": 0, "device_minor": 41, "inode": 92},
        "pumps": {
            "stdout": {"received_bytes": len(stdout), "retained_bytes": len(stdout), "discarded_bytes": 0,
                       "eof": True, "failure": "None", "sha256": digest(stdout)},
            "stderr": {"received_bytes": len(stderr), "retained_bytes": len(stderr), "discarded_bytes": 0,
                       "eof": True, "failure": "None", "sha256": digest(stderr)},
            "received_bytes": len(stdout) + len(stderr), "received_byte_limit": 8192,
            "failure": "None", "discarded_bytes": 0,
        },
        "joins": {"startup": True, "pending_stop": True, "monitor": True, "server": True, "pumps": True},
        "observation_only": True, "native_authority": False, "native_acceptance": False,
    }
    live = {"pid": descriptor["worker_pid"], "uid4": ":".join([str(worker_uid)] * 4),
            "gid4": ":".join([str(worker_gid)] * 4), "cgroup": "0::" + GROUP,
            "start_time_ticks": "987654", "post_exec_image_pinned": True,
            "exact_worker_arguments": True, "ready_protocol_observed": False}
    return {
        "descriptor_raw": descriptor_raw, "kernel_raw": encode(kernel, lf=True),
        "generation": GENERATION, "policy_sha256": POLICY, "account_ids": ACCOUNT_IDS,
        "parent": parent, "stdout": stdout, "stderr": stderr, "live": live,
    }
