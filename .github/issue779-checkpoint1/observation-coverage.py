"""Measure the ordinary None baseline without changing pristine qualification.

The baseline repeats supervisor and worker execution after pristine qualification.
Reports supply coverage data and grant no Observation, package, or release authority.
"""

import base64
from contextlib import ExitStack
import hashlib
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import time
from typing import NamedTuple
import xml.etree.ElementTree as ET

import binding
import observation_worker_hits as worker_hits


SCRIPT = ".github/issue779-checkpoint1/observation-coverage.py"
DRIVER = ".github/issue779-checkpoint1/run-native.py"
WORKER_OBSERVER = ".github/issue779-checkpoint1/observation_worker_hits.py"
MODULE = worker_hits.MODULE
SUPERVISOR_HIT_NAME = worker_hits.HIT_NAME_PATTERNS[MODULE]
ENTRY = "ForgeTrust.AppSurface.Evidence.Observation.Qualification.dll"
# N02 rejects at the root entry guard. N03 runs the worker image with a
# rejected peer. Keep code reached by that probe and the shared descriptor
# parser out of the worker tracker. The worker-only exchange after the peer
# check is measured from EvidenceLinuxWorkerSupervisor.Handshake.cs.
REPLAY_EXCLUDED_FILES = (
    "**/obj/**/LibraryImports.g.cs",
    "**/LinuxEmptyObservationExecution.Entry.cs",
    "**/LinuxProtectedDeployment.Platform.cs",
    "**/Worker/EvidenceLinuxWorkerSupervisor.cs",
)
WORKER_REPLAY_EXCLUDED_FILES = ("**/EvidenceObservationWorkerExecution.Entry.cs",)
WORKER_CONTROL = "EvidenceLinuxWorkerSupervisor"
ROOT_TYPES = (
    "EvidenceEmptyObservationPlan",
    "EvidenceProtectedLaunchInput",
    "LinuxAccountUtility",
    "LinuxCgroupProbe",
    "LinuxControlListener",
    "LinuxEmptyObservationControlServer",
    "LinuxOutputPipes",
    "LinuxOwnerActivation",
    "LinuxOwnerGuard",
    "LinuxProcessIdentity",
    "LinuxRunAccounts",
    "LinuxRunWorkspace",
    "LinuxSystemdBackend",
    "LinuxWorkerProcess",
    "SupervisionControlSequence",
)
# All supervisor replays measure these guarded types. The completed None
# report must show a positive hit for each one.
ROOT_TYPES_REQUIRED_IN_NONE_REPORT = (
    "LinuxEmptyObservationExecution", "LinuxControlConnection", "LinuxProtectedDeployment",
    "LinuxProtectedNode", "LinuxRunAccountNss",
)
# These probes are reached only after successful worker authentication.
WORKER_NAMESPACE = "ForgeTrust.AppSurface.Evidence.Contracts"
WORKER_TYPES = ("EvidenceAdmissionResult", "EvidenceLinuxArtifactRoot", "EvidenceWorkerExecution")
QUALIFICATION_NAMESPACE = worker_hits.QUALIFICATION_MODULE
QUALIFICATION_EXECUTION_CLASS = QUALIFICATION_NAMESPACE + ".EvidenceObservationWorkerExecution"
QUALIFICATION_WORKER_INCLUDE = f"[{QUALIFICATION_NAMESPACE}]{QUALIFICATION_EXECUTION_CLASS}*"
QUALIFICATION_AUTHENTICATED_STATE_MACHINE = re.compile(
    re.escape(QUALIFICATION_EXECUTION_CLASS) + r"/<RunAuthenticatedAsync>d__[0-9]+"
)
MAX_REPORT = 16 * 1024 * 1024
# The workflow's 2,550 s hard stop also covers Python startup and shutdown.
CAPTURE_SECONDS = 2520
SETTLEMENT_SECONDS = 30
COVERLET_FINALIZE_SECONDS = 30
# The native driver runs for 900 seconds. Worker observation also transfers
# the joined hits before exiting. The outer subprocesses need time to reap,
# and each role needs time to transfer its hits before Coverlet can finish.
NATIVE_HARD_STOP_SECONDS = 900
WORKER_OBSERVER_OVERHEAD_SECONDS = 15
WORKER_OBSERVER_SECONDS = NATIVE_HARD_STOP_SECONDS + WORKER_OBSERVER_OVERHEAD_SECONDS
PROCESS_EXIT_SECONDS = 5
SUPERVISOR_TRANSFER_SECONDS = 10
WORKER_TRANSFER_SECONDS = 20
SUPERVISOR_PROCESS_SECONDS = NATIVE_HARD_STOP_SECONDS + PROCESS_EXIT_SECONDS
WORKER_PROCESS_SECONDS = WORKER_OBSERVER_SECONDS + PROCESS_EXIT_SECONDS
SUPERVISOR_RESERVE_SECONDS = SUPERVISOR_PROCESS_SECONDS + SUPERVISOR_TRANSFER_SECONDS
WORKER_RESERVE_SECONDS = WORKER_PROCESS_SECONDS + WORKER_TRANSFER_SECONDS
MEASURE_END = "C1_REPLAY_MEASURE_END"
ROOT_ENV = ("PATH=/usr/bin:/bin", "HOME=/nonexistent", "LANG=C.UTF-8",
            "DOTNET_CLI_TELEMETRY_OPTOUT=1", "DOTNET_CLI_HOME=/tmp", "XDG_RUNTIME_DIR=/tmp")
