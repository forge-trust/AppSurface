"""Exercise the worker renderers and detached readback without a privileged process."""

import base64
from contextlib import contextmanager
import json
from pathlib import Path
import re
import shlex
import stat
import subprocess
import struct
import tempfile
import time
from types import SimpleNamespace
from unittest.mock import MagicMock, Mock, call, patch

from procedures.slot import bridge

from . import REPOSITORY, ROOT, load_script
from .fixture_test_support import CapturedProcedures, peer_members, retained_archive, write_command_receipts
from .slot_test_support import (OWNERS, SHUTDOWN, SUCCESSFUL_SHUTDOWNS, owner_members, shutdown_members,
                                slot_identity)


MARKER = b"ASEVDOBS:Allocate:Io\n"
FIX = b" Fix: use an explicit mode and supported protected worker. See start-here/evidencehost.md.\n"
CANCELLATIONS = {"N08": ("BeforeAllocation", "None"), "N09": ("BeforeActivation", "Completed")}
LIFECYCLE = ("N07", "N08", "N09")
CHECKPOINTS = ("N04", *LIFECYCLE)
SETUP, JOINED, KERNEL, WORKER, TERMINAL, FAILURE, ERROR = range(7)
OBSERVER_PID = 125
BROKER_MARKER = b"ASEVDOBS:Cleanup:Admission\n"
CANCEL_MARKER = b"ASEVDOBS:Allocate:Cancelled\n"


def broker_stderr(peer_pid):
    return (f"ASEVDOBS-READY:N04\nASEVDOBS-PEER:{peer_pid}\n".encode() + BROKER_MARKER
            + b"ASEVD402: The protected broker identity changed." + FIX)


def worker_stderr(case):
    if case == "N04":
        return broker_stderr(OBSERVER_PID)
    allocation = dict(schema="evidence-allocation-failure-v1", phase="Allocation", operation="CreateSlot",
                      stageOutcome="Failed", terminalCode="StageFailed", errorClass="Io", nativeErrno=17)
    prefix, tail = b"", MARKER
    if case == "N07":
        allocation.update(operation="CheckParentIdentity", nativeErrno=None)
    elif case in CANCELLATIONS:
        phase, operation = CANCELLATIONS[case]
        allocation.update(phase=phase, operation=operation, stageOutcome="Cancelled",
                          terminalCode="CallerCancelled", errorClass="Cancelled", nativeErrno=None)
        prefix = (f'{{"schema":"issue779-cancellation-phase-v1","case":"{case}",'
                  f'"phase":"{phase}","native_authority":false}}\n').encode()
        tail = CANCEL_MARKER + f"ASEVDOBS-CLOSED:{case}\n".encode()
    return prefix + bridge.canonical(allocation) + tail + b"ASEVD409: Fresh output allocation or activation failed." + FIX


def inspection(case, data):
    parent = data["parent"]
    if case in CHECKPOINTS:
        return dict(schema="issue779-slot-lifecycle-inspection-v1", control=case, phase="setup",
                    accounts=list(data["account_ids"]), parent=parent, signal=0,
                    replacement=dict(parent, inode=92) if case == "N07" else None,
                    slot=dict(parent, inode=93) if case == "N09" else None)
    sentinel = b"issue779-owned-slot-sentinel\n"
    setup = dict(phase="setup", sha256=bridge.sha(sentinel), parent=parent,
                 sentinel=dict(parent, mode=0o100600, inode=93, length=len(sentinel), links=1))
    if case == "N06":
        _, _, subject, _, results = data["account_ids"]
        setup["sentinel"].update(uid=0, gid=0)
        setup.update(schema="issue779-n06-symlink-inspection-v1", target_sha256=bridge.sha(sentinel),
                     link=dict(parent, inode=94, uid=0, gid=0, mode=0o120777, length=14, links=1),
                     target=dict(parent, inode=95, uid=subject, gid=results, mode=0o40710))
    else:
        setup.update(schema="issue779-n05-slot-inspection-v1", slot=dict(parent, inode=94))
    return setup


def supervisor_stderr(case, data):
    stderr = data["stderr"]
    worker = dict(schema=f"issue779-{case.lower()}-joined-worker-raw-v1", stdout_bytes=0, stdout_base64="",
                  stderr_bytes=len(stderr), stderr_base64=base64.b64encode(stderr).decode(), native_authority=False)
    setup = inspection(case, data)
    kernel = json.loads(data["kernel_raw"])
    error = dict(schema="evidence-native-observation-failure-v4", phase="ServerRun", error_kind="Admission",
                 diagnostic_code="ASEVD410", account_failure=None, custody_failure=None,
                 control_failure=dict(stage="WorkerTerminalTaskCompleted", operation=None,
                                      error_kind="Unknown", diagnostic_code=None))
    after = dict(setup, phase="post_join")
    if case in CANCELLATIONS:
        after["signal"] = 2
    frames = b"".join(map(bridge.canonical, (setup, after, kernel, worker)))
    marker = BROKER_MARKER if case == "N04" else CANCEL_MARKER if case in CANCELLATIONS else MARKER
    return frames + marker + bridge.canonical(error) + (
        b"ASEVD410: The protected empty Observation execution or final cleanup could not be established." + FIX)


def replace_frame(members, index, raw):
    lines = members["logs/n01.stderr"].splitlines(keepends=True)
    lines[index] = raw
    return {**members, "logs/n01.stderr": b"".join(lines)}


