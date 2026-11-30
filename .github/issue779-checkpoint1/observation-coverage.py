"""Measure supervisor and worker coverage in separate replays of the successful None selector.

The qualification run and its receipts stay pristine. Each replay instruments
a fixed set of types. Reports supply coverage data and grant no Observation,
package, or release authority.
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
# Keep the entrypoint and early Linux platform guard outside this replay's probes.
# The unprivileged N02 process must never initialize the root-only hit writer.
ROOT_TYPES = (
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
)
# These types are reached by worker execution after ConnectAsync, so neither
# the unauthenticated N03 probe nor the root host initializes this tracker.
WORKER_NAMESPACE = "ForgeTrust.AppSurface.Evidence.Contracts"
WORKER_TYPES = ("EvidenceAdmissionResult", "EvidenceLinuxArtifactRoot", "EvidenceWorkerExecution")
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
    """Verify both native replays and publish one source-bound Cobertura report."""
    inputs, evidence, work = paths()
    source = os.environ["C1_SOURCE"]
    if os.environ["C1_SELECTOR"] != "None":
        raise ValueError("The coverage replay requires the successful None selector.")
    deadline = time.monotonic() + 90
    pristine = binding.read(evidence / "source.json", deadline=deadline)
    build_raw = binding.read(evidence / "build.json", deadline=deadline)
    build = binding.decode(build_raw)
    binding.verify_build(build, pristine, source, "None", deadline=deadline)
    original_result = binding.decode(binding.read(evidence / "native" / "result.json", deadline=deadline))
    binding.validate_result(original_result, pristine)
    binding.require(original_result["selector"] == "None"
                    and original_result["build_receipt_sha256"] == binding.digest(build_raw),
                    "coverage-original-binding")
    fixture = evidence / "native" / "retained" / "fixture-result.json"
    fixture_hash = binding.digest(binding.read(fixture, 4096, deadline=deadline))
    subprocess.run([*SUDO, SCRIPT, "retain-completed-fixture", fixture_hash],
                   check=True, timeout=10, stdin=subprocess.DEVNULL)

    work.mkdir(mode=0o700)
    hits = work / "hits"
    hits.mkdir(mode=0o700)
    supervisor = work / "supervisor.json"
    measure(inputs, "supervisor", "json", supervisor, hits, MODULE, ROOT_TYPES)
    verify_replay(work, pristine)
    binding.verify_build(build, pristine, source, "None", deadline=time.monotonic() + 90)
    worker = work / "worker"
    worker.mkdir(mode=0o700)
    report = worker / "coverage.cobertura.xml"
    measure(inputs, "worker", "cobertura", report, Path("/tmp"), WORKER_NAMESPACE, WORKER_TYPES,
            "--single-hit", "--merge-with", str(supervisor))
    verify_replay(worker, pristine)
    deadline = time.monotonic() + 90
    binding.verify_build(build, pristine, source, "None", deadline=deadline)
    raw = binding.read(report, maximum=MAX_REPORT, deadline=deadline)
    verify_report(raw)
    identity = binding.decode(pristine)
    output = Path(os.environ["RUNNER_TEMP"]) / "observation-coverage"
    output.mkdir(mode=0o700)
    with (output / report.name).open("xb") as stream:
        stream.write(raw)
    save(output / "receipt.json", {
        "schemaVersion": 1,
        "commit": source,
        "tree": identity["tree"],
        "sdk": build["sdk_version"],
        "repository": os.environ["GITHUB_REPOSITORY"],
        "runId": os.environ["GITHUB_RUN_ID"],
        "runAttempt": os.environ["GITHUB_RUN_ATTEMPT"],
        "reportSha256": hashlib.sha256(raw).hexdigest(),
    })


def measure(inputs, role, format_name, report, temp, namespace, types, *options):
    command = [str(inputs / "coverage-tool" / "coverlet"), str(inputs / "tool" / ENTRY),
               "--target", "/usr/bin/python3", "--targetargs", f"-B {SCRIPT} replay {role}",
               "--format", format_name, "--output", str(report),
               "--exclude-by-file", "**/obj/**/LibraryImports.g.cs", *options]
    for name in types:
        command.extend(("--include", f"[{MODULE}]{namespace}.{name}*"))
    subprocess.run(command, check=True, timeout=1200, env={**os.environ, "TMPDIR": str(temp)},
                   stdin=subprocess.DEVNULL)


def verify_replay(work, pristine):
    deadline = time.monotonic() + 90
    result = binding.decode(binding.read(work / "result.json", deadline=deadline))
    binding.validate_result(result, pristine)
    binding.require(result["selector"] == "None"
                    and result["build_receipt_sha256"] == binding.digest(binding.read(work / "build.json", deadline=deadline))
                    and result["plan_sha256"] == binding.digest(binding.read(work / "plan" / "plan.json", deadline=deadline)),
                    "coverage-replay-binding")


def verify_report(raw):
    classes = ET.fromstring(raw).findall("./packages/package/classes/class")
    for namespace, types in ((MODULE, ROOT_TYPES), (WORKER_NAMESPACE, WORKER_TYPES)):
        names = tuple(namespace + "." + name for name in types)
        if not any(node.get("name", "").startswith(names)
                   and any(int(line.get("hits", "0")) > 0 for line in node.findall("./lines/line"))
                   for node in classes):
            raise ValueError("The native report must contain positive hits for both replay roles.")


def replay(role):
    """Bind the actually instrumented tool image before dispatching the original procedure."""
    inputs, evidence, work = paths()
    if role == "worker":
        work = work / "worker"
    source = os.environ["C1_SOURCE"]
    deadline = time.monotonic() + 90
    tool = inputs / "tool"
    build = binding.decode(binding.read(evidence / "build.json", deadline=deadline))
    original = build["tool"]
    instrumented = binding.inventory(tool, ENTRY, deadline=deadline)
    if (instrumented["directories"] != original["directories"]
            or instrumented["files"].keys() != original["files"].keys()):
        raise ValueError("Coverage instrumentation changed the published tool inventory.")
    changed = {name for name, file in instrumented["files"].items() if file != original["files"][name]}
    if MODULE + ".dll" not in changed or not changed <= {MODULE + ".dll", MODULE + ".pdb"}:
        raise ValueError("Coverage instrumentation changed an unexpected published file.")
    build["tool"] = instrumented
    save(work / "build.json", build)
    subprocess.run(["/usr/bin/python3", "-B", DRIVER, "prepare",
                    "--source-capture", str(evidence / "source.json"), "--source", source,
                    "--selector", "None", "--tool", str(tool), "--runtime", str(inputs / "runtime"),
                    "--build-receipt", str(work / "build.json"), "--output", str(work / "plan")],
                   check=True, timeout=150, stdin=subprocess.DEVNULL)
    suffix = os.environ["GITHUB_RUN_ID"] + "-" + os.environ["GITHUB_RUN_ATTEMPT"]
    workflow = "github-actions-" + suffix
    plan = str(work / "plan" / "plan.json")
    native = str(work / "native")
    if role == "worker":
        replay_worker(["timeout", "--signal=KILL", "915", *SUDO],
                      work, tool, plan, native, workflow)
        return
    subprocess.run(["timeout", "--signal=KILL", "900", *SUDO,
                    DRIVER, "run", "--plan", plan, "--output", native,
                    "--workflow-identity", workflow],
                   check=True, timeout=905, stdin=subprocess.DEVNULL)
    # The input tree stays runner-owned. Transfer only the single joined root
    # process's bounded hit file before the unprivileged Coverlet reads it.
    hits = work / "hits"
    matches = [path.name for path in hits.iterdir()
               if worker_hits.HIT_NAME.fullmatch(path.name)]
    if len(matches) != 1:
        raise ValueError("The native replay must produce one supervisor hit file.")
    with (work / "result.json").open("xb") as result:
        subprocess.run([*SUDO, SCRIPT, "return-hits",
                        str(hits), matches[0], str(os.getuid()), str(os.getgid())],
                       check=True, timeout=10, stdin=subprocess.DEVNULL, stdout=result)


def replay_worker(root_command, work, tool, plan, native, workflow):
    image = binding.read(tool / (MODULE + ".dll"), maximum=MAX_REPORT, deadline=time.monotonic() + 5)
    leaf = worker_hits.hit_leaf(image)
    receipt = work / "worker-hit-transfer.json"
    with receipt.open("xb") as transfer:
        subprocess.run([*root_command, WORKER_OBSERVER, leaf, plan, native, workflow],
                       check=True, timeout=920, stdin=subprocess.DEVNULL, stdout=transfer)
    payload = binding.decode(binding.read(receipt, deadline=time.monotonic() + 5))
    binding.exact(payload, ("result", "hits", "hitsSha256"), "coverage-worker-transfer")
    raw = base64.b64decode(payload["hits"], validate=True)
    worker_hits.validate_hits(raw)
    binding.require(binding.digest(raw) == payload["hitsSha256"], "coverage-worker-hit-digest")
    save(work / "result.json", payload["result"])
    # Input to the same Coverlet invocation that generated the nonce. This
    # exclusive create rejects any stray file written outside the worker.
    with (Path("/tmp") / leaf).open("xb") as hit:
        hit.write(raw)


def return_hits(directory, leaf, uid, gid):
    """Return one genuine process-exit hit file through opened, non-followed descriptors."""
    if (os.geteuid() != 0 or not worker_hits.HIT_NAME.fullmatch(leaf)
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
    fixture = binding.read(native / "retained" / "fixture-result.json", 4096, deadline=deadline)
    anchor = os.open(root, os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC)
    try:
        parent = os.fstat(anchor)
        if parent.st_uid != uid or parent.st_gid != gid or stat.S_IMODE(parent.st_mode) != 0o700:
            raise ValueError("Unsafe native hit directory.")
        fd = os.open(leaf, os.O_RDONLY | os.O_NOFOLLOW | os.O_CLOEXEC | os.O_NONBLOCK, dir_fd=anchor)
        try:
            info = os.fstat(fd)
            if (not stat.S_ISREG(info.st_mode) or info.st_uid != 0 or info.st_nlink != 1
                    or not 4 < info.st_size <= worker_hits.MAX_HITS):
                raise ValueError("Unsafe native hit file.")
            os.fchown(fd, uid, gid)
            os.fchmod(fd, 0o600)
        finally:
            os.close(fd)
    finally:
        os.close(anchor)
    retain_completed_fixture(binding.digest(fixture))
    sys.stdout.buffer.write(result)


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
            or outcome["schema"] != "issue779-native-n01-n02-n03-fixture-v1"
            or outcome["n01_exit"] != 0 or outcome["owned_process_groups_joined"] is not True):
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