ROOT_COMMAND = ("sudo", "--non-interactive", "/usr/bin/env", "-i", *ROOT_ENV)
SUDO = (*ROOT_COMMAND, "/usr/bin/python3", "-B")
FIXTURE_PARENT = Path("/run/appsurface-evidence-fixture")


def save(path, value):
    with path.open("xb") as stream:
        stream.write(binding.canonical(value))


def paths():
    inputs = Path(os.environ["C1_INPUTS"])
    evidence = Path(os.environ["C1_EVIDENCE"])
    work = inputs / "coverage-replay"
    return inputs, evidence, work


def capture():
    """Verify the selector's native replay before publishing run-bound coverage."""
    end = time.monotonic() + CAPTURE_SECONDS
    inputs, evidence, work = paths()
    source = os.environ["C1_SOURCE"]
    selector = os.environ["C1_SELECTOR"]
    binding.require(selector in binding.SELECTORS, "coverage-selector")
    deadline = min(end, time.monotonic() + 90)
    pristine = binding.read(evidence / "source.json", deadline=deadline)
    build_raw = binding.read(evidence / "build.json", deadline=deadline)
    build = binding.decode(build_raw)
    binding.verify_build(build, pristine, source, selector, deadline=deadline)
    if selector == "None":
        retain_pristine_fixture(evidence, pristine, build_raw, deadline)

    work.mkdir(mode=0o700)
    supervisor = prepare_supervisor_command(inputs, work)
    measure(supervisor, pristine, selector, end)
    binding.verify_build(build, pristine, source, selector, deadline=min(end, time.monotonic() + 90))
    worker = prepare_worker_command(inputs, supervisor.report)
    replay_raw = measure(worker, pristine, selector, end)

    deadline = min(end, time.monotonic() + 90)
    binding.verify_build(build, pristine, source, selector, deadline=deadline)
    raw = binding.read(worker.report, maximum=MAX_REPORT, deadline=deadline)
    verify_report(raw, selector)
    identity = binding.decode(pristine)
    binding._remaining(deadline)
    output = Path(os.environ["RUNNER_TEMP"]) / "observation-coverage"
    output.mkdir(mode=0o700)
    with (output / "result.json").open("xb") as stream:
        stream.write(replay_raw)
    with (output / worker.report.name).open("xb") as stream:
        stream.write(raw)
    binding._remaining(deadline)
    save(output / "receipt.json", {
        "schemaVersion": 2,
        "selector": selector,
        "commit": source,
        "tree": identity["tree"],
        "sdk": build["sdk_version"],
        "repository": os.environ["GITHUB_REPOSITORY"],
        "runId": os.environ["GITHUB_RUN_ID"],
        "runAttempt": os.environ["GITHUB_RUN_ATTEMPT"],
        "sourceCaptureSha256": binding.digest(pristine),
        "replayResultSha256": binding.digest(replay_raw),
        "reportSha256": hashlib.sha256(raw).hexdigest(),
    })
    binding._remaining(deadline)


