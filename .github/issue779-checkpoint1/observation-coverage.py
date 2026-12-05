"""Measure the fixed Observation selectors without changing pristine qualification.

None repeats both roles after pristine qualification. The negative selectors
repeat supervisor execution on separate fresh runners. N09 also measures the
original worker's cancellation and joined failure. Reports supply coverage data
and grant no Observation, package, or release authority.
"""

import base64
import hashlib
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import time
import xml.etree.ElementTree as ET

import binding
import observation_worker_hits as worker_hits


SCRIPT = ".github/issue779-checkpoint1/observation-coverage.py"
DRIVER = ".github/issue779-checkpoint1/run-native.py"
WORKER_OBSERVER = ".github/issue779-checkpoint1/observation_worker_hits.py"
MODULE = worker_hits.MODULE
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
# These types are reached only by the root owner, including the private
# qualification paths. Keep the shared entrypoint outside the root probes.
SELECTOR_ROOT_TYPES = ROOT_TYPES + (
    "EvidenceAcceptedBlockedWorkControlRequest", "LinuxN04CheckpointOwner", "LinuxN07CheckpointOwner",
    "LinuxN10PendingStartCheckpoint", "LinuxN12LeaderExitObservation",
    "LinuxOriginalCancellationSignal",
)
# All supervisor replays measure these guarded types. The completed None
# report must show a positive hit for each one.
ROOT_TYPES_REQUIRED_IN_NONE_REPORT = (
    "LinuxEmptyObservationExecution", "LinuxControlConnection", "LinuxProtectedDeployment",
    "LinuxProtectedNode", "LinuxRunAccountNss",
)
OWNER_DEATH_SELECTORS = ("N13", "N14", "N15")
# These probes are reached only after successful worker authentication.
# The N09 supervisor reads EvidenceOriginalCancellationCheckpoint.Frame and Case.
# Its worker replay measures the execution body and leaves that shared type uninstrumented.
WORKER_NAMESPACE = "ForgeTrust.AppSurface.Evidence.Contracts"
WORKER_TYPES = ("EvidenceAdmissionResult", "EvidenceLinuxArtifactRoot", "EvidenceWorkerExecution")
N12_WORKER_TYPE = "LinuxN12WorkerLaunch"
N12_WORKER_LAUNCH_STATE_MACHINE = re.compile(
    re.escape(f"{MODULE}.{N12_WORKER_TYPE}") + r"/<StartCoreAsync>d__[0-9]+"
)
QUALIFICATION_NAMESPACE = worker_hits.QUALIFICATION_MODULE
QUALIFICATION_EXECUTION_CLASS = QUALIFICATION_NAMESPACE + ".EvidenceObservationWorkerExecution"
QUALIFICATION_WORKER_INCLUDE = f"[{QUALIFICATION_NAMESPACE}]{QUALIFICATION_EXECUTION_CLASS}*"
QUALIFICATION_AUTHENTICATED_STATE_MACHINE = re.compile(
    re.escape(QUALIFICATION_EXECUTION_CLASS) + r"/<RunAuthenticatedAsync>d__[0-9]+"
)
MAX_REPORT = 16 * 1024 * 1024
ROOT_ENV = ("PATH=/usr/bin:/bin", "HOME=/nonexistent", "LANG=C.UTF-8",
            "DOTNET_CLI_TELEMETRY_OPTOUT=1", "DOTNET_CLI_HOME=/tmp", "XDG_RUNTIME_DIR=/tmp")
