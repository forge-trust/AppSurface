"""Observe only the generated owner and dependent worker inside a private Linux job."""

from contextlib import contextmanager
import ctypes
import hashlib
import json
import os
from pathlib import Path
import re
import signal
import stat
import subprocess
import sys
import time


RUNTIME_US = 120_000_000
STOP_RESERVE_US = 5_000_000
SUSPENSION_CHECK_US = 1_000_000


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def remaining(end):
    left = end - time.clock_gettime(time.CLOCK_BOOTTIME)
    require(left > 0, "owner-work-deadline")
    return left


def now_us():
    return time.monotonic_ns() // 1000


def command(end, *args):
    result = subprocess.run(["/usr/bin/systemctl", *args], stdin=subprocess.DEVNULL,
                            stdout=subprocess.PIPE, timeout=min(remaining(end), 5), check=True)
    require(len(result.stdout) <= 16384, "owner-unit-size")
    return result.stdout.decode("ascii")


@contextmanager
def retain_units(owner, worker):
    """Keep transient properties queryable until both terminal checks and any guard retry finish."""
    bus = ctypes.c_void_p()
    library = ctypes.CDLL("/usr/lib/x86_64-linux-gnu/libsystemd.so.0")
    library.sd_bus_open_system.argtypes = [ctypes.POINTER(ctypes.c_void_p)]
    library.sd_bus_close_unref.argtypes = [ctypes.c_void_p]
    library.sd_bus_close_unref.restype = ctypes.c_void_p
    library.sd_bus_set_method_call_timeout.argtypes = [ctypes.c_void_p, ctypes.c_uint64]
    call = library.sd_bus_call_method
    call.argtypes = [ctypes.c_void_p, *([ctypes.c_char_p] * 4), ctypes.c_void_p, ctypes.c_void_p, ctypes.c_char_p]
    require(library.sd_bus_open_system(ctypes.byref(bus)) >= 0 and bus.value, "owner-reference-open")
    try:
        require(library.sd_bus_set_method_call_timeout(bus, 1000000) >= 0, "owner-reference-timeout")
        for unit in (owner, worker):
            require(call(bus, b"org.freedesktop.systemd1", b"/org/freedesktop/systemd1",
                         b"org.freedesktop.systemd1.Manager", b"RefUnit", None, None, b"s",
                         ctypes.c_char_p(unit.encode("ascii"))) >= 0, "owner-reference")
        yield
    finally:
        # RefUnit references belong to this connection. Closing it releases both together.
        library.sd_bus_close_unref(bus)


def properties(end, unit, *extra):
    keys = ("Id", "LoadState", "ActiveState", "SubState", "MainPID", "ExecMainPID",
            "ExecMainStartTimestampMonotonic", "NRestarts", *extra)
    lines = command(end, "show", "--all", "--property=" + ",".join(keys), unit).splitlines()
    result = dict(line.split("=", 1) for line in lines)
    require(len(lines) == len(keys) and set(result) == set(keys) and result["Id"] == unit
            and result["LoadState"] == "loaded" and result["NRestarts"] == "0", "owner-properties")
    return result


def live_unit(end, unit, pid, *keys):
    props = properties(end, unit, "ControlGroup", *keys)
    require(props["MainPID"] == props["ExecMainPID"] == str(pid)
            and props["ActiveState"] == "active" and props["SubState"] == "running"
            and props["ControlGroup"] == "/system.slice/" + unit
            and int(props["ExecMainStartTimestampMonotonic"]) > 0, "owner-unit-live")
    return props


def live_owner(end, unit, pid):
    """Check the original lifetime and shutdown policy before observing owner loss."""
    props = live_unit(end, unit, pid, "ActiveEnterTimestampMonotonic", "RuntimeMaxUSec", "TimeoutStopUSec",
                      "ConditionTimestampMonotonic", "ConditionResult", "Restart", "KillMode",
                      "SendSIGKILL", "FinalKillSignal", "RemainAfterExit")
    require(props["ConditionResult"] == "yes" and props["RuntimeMaxUSec"] in ("2min", str(RUNTIME_US))
            and props["TimeoutStopUSec"] in ("5s", str(STOP_RESERVE_US)) and props["Restart"] == "no"
            and props["RemainAfterExit"] == "no" and props["KillMode"] == "control-group"
            and props["SendSIGKILL"] == "yes" and props["FinalKillSignal"] == "9", "owner-policy")
    return props