def retain_pristine_fixture(evidence, pristine, build_raw, deadline):
    """Keep the verified pristine None fixture before reusing its reserved path."""
    original_result = binding.decode(binding.read(evidence / "native" / "result.json", deadline=deadline))
    binding.validate_result(original_result, pristine)
    binding.require(original_result["selector"] == "None"
                    and original_result["build_receipt_sha256"] == binding.digest(build_raw),
                    "coverage-original-binding")
    fixture = evidence / "native" / "retained" / "fixture-result.json"
    fixture_hash = binding.digest(binding.read(fixture, 4096, deadline=deadline))
    subprocess.run([*SUDO, SCRIPT, "retain-completed-fixture", fixture_hash],
                   check=True, timeout=10, stdin=subprocess.DEVNULL)


class _CoverletCommand(NamedTuple):
    """Keep a role's arguments, primary report and tracker directory together."""

    argv: list[str]
    report: Path
    temp: Path


def _coverlet_target(inputs, role):
    return [str(inputs / "coverage-tool" / "coverlet"), str(inputs / "tool" / ENTRY),
            "--target", "/usr/bin/python3", "--targetargs", f"-B {SCRIPT} replay {role}"]


def _supervision_filters(namespace, types, extra_exclusions=()):
    """Exclude shared entry guards before selecting the role's Supervision types."""
    for pattern in (*REPLAY_EXCLUDED_FILES, *extra_exclusions):
        yield "--exclude-by-file"
        yield pattern
    for name in types:
        yield "--include"
        yield f"[{MODULE}]{namespace}.{name}*"


def prepare_supervisor_command(inputs, work):
    """Reserve private supervisor hits and write a JSON report for the worker merge."""
    hits = work / "hits"
    hits.mkdir(mode=0o700)
    report = work / "supervisor.json"
    argv = [*_coverlet_target(inputs, "supervisor"), "--format", "json", "--output", str(report),
            *_supervision_filters(MODULE, ROOT_TYPES + ROOT_TYPES_REQUIRED_IN_NONE_REPORT)]
    return _CoverletCommand(argv, report, hits)


def prepare_worker_command(inputs, supervisor_report):
    """Merge the joined supervisor report with one worker replay in a fresh directory."""
    worker = supervisor_report.parent / "worker"
    worker.mkdir(mode=0o700)
    # The trailing slash lets Coverlet name both reports from the same measurement.
    argv = [*_coverlet_target(inputs, "worker"), "--format", "cobertura", "--format", "json",
            "--output", str(worker) + "/", "--include-test-assembly", "--single-hit",
            "--merge-with", str(supervisor_report),
            *_supervision_filters(WORKER_NAMESPACE, (*WORKER_TYPES, WORKER_CONTROL), WORKER_REPLAY_EXCLUDED_FILES),
            "--include", QUALIFICATION_WORKER_INCLUDE]
    return _CoverletCommand(argv, worker / "coverage.cobertura.xml", Path("/tmp"))