SUDO = ("sudo", "--non-interactive", "/usr/bin/env", "-i", *ROOT_ENV, "/usr/bin/python3", "-B")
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
    inputs, evidence, work = paths()
    source = os.environ["C1_SOURCE"]
    selector = os.environ["C1_SELECTOR"]
    binding.require(selector in binding.SELECTORS, "coverage-selector")
    deadline = time.monotonic() + 90
    pristine = binding.read(evidence / "source.json", deadline=deadline)
    build_raw = binding.read(evidence / "build.json", deadline=deadline)
    build = binding.decode(build_raw)
    binding.verify_build(build, pristine, source, selector, deadline=deadline)
    if selector == "None":
        retain_pristine_fixture(evidence, pristine, build_raw, deadline)

    work.mkdir(mode=0o700)
    hits = work / "hits"
    hits.mkdir(mode=0o700)
    measures_worker = selector in worker_hits.WORKER_REPLAY_MODULES
    report_format = "json" if measures_worker else "cobertura"
    report = work / ("supervisor.json" if measures_worker else "coverage.cobertura.xml")
    root_types = ROOT_TYPES if selector == "None" else SELECTOR_ROOT_TYPES
    measure(inputs, "supervisor", report_format, report, hits, MODULE, root_types + ROOT_TYPES_REQUIRED_IN_NONE_REPORT)
    replay_raw = verify_replay(work, pristine, selector)
    flushed = True
    if selector != "None":
        # An intentional owner death may prevent Coverlet from flushing.
        flushed = binding.read(work / "supervisor-flush", 2, deadline=time.monotonic() + 5)
        binding.require(flushed == b"1" or (flushed == b"0" and selector in OWNER_DEATH_SELECTORS),
                        "coverage-supervisor-flush")
        flushed = flushed == b"1"

    if measures_worker:
        binding.verify_build(build, pristine, source, selector, deadline=time.monotonic() + 90)
        report = measure_worker_replay(inputs, report, selector)
        replay_raw = verify_replay(report.parent, pristine, selector)

    deadline = time.monotonic() + 90
    binding.verify_build(build, pristine, source, selector, deadline=deadline)
    raw = binding.read(report, maximum=MAX_REPORT, deadline=deadline) if flushed else None
    if raw is not None:
        verify_report(raw, selector)
    identity = binding.decode(pristine)
    output = Path(os.environ["RUNNER_TEMP"]) / "observation-coverage"
    output.mkdir(mode=0o700)
    with (output / "result.json").open("xb") as stream:
        stream.write(replay_raw)
    if raw is not None:
        with (output / report.name).open("xb") as stream:
            stream.write(raw)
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
        "reportSha256": hashlib.sha256(raw).hexdigest() if raw is not None else None,
    })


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


def measure_worker_replay(inputs, supervisor_report, selector):
    """Merge one joined worker's closed instrumentation scope with its supervisor replay."""
    worker = supervisor_report.parent / "worker"
    worker.mkdir(mode=0o700)
    report = worker / "coverage.cobertura.xml"
    options = ("--single-hit", "--merge-with", str(supervisor_report))
    if QUALIFICATION_NAMESPACE in worker_hits.WORKER_REPLAY_MODULES[selector]:
        measure(inputs, "worker", "cobertura", report, Path("/tmp"), WORKER_NAMESPACE,
                (*WORKER_TYPES, WORKER_CONTROL), "--include-test-assembly", *options,
                additional_includes=(QUALIFICATION_WORKER_INCLUDE,),
                additional_excluded_files=WORKER_REPLAY_EXCLUDED_FILES)
    else:
        measure(inputs, "worker", "cobertura", report, Path("/tmp"), MODULE, (N12_WORKER_TYPE,), *options)
    return report


def measure(inputs, role, format_name, report, temp, namespace, types, *options,
            additional_includes=(), additional_excluded_files=()):
    formats, destination = ["--format", format_name], str(report)
    if format_name == "cobertura":
        # A directory lets Coverlet name both reports from the same measurement.
        formats += ["--format", "json"]
        destination = str(report.parent) + "/"
    command = [str(inputs / "coverage-tool" / "coverlet"), str(inputs / "tool" / ENTRY),
               "--target", "/usr/bin/python3", "--targetargs", f"-B {SCRIPT} replay {role}",
               *formats, "--output", destination, *options]
    for pattern in (*REPLAY_EXCLUDED_FILES, *additional_excluded_files):
        command.extend(("--exclude-by-file", pattern))
    for name in types:
        command.extend(("--include", f"[{MODULE}]{namespace}.{name}*"))
    for pattern in additional_includes:
        command.extend(("--include", pattern))
    subprocess.run(command, check=True, timeout=1200, env={**os.environ, "TMPDIR": str(temp)},
                   stdin=subprocess.DEVNULL)


def preserve_branch_diagnostics():
    """Retain raw branch identities alongside a completed replay for offline comparison."""
    _, evidence, work = paths()
    deadline = time.monotonic() + 10
    runner_temp = Path(os.environ["RUNNER_TEMP"])
    receipt_raw = binding.read(runner_temp / "observation-coverage" / "receipt.json", 4096, deadline=deadline)
    receipt = binding.decode(receipt_raw)
    if receipt["reportSha256"] is None:
        return

    if receipt["selector"] in worker_hits.WORKER_REPLAY_MODULES:
        reports = {"supervisor.json": work / "supervisor.json", "combined.json": work / "worker" / "coverage.json"}
    else:
        reports = {"supervisor.json": work / "coverage.json"}
    raw_reports = {name: binding.read(path, MAX_REPORT, deadline=deadline) for name, path in reports.items()}
    build_raw = binding.read(evidence / "build.json", deadline=deadline)
    output = runner_temp / "observation-branch-diagnostics"
    output.mkdir(mode=0o700)
    # Instrumented selector jobs publish a different build receipt from the pristine qualification jobs.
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