# Exercise the actual jq and shell control flow. These portable observations
# stand in for host tools and cannot establish a protected Linux result.
LIFECYCLE_CONTROLS = r"""
set -euo pipefail
private=$1; log=$private; observed=0; launch_pid=; observer_pid=; n01=$4; defect=$2; fixture_case=$3
worker_live_stdout=$log/observer.stdout; worker_live_stderr=$log/observer.stderr
names=(worker subject results)
fail() { echo "$1" >&2; exit 1; }
absolute() { [[ ! -L $1 ]] || fail symlink; }
remaining() { :; }
absent_accounts() { :; }
# The fixture expects GNU wc's unpadded single count.
wc() { command wc "$@" | tr -d ' '; }
pin_file() {
 local digest
 digest=$(sha256sum "$1")
 [[ ${digest:0:64} == "$2" ]] || fail file-digest
}
try_bounded() {
 [[ $1 == getent ]] || fail operation
 if [[ $defect == reused && $3 == 65014 ]]; then return 0; fi
 return 2
}
bounded() {
 case $1 in
  jq|cmp|sha256sum|cp|chmod) "$@" ;;
  getent)
   case "$2:$3" in
    group:worker|group:65011) echo worker:x:65011: ;;
    group:subject|group:65013) echo subject:x:65013: ;;
    group:results|group:65014) echo results:x:65014: ;;
    passwd:worker|passwd:65010) echo worker:x:65010:65011:worker ;;
    passwd:subject|passwd:65012) echo subject:x:65012:65013:subject ;;
    *) fail lookup ;;
   esac ;;
  dd) cp "$descriptor" "$private/negative-descriptor.json" ;;
  find)
   if [[ ($fixture_case == N13 || $fixture_case == N14) && $3 == "$workspace/output" ]]; then
    printf x
    if [[ $defect == occupied-output ]]; then printf x; fi
   elif [[ $n01 == 0 && $3 == "$workspace/output/evidence" ]]; then
    for _ in "$3"/*; do printf x; done
   elif [[ $defect == occupied-* && $3 == "$workspace/${defect#occupied-}" ]]; then printf x; fi ;;
  stat)
   case $3 in
    %s) echo 512 ;;
    %u:%g:%a:%h) echo 0:0:400:1 ;;
    %u:%a:%h) echo 0:440:1 ;;
    %g) echo 65011 ;;
    %u:%g:%a)
     if [[ $fixture_case == N08 || $fixture_case == N09 ]]; then echo 0:0:700
     elif [[ $4 == "$workspace" ]]; then echo 0:65011:750
     else echo 65010:65011:700; fi ;;
    %u:%g:%f:%h:%i)
     local inode
     case "$5" in
      "$workspace/worker/broker/control.sock") inode=101 ;;
      "$workspace/worker/broker/n04.sock") inode=102 ;;
      *) fail unexpected-socket ;;
     esac
     if [[ $defect == "substituted-${5##*/}" ]]; then inode=97; fi
     echo "0:65011:c1b0:1:$inode" ;;
    %Hd:%Ld:%i:%h:%s)
     local inode=91
     if [[ $5 == "$workspace/output" && $fixture_case == N07 ]]; then inode=92; fi
     if [[ $5 == "$workspace/output/evidence" ]]; then inode=93; fi
     if [[ $defect == substituted && $5 == "$workspace/output" ]]; then inode=97; fi
     echo "0:41:$inode:2:4096" ;;
    *) fail stat ;;
   esac ;;
  *) fail command ;;
 esac
}
"""


LIFECYCLE_FAILURES = {
    "N04": {"substituted-control.sock": "n04-peer-identity", "substituted-n04.sock": "n04-peer-identity",
            "occupied-output": "n04-publication", "occupied-raw-results": "n04-publication"},
    "N07": {"substituted": "slot-identity", "occupied-output": "slot-nonempty"},
    "N08": {"substituted": "slot-identity", "occupied-output": "slot-nonempty", "reused": "slot-lifecycle-nss"},
    "N09": {"substituted": "slot-identity", "occupied-output": "slot-unexpected-output", "reused": "slot-lifecycle-nss"},
    "N10": {"occupied-output": "shutdown-publication", "occupied-raw-results": "shutdown-publication",
            "descriptor": "pending-descriptor"},
    "N11": {"occupied-output": "shutdown-publication", "occupied-raw-results": "shutdown-publication"},
    **{case: {"reused": "descendant-nss", "extra-file": "final-file-set",
              "bad-summary": "N01-summary", "occupied-raw-results": "final-workspace"} for case in SUCCESSFUL_SHUTDOWNS},
    **{case: {"occupied-output": "owner-publication", "occupied-output/evidence": "owner-publication",
              "occupied-raw-results": "owner-publication"} for case in ("N13", "N14")},
    "N15": {"occupied-output": "owner-publication", "descriptor": "pending-descriptor"},
}


def expected_root_exit(case):
    return "0" if case in SUCCESSFUL_SHUTDOWNS else "1"


def prepare_lifecycle_workspace(root, case, members):
    for name in ("worker", "output", "raw-results", "output-original"):
        (root / name).mkdir()
    if case in ("N09", "N13", "N14", *SUCCESSFUL_SHUTDOWNS):
        (root / "output/evidence").mkdir()
    if case in SUCCESSFUL_SHUTDOWNS:
        (root / "n01.stdout").write_bytes(members["logs/n01.stdout"])
        for name in ("evidence-plan.json", "evidence-manifest.json", "evidence-summary.json"):
            (root / "output/evidence" / name).write_bytes(members["raw-" + name])
    if case == "N04" or case in OWNERS:
        for name in ("observer.stdout", "observer.stderr"):
            (root / name).write_bytes(members["logs/" + name])
    if case not in ("N10", "N15"):
        (root / "worker/worker-control.json").write_bytes(members["negative-descriptor.json"])
    (root / "worker-live.json").write_bytes(members["worker-live.json"])
    (root / "n01.stderr").write_bytes(members["logs/n01.stderr"])


def rendered_slot(rendered, marker):
    """Isolate one substitution using the literal template sections on both sides."""
    template = (ROOT / "procedures/slot/checkpoint-none.sh.in").read_text()
    before, after = template.split(marker)
    prefix = re.split(r"@[A-Z0-9_]+@", before)[-1]
    suffix = re.split(r"@[A-Z0-9_]+@", after)[0]
    _, tail = rendered.split(prefix)
    fragment, _ = tail.split(suffix)
    return fragment


def lifecycle_verifier(script):
    verify = rendered_slot(script.decode(), "@SLOT_VERIFY@\n")
    verify = verify.replace("workspace=/run/appsurface-evidence-$G", "workspace=$private")
    return LIFECYCLE_CONTROLS + verify + "echo peer-checks"


def launcher_joins(script):
    """Use the first shell argument as the launcher status and print any subsequent observer join."""
    run = rendered_slot(script.decode(), "@N03_N01_RUN@\n")
    observer = (ROOT / "procedures/fragments/worker-live-observer-start.sh").read_text()
    _, observer_end = observer.split("@PRIVATE_OBSERVER@\n")
    _, joins = run.split(observer_end)
    return """
launch_status=$1
fail() { echo "$1" >&2; exit 1; }
join_owned() {
    if [[ $1 == launch_pid ]]; then return "$launch_status"; fi
    echo "$1"
}
""" + joins