def measure(command: _CoverletCommand, pristine, selector, end):
    """Run one prepared replay and verify its joined result before returning its bytes."""
    work = command.report.parent
    started = time.monotonic()
    timeout = min(1200, end - started - SETTLEMENT_SECONDS)
    binding.require(timeout > 0, "coverage-capture-deadline")
    environment = {**os.environ, "TMPDIR": str(command.temp), MEASURE_END: str(started + timeout)}
    try:
        subprocess.run(command.argv, check=True, timeout=timeout, env=environment, stdin=subprocess.DEVNULL)
    except subprocess.TimeoutExpired:
        # Killing Coverlet alone does not join its target. Only a complete, bound
        # result from this fresh role directory confirms the protected join.
        wait_for_settlement(work, pristine, selector, min(end, time.monotonic() + SETTLEMENT_SECONDS))
        raise
    return verify_replay(work, pristine, selector, end)


def wait_for_settlement(work, pristine, selector, deadline):
    """Observe the original join without retrying dispatch or releasing quarantined paths."""
    while time.monotonic() < deadline:
        try:
            verify_replay(work, pristine, selector, deadline)
            return
        except (OSError, ValueError):
            # The joined driver may still be publishing the receipt.
            time.sleep(min(0.1, max(0, deadline - time.monotonic())))
    raise binding.Rejected("coverage-replay-settlement-unconfirmed")


def preserve_branch_diagnostics():
    """Retain raw branch identities alongside a completed replay for offline comparison."""
    _, evidence, work = paths()
    deadline = time.monotonic() + 10
    runner_temp = Path(os.environ["RUNNER_TEMP"])
    receipt_raw = binding.read(runner_temp / "observation-coverage" / "receipt.json", 4096, deadline=deadline)
    binding.decode(receipt_raw)  # Reject malformed JSON before retaining the digest of the original bytes.
    reports = {"supervisor.json": work / "supervisor.json",
               "combined.json": work / "worker" / "coverage.json"}
    raw_reports = {name: binding.read(path, MAX_REPORT, deadline=deadline) for name, path in reports.items()}
    build_raw = binding.read(evidence / "build.json", deadline=deadline)
    output = runner_temp / "observation-branch-diagnostics"
    output.mkdir(mode=0o700)
    # The instrumented replay build is separate from pristine qualification.
    with (output / "build-receipt.json").open("xb") as stream:
        stream.write(build_raw)
    for name, raw in raw_reports.items():
        with (output / name).open("xb") as stream:
            stream.write(raw)
    save(output / "manifest.json", {
        "coverageReceiptSha256": binding.digest(receipt_raw),
        "preInstrumentationBuildReceiptSha256": binding.digest(build_raw),
        "reports": {name: binding.digest(raw) for name, raw in raw_reports.items()},
    })


def verify_replay(work, pristine, selector, end):
    deadline = min(end, time.monotonic() + 90)
    raw = binding.read(work / "result.json", deadline=deadline)
    result = binding.decode(raw)
    binding.validate_result(result, pristine)
    binding.require(result["selector"] == selector
                    and result["build_receipt_sha256"] == binding.digest(binding.read(work / "build.json", deadline=deadline))
                    and result["plan_sha256"] == binding.digest(binding.read(work / "plan" / "plan.json", deadline=deadline)),
                    "coverage-replay-binding")
    binding._remaining(deadline)
    return raw