def verify_replay(work, pristine, selector):
    deadline = time.monotonic() + 90
    raw = binding.read(work / "result.json", deadline=deadline)
    result = binding.decode(raw)
    binding.validate_result(result, pristine)
    binding.require(result["selector"] == selector
                    and result["build_receipt_sha256"] == binding.digest(binding.read(work / "build.json", deadline=deadline))
                    and result["plan_sha256"] == binding.digest(binding.read(work / "plan" / "plan.json", deadline=deadline)),
                    "coverage-replay-binding")
    return raw


def verify_report(raw, selector):
    report = ET.fromstring(raw)
    packages = report.findall("./packages/package")
    package_names = [package.get("name", "") for package in packages]
    expected_modules = set(worker_hits.WORKER_REPLAY_MODULES.get(selector, (MODULE,)))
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
    roles = ((MODULE, SELECTOR_ROOT_TYPES),)
    if selector == "None":
        roles = ((MODULE, ROOT_TYPES), (WORKER_NAMESPACE, WORKER_TYPES))
    for namespace, types in roles:
        names = tuple(namespace + "." + name for name in types)
        if not any(name.startswith(names) for name in hit_types):
            raise ValueError("The native report must contain positive hits for each measured replay role.")
    if selector == "None":
        root_names = tuple(f"{MODULE}.{name}" for name in ROOT_TYPES_REQUIRED_IN_NONE_REPORT)
        for name in (*root_names, f"{WORKER_NAMESPACE}.{WORKER_CONTROL}"):
            if name not in hit_types:
                raise ValueError(f"The native report must contain positive hits for {name}.")
    if QUALIFICATION_NAMESPACE in expected_modules:
        if not any(QUALIFICATION_AUTHENTICATED_STATE_MACHINE.fullmatch(name) for name in positive_classes):
            raise ValueError("The native report must contain positive post-authentication worker execution hits.")
    if selector == "N12" and not any(N12_WORKER_LAUNCH_STATE_MACHINE.fullmatch(name) for name in positive_classes):
        raise ValueError("The N12 native report must contain positive joined worker launch hits.")


def replay(role):
    """Bind the actually instrumented tool image before dispatching the original procedure."""
    inputs, evidence, work = paths()
    if role == "worker":
        work = work / "worker"
    source = os.environ["C1_SOURCE"]
    selector = os.environ["C1_SELECTOR"]
    binding.require(selector in binding.SELECTORS
                    and (role != "worker" or selector in worker_hits.WORKER_REPLAY_MODULES),
                    "coverage-selector")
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
    if role == "worker":
        replay_worker(["timeout", "--signal=KILL", "915", *SUDO],
                      work, tool, plan, native, workflow, selector)
        return
    subprocess.run(["timeout", "--signal=KILL", "900", *SUDO,
                    DRIVER, "run", "--plan", plan, "--output", native,
                    "--workflow-identity", workflow],
                   check=True, timeout=905, stdin=subprocess.DEVNULL)
    # The input tree stays runner-owned. Transfer only the single joined root
    # process's bounded hit file before the unprivileged Coverlet reads it.
    hits = work / "hits"
    if selector != "None":
        return_selector_hits(work, tool, hits, selector, workflow)
        return
    matches = [path.name for path in hits.iterdir()
               if worker_hits.HIT_NAME.fullmatch(path.name)]
    if len(matches) != 1:
        raise ValueError("The native replay must produce one supervisor hit file.")
    with (work / "result.json").open("xb") as result:
        subprocess.run([*SUDO, SCRIPT, "return-hits",
                        str(hits), matches[0], str(os.getuid()), str(os.getgid())],
                       check=True, timeout=10, stdin=subprocess.DEVNULL, stdout=result)


def return_selector_hits(work, tool, hits, selector, workflow):
    """Take only the exact tracker named by this instrumented supervisor image."""
    image = binding.read(tool / (MODULE + ".dll"), maximum=MAX_REPORT, deadline=time.monotonic() + 5)
    leaf = worker_hits.hit_leaf(image, hits)
    with (work / "supervisor-transfer.json").open("xb") as transfer:
        subprocess.run([*SUDO, SCRIPT, "return-hits", str(hits), leaf, str(os.getuid()), str(os.getgid()),
                        selector, workflow], check=True, timeout=10, stdin=subprocess.DEVNULL, stdout=transfer)
    payload = binding.decode(binding.read(work / "supervisor-transfer.json", deadline=time.monotonic() + 5))
    binding.exact(payload, ("result", "flushed"), "coverage-supervisor-transfer")
    binding.require(type(payload["flushed"]) is bool, "coverage-supervisor-flush")
    save(work / "result.json", payload["result"])
    with (work / "supervisor-flush").open("xb") as state:
        state.write(b"1" if payload["flushed"] else b"0")