class SlotCollisionTests(CapturedProcedures):
    def setUp(self):
        super().setUp()
        self.deadline = time.monotonic() + 20

    @contextmanager
    def assert_rejected(self, *categories):
        with self.assertRaises(ValueError) as caught:
            yield
        self.assertIn(getattr(caught.exception, "category", None), categories, str(caught.exception))

    def members(self, case):
        script = bridge.checkpoint_source(case, REPOSITORY, self.capture, deadline=self.deadline)
        data = slot_identity() if case in SHUTDOWN or case in OWNERS else slot_identity(worker_stderr(case))
        descriptor = json.loads(data["descriptor_raw"])
        source = descriptor["subject_revision"]
        base = descriptor["base_revision"]
        gen = data["generation"]
        rendered = script.decode()
        peer, _ = peer_members(rendered, source)
        writer, _ = rendered_slot(rendered, "@SLOT_RESULT@\n").split(' >"$private/fixture-result.pending"')
        writer = 'try_bounded() { "$@"; }\n' + writer
        env = dict(G=gen, source_revision=source, base_revision=base, n03_helper_generation="9" * 32,
                   n01=expected_root_exit(case), n02="1", n03_exit="0",
                   policy_sha=data["policy_sha256"],
                   n03_result_sha256=bridge.sha(peer["logs/n03/result.json"]),
                   owner=f"appsurface-evidence-owner-{gen}.service", worker=descriptor["unit"])
        result = subprocess.check_output(["bash", "-c", writer], env=env, timeout=5)
        policy_record = (f"{'5' * 64}  /run/appsurface-evidence-fixture/{gen}/request.json\n"
                         f"{data['policy_sha256']}  /var/lib/appsurface-evidence-fixture/{gen}/tool/fixture-policy.json\n")
        terminal = rendered_slot(rendered, "@SLOT_TERMINAL@")
        members = {**peer, "fixture-result.json": result, "worker-live.json": bridge.canonical(data["live"]),
                   "fixture-stdout.log": (terminal + "\n").encode(),
                   "request-policy.sha256": policy_record.encode(),
                   "logs/n01.stdout": b"",
                   "negative-descriptor.json": data["descriptor_raw"],
                   "negative-account-ids.tsv": ("\t".join(map(str, data["account_ids"])) + "\n").encode()}
        if case in SHUTDOWN:
            shutdown_members(case, members, data, descriptor)
        elif case in OWNERS:
            owner_members(case, members, descriptor)
        else:
            members["logs/n01.stderr"] = supervisor_stderr(case, data)
        if case == "N04":
            members["logs/observer.stdout"] = bridge.canonical(dict(
                schema="issue779-n04-peer-v1", generation=gen, broker_pid=OBSERVER_PID, broker_uid=0,
                peer_pid=descriptor["worker_pid"], peer_uid=descriptor["worker_uid"],
                peer_gid=descriptor["worker_gid"], original_inode=101, replacement_inode=102,
                request_bytes=0, sent_bytes=0, eof=True))
            members["logs/observer.stderr"] = b""
        identity = dict(source=source, base=base, generation=env["n03_helper_generation"], case=case,
                        workflow=descriptor["workflow_identity"], entry_sha256=descriptor["entry_sha256"])
        return script, members, identity

    def test_current_captured_programs_and_full_retained_readback(self):
        for case in bridge.CASE_SETS:
            if case == "None":
                continue
            with self.subTest(case=case), tempfile.TemporaryDirectory() as temp:
                path = Path(temp).resolve()
                script, members, expected = self.members(case)
                dispatch = bridge.dispatch_source(case, REPOSITORY, self.capture, deadline=self.deadline)
                digest = bridge.install_retainer(case, REPOSITORY, self.capture, Path.write_bytes, path,
                                                 deadline=self.deadline)
                retainer = (path / "retain-native.sh").read_bytes()
                self.assertEqual(digest, bridge.sha(retainer))
                for raw in (script, retainer, dispatch):
                    subprocess.run(["bash", "-n"], input=raw, check=True, timeout=5)
                self.assertIn(b"--selector " + case.encode() + b" ", script)
                if case in SUCCESSFUL_SHUTDOWNS:
                    self.assertIn(b"fail final-file-custody", script)
                    self.assertIn(b"fail descendant-nss", script)
                elif case in OWNERS:
                    self.assertIn(b"RuntimeMaxSec=120s", script)
                    self.assertIn(b"fail owner-publication", script)
                else:
                    self.assertEqual(1, script.count(b"fail slot-worker-outcome"))
                    self.assertEqual(1, script.count(b"fail slot-streams"))
                records = bridge.load_records(case, self.capture, REPOSITORY, deadline=self.deadline)
                names = retainer.decode().split("\ninner=(", 1)[1].split(")", 1)[0].split()
                self.assertEqual(records.ARCHIVE_NAMES, set(names) | {
                    "fixture-stdout.log", "fixture-stderr.log", "retention-selection.json"})
                members["retention-selection.json"] = bridge.canonical(dict(
                    schema="issue779-native-retention-selection-v1", selection_status="one-namespace",
                    data_file_count=len(members), data_bytes=sum(map(len, members.values())),
                    missing_fixed_file_count=len(records.ARCHIVE_NAMES) - len(members) - 1))
                archive = retained_archive(sorted(members.items()))
                (path / "native-private.tar").write_bytes(archive)
                for name, raw in members.items():
                    file = path / "retained" / name
                    file.parent.mkdir(parents=True, exist_ok=True)
                    file.write_bytes(raw)
                entry = "ForgeTrust.AppSurface.Evidence.Observation.Qualification.dll"
                build = bridge.canonical({"source_root": str(REPOSITORY), "tool": {
                    "files": {entry: {"sha256": expected["entry_sha256"]}}}})
                capture = bridge.canonical(self.capture)
                (path / "source.json").write_bytes(capture)
                (path / "build.json").write_bytes(build)
                context = dict(output=str(path), selector=case, generation=expected["generation"],
                               workflow_identity=expected["workflow"], source=expected["source"],
                               capture_path=path / "source.json", build_receipt_path=path / "build.json",
                               capture_sha256=bridge.sha(capture), build_receipt_sha256=bridge.sha(build))
                packet = dict(schema="issue779-checkpoint1-native-family-v1", source=expected["source"],
                              selector=case, input_generation=expected["generation"], base_revision=expected["base"],
                              procedure_sha256=bridge.sha(script), archive_sha256=bridge.sha(archive),
                              source_capture_sha256=bridge.sha(capture), build_receipt_sha256=bridge.sha(build),
                              files={k: {"bytes": len(v), "sha256": bridge.sha(v)} for k, v in members.items()},
                              commands=write_command_receipts(path))
                (path / (case + "-evidence.json")).write_bytes(bridge.canonical(packet))
                self.assertEqual(bridge.verify_packet(context, deadline=self.deadline), [
                    dict(case=case, passed=True, skipped=False, procedure_sha256=bridge.sha(script),
                         evidence_sha256=bridge.sha(bridge.canonical(packet)))])
                evidence = "worker-live.json" if case in ("N10", "N15") else "negative-descriptor.json"
                (path / "retained" / evidence).write_bytes(b"{}")
                with self.assertRaisesRegex(ValueError, "packet-retained-bytes"):
                    bridge.verify_packet(context, deadline=self.deadline)

    def test_only_original_failure_with_intact_slot_and_quarantine_is_credited(self):
        for case in ("N05", "N06"):
            _, members, identity = self.members(case)
            records = bridge.load_records(case, self.capture, REPOSITORY, deadline=self.deadline)
            records.validate(members, **identity)
            substitutions = dict(source="e" * 40, base="f" * 40, generation="8" * 32,
                                 case="N06" if case == "N05" else "N05",
                                 workflow="workflow-2", entry_sha256="f" * 64)
            self.assertEqual(identity.keys(), substitutions.keys())
            for key, other in substitutions.items():
                expected = "slot-source-identity" if key in ("workflow", "entry_sha256") else "slot-result"
                with self.subTest(case=case, binding=key), self.assert_rejected(expected):
                    records.validate(members, **{**identity, key: other})
            for name, bad in (("logs/n01.stdout", b"pass"), ("negative-account-ids.tsv", b"1\t2\t1\t4\t5\n"),
                              ("raw-evidence-manifest.json", b"{}"), ("worker-live.json", b"{}"),
                              ("fixture-stdout.log", b"NATIVE_FIXTURE_FAILED:LATE_TERMINAL_OUTPUT\n"),
                              ("request-policy.sha256", members["request-policy.sha256"].replace(b"b" * 64, b"a" * 64)),
                              ("fixture-result.json", members["fixture-result.json"].replace(b"quarantined", b"released"))):
                with self.subTest(case=case, member=name), self.assertRaises(ValueError):
                    records.validate({**members, name: bad}, **identity)
            lines = members["logs/n01.stderr"].splitlines(keepends=True)
            # A locally valid observation of a different object must fail the comparison across the join.
            occupied = ("link", "target") if case == "N06" else ("slot",)
            for node in ("parent", "sentinel") + occupied:
                after = json.loads(lines[JOINED])
                after[node]["inode"] += 100
                changed = replace_frame(members, JOINED, bridge.canonical(after))
                with self.subTest(case=case, replaced=node), self.assert_rejected("slot-substitution"):
                    records.validate(changed, **identity)
            for index, key, wrong in ((SETUP, "phase", "post_join"), (JOINED, "sha256", "f" * 64),
                                      (KERNEL, "native_authority", True), (WORKER, "stderr_base64", "ZmFrZQ=="),
                                      (FAILURE, "phase", "CleanupCustody")):
                changed = replace_frame(members, index, bridge.canonical({**json.loads(lines[index]), key: wrong}))
                with self.subTest(case=case, field=key), self.assertRaises(ValueError):
                    records.validate(changed, **identity)
            for changes in ({"operation": "OpenSlot"}, {"nativeErrno": 13}, {"nativeErrno": None}):
                worker = json.loads(lines[WORKER])
                allocation, rest = base64.b64decode(worker["stderr_base64"]).split(b"\n", 1)
                wrong = bridge.canonical({**json.loads(allocation), **changes}) + rest
                worker.update(stderr_base64=base64.b64encode(wrong).decode(), stderr_bytes=len(wrong))
                changed = replace_frame(members, WORKER, bridge.canonical(worker))
                with self.subTest(case=case, failure=changes), self.assert_rejected("slot-worker-allocation"):
                    records.validate(changed, **identity)

    def test_checkpoints_require_exact_names_disposition_and_original_join(self):
        for case in CHECKPOINTS:
            _, members, identity = self.members(case)
            records = bridge.load_records(case, self.capture, REPOSITORY, deadline=self.deadline)
            records.validate(members, **identity)
            result = json.loads(members["fixture-result.json"])
            result["account_disposition"] = "quarantined" if case in CANCELLATIONS else "removed"
            for name, bad in (("fixture-result.json", bridge.canonical(result)),
                              ("raw-evidence-summary.json", b"{}"), ("logs/n01.stdout", b"ok"),
                              ("negative-account-ids.tsv", b"65010\t65011\t65012\t65013\t65015\n")):
                with self.subTest(case=case, member=name), self.assertRaises(ValueError):
                    records.validate({**members, name: bad}, **identity)
            lines = members["logs/n01.stderr"].splitlines(keepends=True)
            joined = json.loads(lines[JOINED])
            parent = joined["parent"]
            for field, wrong in (("phase", "setup"), ("control", "N07" if case == "N04" else "N01"),
                                 ("signal", False), ("signal", 0 if case in CANCELLATIONS else 2),
                                 ("parent", dict(parent, inode=99)),
                                 ("accounts", [*joined["accounts"][:4], 0]), ("extra", False),
                                 ("slot", dict(parent, inode=101)), ("replacement", dict(parent, inode=102)),
                                 ("slot", parent), ("replacement", parent)):
                changed = replace_frame(members, JOINED, bridge.canonical({**joined, field: wrong}))
                with self.subTest(case=case, field=field), self.assertRaises(ValueError):
                    records.validate(changed, **identity)
            with self.assertRaises(ValueError):
                records.validate(replace_frame(members, TERMINAL, b""), **identity)

    def test_only_peer_and_owner_cases_embed_their_captured_observer_in_the_existing_shell(self):
        for case in bridge.CASE_SETS:
            script = bridge.checkpoint_source(case, REPOSITORY, self.capture, deadline=self.deadline)
            self.assertEqual(case == "N04", b"N04_PEER" in script)
            self.assertEqual(case in OWNERS, b"OWNER_CASE" in script)
            if case == "N04" or case in OWNERS:
                kind, marker = ("broker", b"N04_PEER") if case == "N04" else ("owner", b"OWNER_CASE")
                source = (ROOT / f"procedures/slot/observe-{kind}.py").read_bytes()
                quoted = script.split(b"\"$(remaining)\" bash -c ", 1)[1].split(b"' -- \"$work_end\"", 1)[0] + b"'"
                (command,) = shlex.split(quoted.decode())
                body = command.encode()
                subprocess.run(["bash", "-n"], input=body, check=True, timeout=5)
                self.assertIn(b"   /usr/bin/python3.12 -I -S -B - ", body)
                if case in OWNERS:
                    self.assertIn(b' - ' + case.encode() + b' "$end" "$control" ', body)
                self.assertEqual(source, body.split(b"<<\\" + marker + b"\n", 1)[1].split(marker + b"\n", 1)[0])

    def test_broker_observer_requires_matching_worker_and_immediate_eof(self):
        observer = load_script("procedures/slot/observe-broker.py")
        ids = (123, 65010, 65011)
        with patch.object(observer.socket, "SO_PEERCRED", 17, create=True):
            for peer, data in ((ids, b""), (ids, b"x"), ((124, *ids[1:]), b"")):
                with self.subTest(peer=peer, data=data):
                    connection = Mock(spec=["getsockopt", "recv"])
                    connection.getsockopt.return_value = struct.pack("iII", *peer)
                    connection.recv.return_value = data
                    if peer == ids and not data:
                        self.assertEqual(ids, observer.observe_connection(connection, ids))
                        connection.getsockopt.assert_called_once_with(observer.socket.SOL_SOCKET, 17, 12)
                        connection.recv.assert_called_once_with(1)
                    else:
                        with self.assertRaises(ValueError):
                            observer.observe_connection(connection, ids)
                    if peer != ids:
                        connection.recv.assert_not_called()

    def test_broker_observer_output_matches_readback_and_rechecks_both_names(self):
        _, members, identity = self.members("N04")
        observer = load_script("procedures/slot/observe-broker.py")
        descriptor = json.loads(members["negative-descriptor.json"])
        ids = (descriptor["worker_pid"], descriptor["worker_uid"], descriptor["worker_gid"])
        with patch.object(observer, "os") as os_api, patch.object(observer, "socket") as sockets:
            def observe(*inodes):
                os_api.fstat.side_effect = [
                    SimpleNamespace(st_uid=0, st_gid=ids[2], st_mode=stat.S_IFDIR | mode)
                    for mode in (0o755, 0o750, 0o710, 0o710)]
                os_api.lstat.side_effect = [
                    SimpleNamespace(st_uid=0, st_gid=ids[2], st_mode=stat.S_IFSOCK | 0o660, st_nlink=1, st_ino=inode)
                    for inode in inodes]
                return observer.observe(descriptor["socket_path"], *ids)

            os_api.getpid.return_value = OBSERVER_PID
            os_api.getuid.return_value = os_api.geteuid.return_value = 0
            listener = sockets.socket.return_value.__enter__.return_value
            connection = MagicMock()
            connection.getsockopt.return_value = struct.pack("iII", *ids)
            connection.recv.return_value = b""
            listener.accept.return_value = (connection, None)
            observed = observe(101, 102, 101, 102)
            listener.bind.assert_called_once_with("n04.sock")
            self.assertEqual(os_api.lstat.call_args_list, [call("control.sock"), call("n04.sock")] * 2)
            self.assertEqual(json.loads(members["logs/observer.stdout"]), observed)
            records = bridge.load_records("N04", self.capture, REPOSITORY, deadline=self.deadline)
            records.validate({**members, "logs/observer.stdout": bridge.canonical(observed)}, **identity)
            for samples in ([101, 101], [101, 102, 103], [101, 102, 101, 103]):
                with self.subTest(samples=samples), self.assertRaises(ValueError):
                    observe(*samples)

    def test_broker_requires_independent_peer_identity_and_no_io(self):
        _, members, identity = self.members("N04")
        records = bridge.load_records("N04", self.capture, REPOSITORY, deadline=self.deadline)
        records.validate(members, **identity)
        observer = json.loads(members["logs/observer.stdout"])
        descriptor = json.loads(members["negative-descriptor.json"])
        for field, wrong in (
            ("schema", "issue779-n04-peer-v2"), ("generation", "2" * 32),
            ("broker_pid", OBSERVER_PID + 1), ("broker_uid", 1),
            ("peer_pid", descriptor["worker_pid"] + 1), ("peer_uid", descriptor["worker_uid"] + 1),
            ("peer_gid", descriptor["worker_gid"] + 1), ("original_inode", 0),
            ("replacement_inode", observer["original_inode"]), ("replacement_inode", 2**64),
            ("request_bytes", 1), ("sent_bytes", 1), ("request_bytes", False),
            ("eof", False), ("eof", 1), ("unexpected", 0),
        ):
            raw = bridge.canonical({**observer, field: wrong})
            with self.subTest(field=field, value=wrong), self.assertRaises(ValueError):
                records.validate({**members, "logs/observer.stdout": raw}, **identity)
        original = members["logs/observer.stdout"]
        for raw in (b"", original[:-1], original + b"\n", original.replace(b"\n", b"\r\n"),
                    original + b" " * 1024, b'{"schema":1,"schema":2}\n',
                    b'{"schema":NaN}\n', b"\xff\n", b"[]\n"):
            with self.subTest(raw=raw[:40]), self.assertRaises(ValueError):
                records.validate({**members, "logs/observer.stdout": raw}, **identity)
        with self.assertRaises(ValueError):
            records.validate({**members, "logs/observer.stderr": b"unexpected\n"}, **identity)

    def test_matching_records_still_require_a_distinct_observer(self):
        _, members, identity = self.members("N04")
        records = bridge.load_records("N04", self.capture, REPOSITORY, deadline=self.deadline)
        descriptor = json.loads(members["negative-descriptor.json"])
        observer = json.loads(members["logs/observer.stdout"])
        for pid in (descriptor["broker_pid"], descriptor["worker_pid"]):
            changed = {**members, "logs/n01.stderr": supervisor_stderr("N04", slot_identity(broker_stderr(pid))),
                       "logs/observer.stdout": bridge.canonical(dict(observer, broker_pid=pid))}
            with self.subTest(pid=pid), self.assert_rejected("slot-broker-identity"):
                records.validate(changed, **identity)

    def test_broker_requires_exact_worker_frames_and_matching_peer(self):
        _, members, identity = self.members("N04")
        records = bridge.load_records("N04", self.capture, REPOSITORY, deadline=self.deadline)
        original = worker_stderr("N04")
        for wrong in (broker_stderr(0), broker_stderr(f"0{OBSERVER_PID}"), broker_stderr(2**31),
                      original.replace(b"READY:N04", b"READY:N05"),
                      original.replace(BROKER_MARKER, MARKER),
                      original.replace(BROKER_MARKER, BROKER_MARKER * 2),
                      original.replace(b"broker identity changed", b"control peer unavailable"),
                      original + b"extra\n"):
            bad = supervisor_stderr("N04", slot_identity(wrong))
            with self.subTest(stderr=wrong), self.assert_rejected("slot-broker-worker"):
                records.validate({**members, "logs/n01.stderr": bad}, **identity)

        mismatch = supervisor_stderr("N04", slot_identity(broker_stderr(OBSERVER_PID + 1)))
        with self.assert_rejected("slot-broker-identity"):
            records.validate({**members, "logs/n01.stderr": mismatch}, **identity)

    def test_broker_requires_original_markers_join_and_no_publication(self):
        _, members, identity = self.members("N04")
        records = bridge.load_records("N04", self.capture, REPOSITORY, deadline=self.deadline)
        lines = members["logs/n01.stderr"].splitlines(keepends=True)
        for index, replacement in ((TERMINAL, MARKER), (TERMINAL, b"ASEVDOBS:Cleanup:Io\n"),
                                   (FAILURE, bridge.canonical({"phase": "CleanupCustody"})),
                                   (ERROR, b"ASEVD410: failed\n")):
            changed = replace_frame(members, index, replacement)
            with self.subTest(frame=index), self.assertRaises(ValueError):
                records.validate(changed, **identity)
        for field, wrong in (("owned_process_groups_joined", False), ("trusted_enabled", True),
                             ("native_acceptance", True), ("root_exit", False),
                             ("schema", "issue779-slot-lifecycle-v1")):
            result = json.loads(members["fixture-result.json"])
            result[field] = wrong
            with self.subTest(field=field), self.assertRaises(ValueError):
                records.validate({**members, "fixture-result.json": bridge.canonical(result)}, **identity)
        for name in ("raw-evidence-plan.json", "raw-evidence-manifest.json",
                     "raw-evidence-summary.json", "final-files.sha256"):
            with self.subTest(publication=name), self.assertRaises(ValueError):
                records.validate({**members, name: b"{}"}, **identity)
        for field in ("server", "pumps"):
            kernel = json.loads(lines[KERNEL])
            kernel["joins"][field] = False
            changed = replace_frame(members, KERNEL, bridge.canonical(kernel))
            with self.subTest(kernel_join=field), self.assertRaises(ValueError):
                records.validate(changed, **identity)

    def test_rehashed_wrong_worker_reason_delay_or_missing_close_never_qualifies(self):
        for case in LIFECYCLE:
            _, members, identity = self.members(case)
            records = bridge.load_records(case, self.capture, REPOSITORY, deadline=self.deadline)
            original = worker_stderr(case)
            wrong = [worker_stderr(other) for other in ("N05", *LIFECYCLE) if other != case]
            if case == "N07":
                wrong.append(original.replace(b"CheckParentIdentity", b"OpenParent"))
            else:
                close = f"ASEVDOBS-CLOSED:{case}\n".encode()
                wrong.extend((original.replace(close, b""), original.replace(close, close * 2),
                              original.replace(b"CallerCancelled", b"DeadlineExceeded"),
                              original.replace(b"Allocate:Cancelled", b"Allocate:Io"),
                              original.split(b"\n", 1)[1], original.replace(b"false", b"0")))
            for stderr in wrong:
                # Rebuild both the full stream record and kernel hashes for the wrong bytes.
                bad = supervisor_stderr(case, slot_identity(stderr))
                with self.subTest(case=case, stderr=stderr), self.assert_rejected(
                        "slot-worker-phase", "slot-worker-terminal", "slot-worker-allocation"):
                    records.validate({**members, "logs/n01.stderr": bad}, **identity)

    def test_lifecycle_shell_reaches_shared_peer_checks_only_after_terminal_verification(self):
        for case in (*CHECKPOINTS, *SHUTDOWN, *OWNERS):
            script, members, _ = self.members(case)
            verifier = lifecycle_verifier(script)
            for defect, expected in (("none", None), *LIFECYCLE_FAILURES[case].items()):
                with self.subTest(case=case, defect=defect), tempfile.TemporaryDirectory() as temp:
                    root = Path(temp)
                    prepare_lifecycle_workspace(root, case, members)
                    if defect == "descriptor":
                        (root / "worker/worker-control.json").touch()
                    elif defect == "extra-file":
                        (root / "output/evidence/extra").touch()
                    elif defect == "bad-summary":
                        (root / "n01.stdout").write_bytes(b"{}")
                    result = subprocess.run(["bash", "-c", verifier, "--", temp, defect, case,
                                             expected_root_exit(case)],
                                            capture_output=True, text=True, timeout=5)
                    if expected is not None:
                        self.assertEqual(1, result.returncode)
                        self.assertEqual(expected, result.stderr.strip())
                        self.assertEqual("", result.stdout)
                        continue
                    self.assertEqual(0, result.returncode, result.stderr)
                    self.assertEqual("peer-checks\n", result.stdout)
                    if case in SUCCESSFUL_SHUTDOWNS:
                        self.assertEqual(members["final-files.sha256"], (root / "final-files.sha256").read_bytes())
                    for name in ("negative-account-ids.tsv", "negative-descriptor.json"):
                        if name in members:
                            self.assertEqual(members[name], (root / name).read_bytes())
                        else:
                            self.assertFalse((root / name).exists())

    def test_rehashed_descriptor_must_still_match_the_selected_source(self):
        substitutions = dict(subject_revision="e" * 40, base_revision="f" * 40,
                             workflow_identity="another-workflow", entry_sha256="f" * 64)
        for case, category in (("N05", "slot-source-identity"), ("N11", "shutdown-descriptor"),
                               ("N13", "owner-descriptor"), ("N16", "shutdown-descriptor")):
            _, members, identity = self.members(case)
            records = bridge.load_records(case, self.capture, REPOSITORY, deadline=self.deadline)
            original = members["negative-descriptor.json"]
            phase = members["logs/n01.stderr"]
            for field, value in substitutions.items():
                with self.subTest(case=case, field=field), self.assert_rejected(category):
                    descriptor = bridge.canonical({**json.loads(original), field: value}).removesuffix(b"\n")
                    updated = phase.replace(bridge.sha(original).encode(), bridge.sha(descriptor).encode())
                    self.assertNotEqual(phase, updated)
                    changed = {**members, "negative-descriptor.json": descriptor, "logs/n01.stderr": updated}
                    if case in OWNERS:
                        terminal = json.loads(members["logs/observer.stdout"])
                        terminal["phase_sha256"] = bridge.sha(updated)
                        changed["logs/observer.stdout"] = bridge.canonical(terminal)
                    records.validate(changed, **identity)

    def test_launcher_exit_requires_an_allowed_integer_for_every_family(self):
        for case, invalid in (("N04", 137), ("N05", 0), ("N09", 0), ("N12", 1), ("N13", 143),
                              ("N14", 0), ("N15", 143), ("N16", 1)):
            _, members, identity = self.members(case)
            records = bridge.load_records(case, self.capture, REPOSITORY, deadline=self.deadline)
            receipt = json.loads(members["fixture-result.json"])
            for code in (invalid, bool(receipt["root_exit"]), float(receipt["root_exit"])):
                with self.subTest(case=case, code=code), self.assert_rejected("owner-launch", "slot-result"):
                    raw = bridge.canonical({**receipt, "root_exit": code})
                    records.validate({**members, "fixture-result.json": raw}, **identity)

    def test_only_expected_launcher_exits_reach_the_observer_join(self):
        allowed = {"None": (0,), "N12": (0,), "N13": (1, 137, 255), "N14": (1, 137, 143),
                   "N15": (1, 137, 255), "N16": (0,)}
        for case in bridge.CASE_SETS:
            script = bridge.checkpoint_source(case, REPOSITORY, self.capture, deadline=self.deadline)
            joins = launcher_joins(script)
            for code in (0, 1, 2, 124, 137, 143, 255):
                with self.subTest(case=case, code=code):
                    result = subprocess.run(["bash", "-c", joins, "--", str(code)],
                                            capture_output=True, text=True, timeout=5)
                    if code in allowed.get(case, (1,)):
                        self.assertEqual(0, result.returncode, result.stderr)
                        self.assertEqual("observer_pid\n", result.stdout)
                    else:
                        self.assertEqual(1, result.returncode, result.stderr)
                        self.assertIn("N01-launch-outcome", result.stderr)
                        self.assertEqual("", result.stdout)

    def test_launcher_255_requires_a_complete_owner_kill_observation(self):
        for case in OWNERS:
            _, members, identity = self.members(case)
            records = bridge.load_records(case, self.capture, REPOSITORY, deadline=self.deadline)
            receipt = json.loads(members["fixture-result.json"])
            members["fixture-result.json"] = bridge.canonical({**receipt, "root_exit": 255})
            with self.subTest(case=case):
                if case == "N14":
                    with self.assert_rejected("owner-launch"):
                        records.validate(members, **identity)
                    continue
                records.validate(members, **identity)
                terminal = json.loads(members["logs/observer.stdout"])
                for change in (dict(status=15), dict(groups_empty=False), dict(result="timeout")):
                    with self.subTest(change=change), self.assert_rejected("owner-terminal"):
                        raw = bridge.canonical({**terminal, **change})
                        records.validate({**members, "logs/observer.stdout": raw}, **identity)
                with self.assert_rejected("owner-frame"):
                    records.validate({**members, "logs/observer.stdout": b""}, **identity)

    def test_owner_readback_binds_each_phase_and_terminal_to_the_original_run(self):
        for case in OWNERS:
            _, members, identity = self.members(case)
            records = bridge.load_records(case, self.capture, REPOSITORY, deadline=self.deadline)
            owner = json.loads(members["logs/n01.stderr"])
            terminal = json.loads(members["logs/observer.stdout"])
            for field, value in dict(source="0"*40, base="0"*40, generation="0"*32, control="N16",
                                     accounts=[], phase="ready", worker_pid=999, worker_ticks=987655, owner_pid=123,
                                     owner_ticks=987655, workflow="other", policy_sha256="d"*64, entry_sha256="b"*64,
                                     descriptor_sha256="c"*64, pending_job="/job/5", extra=False).items():
                with self.subTest(case=case, phase=field), self.assertRaises(ValueError):
                    raw = bridge.canonical({**owner, field: value})
                    update = {**terminal, "phase_sha256": bridge.sha(raw)}
                    records.validate({**members, "logs/n01.stderr": raw,
                                      "logs/observer.stdout": bridge.canonical(update)}, **identity)
            for field, value in dict(phase_sha256="f"*64, generation="0"*32, worker_pid=124, owner_ticks=1,
                                     owner_pid=False, worker_ticks=0, owner_unit="other", worker_unit="other",
                                     guard_inode=0, binds_to=1, after=False, groups_empty=False, code=1, status=0,
                                     signal=15, signal_us=9_000_000, joined_us=135_000_001, worker_exit_us=11,
                                     native_authority=True, unexpected=1, result="success").items():
                with self.subTest(case=case, terminal=field), self.assertRaises(ValueError):
                    raw = bridge.canonical({**terminal, field: value})
                    records.validate({**members, "logs/observer.stdout": raw}, **identity)
            for name in ("negative-descriptor.json", "worker-live.json", "negative-account-ids.tsv",
                         "logs/observer.stderr", "logs/n01.stdout", "final-files.sha256"):
                with self.subTest(case=case, member=name), self.assertRaises(ValueError):
                    records.validate({**members, name: b"{}\n"}, **identity)

    def test_suspension_requires_original_runtime_and_stop_deadline_even_for_sigkill(self):
        _, members, identity = self.members("N14")
        records = bridge.load_records("N14", self.capture, REPOSITORY, deadline=self.deadline)
        original = json.loads(members["logs/observer.stdout"])

        def check(**changes):
            raw = bridge.canonical({**original, **changes})
            records.validate({**members, "logs/observer.stdout": raw}, **identity)

        check(owner_exit_us=135_000_000, joined_us=135_000_000, status=9)
        receipt = json.loads(members["fixture-result.json"])
        for code, status in ((137, 9), (143, 15)):
            with self.subTest(code=code):
                launched = {**members, "fixture-result.json": bridge.canonical({**receipt, "root_exit": code})}
                terminal = bridge.canonical({**original, "status": status})
                records.validate({**launched, "logs/observer.stdout": terminal}, **identity)
                wrong = bridge.canonical({**original, "status": 9 if status == 15 else 15})
                with self.assert_rejected("owner-launch-status"):
                    records.validate({**launched, "logs/observer.stdout": wrong}, **identity)
        for changes in (dict(owner_exit_us=129_999_999), dict(joined_us=135_000_001),
                        dict(suspended_us=128_999_999), dict(suspended_us=None),
                        dict(worker_exit_us=128_000_000), dict(result="signal"), dict(status=15.0)):
            with self.subTest(changes=changes), self.assertRaises(ValueError):
                check(**changes)

    def test_pending_owner_requires_fresh_condition_check_without_reactivation(self):
        _, members, identity = self.members("N15")
        records = bridge.load_records("N15", self.capture, REPOSITORY, deadline=self.deadline)
        terminal = json.loads(members["logs/observer.stdout"])
        for field, value in dict(before_us=10_000_001, after_us=15_499_999, condition=True, new_exec=True).items():
            with self.subTest(field=field), self.assertRaises(ValueError):
                retry = {**terminal["retry"], field: value}
                raw = bridge.canonical({**terminal, "retry": retry})
                records.validate({**members, "logs/observer.stdout": raw}, **identity)

    def test_shutdown_requires_original_join_terminal_observation_and_live_identity(self):
        defects = {
            "N10": dict(start_published=True, start_cancelled=False, late_job="/job/12"),
            "N11": dict(callback="allocate", wait_committed=False, grace_seconds=0, ready_to_terminal_ms=5000.0,
                        disposer_invoked=True),
            "N12": dict(child_pid=123, child_ticks=987653, child_group="/system.slice/other.service",
                        group_inode=0, populated_after_exit=False, output_joined_at_exit=True),
            "N16": dict(accepted_write_committed=False, request_blocked_during_control_overlap=False,
                        original_body_joined=False, original_request_response_committed=False,
                        stop_write_committed=False, positive_wait_write_committed=False,
                        exit_write_committed=False, handlers_joined=False,
                        active_workloads=1, active_controls=1),
        }
        for case in SHUTDOWN:
            _, members, identity = self.members(case)
            records = bridge.load_records(case, self.capture, REPOSITORY, deadline=self.deadline)
            frame = json.loads(members["logs/n01.stderr"].splitlines()[0])
            invalid = dict(control="None", generation="0" * 32, source="f" * 40, base="a" * 40,
                           workflow="other", entry_sha256="1" * 64, policy_sha256="0" * 64, accounts=[],
                           descriptor_sha256="f" * 64, pid=777, ticks=9, unit="foreign", stopped="active",
                           code=False, status=42, stops=1, group_empty=False, stdout_eof=False, stderr_eof=1,
                           stderr_bytes=-1, stderr_sha256="invalid", native_authority=True, extra=True)
            for field, value in (*invalid.items(), *defects[case].items()):
                with self.subTest(case=case, field=field), self.assertRaises(ValueError):
                    bad = dict(frame)
                    if field in defects[case]:
                        bad["observation"] = {**frame["observation"], field: value}
                    else:
                        bad[field] = value
                    records.validate(replace_frame(members, 0, bridge.canonical(bad)), **identity)
            for bad in (b"{}\n", b"{", b"x" * 4097 + b"\n",
                        bridge.canonical(frame).replace(b"{", b'{"stops":2,', 1)):
                with self.subTest(case=case, length=len(bad)), self.assertRaises(ValueError):
                    records.validate(replace_frame(members, 0, bad), **identity)

    def test_stalled_callback_accepts_exactly_one_stopping_grace_but_not_a_millisecond_less(self):
        _, members, identity = self.members("N11")
        records = bridge.load_records("N11", self.capture, REPOSITORY, deadline=self.deadline)
        frame = json.loads(members["logs/n01.stderr"].splitlines()[0])

        def with_elapsed(milliseconds):
            frame["observation"]["ready_to_terminal_ms"] = milliseconds
            return replace_frame(members, 0, bridge.canonical(frame))

        records.validate(with_elapsed(5000), **identity)
        with self.assert_rejected("shutdown-stall"):
            records.validate(with_elapsed(4999), **identity)

    def test_n16_requires_exact_overlap_facts_and_successful_silent_worker(self):
        _, members, identity = self.members("N16")
        records = bridge.load_records("N16", self.capture, REPOSITORY, deadline=self.deadline)
        frame = json.loads(members["logs/n01.stderr"])
        expected = frame["observation"]
        records.validate(members, **identity)

        def reject(**changes):
            with self.subTest(changes=changes), self.assertRaises(ValueError):
                records.validate(replace_frame(members, 0, bridge.canonical({**frame, **changes})), **identity)

        for field, value in expected.items():
            missing = expected.copy()
            del missing[field]
            reject(observation=missing)
            # JSON booleans, integers and floats with equal Python values are distinct wire types.
            for substitute in ((1, 1.0) if value is True else (False, 0.0)):
                reject(observation={**expected, field: substitute})
        reject(observation={**expected, "extra": True})
        reject(code=0)
        reject(stderr_bytes=1, stderr_sha256=bridge.sha(b"x"))
        reject(control="N12")

        _, n12_members, _ = self.members("N12")
        with self.assertRaises(ValueError):
            records.validate(n12_members, **identity)

        wrong_accounts = {**members, "negative-account-ids.tsv": b"65010\t65011\t65012\t65013\t65015\n"}
        with self.assertRaises(ValueError):
            records.validate(wrong_accounts, **identity)

    def test_shutdown_cannot_substitute_generic_failures_or_partial_success(self):
        for case in SHUTDOWN:
            _, members, identity = self.members(case)
            records = bridge.load_records(case, self.capture, REPOSITORY, deadline=self.deadline)
            for name in ("logs/n01.stdout", "logs/n01.stderr", "worker-live.json",
                         "negative-descriptor.json", "negative-account-ids.tsv", "final-files.sha256",
                         "raw-evidence-plan.json", "raw-evidence-manifest.json", "raw-evidence-summary.json"):
                with self.subTest(case=case, member=name), self.assertRaises(ValueError):
                    records.validate({**members, name: b"{}\n"}, **identity)
            if case not in SUCCESSFUL_SHUTDOWNS:
                with self.subTest(case=case), self.assertRaises(ValueError):
                    records.validate(replace_frame(members, 1, b"{}\n"), **identity)
                continue
            # Even a consistently rehashed result must still be empty and informational.
            name = "raw-evidence-manifest.json"
            manifest = json.loads(members[name])
            for field, value in (("Eligibility", "Trusted"), ("Metrics", {"CleanupCompleted": False}),
                                 ("ResourceResults", [1]), ("ProducerResults", [1])):
                raw = bridge.canonical({**manifest, field: value})
                hashes = members["final-files.sha256"].replace(bridge.sha(members[name]).encode(),
                                                              bridge.sha(raw).encode())
                with self.subTest(field=field), self.assert_rejected("shutdown-manifest"):
                    records.validate({**members, name: raw, "final-files.sha256": hashes}, **identity)