def verify_report(raw, selector):
    binding.require(selector == "None", "coverage-selector")
    report = ET.fromstring(raw)
    packages = report.findall("./packages/package")
    package_names = [package.get("name", "") for package in packages]
    expected_modules = set(worker_hits.WORKER_REPLAY_MODULES[selector])
    if len(package_names) != len(expected_modules) or set(package_names) != expected_modules:
        raise ValueError("The native report must contain the exact replay module package inventory.")
    positive_classes = set()
    for package in packages:
        for node in package.findall("./classes/class"):
            name = node.get("name", "")
            if package.get("name") == QUALIFICATION_NAMESPACE:
                allowed = name == QUALIFICATION_EXECUTION_CLASS or name.startswith(
                    QUALIFICATION_EXECUTION_CLASS + "/<")
            else:
                allowed = name.startswith((MODULE + ".", WORKER_NAMESPACE + "."))
            if not allowed:
                raise ValueError("The native report contains a class outside its exact replay module.")
            if any(int(line.get("hits", "0")) > 0 for line in node.findall("./lines/line")):
                positive_classes.add(name)
    hit_types = {name.partition("/")[0] for name in positive_classes}
    roles = ((MODULE, ROOT_TYPES), (WORKER_NAMESPACE, WORKER_TYPES))
    for namespace, types in roles:
        names = tuple(namespace + "." + name for name in types)
        if hit_types.isdisjoint(names):
            raise ValueError("The native report must contain positive hits for each measured replay role.")
    root_names = tuple(f"{MODULE}.{name}" for name in ROOT_TYPES_REQUIRED_IN_NONE_REPORT)
    for name in (*root_names, f"{WORKER_NAMESPACE}.{WORKER_CONTROL}"):
        if name not in hit_types:
            raise ValueError(f"The native report must contain positive hits for {name}.")
    if not any(QUALIFICATION_AUTHENTICATED_STATE_MACHINE.fullmatch(name) for name in positive_classes):
        raise ValueError("The native report must contain positive post-authentication worker execution hits.")


def replay(role):
    """Bind the actually instrumented tool image before dispatching the original procedure."""
    inputs, evidence, work = paths()
    if role == "worker":
        work = work / "worker"
    source = os.environ["C1_SOURCE"]
    selector = os.environ["C1_SELECTOR"]
    binding.require(selector == "None" and role in ("supervisor", "worker"), "coverage-selector")
    deadline = time.monotonic() + 90
    tool = inputs / "tool"
    build = binding.decode(binding.read(evidence / "build.json", deadline=deadline))
    original = build["tool"]
    instrumented = binding.inventory(tool, ENTRY, deadline=deadline)
    if (instrumented["directories"] != original["directories"]
            or instrumented["files"].keys() != original["files"].keys()):
        raise ValueError("Coverage instrumentation changed the published tool inventory.")
    changed = {name for name, file in instrumented["files"].items() if file != original["files"][name]}
    modules = worker_hits.WORKER_REPLAY_MODULES[selector] if role == "worker" else (MODULE,)
    required = {module + ".dll" for module in modules}
    allowed = required | {dll.removesuffix(".dll") + ".pdb" for dll in required}
    if not required <= changed or not changed <= allowed:
        raise ValueError("Coverage instrumentation changed an unexpected published file.")
    build["tool"] = instrumented
    save(work / "build.json", build)
    subprocess.run(["/usr/bin/python3", "-B", DRIVER, "prepare",
                    "--source-capture", str(evidence / "source.json"), "--source", source,
                    "--selector", selector, "--tool", str(tool), "--runtime", str(inputs / "runtime"),
                    "--build-receipt", str(work / "build.json"), "--output", str(work / "plan")],
                   check=True, timeout=150, stdin=subprocess.DEVNULL)
    suffix = os.environ["GITHUB_RUN_ID"] + "-" + os.environ["GITHUB_RUN_ATTEMPT"]
    workflow = "github-actions-" + suffix
    plan = str(work / "plan" / "plan.json")
    native = str(work / "native")
    # Reserve the original native timeout, hit transfer and Coverlet's report
    # write and image restoration. Never shorten the native run.
    remaining = float(os.environ[MEASURE_END]) - time.monotonic()
    reserve = WORKER_RESERVE_SECONDS if role == "worker" else SUPERVISOR_RESERVE_SECONDS
    binding.require(remaining > reserve + COVERLET_FINALIZE_SECONDS, "coverage-replay-reserve")
    # The timeout must be able to signal the privileged driver, even if sudo uses a separate session.
    hard_stop = WORKER_OBSERVER_SECONDS if role == "worker" else NATIVE_HARD_STOP_SECONDS
    command = [*ROOT_COMMAND, "/usr/bin/timeout", "--signal=KILL", str(hard_stop), "/usr/bin/python3", "-B"]
    if role == "worker":
        replay_worker(command, work, tool, plan, native, workflow, selector)
        return
    subprocess.run([*command, DRIVER, "run", "--plan", plan, "--output", native,
                    "--workflow-identity", workflow],
                   check=True, timeout=SUPERVISOR_PROCESS_SECONDS, stdin=subprocess.DEVNULL)
    # The input tree stays runner-owned. Transfer only the single joined root
    # process's bounded hit file before the unprivileged Coverlet reads it.
    hits = work / "hits"
    matches = [path.name for path in hits.iterdir() if SUPERVISOR_HIT_NAME.fullmatch(path.name)]
    if len(matches) != 1:
        raise ValueError("The native replay must produce one supervisor hit file.")
    with (work / "result.json").open("xb") as result:
        subprocess.run([*SUDO, SCRIPT, "return-hits",
                        str(hits), matches[0], str(os.getuid()), str(os.getgid())],
                       check=True, timeout=SUPERVISOR_TRANSFER_SECONDS, stdin=subprocess.DEVNULL, stdout=result)


