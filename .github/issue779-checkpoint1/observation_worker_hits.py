"""Retain exact Coverlet close-write events from the selected joined worker."""

import base64
import ctypes
import os
from pathlib import Path
import re
import select
import stat
import struct
import subprocess
import sys
import time

import binding


MODULE = "ForgeTrust.AppSurface.Evidence.Supervision"
QUALIFICATION_MODULE = "ForgeTrust.AppSurface.Evidence.Observation.Qualification"
MODULES = (MODULE, QUALIFICATION_MODULE)
WORKER_REPLAY_MODULES = {"None": MODULES}
FIXTURE_SCHEMAS = {"None": "issue779-native-n01-n02-n03-fixture-v1"}
HIT_NAME_PATTERNS = {
    module: re.compile(re.escape(module) + r"_[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}")
    for module in MODULES
}
MAX_HITS = 1024 * 1024
EVENT = struct.Struct("=IBBHQii")
FAN_CLOEXEC = 0x00000001
FAN_NONBLOCK = 0x00000002
FAN_MARK_ADD = 0x00000001
FAN_MARK_FILESYSTEM = 0x00000100
FAN_CLOSE_WRITE = 0x00000008


def hit_leaf(image, directory=Path("/tmp"), module=MODULE):
    # The pinned Coverlet console embeds the original absolute hit path as a
    # UTF-16 IL user string. Require one exact tracker path in the selected module.
    if module not in HIT_NAME_PATTERNS:
        raise ValueError("Unsupported Coverlet tracker module.")
    prefix = str(directory / (module + "_")).encode("utf-16le")
    matches = re.findall(re.escape(prefix) + b"((?:[0-9a-f-]\x00){36})", image)
    if len(matches) != 1:
        raise ValueError("The instrumented module must have one exact hit path.")
    leaf = module + "_" + matches[0].decode("utf-16le")
    if not HIT_NAME_PATTERNS[module].fullmatch(leaf):
        raise ValueError("Invalid Coverlet hit path.")
    return leaf


def validate_hits(raw):
    if not 8 <= len(raw) <= MAX_HITS or len(raw) % 4:
        raise ValueError("Invalid worker hit length.")
    count = struct.unpack_from("<I", raw)[0]
    hits = {value for (value,) in struct.iter_unpack("<i", memoryview(raw)[4:])}
    if 4 + 4 * count != len(raw) or hits not in ({1}, {0, 1}):
        raise ValueError("Invalid single-hit worker counters.")


def open_observer():
    # Linux fanotify notification-only mode. A filesystem mark also sees
    # closes through systemd's existing private bind mount of /tmp. Events
    # never grant or block worker I/O. Only the nonce-matched descriptor is
    # kept; unrelated descriptors are immediately closed without reading.
    libc = ctypes.CDLL(None, use_errno=True)
    libc.fanotify_mark.argtypes = (ctypes.c_int, ctypes.c_uint, ctypes.c_uint64,
                                  ctypes.c_int, ctypes.c_char_p)
    fd = libc.fanotify_init(FAN_CLOEXEC | FAN_NONBLOCK, os.O_RDONLY | os.O_CLOEXEC | os.O_NONBLOCK)
    if fd < 0:
        raise OSError(ctypes.get_errno(), "Could not start the native coverage observer.")
    if libc.fanotify_mark(fd, FAN_MARK_ADD | FAN_MARK_FILESYSTEM, FAN_CLOSE_WRITE, -100, b"/tmp") < 0:
        with binding.closing_descriptors((fd,)):
            raise OSError(ctypes.get_errno(), "Could not observe the worker's temporary filesystem.")
    return fd


def retain_events(observer, leaves, retained):
    """Retain matching duplicates and close all original event descriptors, even on rejection."""
    try:
        events = list(EVENT.iter_unpack(os.read(observer, EVENT.size * 128)))
    except BlockingIOError:
        return
    with binding.closing_descriptors(event[-2] for event in events if event[-2] >= 0):
        for length, version, reserved, metadata, mask, fd, pid in events:
            if (length, version, reserved, metadata, mask) != (EVENT.size, 3, 0, EVENT.size, FAN_CLOSE_WRITE):
                raise ValueError("The native coverage observer lost closed-file events.")
            if fd < 0:
                raise ValueError("The native coverage observer received no file descriptor.")
            name = os.path.basename(os.readlink(f"/proc/self/fd/{fd}")).removesuffix(" (deleted)")
            # Ignore non-tracker files (including Coverlet's backup files).
            # Tracker-shaped names must match the selected module and its nonce.
            matching = [module for module, pattern in HIT_NAME_PATTERNS.items()
                        if pattern.fullmatch(name)]
            if not matching:
                continue
            module = matching[0]
            if module not in leaves or name != leaves[module]:
                raise ValueError("The worker closed an unexpected nonce tracker.")
            if module in retained:
                raise ValueError("Multiple processes or flushes wrote the worker hit path.")
            if retained and any(existing_pid != pid for existing_pid, _ in retained.values()):
                raise ValueError("Worker trackers were written by different processes.")
            retained[module] = (pid, os.dup(fd))


