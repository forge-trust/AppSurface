"""Protect fixture resources when stopped cleanup cannot establish ownership."""

import fcntl
import hashlib
import importlib.util
import json
import os
from pathlib import Path
from subprocess import CompletedProcess
import tempfile
import unittest
from unittest.mock import patch

from replay_environment import supervised_lease_directory


def load_cleanup_module():
    path = Path(__file__).with_name("cleanup-stopped-normal.py")
    spec = importlib.util.spec_from_file_location("cleanup_stopped_normal", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class CleanupEvidenceReservationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.cleanup = load_cleanup_module()

    def test_occupied_evidence_directory_prevents_docker_and_file_removal(self):
        with tempfile.TemporaryDirectory(prefix="i888-normal-run-") as scratch:
            root = Path(scratch).resolve()
            fixture_file = root / "fixture-input.json"
            fixture_file.write_text("retain fixture input\n")
            receipt = root / "run-receipt.json"
            receipt.write_text(json.dumps({
                "root": str(root),
                "volume": "appsurface-issue888-normal-" + "0" * 32,
                "daemon": "fixture-daemon",
            }))
            evidence = root / "occupied-evidence"
            evidence.mkdir()
            sentinel = evidence / "existing-proof.txt"
            sentinel.write_text("retain existing evidence\n")

            argv = ["cleanup-stopped-normal.py", "--receipt", str(receipt), "--evidence", str(evidence)]
            with patch("sys.argv", argv), patch.object(self.cleanup.os, "umask"), \
                    patch.object(self.cleanup, "FIXTURE_ROOT_PARENT", root.parent), \
                    patch.object(self.cleanup.subprocess, "run") as docker, \
                    patch.object(self.cleanup.shutil, "rmtree") as remove_tree, \
                    patch.object(self.cleanup.Path, "unlink", autospec=True) as unlink:
                with self.assertRaises(FileExistsError):
                    self.cleanup.main()

            docker.assert_not_called()
            remove_tree.assert_not_called()
            unlink.assert_not_called()
            self.assertEqual("retain fixture input\n", fixture_file.read_text())
            self.assertEqual("retain existing evidence\n", sentinel.read_text())
            self.assertEqual(str(root), json.loads(receipt.read_text())["root"])

    def test_cleanup_receipt_binds_original_bytes_when_input_is_replaced(self):
        with tempfile.TemporaryDirectory(prefix="i888-normal-run-") as scratch:
            root = Path(scratch).resolve()
            receipt = root / "run-receipt.json"
            original = json.dumps({
                "root": str(root),
                "volume": "appsurface-issue888-normal-" + "0" * 32,
                "daemon": "fixture-daemon",
            }).encode()
            replacement = b'{"daemon":"replacement"}'
            receipt.write_bytes(original)
            evidence = root / "cleanup-evidence"

            def inspect_fixture(args, **kwargs):
                if args[3] == "info":
                    receipt.write_bytes(replacement)
                    return CompletedProcess(args, 0, "fixture-daemon", "")
                if args[3] == "ps" or args[3:5] == ["volume", "ls"]:
                    return CompletedProcess(args, 0, "", "")
                raise AssertionError(f"unexpected fixture command: {args[3:]}")

            argv = ["cleanup-stopped-normal.py", "--receipt", str(receipt), "--evidence", str(evidence)]
            with patch("sys.argv", argv), patch.object(self.cleanup.os, "umask"), \
                    patch.object(self.cleanup, "FIXTURE_ROOT_PARENT", root.parent), \
                    patch.object(self.cleanup.subprocess, "run", side_effect=inspect_fixture):
                self.cleanup.main()

            result = json.loads((evidence / "receipt.json").read_text())
            self.assertEqual(hashlib.sha256(original).hexdigest(), result["originalReceiptSha256"])
            self.assertEqual(result["originalReceiptSha256"], result["originalReceiptUnchanged"])
            self.assertEqual(replacement, receipt.read_bytes())

    def test_run_directory_resolution_rejects_parent_traversal(self):
        with tempfile.TemporaryDirectory() as temporary:
            parent = Path(temporary).resolve()
            root = parent / "fixture"
            root.mkdir()
            owner = "a" * 32
            with self.assertRaisesRegex(ValueError, "owner record changed"):
                self.cleanup.resolve_run_directory(root, owner, str(root / ".." / "outside" / owner))
            valid = root / owner
            valid.mkdir()
            self.assertEqual(valid, self.cleanup.resolve_run_directory(root, owner, str(valid)))


class CleanupLeaseTests(unittest.TestCase):
    FIRST_CONTAINER_ID = "a" * 64
    SECOND_CONTAINER_ID = "b" * 64

    @classmethod
    def setUpClass(cls):
        cls.cleanup = load_cleanup_module()

    def setUp(self):
        scratch = tempfile.TemporaryDirectory(prefix="i888-normal-run-")
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.daemon = "fixture-daemon"
        self.volume = "appsurface-issue888-normal-" + "1" * 32
        lease = supervised_lease_directory(self.root / "leases", self.daemon, self.volume)
        lease.mkdir(parents=True)
        self.lock = lease / "owner.lock"
        self.lock.touch()
        self.marker = lease / "active.json"
        self.receipt = self.root / "run-receipt.json"
        metadata = {"Name": self.volume, "CreatedAt": "2026-11-30T12:00:00Z", "Mountpoint": "/fixture/volume"}
        self.identity = {**metadata, "Root": {"Inode": 42}}
        self.observation = {"leaseHeld": True, "activeHeld": True, "volumeIdentity": self.identity}
        self.inspected_volume = {**metadata, "Driver": "local", "Scope": "local", "Options": None}
        self.write_receipt([{"preclean": self.observation}])
        self.evidence = self.root / "cleanup-evidence"
        self.removals = []

    def write_receipt(self, cases, **extra):
        self.receipt.write_text(json.dumps({
            "root": str(self.root), "volume": self.volume, "daemon": self.daemon, "cases": cases, **extra,
        }))

    def docker(self, args, **kwargs):
        command = args[3:]
        if command[0] == "info":
            output = self.daemon
        elif command[0] == "ps":
            output = ""
        elif command[:2] == ["volume", "ls"]:
            output = self.volume
        elif command[:2] == ["volume", "inspect"]:
            output = json.dumps([self.inspected_volume])
        elif command[0] == "rm" or command[:2] == ["volume", "rm"]:
            self.removals.append(command)
            output = ""
        else:
            raise AssertionError(f"unexpected fixture command: {command}")
        return CompletedProcess(args, 0, output, "")

    def run_cleanup(self, docker=None):
        argv = ["cleanup-stopped-normal.py", "--receipt", str(self.receipt), "--evidence", str(self.evidence)]
        with patch("sys.argv", argv), patch.object(self.cleanup.os, "umask"), \
                patch.object(self.cleanup, "FIXTURE_ROOT_PARENT", self.root.parent), \
                patch.object(self.cleanup.subprocess, "run", side_effect=docker or self.docker):
            self.cleanup.main()

    def test_receipt_published_after_reservation_is_preserved(self):
        published = self.evidence / "receipt.json"
        original = b'{"passed":false,"fixture":"existing"}'

        def inventory(args, **kwargs):
            if args[3] == "info":
                published.write_bytes(original)
            if args[3:5] == ["volume", "ls"]:
                return CompletedProcess(args, 0, "", "")
            return self.docker(args, **kwargs)

        with self.assertRaises(FileExistsError):
            self.run_cleanup(inventory)

        self.assertEqual(original, published.read_bytes())
        self.assertEqual([published], list(self.evidence.iterdir()))
        self.assertEqual([], self.removals)

    def test_recorded_daemon_must_match_live_daemon_before_cleanup(self):
        commands = []

        def inventory(args, **_kwargs):
            commands.append(args[3:])
            return CompletedProcess(args, 0, "different-daemon", "")

        with self.assertRaisesRegex(ValueError, "daemon changed"):
            self.run_cleanup(inventory)

        self.assertEqual([["info", "--format", "{{.ID}}"]], commands)
        self.assertEqual([], self.removals)

    def test_command_deadline_keeps_timeout_cap_and_diagnostic(self):
        commands = []

        def inventory(args, **kwargs):
            commands.append((args[3:], kwargs["timeout"]))
            return self.docker(args, **kwargs)

        with patch.object(self.cleanup.time, "monotonic", side_effect=[100.0, 100.0, 130.0]):
            with self.assertRaisesRegex(TimeoutError, "^fixture cleanup deadline$"):
                self.run_cleanup(inventory)

        self.assertEqual([(["info", "--format", "{{.ID}}"], 8)], commands)
        self.assertEqual([], self.removals)
        self.assertFalse((self.evidence / "receipt.json").exists())

    def test_failed_removal_reports_an_already_absent_marker_as_unchanged(self):
        def inventory(args, **kwargs):
            if args[3:5] == ["volume", "rm"]:
                return CompletedProcess(args, 1, "", "")
            return self.docker(args, **kwargs)

        with self.assertRaisesRegex(RuntimeError, "fixture inventory unavailable"):
            self.run_cleanup(inventory)

        result = json.loads((self.evidence / "receipt.json").read_text())
        self.assertFalse(result["passed"])
        self.assertFalse(result["activeMarkerRetained"])
        self.assertTrue(result["retainedMarkerUnchanged"])
        self.assertEqual({"operation": "remove-volume", "target": self.volume},
                         result["failure"]["unconfirmedRemoval"])

    def test_marker_published_before_lease_acquisition_blocks_removal(self):
        marker_bytes = json.dumps({"OwnerProcess": {"Pid": os.getpid()}}).encode()
        flock = fcntl.flock

        def publish_then_lock(held, operation):
            self.marker.write_bytes(marker_bytes)
            flock(held, operation)

        with patch.object(self.cleanup.fcntl, "flock", side_effect=publish_then_lock):
            with self.assertRaisesRegex(ValueError, "owner PID live or reused"):
                self.run_cleanup()

        self.assertEqual([], self.removals)
        self.assertEqual(marker_bytes, self.marker.read_bytes())
        self.assertFalse((self.evidence / "receipt.json").exists())

    def test_missing_lease_blocks_volume_removal(self):
        self.lock.unlink()

        with self.assertRaisesRegex(ValueError, "fixture cleanup requires the owner lock"):
            self.run_cleanup()

        self.assertEqual([], self.removals)
        self.assertFalse((self.evidence / "receipt.json").exists())

    def test_missing_lease_preserves_private_inputs_when_volume_is_absent(self):
        self.lock.unlink()
        case = self.root / "case"
        private = case / "private"
        private.mkdir(parents=True)
        (case / "input.json").write_text("{}")
        (private / "fixture-input.json").write_text("synthetic fixture input")
        browser = case / "browser-private.json"
        browser.write_text("synthetic browser input")

        def empty_volume_inventory(args, **kwargs):
            if args[3:5] == ["volume", "ls"]:
                return CompletedProcess(args, 0, "", "")
            return self.docker(args, **kwargs)

        with self.assertRaisesRegex(ValueError, "fixture cleanup requires the owner lock"):
            self.run_cleanup(empty_volume_inventory)

        self.assertEqual("synthetic fixture input", (private / "fixture-input.json").read_text())
        self.assertEqual("synthetic browser input", browser.read_text())
        self.assertEqual([], self.removals)

    def test_rechecks_marker_before_removing_volume(self):
        marker_bytes = json.dumps({"OwnerProcess": {"Pid": os.getpid()}}).encode()

        def publish_during_inventory(args, **kwargs):
            if args[3:5] == ["volume", "inspect"]:
                self.marker.write_bytes(marker_bytes)
            return self.docker(args, **kwargs)

        with self.assertRaisesRegex(ValueError, "retained marker changed"):
            self.run_cleanup(publish_during_inventory)

        self.assertEqual([], self.removals)
        self.assertEqual(marker_bytes, self.marker.read_bytes())

    def test_replaced_lock_cannot_authorize_volume_removal(self):
        replacement = self.root / "replacement.lock"
        replacement.touch()

        def replace_during_inventory(args, **kwargs):
            if args[3:5] == ["volume", "inspect"]:
                replacement.replace(self.lock)
            return self.docker(args, **kwargs)

        with self.assertRaisesRegex(ValueError, "fixture owner lock changed"):
            self.run_cleanup(replace_during_inventory)

        self.assertEqual([], self.removals)

    def assert_unverified_container_blocks_cleanup(self, state_overrides):
        owner = "2" * 32
        run = self.root / owner
        private = run / "private-fixture"
        private.mkdir(parents=True)
        (private / "input.json").write_text("{}")
        case = self.root / "case"
        case.mkdir()
        (case / "registration.json").write_text(json.dumps({"OwnerId": owner, "RunDirectory": str(run)}))
        inspected = []

        def inventory(args, **kwargs):
            command = args[3:]
            if command == ["ps", "-aq", "--no-trunc", "--filter", f"label=appsurface.run={owner}"]:
                return CompletedProcess(args, 0, f"{self.FIRST_CONTAINER_ID}\n{self.SECOND_CONTAINER_ID}\n", "")
            if command[0] == "inspect":
                container_id = command[1]
                inspected.append(container_id)
                state = {"Running": False, "Paused": False, "Restarting": False, "Pid": 0, "Status": "exited"}
                if container_id == self.SECOND_CONTAINER_ID:
                    state.update(state_overrides)
                details = {
                    "Id": container_id,
                    "Name": f"/appsurface-owned-{owner}-{container_id}",
                    "Config": {"Labels": {"appsurface.run": owner}},
                    "State": state,
                    "HostConfig": {"Privileged": False, "RestartPolicy": {"Name": "no"}},
                    "Mounts": [{"Type": "volume", "Name": self.volume}],
                }
                return CompletedProcess(args, 0, json.dumps([details]), "")
            return self.docker(args, **kwargs)

        with self.assertRaisesRegex(ValueError, "container is not definitely stopped"):
            self.run_cleanup(inventory)

        self.assertEqual([self.FIRST_CONTAINER_ID, self.SECOND_CONTAINER_ID], inspected)
        self.assertEqual([], self.removals)
        self.assertTrue((private / "input.json").is_file())
        self.assertFalse((self.evidence / "receipt.json").exists())

    def test_running_container_blocks_removal_of_preceding_stopped_container(self):
        self.assert_unverified_container_blocks_cleanup({"Running": True, "Pid": 42, "Status": "running"})

    def test_boolean_pid_blocks_removal_of_preceding_stopped_container(self):
        self.assert_unverified_container_blocks_cleanup({"Pid": False})

    def test_short_container_id_blocks_cleanup_before_inspect(self):
        owner = "2" * 32
        private = self.root / owner / "private-fixture"
        private.mkdir(parents=True)
        case = self.root / "case"
        case.mkdir()
        (case / "registration.json").write_text(json.dumps({"OwnerId": owner, "RunDirectory": str(private.parent)}))

        def short_inventory(args, **kwargs):
            if args[3] == "ps":
                return CompletedProcess(args, 0, self.FIRST_CONTAINER_ID[:12], "")
            return self.docker(args, **kwargs)

        with self.assertRaisesRegex(ValueError, "fixture cleanup requires a full container ID"):
            self.run_cleanup(short_inventory)

        self.assertEqual([], self.removals)
        self.assertTrue(private.is_dir())
        self.assertFalse((self.evidence / "receipt.json").exists())

    def run_partial_cleanup_and_retry(self, failing_command):
        owner = "2" * 32
        run = self.root / owner
        case = self.root / "case"
        case.mkdir()
        (case / "registration.json").write_text(json.dumps({"OwnerId": owner, "RunDirectory": str(run)}))
        container_ids = [self.FIRST_CONTAINER_ID, self.SECOND_CONTAINER_ID]
        volume_present = True
        fail_once = True
        marker_bytes = json.dumps({"OwnerProcess": {"Pid": 123}, "Volume": self.identity}).encode()
        self.marker.write_bytes(marker_bytes)
        original_digest = hashlib.sha256(self.receipt.read_bytes()).hexdigest()

        def inventory(args, **kwargs):
            nonlocal volume_present, fail_once
            command = args[3:]
            if fail_once and command == failing_command:
                fail_once = False
                if command[:2] == ["volume", "rm"]:
                    volume_present = False  # Docker applied this removal before losing the acknowledgement.
                return CompletedProcess(args, 1, "", "")
            if command[0] == "ps":
                return CompletedProcess(args, 0, "\n".join(container_ids), "")
            if command[0] == "inspect":
                container_id = command[1]
                self.assertIn(container_id, container_ids)
                details = {
                    "Id": container_id,
                    "Name": f"/appsurface-owned-{owner}-{container_id}",
                    "Config": {"Labels": {"appsurface.run": owner}},
                    "State": {"Running": False, "Paused": False, "Restarting": False, "Pid": 0, "Status": "exited"},
                    "HostConfig": {"Privileged": False, "RestartPolicy": {"Name": "no"}},
                    "Mounts": [{"Type": "volume", "Name": self.volume}],
                }
                return CompletedProcess(args, 0, json.dumps([details]), "")
            if command[0] == "rm":
                container_ids.remove(command[1])
            if command[:2] == ["volume", "ls"] and not volume_present:
                return CompletedProcess(args, 0, "", "")
            if command[:2] == ["volume", "rm"]:
                self.assertTrue(volume_present)
                volume_present = False
            return self.docker(args, **kwargs)

        with patch.object(self.cleanup.os, "kill", side_effect=ProcessLookupError):
            with self.assertRaisesRegex(RuntimeError, "fixture inventory unavailable"):
                self.run_cleanup(inventory)
            failure = json.loads((self.evidence / "receipt.json").read_text())
            self.assertFalse(failure["passed"])
            self.assertFalse(failure["volumeRemoved"])
            self.assertTrue(failure["activeMarkerRetained"])
            self.assertTrue(failure["retainedMarkerUnchanged"])
            self.assertEqual(original_digest, failure["originalReceiptSha256"])
            self.assertEqual(failure["originalReceiptSha256"], failure["originalReceiptUnchanged"])
            self.assertEqual(marker_bytes, self.marker.read_bytes())

            self.evidence = self.root / "retry-evidence"
            self.run_cleanup(inventory)
            retry = json.loads((self.evidence / "receipt.json").read_text())

        self.assertTrue(retry["passed"])
        self.assertEqual(original_digest, retry["originalReceiptSha256"])
        self.assertEqual(retry["originalReceiptSha256"], retry["originalReceiptUnchanged"])
        self.assertEqual(marker_bytes, self.marker.read_bytes())
        self.assertEqual([], container_ids)
        self.assertFalse(volume_present)
        return failure, retry

    def test_failed_second_container_removal_records_first_and_retries_remaining(self):
        failure, retry = self.run_partial_cleanup_and_retry(["rm", self.SECOND_CONTAINER_ID])

        self.assertEqual([self.FIRST_CONTAINER_ID], [item["id"] for item in failure["containersRemoved"]])
        step = {"operation": "remove-container", "target": self.SECOND_CONTAINER_ID}
        self.assertEqual(step, failure["failure"]["step"])
        self.assertEqual(step, failure["failure"]["unconfirmedRemoval"])
        self.assertEqual([self.SECOND_CONTAINER_ID], [item["id"] for item in retry["containersRemoved"]])
        self.assertTrue(retry["volumeRemoved"])

    def test_marker_guard_refusal_records_prior_removal_without_dispatching_next(self):
        owner = "2" * 32
        run = self.root / owner
        case = self.root / "case"
        case.mkdir()
        (case / "registration.json").write_text(json.dumps({"OwnerId": owner, "RunDirectory": str(run)}))
        container_ids = [self.FIRST_CONTAINER_ID, self.SECOND_CONTAINER_ID]
        original_marker = json.dumps({"OwnerProcess": {"Pid": 123}, "Volume": self.identity}).encode()
        replacement_marker = b'{"OwnerProcess":{"Pid":123},"Volume":{"Name":"replacement"}}'
        self.marker.write_bytes(original_marker)
        dispatched_removals = []

        def inventory(args, **kwargs):
            command = args[3:]
            if command[0] == "rm" or command[:2] == ["volume", "rm"]:
                dispatched_removals.append(command)
            if command == ["ps", "-aq", "--no-trunc", "--filter", f"label=appsurface.run={owner}"]:
                return CompletedProcess(args, 0, "\n".join(container_ids), "")
            if command[0] == "inspect":
                container_id = command[1]
                details = {
                    "Id": container_id,
                    "Name": f"/appsurface-owned-{owner}-{container_id}",
                    "Config": {"Labels": {"appsurface.run": owner}},
                    "State": {"Running": False, "Paused": False, "Restarting": False, "Pid": 0, "Status": "exited"},
                    "HostConfig": {"Privileged": False, "RestartPolicy": {"Name": "no"}},
                    "Mounts": [{"Type": "volume", "Name": self.volume}],
                }
                return CompletedProcess(args, 0, json.dumps([details]), "")
            if command[0] == "rm":
                self.assertEqual(self.FIRST_CONTAINER_ID, command[1])
                container_ids.remove(command[1])
                self.marker.write_bytes(replacement_marker)
                return CompletedProcess(args, 0, "", "")
            return self.docker(args, **kwargs)

        with patch.object(self.cleanup.os, "kill", side_effect=ProcessLookupError):
            with self.assertRaisesRegex(ValueError, "retained marker changed"):
                self.run_cleanup(inventory)

        failure = json.loads((self.evidence / "receipt.json").read_text())
        refused_step = {"operation": "remove-container", "target": self.SECOND_CONTAINER_ID}
        self.assertFalse(failure["passed"])
        self.assertEqual([self.FIRST_CONTAINER_ID], [item["id"] for item in failure["containersRemoved"]])
        self.assertEqual(refused_step, failure["failure"]["step"])
        self.assertIsNone(failure["failure"]["unconfirmedRemoval"])
        self.assertTrue(failure["activeMarkerRetained"])
        self.assertFalse(failure["retainedMarkerUnchanged"])
        self.assertEqual(replacement_marker, self.marker.read_bytes())
        self.assertEqual([["rm", self.FIRST_CONTAINER_ID]], dispatched_removals)

    def test_failed_volume_acknowledgement_is_unconfirmed_and_retry_rechecks_inventory(self):
        failure, retry = self.run_partial_cleanup_and_retry(["volume", "rm", self.volume])

        self.assertEqual([self.FIRST_CONTAINER_ID, self.SECOND_CONTAINER_ID],
                         [item["id"] for item in failure["containersRemoved"]])
        step = {"operation": "remove-volume", "target": self.volume}
        self.assertEqual(step, failure["failure"]["step"])
        self.assertEqual(step, failure["failure"]["unconfirmedRemoval"])
        self.assertEqual([], retry["containersRemoved"])
        self.assertFalse(retry["volumeRemoved"])

    def test_removes_matching_volume_under_lease_after_marker_clear(self):
        def verify_held_lease(args, **kwargs):
            if args[3:5] == ["volume", "rm"]:
                with self.lock.open("r+b") as contender:
                    with self.assertRaises(BlockingIOError):
                        fcntl.flock(contender, fcntl.LOCK_EX | fcntl.LOCK_NB)
            return self.docker(args, **kwargs)

        self.run_cleanup(verify_held_lease)

        self.assertEqual([["volume", "rm", self.volume]], self.removals)
        result = json.loads((self.evidence / "receipt.json").read_text())
        self.assertTrue(result["volumeRemoved"])
        self.assertTrue(result["retainedMarkerUnchanged"])
        self.assertFalse(result["activeMarkerRetained"])

    def test_retains_same_name_replacement_volume_after_marker_clear(self):
        self.inspected_volume["CreatedAt"] = "2026-11-30T12:01:00Z"

        with self.assertRaisesRegex(ValueError, "volume metadata changed"):
            self.run_cleanup()

        self.assertEqual([], self.removals)
        self.assertFalse((self.evidence / "receipt.json").exists())

    def bind_inventory(self, source, *, volume_present=True, replace_on_recheck=False):
        owner = "2" * 32
        run = self.root / owner
        run.mkdir()
        case = self.root / "case"
        case.mkdir()
        (case / "registration.json").write_text(json.dumps({"OwnerId": owner, "RunDirectory": str(run)}))
        inspections = 0

        def inventory(args, **kwargs):
            nonlocal inspections
            command = args[3:]
            if command == ["ps", "-aq", "--no-trunc", "--filter", f"label=appsurface.run={owner}"]:
                return CompletedProcess(args, 0, self.FIRST_CONTAINER_ID, "")
            if command[0] == "inspect":
                details = {
                    "Id": self.FIRST_CONTAINER_ID,
                    "Name": f"/appsurface-owned-{owner}-worker",
                    "Config": {"Labels": {"appsurface.run": owner}},
                    "State": {"Running": False, "Paused": False, "Restarting": False, "Pid": 0, "Status": "exited"},
                    "HostConfig": {"Privileged": False, "RestartPolicy": {"Name": "no"}},
                    "Mounts": [{"Type": "bind", "Source": source}],
                }
                return CompletedProcess(args, 0, json.dumps([details]), "")
            if command[:2] == ["volume", "ls"] and not volume_present:
                return CompletedProcess(args, 0, "", "")
            if command[:2] == ["volume", "inspect"]:
                inspections += 1
                if replace_on_recheck and inspections > 1:
                    self.inspected_volume["CreatedAt"] = "replacement"
            return self.docker(args, **kwargs)

        return inventory

    def test_matching_nondefault_volume_bind_is_verified_before_removal(self):
        self.run_cleanup(self.bind_inventory(self.identity["Mountpoint"]))

        self.assertEqual([["rm", self.FIRST_CONTAINER_ID], ["volume", "rm", self.volume]], self.removals)

    def test_differing_volume_bind_is_rejected(self):
        with self.assertRaisesRegex(ValueError, "foreign bind mount"):
            self.run_cleanup(self.bind_inventory(f"/var/lib/docker/volumes/{self.volume}/_data"))
        self.assertEqual([], self.removals)

    def test_absent_volume_cannot_authorize_external_bind(self):
        with self.assertRaisesRegex(ValueError, "volume-backed bind has no live volume"):
            self.run_cleanup(self.bind_inventory(self.identity["Mountpoint"], volume_present=False))
        self.assertEqual([], self.removals)

    def test_volume_identity_is_rechecked_before_volume_removal(self):
        with self.assertRaisesRegex(ValueError, "volume metadata changed"):
            self.run_cleanup(self.bind_inventory(self.identity["Mountpoint"], replace_on_recheck=True))
        self.assertEqual([["rm", self.FIRST_CONTAINER_ID]], self.removals)

    def test_retains_volume_without_a_recorded_identity(self):
        self.write_receipt([{"preclean": None}])

        with self.assertRaisesRegex(ValueError, "fixture volume identity was not recorded"):
            self.run_cleanup()

        self.assertEqual([], self.removals)

    def test_retains_volume_when_observer_did_not_hold_the_marker(self):
        self.write_receipt([{"preclean": {**self.observation, "activeHeld": False}}])

        with self.assertRaisesRegex(ValueError, "unqualified stopped volume observation"):
            self.run_cleanup()

        self.assertEqual([], self.removals)

    def test_retained_marker_with_volume_identity_can_qualify_cleanup(self):
        self.write_receipt([{"preclean": None}])
        marker_bytes = json.dumps({"OwnerProcess": {"Pid": 123}, "Volume": self.identity}).encode()
        self.marker.write_bytes(marker_bytes)
        with patch.object(self.cleanup.os, "kill", side_effect=ProcessLookupError):
            self.run_cleanup()

        self.assertEqual([["volume", "rm", self.volume]], self.removals)
        self.assertEqual(marker_bytes, self.marker.read_bytes())

    def test_retains_volume_when_marker_conflicts_with_receipt(self):
        replaced = {**self.identity, "Root": {"Inode": 43}}
        marker_bytes = json.dumps({"OwnerProcess": {"Pid": 123}, "Volume": replaced}).encode()
        self.marker.write_bytes(marker_bytes)
        with patch.object(self.cleanup.os, "kill", side_effect=ProcessLookupError):
            with self.assertRaisesRegex(ValueError, "conflicting recorded volume identities"):
                self.run_cleanup()

        self.assertEqual([], self.removals)
        self.assertEqual(marker_bytes, self.marker.read_bytes())

    def test_legacy_bootstrap_can_qualify_volume_with_its_saved_label_and_creation_time(self):
        label = "legacy-fixture-label"
        self.inspected_volume["Labels"] = {"appsurface.issue888.legacy": label}
        self.write_receipt([], passed=True, fixture="legacy-uid1000", legacyBootstrap={
            "volume": self.volume, "label": label, "createdAt": self.identity["CreatedAt"], "activeCleared": True,
        })

        self.run_cleanup()

        self.assertEqual([["volume", "rm", self.volume]], self.removals)


if __name__ == "__main__":
    unittest.main()