def replay_worker(root_command, work, tool, plan, native, workflow, selector):
    modules = worker_hits.WORKER_REPLAY_MODULES[selector]
    leaves = {}
    for module in modules:
        image = binding.read(tool / (module + ".dll"), maximum=MAX_REPORT, deadline=time.monotonic() + 5)
        leaves[module] = worker_hits.hit_leaf(image, module=module)
    receipt = work / "worker-hit-transfer.json"
    with receipt.open("xb") as transfer:
        subprocess.run([*root_command, WORKER_OBSERVER, selector, plan, native, workflow, *leaves.values()],
                       check=True, timeout=WORKER_PROCESS_SECONDS, stdin=subprocess.DEVNULL, stdout=transfer)
    payload = binding.decode(binding.read(receipt, deadline=time.monotonic() + 5))
    binding.exact(payload, ("result", "hits", "hitsSha256"), "coverage-worker-transfer")
    binding.exact(payload["hits"], modules, "coverage-worker-hit-modules")
    binding.exact(payload["hitsSha256"], modules, "coverage-worker-hit-digests")
    raw_by_module = {}
    for module in modules:
        raw = base64.b64decode(payload["hits"][module], validate=True)
        worker_hits.validate_hits(raw)
        binding.require(binding.digest(raw) == payload["hitsSha256"][module],
                        "coverage-worker-hit-digest")
        raw_by_module[module] = raw
    # Keep each inode pinned until publication. A collision on a later nonce
    # must not leave the earlier tracker behind or remove the colliding file.
    with ExitStack() as handles, ExitStack() as rollback:
        for module in modules:
            path = Path("/tmp") / leaves[module]
            hit = handles.enter_context(path.open("xb"))
            rollback.callback(remove_owned_tracker, path, hit)
            hit.write(raw_by_module[module])
            hit.flush()
        save(work / "result.json", payload["result"])
        rollback.pop_all()


def remove_owned_tracker(path, hit):
    """Remove only a tracker still naming this transfer's open file."""
    try:
        if os.path.samestat(path.lstat(), os.fstat(hit.fileno())):
            path.unlink()
    except FileNotFoundError:
        # An absent tracker requires no rollback.
        pass


def return_hits(directory, leaf, uid, gid):
    """Return one genuine process-exit hit file through opened, non-followed descriptors."""
    if (os.geteuid() != 0 or not SUPERVISOR_HIT_NAME.fullmatch(leaf)
            or not (0 < uid < 2**31 and 0 < gid < 2**31)):
        raise ValueError("Unsupported native hit transfer.")
    root = binding.absolute(directory)
    if root.resolve(strict=True) != root or root.name != "hits" or root.parent.name != "coverage-replay":
        raise ValueError("Noncanonical native hit directory.")
    native = root.parent / "native"
    facts = native.lstat()
    if not stat.S_ISDIR(facts.st_mode) or facts.st_uid != 0 or stat.S_IMODE(facts.st_mode) != 0o700:
        raise ValueError("Unsafe native replay directory.")
    deadline = time.monotonic() + 5
    result = binding.read(native / "result.json", deadline=deadline)
    release_root_hit(root, leaf, uid, gid)
    fixture = binding.read(native / "retained" / "fixture-result.json", 4096, deadline=deadline)
    retain_completed_fixture(binding.digest(fixture))
    sys.stdout.buffer.write(result)


