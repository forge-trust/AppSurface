"""Exercise the actual N05/N06 renderers and detached readback without a privileged process."""

import base64
import json
from pathlib import Path
import subprocess
import tempfile
import time

from procedures.slot import bridge

from . import REPOSITORY
from .fixture_test_support import CapturedProcedures, peer_members, retained_archive, write_command_receipts
from .slot_test_support import slot_identity


MARKER = b"ASEVDOBS:Allocate:Io\n"
FIX = b" Fix: use an explicit mode and supported protected worker. See start-here/evidencehost.md.\n"


def worker_stderr():
    allocation = dict(schema="evidence-allocation-failure-v1", phase="Allocation", operation="CreateSlot",
                      stageOutcome="Failed", terminalCode="StageFailed", errorClass="Io", nativeErrno=17)
    return bridge.canonical(allocation) + MARKER + b"ASEVD409: Fresh output allocation or activation failed." + FIX


def inspection(case, data):
    parent = data["parent"]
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
    frames = b"".join(map(bridge.canonical, (setup, dict(setup, phase="post_join"), kernel, worker)))
    return frames + MARKER + bridge.canonical(error) + (
        b"ASEVD410: The protected empty Observation execution or final cleanup could not be established." + FIX)


class SlotCollisionTests(CapturedProcedures):
    def setUp(self):
        super().setUp()
        self.deadline = time.monotonic() + 20

    def members(self, case):
        script = bridge.checkpoint_source(case, REPOSITORY, self.capture, deadline=self.deadline)
        data = slot_identity(worker_stderr())
        descriptor = json.loads(data["descriptor_raw"])
        source = descriptor["subject_revision"]
        base = descriptor["base_revision"]
        gen = data["generation"]
        rendered = script.decode()
        peer, _ = peer_members(rendered, source)
        writer = rendered[rendered.index(' try_bounded jq -jcS -n --arg g "$G"'):]
        writer = 'try_bounded() { "$@"; }\n' + writer.split(' >"$private/fixture-result.pending"', 1)[0]
        env = dict(G=gen, source_revision=source, base_revision=base, n03_helper_generation="9" * 32,
                   n01="1", n02="1", n03_exit="0", policy_sha=data["policy_sha256"],
                   n03_result_sha256=bridge.sha(peer["logs/n03/result.json"]),
                   owner=f"appsurface-evidence-owner-{gen}.service", worker=descriptor["unit"])
        result = subprocess.check_output(["bash", "-c", writer], env=env, timeout=5)
        policy_record = (f"{'5' * 64}  /run/appsurface-evidence-fixture/{gen}/request.json\n"
                         f"{data['policy_sha256']}  /var/lib/appsurface-evidence-fixture/{gen}/tool/fixture-policy.json\n")
        members = {**peer, "fixture-result.json": result, "worker-live.json": bridge.canonical(data["live"]),
                   "fixture-stdout.log": f"{case}_SLOT_COLLISION_TERMINAL\n".encode(),
                   "request-policy.sha256": policy_record.encode(),
                   "logs/n01.stdout": b"", "logs/n01.stderr": supervisor_stderr(case, data),
                   "negative-descriptor.json": data["descriptor_raw"],
                   "negative-account-ids.tsv": ("\t".join(map(str, data["account_ids"])) + "\n").encode()}
        identity = dict(source=source, base=base, generation=env["n03_helper_generation"], case=case,
                        workflow=descriptor["workflow_identity"], entry_sha256=descriptor["entry_sha256"])
        return script, members, identity

    def test_current_captured_programs_and_full_retained_readback(self):
        for case in ("N05", "N06"):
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
                self.assertIn(b"if ((n01 != 1)); then", script)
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
                (path / "retained/negative-descriptor.json").write_bytes(b"{}")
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
                with self.subTest(case=case, binding=key), self.assertRaises(ValueError) as caught:
                    records.validate(members, **{**identity, key: other})
                expected = "slot-source-identity" if key in ("workflow", "entry_sha256") else "slot-result"
                self.assertEqual(expected, caught.exception.category)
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
                after = json.loads(lines[1])
                after[node]["inode"] += 100
                changed = lines.copy()
                changed[1] = bridge.canonical(after)
                with self.subTest(case=case, replaced=node), self.assertRaises(ValueError) as caught:
                    records.validate({**members, "logs/n01.stderr": b"".join(changed)}, **identity)
                self.assertEqual("slot-substitution", caught.exception.category)
            for index, key, wrong in ((0, "phase", "post_join"), (1, "sha256", "f" * 64),
                                      (2, "native_authority", True), (3, "stderr_base64", "ZmFrZQ=="),
                                      (5, "phase", "CleanupCustody")):
                changed = lines.copy()
                changed[index] = bridge.canonical({**json.loads(lines[index]), key: wrong})
                with self.subTest(case=case, field=key), self.assertRaises(ValueError):
                    records.validate({**members, "logs/n01.stderr": b"".join(changed)}, **identity)
            for changes in ({"operation": "OpenSlot"}, {"nativeErrno": 13}, {"nativeErrno": None}):
                worker = json.loads(lines[3])
                allocation, rest = base64.b64decode(worker["stderr_base64"]).split(b"\n", 1)
                wrong = bridge.canonical({**json.loads(allocation), **changes}) + rest
                worker.update(stderr_base64=base64.b64encode(wrong).decode(), stderr_bytes=len(wrong))
                changed = lines.copy()
                changed[3] = bridge.canonical(worker)
                with self.subTest(case=case, failure=changes), self.assertRaises(ValueError) as caught:
                    records.validate({**members, "logs/n01.stderr": b"".join(changed)}, **identity)
                self.assertEqual("slot-worker-allocation", caught.exception.category)