def replay_worker(root_command, work, tool, plan, native, workflow, selector):
    modules = worker_hits.WORKER_REPLAY_MODULES[selector]
    leaves = {}
    for module in modules:
        image = binding.read(tool / (module + ".dll"), maximum=MAX_REPORT, deadline=time.monotonic() + 5)
        leaves[module] = worker_hits.hit_leaf(image, module=module)
    receipt = work / "worker-hit-transfer.json"
    with receipt.open("xb") as transfer:
        subprocess.run([*root_command, WORKER_OBSERVER, selector, plan, native, workflow, *leaves.values()],
                       check=True, timeout=920, stdin=subprocess.DEVNULL, stdout=transfer)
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
    for module in modules:
        # Input to the same Coverlet invocation that generated the nonce. This
        # exclusive create rejects any stray file written outside the worker.
        with (Path("/tmp") / leaves[module]).open("xb") as hit:
            hit.write(raw_by_module[module])
    save(work / "result.json", payload["result"])


def return_hits(directory, leaf, uid, gid, selector="None", workflow=None):
    """Return one genuine process-exit hit file through opened, non-followed descriptors."""
    if (os.geteuid() != 0 or not worker_hits.HIT_NAME.fullmatch(leaf)
            or selector not in binding.SELECTORS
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
    if selector != "None":
        parsed = binding.decode(result)
        binding.validate_result(parsed, binding.read(native / "source.json", deadline=deadline))
        execution = binding.decode(binding.read(native / "execution.json", 4096, deadline=deadline))
        binding.require(parsed["selector"] == selector
                        and re.fullmatch(r"github-actions-[1-9][0-9]*-[1-9][0-9]*", workflow or "")
                        and execution["workflow_identity"] == workflow, "coverage-replay-workflow")
    flushed = release_root_hit(root, leaf, uid, gid, selector in OWNER_DEATH_SELECTORS)
    if selector in worker_hits.WORKER_REPLAY_MODULES:
        if selector == "N09":
            fixture, _ = worker_hits.read_n09_fixture(native, parsed, workflow, deadline=deadline)
        else:
            fixture = binding.read(native / "retained" / "fixture-result.json", 4096, deadline=deadline)
        retain_completed_fixture(binding.digest(fixture), selector)
    if selector == "None":
        sys.stdout.buffer.write(result)
    else:
        sys.stdout.buffer.write(binding.canonical({"result": parsed, "flushed": flushed}))


def release_root_hit(root, leaf, uid, gid, allow_absent):
    """Return a joined root tracker to Coverlet, allowing absence only after owner death."""
    anchor = os.open(root, os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC)
    try:
        parent = os.fstat(anchor)
        if parent.st_uid != uid or parent.st_gid != gid or stat.S_IMODE(parent.st_mode) != 0o700:
            raise ValueError("Unsafe native hit directory.")
        try:
            fd = os.open(leaf, os.O_RDONLY | os.O_NOFOLLOW | os.O_CLOEXEC | os.O_NONBLOCK, dir_fd=anchor)
        except FileNotFoundError:
            if allow_absent:
                return False
            raise
        try:
            info = os.fstat(fd)
            if (not stat.S_ISREG(info.st_mode) or info.st_uid != 0 or info.st_nlink != 1
                    or not 4 < info.st_size <= worker_hits.MAX_HITS):
                raise ValueError("Unsafe native hit file.")
            os.fchown(fd, uid, gid)
            os.fchmod(fd, 0o600)
            return True
        finally:
            os.close(fd)
    finally:
        os.close(anchor)


def retain_completed_fixture(expected_hash, selector="None"):
    """Preserve one verified, completed fixture outside the next run's reserved path."""
    parent = FIXTURE_PARENT
    if (os.geteuid() != 0 or not binding.HEX64.fullmatch(expected_hash)
            or selector not in worker_hits.FIXTURE_SCHEMAS):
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
            or not worker_hits.fixture_joined(outcome, selector)):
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
    elif command == "return-hits" and (len(args) == 4 or (len(args) == 6 and args[4] != "None")):
        return_hits(args[0], args[1], int(args[2]), int(args[3]), *args[4:])
    elif command == "retain-completed-fixture" and len(args) == 1:
        retain_completed_fixture(args[0])
    else:
        raise ValueError("Unsupported Observation coverage command.")


if __name__ == "__main__":
    main()
