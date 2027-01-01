"""Fixed slot/peer root bridge; all native predicates remain in the literal shells.

Current source/build/helper receipts are verified without translating the old build
schema. Only raw actual private records can pass the readable record validators.
"""
from pathlib import Path
import hashlib
import json
import os
import pwd
import re
import stat
import subprocess
import sys
import tempfile
import time
import types

HERE = Path(__file__).resolve().parent
C1 = HERE.parents[1]
CASES = ("N01", "N02", "N03")
CASE_SETS = {
    "None": CASES,
    "N04": ("N04",),
    "N05": ("N05",),
    "N06": ("N06",),
    "N07": ("N07",),
    "N08": ("N08",),
    "N09": ("N09",),
    "N10": ("N10",),
    "N11": ("N11",),
    "N12": ("N12",),
    "N13": ("N13",),
    "N14": ("N14",),
    "N15": ("N15",),
    "N16": ("N16",),
}
QUALIFICATION_ENTRY = "ForgeTrust.AppSurface.Evidence.Observation.Qualification.dll"
N03_RESULT_PARSER = C1 / "procedures/parsers/check_n03_result.py"
RETAINED_ARCHIVE_PARSER = C1 / "procedures/parsers/inspect_retained_archive.py"
MAX_PROCEDURE = 131072
MAX_JSON = 8 * 1024**2
MAX_ARCHIVE = 33619968


def need(ok, code):
    if not ok:
        raise ValueError("c1-slot-peer-" + code)


def sha(raw):
    return hashlib.sha256(raw).hexdigest()


def pairs(items):
    """Reject exact duplicate JSON names; Linux inventory paths are case-sensitive.

    Closed receipt/envelope field sets are validated separately. Case folding
    here would reject legitimate distinct published paths such as Assets/assets.
    """
    value = {}
    for key, item in items:
        need(type(key) is str and key not in value, "json-member")
        value[key] = item
    return value


def decode(raw):
    return json.loads(raw, object_pairs_hook=pairs,
                      parse_constant=lambda _: need(False, "json-number"))


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":")).encode() + b"\n"


def remaining(deadline):
    value = deadline - time.monotonic()
    need(value > 0, "original-deadline")
    return value


def read(path, cap, *, deadline):
    path = Path(path)
    need(path.is_absolute() and path.resolve(strict=True) == path, "path")
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK | os.O_CLOEXEC)
    signature = lambda s: (s.st_dev, s.st_ino, s.st_mode, s.st_uid, s.st_gid, s.st_nlink,
                           s.st_size, s.st_mtime_ns, s.st_ctime_ns)
    try:
        before = os.fstat(fd)
        need(stat.S_ISREG(before.st_mode) and before.st_nlink == 1 and 0 <= before.st_size <= cap, "file")
        raw = bytearray()
        while len(raw) <= before.st_size:
            remaining(deadline)
            chunk = os.read(fd, min(65536, before.st_size + 1 - len(raw)))
            if not chunk:
                break
            raw.extend(chunk)
        need(len(raw) == before.st_size and signature(before) == signature(os.fstat(fd))
             == signature(path.lstat()), "changed-file")
        return bytes(raw)
    finally:
        os.close(fd)


def read_pinned_source(path, capture, source_root, code, *, deadline, cap=MAX_PROCEDURE):
    rel = Path(path).relative_to(source_root).as_posix()
    raw = read(path, cap, deadline=deadline)
    need(sha(raw) == capture["files"][rel]["sha256"], code)
    return raw


def load(path, capture, source_root, *, deadline):
    raw = read_pinned_source(path, capture, source_root, "source-module", deadline=deadline)
    module = types.ModuleType("c1_fixed_" + Path(path).stem)
    module.__file__ = str(path)
    exec(compile(raw, str(path), "exec", dont_inherit=True), module.__dict__)
    return module


def _procedure_reader(source_root, capture, *, deadline):
    def source(rel):
        return read_pinned_source(C1 / rel, capture, source_root, "installed-procedure", deadline=deadline)

    return source


def checkpoint_source(case, source_root, capture, *, deadline):
    """Rebuild the original fixture using only captured template, fragments and selector data."""
    materializer = load(C1 / "procedures/fixture_source.py", capture, source_root, deadline=deadline)
    return materializer.materialize(case, _procedure_reader(source_root, capture, deadline=deadline))


def dispatch_source(case, source_root, capture, *, deadline):
    materializer = load(C1 / "procedures/dispatcher_source.py", capture, source_root, deadline=deadline)
    return materializer.materialize(case, _procedure_reader(source_root, capture, deadline=deadline))


