"""Retain exact Coverlet close-write events from the selected joined worker."""

import base64
import ctypes
import io
import os
from pathlib import Path
import re
import select
import stat
import struct
import subprocess
import sys
import tarfile
import time

import binding


MODULE = "ForgeTrust.AppSurface.Evidence.Supervision"
QUALIFICATION_MODULE = "ForgeTrust.AppSurface.Evidence.Observation.Qualification"
MODULES = (MODULE, QUALIFICATION_MODULE)
WORKER_REPLAY_MODULES = {"None": MODULES, "N12": (MODULE,), "N09": MODULES}
FIXTURE_SCHEMAS = {
    "None": "issue779-native-n01-n02-n03-fixture-v1",
    "N12": "issue779-native-n12-fixture-v1",
    "N09": "issue779-n09-retained-slot-fixture-v1",
}
HIT_NAME_PATTERNS = {
    module: re.compile(re.escape(module) + r"_[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}")
    for module in MODULES
}
HIT_NAME = HIT_NAME_PATTERNS[MODULE]
MAX_HITS = 1024 * 1024
EVENT = struct.Struct("=IBBHQii")
FAN_CLOEXEC = 0x00000001
FAN_NONBLOCK = 0x00000002
FAN_MARK_ADD = 0x00000001
FAN_MARK_FILESYSTEM = 0x00000100
FAN_CLOSE_WRITE = 0x00000008
N09_MAX_ARCHIVE = 33619968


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
        error = ctypes.get_errno()
        os.close(fd)
        raise OSError(error, "Could not observe the worker's temporary filesystem.")
    return fd


def retain_events(observer, leaves, retained):
    try:
        events = list(EVENT.iter_unpack(os.read(observer, EVENT.size * 128)))
    except BlockingIOError:
        return
    try:
        for length, version, reserved, metadata, mask, fd, pid in events:
            if (length, version, reserved, metadata, mask) != (EVENT.size, 3, 0, EVENT.size, FAN_CLOSE_WRITE):
                raise ValueError("The native coverage observer lost closed-file events.")
            if fd < 0:
                raise ValueError("The native coverage observer received no file descriptor.")
            name = os.path.basename(os.readlink(f"/proc/self/fd/{fd}")).removesuffix(" (deleted)")
            # Ignore non-tracker files (including Coverlet's backup files).
            # Tracker-shaped names must match the selected module and its nonce.
            module = next((candidate for candidate, pattern in HIT_NAME_PATTERNS.items()
                           if pattern.fullmatch(name)), None)
            if module is None:
                continue
            if module not in leaves:
                raise ValueError("The worker closed a tracker outside the selected modules.")
            if name != leaves[module]:
                raise ValueError("The worker closed an unexpected nonce tracker.")
            if module in retained:
                raise ValueError("Multiple processes or flushes wrote the worker hit path.")
            if retained and any(existing_pid != pid for existing_pid, _ in retained.values()):
                raise ValueError("Worker trackers were written by different processes.")
            retained[module] = (pid, os.dup(fd))
    finally:
        for event in events:
            fd = event[-2]
            if fd >= 0:
                os.close(fd)


def read_joined_hits(pid, fd, live, fixture, selector):
    if not fixture_joined(fixture, selector):
        raise ValueError("The coverage event does not belong to the selected joined worker.")
    unit = (f"appsurface-evidence-worker-{fixture['generation']}.service"
            if selector == "N09" else fixture["worker_unit"])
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
    """Recognize only the fixed completed fixture shapes used for worker custody."""
    if (selector not in FIXTURE_SCHEMAS or type(outcome) is not dict
            or outcome.get("schema") != FIXTURE_SCHEMAS[selector]):
        return False
    if selector == "N09":
        return (type(outcome.get("generation")) is str
                and re.fullmatch(r"[0-9a-f]{32}", outcome["generation"]) is not None
                and type(outcome.get("root_launch_exit")) is int and outcome["root_launch_exit"] == 1
                and outcome.get("fixture_processes_joined") is True
                and outcome.get("fresh_generated_groups_empty") is True)
    return (type(outcome.get("n01_exit")) is int and outcome["n01_exit"] == 0
            and outcome.get("owned_process_groups_joined") is True)


def _read_native_file(path, maximum, *, deadline):
    """Read one checked root-private member from the completed native output."""
    before = path.lstat()
    if (not stat.S_ISREG(before.st_mode) or before.st_uid != 0 or before.st_gid != 0
            or stat.S_IMODE(before.st_mode) != 0o600 or before.st_nlink != 1):
        raise ValueError("The N09 native output member is not privately retained.")
    raw = binding.read(path, maximum, deadline=deadline)
    if binding._identity(before) != binding._identity(path.lstat()):
        raise ValueError("The N09 native output member changed during verification.")
    return raw


