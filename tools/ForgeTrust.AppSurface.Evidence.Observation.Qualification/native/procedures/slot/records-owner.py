"""Cross-check the private owner's last phase against an independent terminal observation."""

import hashlib
import re

from baseline_records import decode, require
from check_slot_identity import (FIXTURE_SECONDS, MAX_PID, UINT64_MAX, require_live_worker,
                                 require_worker_descriptor)
from private_records import (ARCHIVE_NAMES, require_descriptor_source, require_exact, require_fixture_result,
                             require_positive)

__all__ = ("ARCHIVE_NAMES", "validate")

RUNTIME_US = 120_000_000
STOP_US = FIXTURE_SECONDS["stopping_seconds"] * 1_000_000


def _frame(raw, limit):
    require(0 < len(raw) <= limit and raw.endswith(b"\n") and raw.count(b"\n") == 1
            and b"\r" not in raw, "owner-frame")
    return decode(raw)


def _number(data, key, limit=UINT64_MAX):
    return require_positive(data[key], limit, "owner-number")


def _terminal(observed, case, root, phase, run, worker):
    active = _number(observed, "active_us")
    sent = _number(observed, "signal_us")
    ended = _number(observed, "owner_exit_us")
    worker_exit = _number(observed, "worker_exit_us")
    joined = _number(observed, "joined_us")
    expires = active + RUNTIME_US
    require(active <= sent < expires and sent <= ended <= joined <= expires + STOP_US
            and sent <= worker_exit <= joined, "owner-deadline")
    suspended = retry = None
    if case == "N14":
        suspended = _number(observed, "suspended_us")
        require(sent < suspended and expires - 1_000_000 <= suspended < expires <= ended
                and suspended <= worker_exit and observed["status"] in (9, 15), "owner-timeout")
    elif case == "N15":
        attempt = observed["retry"]
        before, after = _number(attempt, "before_us"), _number(attempt, "after_us")
        require(before <= active and joined <= after, "owner-retry-order")
        retry = dict(before_us=before, after_us=after, condition=False, new_exec=False)

    require_exact(observed, dict(
        schema="issue779-owner-terminal-v1", control=case, generation=run,
        phase_sha256=hashlib.sha256(root).hexdigest(), owner_pid=phase["owner_pid"], owner_ticks=phase["owner_ticks"],
        worker_pid=phase["worker_pid"], worker_ticks=phase["worker_ticks"],
        owner_unit=f"appsurface-evidence-owner-{run}.service", worker_unit=worker, binds_to=True, after=True,
        guard_inode=_number(observed, "guard_inode"), signal=19 if case == "N14" else 9,
        active_us=active, signal_us=sent, suspended_us=suspended, joined_us=joined,
        owner_exit_us=ended, result="timeout" if case == "N14" else "signal", code=2,
        status=_number(observed, "status") if case == "N14" else 9, worker_exit_us=worker_exit,
        groups_empty=True, retry=retry, native_authority=False), "owner-terminal")


def validate(members, *, source, base, generation, case, workflow, entry_sha256):
    """Require the selected source, live identities, exact phase, terminal cause and any replay."""
    try:
        require(case in ("N13", "N14", "N15"), "owner-case")
        run, policy, ids, root_exit = require_fixture_result(
            members, source=source, base=base, generation=generation, case=case)
        require(run != "0" * 32 and members["logs/observer.stderr"] == b"", "owner-generation")
        root = members["logs/n01.stderr"]
        phase = _frame(root, 4097)
        owner = _number(phase, "owner_pid", MAX_PID)
        pid = _number(phase, "worker_pid", MAX_PID)
        ticks = _number(phase, "worker_ticks")
        owner_ticks = _number(phase, "owner_ticks")
        require(owner > 1 and owner != pid and owner_ticks <= ticks, "owner-process")
        worker = f"appsurface-evidence-worker-{run}.service"
        live = members["worker-live.json"]
        require(0 < len(live) <= 4096, "owner-live")
        require_live_worker(decode(live), pid=pid, ticks=ticks, group="/system.slice/" + worker,
                            worker_uid=ids[0], worker_gid=ids[1])
        pending = digest = None
        if case == "N15":
            pending = phase["pending_job"]
            require("negative-descriptor.json" not in members
                    and re.fullmatch(r"/org/freedesktop/systemd1/job/[1-9][0-9]{0,9}", pending), "owner-start")
        else:
            raw = members["negative-descriptor.json"]
            descriptor = require_worker_descriptor(raw, run, policy, ids)
            require(descriptor["worker_pid"] == pid and descriptor["broker_pid"] == owner, "owner-descriptor")
            require_descriptor_source(descriptor, source=source, base=base, workflow=workflow,
                                      entry_sha256=entry_sha256, category="owner-descriptor")
            digest = hashlib.sha256(raw).hexdigest()
        require_exact(phase, dict(
            schema="issue779-owner-phase-v1", control=case, generation=run, source=source, base=base,
            workflow=workflow, entry_sha256=entry_sha256, policy_sha256=policy, accounts=list(ids), owner_pid=owner,
            owner_ticks=owner_ticks, worker_pid=pid, worker_ticks=ticks, descriptor_sha256=digest,
            phase="pending-start" if case == "N15" else "activated", pending_job=pending), "owner-phase")
        observed = _frame(members["logs/observer.stdout"], 4096)
        _terminal(observed, case, root, phase, run, worker)
        # Only the signal-encoded launcher exits carry a signal to cross-check.
        # The case-specific allowlist and independent terminal proof also apply to 1 and 255.
        if root_exit in (137, 143):
            require(root_exit == 128 + observed["status"], "owner-launch-status")
    except (KeyError, TypeError, AttributeError, OverflowError, RecursionError, UnicodeError):
        raise ValueError("owner-invalid-record") from None