def read_joined_hits(pid, fd, live, fixture):
    selector = "None"
    if not fixture_joined(fixture, selector):
        raise ValueError("The coverage event does not belong to the selected joined worker.")
    unit = fixture["worker_unit"]
    if (type(pid) is not int or pid <= 1 or pid != live["pid"]
            or type(live["start_time_ticks"]) is not str
            or live["cgroup"] != "0::/system.slice/" + unit
            or not re.fullmatch(r"[1-9][0-9]*", live["start_time_ticks"])
            or live["post_exec_image_pinned"] is not True or live["exact_worker_arguments"] is not True):
        raise ValueError("The coverage event does not belong to the selected joined worker.")
    before = os.fstat(fd)
    if (not stat.S_ISREG(before.st_mode) or before.st_mode & 0o022 or before.st_nlink not in (0, 1)
            or before.st_uid == 0 or before.st_gid == 0
            or live["uid4"] != ":".join([str(before.st_uid)] * 4)
            or live["gid4"] != ":".join([str(before.st_gid)] * 4)
            or not 8 <= before.st_size <= MAX_HITS):
        raise ValueError("Invalid custody for the worker hit descriptor.")
    with os.fdopen(os.dup(fd), "rb") as stream:
        raw = stream.read(MAX_HITS + 1)
    after = os.fstat(fd)
    # PrivateTmp cleanup may unlink the file before or during the read. The
    # kernel descriptor pins the inode. Content, identity and ownership stay fixed.
    if (len(raw) != before.st_size or after.st_nlink not in (0, 1)
            or (after.st_dev, after.st_ino, after.st_mode, after.st_uid, after.st_gid,
                after.st_size, after.st_mtime_ns) !=
               (before.st_dev, before.st_ino, before.st_mode, before.st_uid, before.st_gid,
                before.st_size, before.st_mtime_ns)):
        raise ValueError("The worker hit descriptor changed during transfer.")
    validate_hits(raw)
    return raw


def validate_expected_leaves(leaves, selector):
    if selector != "None":
        raise ValueError("Unsupported worker replay selector.")
    modules = WORKER_REPLAY_MODULES[selector]
    if (type(leaves) is not dict or set(leaves) != set(modules)
            or any(type(leaves[module]) is not str for module in modules)
            or len(set(leaves.values())) != len(modules)
            or any(not HIT_NAME_PATTERNS[module].fullmatch(leaves[module]) for module in modules)):
        raise ValueError("The native worker requires one exact tracker name per instrumented module.")


def validate_tracker_set(leaves, retained, selector):
    validate_expected_leaves(leaves, selector)
    if set(retained) != leaves.keys():
        raise ValueError("The native replay must produce one joined worker hit file per module.")
    if len({pid for pid, _ in retained.values()}) != 1:
        raise ValueError("Worker trackers were written by different processes.")


def fixture_joined(outcome, selector):
    """Recognize only the completed ordinary fixture used for worker custody."""
    return (selector == "None" and type(outcome) is dict
            and outcome.get("schema") == FIXTURE_SCHEMAS["None"]
            and type(outcome.get("n01_exit")) is int and outcome["n01_exit"] == 0
            and outcome.get("owned_process_groups_joined") is True)


def observe(selector, plan, native, workflow, *leaf_names):
    """Emit joined hit data only after every tracker and the observer have closed successfully."""
    if sys.platform != "linux" or os.geteuid() != 0 or selector != "None":
        raise ValueError("The hit observer requires the native Linux replay and a pinned hit name.")
    modules = WORKER_REPLAY_MODULES[selector]
    if len(leaf_names) != len(modules):
        raise ValueError("The worker observer requires exactly one tracker per module.")
    leaves = dict(zip(modules, leaf_names))
    validate_expected_leaves(leaves, selector)
    retained = {}

    def owned_descriptors():
        # The tracker set can grow until the final event is drained.
        for _, fd in retained.values():
            yield fd
        yield observer

    observer = open_observer()
    with binding.closing_descriptors(owned_descriptors()):
        command = ["/usr/bin/python3", "-B", ".github/issue779-checkpoint1/run-native.py", "run",
                   "--plan", plan, "--output", native, "--workflow-identity", workflow]
        with subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=sys.stderr) as replay:
            while replay.poll() is None:
                if select.select([observer], [], [], 0.1)[0]:
                    # Let the original driver settle and retain its evidence
                    # even when coverage custody fails.
                    try:
                        retain_events(observer, leaves, retained)
                    except (OSError, ValueError) as error:
                        replay.wait()
                        raise ValueError("Native worker hit observation failed.") from error
            if replay.returncode != 0:
                raise subprocess.CalledProcessError(replay.returncode, command)
        # The original driver has joined the worker and authenticated retained
        # fixture data. Drain any final kernel events before accepting a hit.
        deadline = time.monotonic() + 5
        while select.select([observer], [], [], 0)[0]:
            if time.monotonic() >= deadline:
                raise ValueError("The native coverage observer did not drain.")
            retain_events(observer, leaves, retained)
        validate_tracker_set(leaves, retained, selector)
        output = Path(native)
        result = binding.decode(binding.read(output / "result.json", deadline=deadline))
        binding.require(result["selector"] == selector, "coverage-worker-selector")
        live = binding.decode(binding.read(output / "retained" / "worker-live.json", 4096,
                                           deadline=deadline))
        fixture = binding.decode(binding.read(output / "retained" / "fixture-result.json", 4096,
                                              deadline=deadline))
        raw = {module: read_joined_hits(*retained[module], live, fixture) for module in leaves}
    sys.stdout.buffer.write(binding.canonical({
        "result": result,
        "hits": {module: base64.b64encode(raw[module]).decode("ascii") for module in raw},
        "hitsSha256": {module: binding.digest(raw[module]) for module in raw},
    }))


if __name__ == "__main__":
    os.umask(0o077)
    observe(*sys.argv[1:])
