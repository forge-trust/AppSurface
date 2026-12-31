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


SUCCESSFUL_SHUTDOWNS = ("N12", "N16")
SHUTDOWN = ("N10", "N11", *SUCCESSFUL_SHUTDOWNS)


def shutdown_members(case, members, data, descriptor):
    """Build independent shutdown records for failure, descendant and accepted-work checks."""
    ctl = dict(stage="WorkerTerminalTaskCompleted", operation=None, error_kind="Unknown", diagnostic_code=None)
    failure = dict(schema="evidence-native-observation-failure-v4", phase="ServerRun", error_kind="Admission",
                   diagnostic_code="ASEVD410", account_failure=None, custody_failure=None, control_failure=ctl)
    if case == "N10":
        stderr, code, status = b"", 2, 15
        del members["negative-descriptor.json"]
        failure.update(phase="WorkerStart", error_kind="Cancelled", diagnostic_code=None, control_failure=None)
        observation = dict(late_job="/org/freedesktop/systemd1/job/17", start_published=False, start_cancelled=True)
    elif case == "N11":
        stderr, code, status = (b"ASEVDOBS-ENTERED:N11\nProcess terminated. Owned Evidence callback or write "
                                b"remained active after its bounded grace.\n"), 3, 6
        observation = dict(callback="resolve", grace_seconds=5, ready_to_terminal_ms=15076,
                           wait_committed=True, disposer_invoked=False)
    else:
        stderr, code, status = b"", 1, 0
        if case == "N12":
            stderr = b"ASEVDOBS-CHILD:127\n"
            observation = dict(child_pid=127, child_ticks=987699, child_group=GROUP, group_inode=1254,
                               populated_after_exit=True, output_joined_at_exit=False)
        else:
            observation = dict(accepted_write_committed=True, request_blocked_during_control_overlap=True,
                               original_body_joined=True, original_request_response_committed=True,
                               stop_write_committed=True, positive_wait_write_committed=True,
                               exit_write_committed=True, handlers_joined=True,
                               active_workloads=0, active_controls=0)
        result = dict(ClaimKind="ObservationOnly", Eligibility="Informational", ExecutionVerdict="Passed",
                      Mode="Observation")
        members["logs/n01.stdout"] = encode(dict(result, CleanupCompleted=True), lf=True)
        manifest = dict(result, Metrics=dict(CleanupCompleted=True), ResourceResults=[], ProducerResults=[])
        hashes = b""
        for name, value in (("plan", {"resources": []}), ("manifest", manifest), ("summary", result)):
            raw = encode(value)
            members[f"raw-evidence-{name}.json"] = raw
            hashes += f"{digest(raw)}  evidence-{name}.json\n".encode()
        members["final-files.sha256"] = hashes
    frame = dict(schema="issue779-shutdown-v1", control=case, generation=GENERATION,
                 source=descriptor["subject_revision"], base=descriptor["base_revision"],
                 workflow=descriptor["workflow_identity"], entry_sha256=descriptor["entry_sha256"],
                 policy_sha256=POLICY, descriptor_sha256=None if case == "N10" else digest(data["descriptor_raw"]),
                 accounts=list(ACCOUNT_IDS), pid=123, ticks=987654, unit=descriptor["unit"], status=status, code=code,
                 stopped="failed" if case == "N11" else "inactive", stops=2, group_empty=True, stdout_eof=True,
                 stderr_eof=True, stderr_bytes=len(stderr), stderr_sha256=digest(stderr), observation=observation,
                 native_authority=False)
    members["logs/n01.stderr"] = encode(frame, lf=True)
    if case not in SUCCESSFUL_SHUTDOWNS:
        members["logs/n01.stderr"] += (encode(failure, lf=True)
            + b"ASEVD410: The protected empty Observation execution or final cleanup could not be established."
              b" Fix: use an explicit mode and supported protected worker. See start-here/evidencehost.md.\n")


OWNERS = ("N13", "N14", "N15")


def owner_members(case, members, descriptor):
    """Independent phase and terminal records, including a skipped same-generation restart for N15."""
    pending, suspended = case == "N15", case == "N14"
    if pending:
        del members["negative-descriptor.json"]
    common = dict(control=case, generation=GENERATION, owner_pid=124, owner_ticks=987123,
                  worker_pid=123, worker_ticks=987654)
    phase = dict(common, schema="issue779-owner-phase-v1", source=descriptor["subject_revision"],
                 base=descriptor["base_revision"], workflow=descriptor["workflow_identity"],
                 entry_sha256=descriptor["entry_sha256"], policy_sha256=POLICY, accounts=list(ACCOUNT_IDS),
                 descriptor_sha256=None if pending else digest(members["negative-descriptor.json"]),
                 phase="pending-start" if pending else "activated",
                 pending_job="/org/freedesktop/systemd1/job/17" if pending else None)
    members["logs/n01.stderr"] = encode(phase, lf=True)
    end = 130_000_000 if suspended else 15_000_000
    retry = dict(before_us=9_000_000, after_us=16_000_000, condition=False, new_exec=False)
    terminal = dict(common, schema="issue779-owner-terminal-v1", phase_sha256=digest(members["logs/n01.stderr"]),
                    owner_unit=f"appsurface-evidence-owner-{GENERATION}.service", worker_unit=descriptor["unit"],
                    binds_to=True, after=True, guard_inode=1234, signal=19 if suspended else 9, active_us=10_000_000,
                    signal_us=14_000_000, suspended_us=129_000_000 if suspended else None, joined_us=end+500_000,
                    owner_exit_us=end, result="timeout" if suspended else "signal", code=2, status=15 if suspended else 9,
                    worker_exit_us=end+50_000, groups_empty=True, retry=retry if pending else None, native_authority=False)
    members["logs/observer.stdout"] = encode(terminal, lf=True)
    members["logs/observer.stderr"] = b""