def process(pid, unit, uid, gid, argv):
    root = Path("/proc") / str(pid)
    fields = (root / "stat").read_bytes().rsplit(b") ", 1)[1].split()
    status = (root / "status").read_text().splitlines()
    for key, number in (("Uid:", uid), ("Gid:", gid)):
        require([line.split()[1:] for line in status if line.startswith(key)] == [[str(number)] * 4],
                "owner-credentials")
    require(fields[0] in (b"S", b"R", b"D") and int(fields[19]) > 0
            and (root / "cgroup").read_text() == "0::/system.slice/" + unit + "\n"
            and os.readlink(root / "exe") == argv[0]
            and (root / "cmdline").read_bytes() == b"".join(os.fsencode(arg) + b"\0" for arg in argv),
            "owner-process")
    return int(fields[19])


def consumed(run):
    folder = Path("/run/appsurface-evidence-owners") / run
    info = folder.lstat()
    require(info.st_uid == info.st_gid == 0 and info.st_mode == stat.S_IFDIR | 0o700
            and not os.path.lexists(folder / "armed"), "owner-armed")
    path = folder / "consumed"
    info = path.lstat()
    require(info.st_uid == info.st_gid == 0 and info.st_mode == stat.S_IFREG | 0o600
            and info.st_nlink == 1 and info.st_size == 33 and path.read_bytes() == (run + "\n").encode(),
            "owner-consumed")
    return info.st_dev, info.st_ino


def phase_line(end, run, case, worker_pid):
    path = Path("/run/appsurface-evidence-fixture") / run / "logs/n01.stderr"
    while True:
        remaining(end)
        with path.open("rb") as stream:
            raw = stream.readline(4098)
        require(len(raw) <= 4097, "owner-phase-size")
        if raw.endswith(b"\n"):
            frame = json.loads(raw)
            require(frame["schema"] == "issue779-owner-phase-v1" and frame["generation"] == run
                    and frame["control"] == case and frame["worker_pid"] == worker_pid
                    and frame["phase"] == ("pending-start" if case == "N15" else "activated"), "owner-phase")
            return frame, hashlib.sha256(raw).hexdigest()
        time.sleep(0.02)


def check_empty(unit, pid):
    require(not os.path.lexists("/proc/" + str(pid)), "owner-process-remains")
    group = Path("/sys/fs/cgroup/system.slice") / unit
    if os.path.lexists(group):
        require(stat.S_ISDIR(group.lstat().st_mode)
                and "populated 0" in (group / "cgroup.events").read_text().splitlines(), "owner-group")


def wait_terminal(end, unit, original, bound):
    while now_us() < bound:
        final = properties(end, unit, "ExecMainCode", "ExecMainStatus", "Result", "ExecMainExitTimestampMonotonic")
        if final["ActiveState"] in ("inactive", "failed") and final["MainPID"] == "0":
            require(final["SubState"] in ("dead", "failed") and final["ExecMainPID"] == original["MainPID"]
                    and final["ExecMainStartTimestampMonotonic"] == original["ExecMainStartTimestampMonotonic"],
                    "owner-terminal-identity")
            check_empty(unit, int(original["MainPID"]))
            return final
        time.sleep(0.05)
    raise ValueError("owner-terminal-late")


def retry_consumed(end, owner, worker, original, dependent):
    """Request the same loaded unit once. Its original missing armed file must prevent a second exec."""
    before = int(original["ConditionTimestampMonotonic"])
    command(end, "start", owner)
    after = properties(end, owner, "ConditionResult", "ConditionTimestampMonotonic")
    later = int(after["ConditionTimestampMonotonic"])
    require(after["ConditionResult"] == "no" and 0 < before < later, "owner-retry-condition")
    for unit, initial, current in ((owner, original, after), (worker, dependent, properties(end, worker))):
        require(current["ActiveState"] in ("failed", "inactive") and current["MainPID"] == "0"
                and current["ExecMainStartTimestampMonotonic"] == initial["ExecMainStartTimestampMonotonic"]
                and current["ExecMainPID"] == initial["MainPID"], "owner-restarted")
        check_empty(unit, int(initial["MainPID"]))
    return dict(before_us=before, after_us=later, condition=False, new_exec=False)