def install_retainer(case, source_root, capture, save, reviewed, *, deadline):
    """Install the original retainer bytes from the fixed, capture-bound sources."""
    materializer = load(C1 / "procedures/retainer_source.py", capture, source_root, deadline=deadline)
    return materializer.install(case, _procedure_reader(source_root, capture, deadline=deadline), save, reviewed)


def load_records(case, capture, source_root, *, deadline):
    need(case in CASE_SETS, "slot-case-selector")
    paths = {"check_n03_result": N03_RESULT_PARSER,
             "baseline_records": HERE / "records-none.py"}
    if case == "None":
        return load_modules(paths, capture, source_root, deadline=deadline)["baseline_records"]
    paths["check_slot_identity"] = C1 / "procedures/parsers/check_slot_identity.py"
    paths["private_records"] = HERE / "records-private.py"
    if case in ("N13", "N14", "N15"):
        paths["case_records"] = HERE / "records-owner.py"
    elif case in ("N10", "N11", "N12", "N16"):
        paths["case_records"] = HERE / "records-shutdown.py"
    else:
        paths["case_records"] = HERE / "records-collision.py"
    return load_modules(paths, capture, source_root, deadline=deadline)["case_records"]


def save_archive(path, raw, *, deadline):
    """Retain the original USTAR bytes under their separate archive bound.

    The generic per-log/leaf writer keeps its 8 MiB cap. This fixed archive
    writer is exclusive, retains its FD through fsync and named-file identity
    checks, and never overwrites or truncates a prior generation's evidence.
    It copies data only; no successful write establishes a native outcome.
    """
    path = Path(path)
    need(path.name == "native-private.tar" and path.parent.resolve(strict=True) == path.parent,
         "archive-output-path")
    need(type(raw) is bytes and 0 < len(raw) <= MAX_ARCHIVE, "archive-output-bound")
    remaining(deadline)
    parent = path.parent.lstat()
    need(stat.S_ISDIR(parent.st_mode) and parent.st_uid == os.geteuid()
         and stat.S_IMODE(parent.st_mode) == 0o700, "archive-output-parent")
    with tempfile.TemporaryDirectory(prefix=".archive-", dir=path.parent) as directory:
        staged = Path(directory) / path.name
        _write_archive(staged, raw, deadline)
        remaining(deadline)
        os.link(staged, path, follow_symlinks=False)


def _write_archive(path, raw, deadline):
    """Complete the private write and identity checks before exclusive publication."""
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC, 0o600)
    try:
        os.fchmod(fd, 0o600)
        view = memoryview(raw)
        while view:
            remaining(deadline)
            written = os.write(fd, view)
            need(written > 0, "archive-output-write")
            view = view[written:]
        os.fsync(fd)
        opened, named = os.fstat(fd), path.lstat()
        facts = lambda s: (s.st_dev, s.st_ino, s.st_uid, s.st_gid, s.st_mode, s.st_nlink, s.st_size)
        need(facts(opened) == facts(named) and stat.S_ISREG(opened.st_mode)
             and opened.st_uid == os.geteuid() and opened.st_nlink == 1
             and stat.S_IMODE(opened.st_mode) == 0o600 and opened.st_size == len(raw), "archive-output-custody")
        remaining(deadline)
    finally:
        os.close(fd)
    remaining(deadline)


def prerequisites(context, *, deadline):
    """Verify original current inputs and adopt only the dispatcher's five root600 files."""
    need(os.geteuid() == 0 and sys.platform == "linux"
         and context.get("selector") in CASE_SETS, "root-selector")
    need(0 < remaining(deadline) <= 900 and re.fullmatch("[0-9a-f]{32}", context["generation"]), "deadline-generation")
    cap_raw = read(context["capture_path"], MAX_JSON, deadline=deadline)
    build_raw = read(context["build_receipt_path"], MAX_JSON, deadline=deadline)
    need(sha(cap_raw) == context["capture_sha256"] and sha(build_raw) == context["build_receipt_sha256"], "input-sha")
    capture, build = decode(cap_raw), decode(build_raw)
    source_root = Path(build["source_root"])
    need(Path(context["binding_validator"]) == source_root / "tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/binding.py"
         and capture["source"] == context["source"], "source-validator")
    binding = load(Path(context["binding_validator"]), capture, source_root, deadline=deadline)
    need(sha(read(context["binding_validator"], 131072, deadline=deadline)) == context["binding_validator_sha256"], "binding-sha")
    binding.verify_build(build, cap_raw, context["source"], context["selector"], deadline=deadline)
    need(build["tool"]["root"] == context["tool_root"] and build["runtime"]["root"] == context["runtime_root"], "root-selection")
    output = binding.verify_dispatcher_inputs(
        context, cap_raw, build_raw, deadline=deadline, read_input=read, decode_input=decode, need=need,
    )
    staging = load(C1 / "procedures/staging.py", capture, source_root, deadline=deadline)
    prepared = staging.prepare_verified_inputs(context, binding, capture, build, cap_raw, build_raw,
                                                 deadline=deadline)
    helpers = load(C1 / "procedures/slot/helpers.py", capture, source_root, deadline=deadline)
    peer = helpers.build_peer_inputs(context, prepared, binding, deadline=deadline)
    need(peer["generation"] == context["generation"], "helper-input-generation")
    base = subprocess.run(["git", "--no-optional-locks", "-c", "core.fsmonitor=false",
        "-c", "safe.directory=" + str(source_root), "rev-parse", context["source"] + "^"], cwd=source_root,
        stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
        timeout=min(15, remaining(deadline)), check=False)
    need(base.returncode == 0 and re.fullmatch(b"[0-9a-f]{40}\\n", base.stdout), "current-parent")
    return staging, capture, build, prepared, peer, base.stdout.decode().strip(), output