def read_n09_archive(archive_raw, *, deadline):
    """Read only the two bounded members from the driver's already-validated USTAR."""
    members = {}
    required = {"fixture-result.json", "worker-live.json"}
    with tarfile.open(fileobj=io.BytesIO(archive_raw), mode="r:") as archive:
        for entry in archive:
            binding.require(time.monotonic() < deadline, "coverage-n09-archive-deadline")
            if entry.name not in required:
                continue
            if entry.name in members or not entry.isfile() or not 0 < entry.size <= 4096:
                raise ValueError("The N09 archive has an invalid worker fixture or live sample.")
            with archive.extractfile(entry) as member:
                members[entry.name] = member.read()
    if set(members) != required:
        raise ValueError("The N09 archive is missing its worker fixture or live sample.")
    return members["fixture-result.json"], binding.decode(members["worker-live.json"])


def read_n09_fixture(output, result, workflow, *, deadline):
    """Bind tracker custody to the original source-verified N09 replay archive.

    The native driver publishes its result only after validating the joined
    process and the independent live sample. Read those exact immutable inputs
    by digest before matching the kernel close-write events to the worker.
    """
    output = Path(output)
    info = output.lstat()
    if (output.resolve(strict=True) != output or not stat.S_ISDIR(info.st_mode)
            or info.st_uid != 0 or info.st_gid != 0 or stat.S_IMODE(info.st_mode) != 0o700):
        raise ValueError("The N09 result directory is not root-owned and private.")
    recorded = binding.decode(_read_native_file(output / "result.json", binding.MAX_JSON,
                                                 deadline=deadline))
    if recorded != result or recorded["selector"] != "N09":
        raise ValueError("The N09 result does not match the completed driver run.")

    evidence_raw = _read_native_file(output / "N09-evidence.json", binding.MAX_JSON, deadline=deadline)
    evidence = binding.decode(evidence_raw)
    case, = recorded["cases"]
    if (case["case"] != "N09" or case["passed"] is not True or case["skipped"] is not False
            or binding.digest(evidence_raw) != case["evidence_sha256"]
            or evidence["schema"] != "issue779-checkpoint1-n09-evidence-v1"
            or evidence["selector"] != "N09" or evidence["workflow_identity"] != workflow
            or evidence["procedure_sha256"] != case["procedure_sha256"]
            or any(evidence[key] != recorded[key] for key in
                   ("source", "source_capture_sha256", "build_receipt_sha256"))):
        raise ValueError("The N09 evidence does not match the completed driver run.")

    archive = _read_native_file(output / "native-private.tar", N09_MAX_ARCHIVE, deadline=deadline)
    if evidence["archive_bytes"] != len(archive) or evidence["archive_sha256"] != binding.digest(archive):
        raise ValueError("The N09 retained archive does not match the verified evidence.")
    return read_n09_archive(archive, deadline=deadline)


def observe(selector, plan, native, workflow, *leaf_names):
    if sys.platform != "linux" or os.geteuid() != 0 or selector not in WORKER_REPLAY_MODULES:
        raise ValueError("The hit observer requires the native Linux replay and a pinned hit name.")
    leaves = dict(zip(WORKER_REPLAY_MODULES[selector], leaf_names, strict=True))
    validate_expected_leaves(leaves, selector)
    retained = {}
    observer = open_observer()
    try:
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
        if selector == "N09":
            fixture_raw, live = read_n09_fixture(output, result, workflow, deadline=deadline)
            fixture = binding.decode(fixture_raw)
        else:
            live = binding.decode(binding.read(output / "retained" / "worker-live.json", 4096,
                                               deadline=deadline))
            fixture = binding.decode(binding.read(output / "retained" / "fixture-result.json", 4096,
                                                  deadline=deadline))
        raw = {module: read_joined_hits(*retained[module], live, fixture, selector) for module in leaves}
        sys.stdout.buffer.write(binding.canonical({
            "result": result,
            "hits": {module: base64.b64encode(raw[module]).decode("ascii") for module in raw},
            "hitsSha256": {module: binding.digest(raw[module]) for module in raw},
        }))
    finally:
        for _, fd in retained.values():
            os.close(fd)
        os.close(observer)


if __name__ == "__main__":
    os.umask(0o077)
    observe(*sys.argv[1:])