def observe(case, end, control, host, entry, pid, uid, gid):
    match = re.fullmatch(r"/run/appsurface-evidence-([0-9a-f]{32})/worker/broker/control[.]sock", control)
    require(match and case in ("N13", "N14", "N15") and os.getuid() == os.geteuid() == 0
            and min(pid, uid, gid) > 0, "owner-fixture")
    run = match[1]
    owner = f"appsurface-evidence-owner-{run}.service"
    worker = f"appsurface-evidence-worker-{run}.service"
    request = f"/run/appsurface-evidence-fixture/{run}/request.json"
    frame, digest = phase_line(end, run, case, pid)
    # Derive the target from systemd, never from a PID supplied by a worker or its receipt.
    with retain_units(owner, worker):
        owner_pid = int(properties(end, owner)["MainPID"])
        require(owner_pid > 1 and owner_pid == frame["owner_pid"] and owner_pid != pid, "owner-pid")
        fd = os.pidfd_open(owner_pid)
        try:
            original = live_owner(end, owner, owner_pid)
            dependent = live_unit(end, worker, pid, "BindsTo", "After")
            require(owner in dependent["BindsTo"].split() and owner in dependent["After"].split(), "owner-policy")
            active = int(original["ActiveEnterTimestampMonotonic"])
            expires = active + RUNTIME_US
            guard = consumed(run)
            owner_argv = [host, entry, "evidence", "supervise", "--request", request]
            worker_argv = [host, entry, "evidence", "worker", "--control", control]
            ticks = process(owner_pid, owner, 0, 0, owner_argv)
            require(ticks == frame["owner_ticks"]
                    and process(pid, worker, uid, gid, worker_argv) == frame["worker_ticks"], "owner-worker")
            sent = now_us()
            require(0 < active <= sent < expires and remaining(end) > 0, "owner-window")
            action = signal.SIGSTOP if case == "N14" else signal.SIGKILL
            signal.pidfd_send_signal(fd, action)
        finally:
            os.close(fd)

        suspended = None
        if case == "N14":
            # No resume or second signal. Confirm the original worker is still present just before expiry.
            while now_us() < expires - SUSPENSION_CHECK_US:
                remaining(end)
                time.sleep(0.1)
            require((Path("/proc") / str(owner_pid) / "stat").read_bytes().rsplit(b") ", 1)[1].startswith(b"T ")
                    and process(pid, worker, uid, gid, worker_argv) == frame["worker_ticks"], "owner-suspension")
            suspended = now_us()
        bound = expires + STOP_RESERVE_US
        final = wait_terminal(end, owner, original, bound)
        stopped = wait_terminal(end, worker, dependent, bound)
        joined = now_us()
        require(joined <= bound and consumed(run) == guard, "owner-terminal")
        retry = retry_consumed(end, owner, worker, original, dependent) if case == "N15" else None
        require(consumed(run) == guard and remaining(end) > 0, "owner-guard-changed")
        return dict(schema="issue779-owner-terminal-v1", control=case, generation=run, phase_sha256=digest,
                    owner_pid=owner_pid, owner_ticks=ticks, worker_pid=pid, worker_ticks=frame["worker_ticks"],
                    owner_unit=owner, worker_unit=worker, binds_to=True, after=True, guard_inode=guard[1],
                    signal=int(action), active_us=active, signal_us=sent, suspended_us=suspended, joined_us=joined,
                    owner_exit_us=int(final["ExecMainExitTimestampMonotonic"]), result=final["Result"],
                    code=int(final["ExecMainCode"]), status=int(final["ExecMainStatus"]),
                    worker_exit_us=int(stopped["ExecMainExitTimestampMonotonic"]), groups_empty=True,
                    retry=retry, native_authority=False)


if __name__ == "__main__":
    case, end, control, host, entry, pid, uid, gid = sys.argv[1:]
    print(json.dumps(observe(case, int(end), control, host, entry, int(pid), int(uid), int(gid)),
                     separators=(",", ":")))