def load_modules(paths, capture, source_root, *, deadline):
    """Scope sibling imports to fixed, capture-bound modules in dependency order."""
    previous = {name: sys.modules.get(name) for name in paths}
    modules = {}
    try:
        for name, path in paths.items():
            module = load(path, capture, source_root, deadline=deadline)
            sys.modules[name] = module
            modules[name] = module
    finally:
        for name, original in previous.items():
            if original is None:
                sys.modules.pop(name, None)
            else:
                sys.modules[name] = original
    return modules


def validate_packet(context, packet, capture_raw, build_raw, raw_members, *, archive_raw, deadline):
    """Re-run original readable data predicates against all actual retained raw bytes."""
    need(context.get("selector") in CASE_SETS, "slot-case-selector")
    case = context["selector"]
    capture, build = decode(capture_raw), decode(build_raw)
    need(sha(capture_raw) == context["capture_sha256"] and sha(build_raw) == context["build_receipt_sha256"], "packet-inputs")
    need(set(packet) == {"schema", "source", "selector", "input_generation", "source_capture_sha256",
         "build_receipt_sha256", "base_revision", "procedure_sha256", "archive_sha256", "files", "commands"}, "packet-fields")
    need(packet["schema"] == "issue779-checkpoint1-native-family-v1" and packet["source"] == context["source"]
         and packet["selector"] == case and packet["input_generation"] == context["generation"]
         and packet["source_capture_sha256"] == context["capture_sha256"]
         and packet["build_receipt_sha256"] == context["build_receipt_sha256"], "packet-source")
    validate_commands(packet["commands"], capture, deadline=deadline)
    source_root = Path(build["source_root"])
    need(packet["procedure_sha256"] == sha(checkpoint_source(case, source_root, capture, deadline=deadline)),
         "packet-procedure")
    need(type(packet["files"]) is dict and set(packet["files"]) == set(raw_members), "packet-files")
    for name, raw in raw_members.items():
        need(packet["files"][name] == {"bytes": len(raw), "sha256": sha(raw)}, "packet-retained-bytes")
    need(type(archive_raw) is bytes and packet["archive_sha256"] == sha(archive_raw), "packet-archive")
    records = load_records(case, capture, source_root, deadline=deadline)
    archive_reader = load(RETAINED_ARCHIVE_PARSER, capture, source_root, deadline=deadline)
    members = archive_reader.unpack_members(archive_raw, records.ARCHIVE_NAMES, need=need)
    need(members == raw_members, "packet-raw-archive-members")
    need(re.fullmatch("[0-9a-f]{40}", packet["base_revision"]), "packet-base")
    identity = dict(source=context["source"], base=packet["base_revision"], generation=context["generation"])
    if case != "None":
        identity.update(case=case, workflow=context["workflow_identity"],
                        entry_sha256=build["tool"]["files"][QUALIFICATION_ENTRY]["sha256"])
    records.validate(members, **identity)
    rows = [
        {"case": name, "passed": True, "skipped": False,
         "procedure_sha256": packet["procedure_sha256"], "evidence_sha256": sha(canonical(packet))}
        for name in CASE_SETS[case]
    ]
    return rows


def _command_receipts(capture, *, deadline):
    return load(C1 / "procedures/command_receipts.py", capture, C1.parents[2], deadline=deadline)


def _need_command(ok, code):
    """Keep the slot diagnostic for an invalid stream name set."""
    need(ok, "packet-command-stream" if code == "packet-command-stream-names" else code)