def release_root_hit(root, leaf, uid, gid):
    """Return the joined root tracker to Coverlet after the original supervisor exits."""
    anchor = os.open(root, os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC)
    try:
        parent = os.fstat(anchor)
        if parent.st_uid != uid or parent.st_gid != gid or stat.S_IMODE(parent.st_mode) != 0o700:
            raise ValueError("Unsafe native hit directory.")
        try:
            fd = os.open(leaf, os.O_RDONLY | os.O_NOFOLLOW | os.O_CLOEXEC | os.O_NONBLOCK, dir_fd=anchor)
        except FileNotFoundError:
            raise
        try:
            info = os.fstat(fd)
            if (not stat.S_ISREG(info.st_mode) or info.st_uid != 0 or info.st_nlink != 1
                    or not 4 < info.st_size <= worker_hits.MAX_HITS):
                raise ValueError("Unsafe native hit file.")
            os.fchown(fd, uid, gid)
            os.fchmod(fd, 0o600)
            return
        finally:
            os.close(fd)
    finally:
        os.close(anchor)


def retain_completed_fixture(expected_hash):
    """Preserve one verified, completed fixture outside the next run's reserved path."""
    parent = FIXTURE_PARENT
    if os.geteuid() != 0 or not binding.HEX64.fullmatch(expected_hash):
        raise ValueError("Unsupported native fixture retention.")
    if parent.resolve(strict=True) != parent:
        raise ValueError("Noncanonical native fixture path.")
    require_root_directory(parent, private=True)
    require_root_directory(parent.parent, private=False)
    entries = list(parent.iterdir())
    if len(entries) != 1 or not re.fullmatch(r"[0-9a-f]{32}", entries[0].name):
        raise ValueError("Expected one completed native fixture generation.")
    fixture = entries[0]
    require_root_directory(fixture, private=True)
    leaf = fixture / "fixture-result.json"
    info = leaf.lstat()
    if info.st_uid != 0 or info.st_gid != 0 or stat.S_IMODE(info.st_mode) != 0o600:
        raise ValueError("Unsafe completed native fixture result.")
    raw = binding.read(leaf, 4096, deadline=time.monotonic() + 5)
    outcome = binding.decode(raw)
    if (binding.digest(raw) != expected_hash or outcome["generation"] != fixture.name
            or not worker_hits.fixture_joined(outcome, "None")):
        raise ValueError("The native fixture does not match the completed replay.")
    destination = parent.with_name("appsurface-evidence-coverage-retained-" + fixture.name)
    if os.path.lexists(destination):
        raise ValueError("The completed native fixture destination already exists.")
    parent.rename(destination)


def require_root_directory(path, *, private):
    info = path.lstat()
    if (not stat.S_ISDIR(info.st_mode) or info.st_uid != 0 or info.st_gid != 0
            or info.st_mode & 0o022 or (private and stat.S_IMODE(info.st_mode) != 0o700)):
        raise ValueError("Unsafe native fixture directory.")


def main():
    os.umask(0o077)
    command, *args = sys.argv[1:]
    if command == "capture" and not args:
        capture()
    elif command == "branch-diagnostics" and not args:
        preserve_branch_diagnostics()
    elif command == "replay" and args in (["supervisor"], ["worker"]):
        replay(args[0])
    elif command == "return-hits" and len(args) == 4:
        return_hits(args[0], args[1], int(args[2]), int(args[3]))
    elif command == "retain-completed-fixture" and len(args) == 1:
        retain_completed_fixture(args[0])
    else:
        raise ValueError("Unsupported Observation coverage command.")


if __name__ == "__main__":
    main()