def validate_commands(commands, capture, *, deadline):
    _command_receipts(capture, deadline=deadline).validate(commands, need=_need_command)


def verify_command_logs(output, commands, capture, *, deadline):
    _command_receipts(capture, deadline=deadline).verify(
        output, commands, need=_need_command, read=read, decode=decode, deadline=deadline)


def _run_fixture(context, native, runner, fixture, reviewed, control, output, *, deadline):
    """Dispatch only with a full retention reserve, preserving the original failure on cleanup."""
    case = context["selector"]
    fixture_error, archive = None, None
    runner.phase = "actual-" + case
    dispatch = read(reviewed / "dispatch.sh", 131072, deadline=deadline).decode()
    # Reserve retention after setup, including the pinned dispatcher read.
    start = time.monotonic()
    # Subtracting a fractional start can round an exact 665-second budget up.
    need(deadline > start + 665, "original-fixture-retention-reserve")
    try:
        code, _ = runner.run(native.ROOT_PREFIX + ["-c", dispatch, "--", context["generation"],
            fixture[2]] + fixture, start + 630, allow_failure=True)
        need(code == 0, "actual-fixture-exit")
    except BaseException as caught:
        fixture_error = caught
    finally:
        try:
            runner.phase = "private-retention"
            retain_end = min(deadline - 5, time.monotonic() + 30)
            remaining(retain_end)
            _, retention_marker = runner.run(native.ROOT_PREFIX + [str(reviewed / "retain-native.sh"), "--execute",
                "--generation", context["generation"], "--deadline-monotonic-ms", native.root_deadline(retain_end),
                "--reviewed-script-sha256", sha(read(reviewed / "retain-native.sh", 131072, deadline=retain_end))], retain_end)
            need(retention_marker.startswith(b"NATIVE_RETENTION_COMPLETED:DATA_ONLY:FILES="), "retention-terminal-marker")
            archive = read(control / "native.tar", MAX_ARCHIVE, deadline=retain_end)
            if fixture_error is not None:
                save_archive(output / "native-private.tar", archive, deadline=retain_end)
        except BaseException:
            if fixture_error is None:
                raise
        if fixture_error is not None:
            raise fixture_error
    need(archive is not None, "retention-missing")
    return archive


def execute_case(context, *, deadline):
    staging, capture, build, prepared, peer, base, output = prerequisites(context, deadline=deadline)
    source_root, control = Path(build["source_root"]), prepared["control"]
    case = context["selector"]
    reviewed = prepared["retained"] / "reviewed"
    reviewed.mkdir(mode=0o700)
    checkpoint = checkpoint_source(case, source_root, capture, deadline=deadline)
    staging.save(reviewed / "checkpoint-n01-n02-v5.sh", checkpoint)
    os.chmod(reviewed / "checkpoint-n01-n02-v5.sh", 0o444)
    install_retainer(case, source_root, capture, staging.save, reviewed, deadline=deadline)
    dispatch_raw = dispatch_source(case, source_root, capture, deadline=deadline)
    staging.save(reviewed / "dispatch.sh", dispatch_raw)
    os.chmod(reviewed / "dispatch.sh", 0o444)
    audit_module = load(C1 / "procedures/os_audit.py", capture, source_root, deadline=deadline)
    audit_owner = audit_module.Audit(min(deadline - 5, time.monotonic() + 60))
    audit_owner.initialize_tools()
    audit = audit_owner.build(
        str(prepared["roots"]["runtime"]), str(prepared["roots"]["tool"]), False, str(peer["root"]))
    staging.save(control / "os-audit.json", audit)
    native = load(C1 / "procedures/native_process.py", capture, source_root, deadline=deadline)
    commands_output = output / "commands"
    commands_output.mkdir(mode=0o700)
    runner = native.Runner(commands_output, deadline)
    original_actor = source_root.lstat()
    uid, gid = original_actor.st_uid, original_actor.st_gid
    need(pwd.getpwuid(uid).pw_gid == gid, "n02-actual-source-actor")
    need(0 < uid < 2**32-1 and 0 < gid < 2**32-1, "n02-real-credentials")
    fixture = ["--execute", "--reviewed-script-sha256", sha(checkpoint)]
    for role, flag in (("source", "source"), ("tool", "payload"), ("runtime", "runtime")):
        map_path, node_path = control / (role + ".tsv"), control / (role + "-nodes.json")
        fixture += ["--" + flag + "-root", str(prepared["roots"][role]),
            "--" + flag + "-manifest", str(map_path), "--" + flag + "-manifest-sha256", sha(read(map_path, MAX_JSON, deadline=deadline)),
            "--" + flag + "-nodes", str(node_path), "--" + flag + "-nodes-sha256", sha(read(node_path, MAX_JSON, deadline=deadline))]
    fixture += ["--source-review", str(control / "source.json"), "--source-review-sha256", context["capture_sha256"],
        "--source-capture", str(control / "source.json"), "--source-capture-sha256", context["capture_sha256"],
        "--build-receipt", str(control / "build-receipt.json"), "--build-receipt-sha256", context["build_receipt_sha256"],
        "--binding-validator", str(control / "binding.py"), "--binding-validator-sha256", context["binding_validator_sha256"],
        "--binding-deadline-monotonic", repr(deadline), "--os-audit", str(control / "os-audit.json"), "--os-audit-sha256", sha(audit),
        "--source-revision", context["source"], "--base-revision", base, "--workflow-identity", context["workflow_identity"],
        "--entry", QUALIFICATION_ENTRY, "--entry-sha256", build["tool"]["files"][QUALIFICATION_ENTRY]["sha256"],
        "--runtime-host", "dotnet", "--n02-uid", str(uid), "--n02-gid", str(gid),
        "--n03-helper-root", str(peer["root"]), "--n03-helper-map", str(peer["map"]), "--n03-helper-map-sha256", peer["map_sha256"],
        "--n03-helper-nodes", str(peer["nodes"]), "--n03-helper-nodes-sha256", peer["nodes_sha256"],
        "--n03-helper-entry-sha256", peer["entry_sha256"], "--n03-helper-generation", peer["generation"]]
    archive = _run_fixture(context, native, runner, fixture, reviewed, control, output, deadline=deadline)
    records = load_records(case, capture, source_root, deadline=deadline)
    archive_reader = load(RETAINED_ARCHIVE_PARSER, capture, source_root, deadline=deadline)
    values = archive_reader.unpack_members(archive, records.ARCHIVE_NAMES, need=need)
    save_archive(output / "native-private.tar", archive, deadline=deadline)
    retained = output / "retained"
    retained.mkdir(mode=0o700)
    for name, raw in values.items():
        path = retained / name
        path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
        staging.save(path, raw)
    packet = {"schema": "issue779-checkpoint1-native-family-v1", "source": context["source"], "selector": case,
        "input_generation": context["generation"], "source_capture_sha256": context["capture_sha256"],
        "build_receipt_sha256": context["build_receipt_sha256"], "base_revision": base,
        "procedure_sha256": fixture[2], "archive_sha256": sha(archive),
        "files": {n: {"bytes": len(v), "sha256": sha(v)} for n, v in values.items()}, "commands": runner.records}
    result = validate_packet(context, packet, prepared["capture_raw"], prepared["build_raw"], values,
                             archive_raw=archive, deadline=deadline)
    packet_raw = canonical(packet)
    for name in CASE_SETS[case]:
        staging.save(output / (name + "-evidence.json"), packet_raw)
    return result


def read_case_packet(output, *, deadline, case="None"):
    """Require every bounded case file to match the canonical bytes used for the result digest."""
    primary, *copies = (output / (name + "-evidence.json") for name in CASE_SETS[case])
    raw = read(primary, MAX_JSON, deadline=deadline)
    for path in copies:
        need(read(path, MAX_JSON, deadline=deadline) == raw, "packet-copy")
    packet = decode(raw)
    need(raw == canonical(packet), "packet-canonical")
    return packet


def verify_packet(context, *, deadline):
    """No process/repair: bind retained actual leaves and repeat original data predicates."""
    need(context.get("selector") in CASE_SETS, "slot-case-selector")
    output = Path(context["output"])
    packet = read_case_packet(output, deadline=deadline, case=context["selector"])
    capture_raw = read(context["capture_path"], MAX_JSON, deadline=deadline)
    build_raw = read(context["build_receipt_path"], MAX_JSON, deadline=deadline)
    need(sha(capture_raw) == context["capture_sha256"] and
         sha(build_raw) == context["build_receipt_sha256"], "packet-inputs")
    capture, build = decode(capture_raw), decode(build_raw)
    records = load_records(context["selector"], capture, Path(build["source_root"]), deadline=deadline)
    need(set(packet["files"]) <= records.ARCHIVE_NAMES, "aggregate-fixed-leaves")
    values = {name: read(output / "retained" / name, MAX_JSON, deadline=deadline) for name in packet["files"]}
    verify_command_logs(output, packet["commands"], capture, deadline=deadline)
    archive = read(output / "native-private.tar", MAX_ARCHIVE, deadline=deadline)
    return validate_packet(context, packet, capture_raw, build_raw, values, archive_raw=archive, deadline=deadline)
