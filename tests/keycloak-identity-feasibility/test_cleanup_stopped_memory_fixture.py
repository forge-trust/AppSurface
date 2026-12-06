"""Bind stopped-memory cleanup evidence to the failure receipt snapshot."""

import hashlib
import importlib.util
import json
from pathlib import Path
import shutil
from subprocess import CompletedProcess
import tempfile
import time
import unittest
from unittest.mock import Mock, patch


def load_cleanup_module():
    path = Path(__file__).with_name("cleanup-stopped-memory-fixture.py")
    spec = importlib.util.spec_from_file_location("cleanup_stopped_memory_fixture", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class StoppedMemoryCleanupReceiptTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.cleanup = load_cleanup_module()

    def create_fixture(self, root):
        run_id = "a" * 32
        daemon_id = "fixture-daemon"
        image_id = "sha256:" + "b" * 64
        resource_name = "appsurface-issue888-memory-" + run_id
        private_input = root / "private-input.json"
        private_input.write_text("synthetic private input\n")
        (root / "active.json").write_text(json.dumps({
            "ownerId": run_id,
            "daemonId": daemon_id,
            "name": resource_name,
        }))

        members = []
        for index, suffix in enumerate(("", "-worker", "-web", "-foreign")):
            members.append(({
                "name": resource_name + suffix,
                "root": str(root),
                "runId": run_id,
                "daemonId": daemon_id,
                "imageId": image_id,
            }, "container-" + str(index)))

        observation = {
            "injectObserverFailure": True,
            "config": {
                "root": str(root),
                "privateInput": str(private_input),
                "name": resource_name,
                "runId": run_id,
                "daemonId": daemon_id,
                "imageId": image_id,
            },
            "resources": members,
        }
        (root / "stopped-observation.json").write_text(json.dumps(observation))

        original = json.dumps({
            "passed": False,
            "workerAnchor": "synthetic-anchor",
            "injectedStopObserverFailure": True,
            "fault": "AssertionError: independent-stop-before-clean",
            "observerResult": {
                "exitCode": 75,
                "code": "InjectedStoppedObservationUnavailable",
                "leaseHeld": True,
                "activeHeld": True,
            },
            "retainedAtObserverFailure": {"active": True, "privateInput": True},
            "runtimeRoot": str(root),
            "daemonId": daemon_id,
        }).encode()
        replacement = b'{"receipt":"replaced after parse"}\n'
        receipt = root / "failed-receipt.json"
        receipt.write_bytes(original)
        evidence = root / "cleanup-evidence"
        return private_input, original, replacement, receipt, evidence

    def stopped_observation(self, root):
        inputs = json.loads((root / "stopped-observation.json").read_text())
        return {
            "independentProcess": True, "leaseHeld": True, "activeHeld": True,
            "states": [{"containerId": identifier, "status": "exited", "pid": 0}
                       for _, identifier in inputs["resources"]],
        }

    def test_copied_observer_starts_without_the_replay_driver_or_worker_reader(self):
        boundary = self.cleanup.boundary
        source = Path(boundary.__file__).parent
        with tempfile.TemporaryDirectory() as temporary:
            copied = Path(temporary)
            for name in ("memory_fixture.py", "replay_environment.py"):
                shutil.copyfile(source / name, copied / name)
            observation = copied / "observation.json"
            observation.write_text(json.dumps({"config": {"root": str(copied / "unqualified")}}))

            with patch.object(boundary, "__file__", str(copied / "memory_fixture.py")):
                result = boundary.run_stopped_observer(observation, time.monotonic() + boundary.STOP_LIMIT)

        self.assertNotEqual(0, result.returncode)
        self.assertIn("ValueError: unqualified observation root", result.stderr)

    def test_replaced_failure_receipt_keeps_digest_of_parsed_bytes(self):
        cleanup = self.cleanup
        with tempfile.TemporaryDirectory(prefix="i888-memory-run-") as temporary:
            root = Path(temporary).resolve()
            _, original, replacement, receipt, evidence = self.create_fixture(root)
            argv = ["cleanup-stopped-memory-fixture.py", "--receipt", str(receipt),
                    "--evidence", str(evidence)]
            docker = Mock()
            docker.run.return_value = CompletedProcess([], 0, "", "")
            result = CompletedProcess([], 0, json.dumps(self.stopped_observation(root)), "")

            def replace_receipt_before_cleanup():
                receipt.write_bytes(replacement)
                return docker

            with patch("sys.argv", argv), patch.object(cleanup.os, "umask"), \
                    patch.object(cleanup.boundary, "MEMORY_FIXTURE_ROOT_PARENT", root.parent), \
                    patch.object(cleanup.boundary, "Docker", side_effect=replace_receipt_before_cleanup), \
                    patch.object(cleanup.boundary, "verify_stopped"), \
                    patch.object(cleanup.boundary.subprocess, "run", return_value=result):
                cleanup.main()

            retained = json.loads((evidence / "retained-at-failure.json").read_text())
            result = json.loads((evidence / "receipt.json").read_text())
            self.assertEqual(hashlib.sha256(original).hexdigest(), retained["originalReceiptSha256"])
            self.assertEqual(retained["originalReceiptSha256"], result["originalReceiptSha256"])
            self.assertEqual(replacement, receipt.read_bytes())
            self.assertEqual({name: hashlib.sha256(Path(cleanup.__file__).with_name(name).read_bytes()).hexdigest()
                              for name in ("cleanup-stopped-memory-fixture.py", "memory_fixture.py", "replay_environment.py")},
                             result["sourceHashes"])
            self.assertTrue(result["activeMarkerRetained"])
            self.assertTrue(result["originalFailurePreserved"])
            self.assertEqual(["container-0", "container-1", "container-2", "container-3"], result["resourcesRemoved"])

    def test_malformed_observer_field_is_rejected_from_independent_receipt(self):
        cleanup = self.cleanup
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            receipt = root / "malformed-receipt.json"
            evidence = root / "cleanup-evidence"
            receipt.write_text(json.dumps({
                "passed": False,
                "workerAnchor": "synthetic-anchor",
                "injectedStopObserverFailure": True,
                "fault": "AssertionError: independent-stop-before-clean",
                "observerResult": {
                    "exitCode": 75,
                    "code": "InjectedStoppedObservationUnavailable",
                    "leaseHeld": False,
                    "activeHeld": True,
                },
                "retainedAtObserverFailure": {"active": True, "privateInput": True},
            }))
            argv = ["cleanup-stopped-memory-fixture.py", "--receipt", str(receipt),
                    "--evidence", str(evidence)]

            with patch("sys.argv", argv), patch.object(cleanup.os, "umask"), \
                    patch.object(cleanup.boundary, "Docker") as docker:
                with self.assertRaisesRegex(ValueError, "expected failed observer fixture"):
                    cleanup.main()

            docker.assert_not_called()
            self.assertFalse(evidence.exists())

    def test_zero_exit_requires_proof_for_every_stopped_container(self):
        cleanup = self.cleanup
        for defect in ("missing lease", "wrong container", "duplicate container", "running container"):
            with self.subTest(defect=defect), tempfile.TemporaryDirectory(prefix="i888-memory-run-") as temporary:
                root = Path(temporary).resolve()
                private_input, _, _, receipt, evidence = self.create_fixture(root)
                observation = self.stopped_observation(root)
                if defect == "missing lease":
                    del observation["leaseHeld"]
                elif defect == "wrong container":
                    observation["states"][0]["containerId"] = "wrong"
                elif defect == "duplicate container":
                    observation["states"][0] = observation["states"][1]
                else:
                    observation["states"][0]["status"] = "running"
                result = CompletedProcess([], 0, json.dumps(observation), "")
                docker = Mock()
                argv = ["cleanup-stopped-memory-fixture.py", "--receipt", str(receipt),
                        "--evidence", str(evidence)]
                with patch("sys.argv", argv), patch.object(cleanup.os, "umask"), \
                        patch.object(cleanup.boundary, "MEMORY_FIXTURE_ROOT_PARENT", root.parent), \
                        patch.object(cleanup.boundary, "Docker", return_value=docker), \
                        patch.object(cleanup.boundary.subprocess, "run", return_value=result):
                    with self.assertRaisesRegex(RuntimeError, "independent cleanup observation unavailable"):
                        cleanup.main()

                docker.run.assert_not_called()
                self.assertTrue(private_input.exists())
                self.assertTrue((root / "active.json").is_file())
                self.assertFalse((evidence / "preclean.json").exists())
                self.assertFalse((evidence / "receipt.json").exists())

    def test_cleanup_expiry_is_checked_against_mock_clock(self):
        cleanup = self.cleanup
        with tempfile.TemporaryDirectory(prefix="i888-memory-run-") as temporary:
            root = Path(temporary).resolve()
            private_input, original, _, receipt, evidence = self.create_fixture(root)
            argv = ["cleanup-stopped-memory-fixture.py", "--receipt", str(receipt),
                    "--evidence", str(evidence)]
            docker = Mock()
            docker.run.return_value = CompletedProcess([], 0, "", "")
            observe = Mock(return_value=CompletedProcess([], 0, json.dumps(self.stopped_observation(root)), ""))

            def clock():
                return 100.0 if private_input.exists() else 130.0

            with patch("sys.argv", argv), patch.object(cleanup.os, "umask"), \
                    patch.object(cleanup.boundary, "MEMORY_FIXTURE_ROOT_PARENT", root.parent), \
                    patch.object(cleanup.time, "monotonic", side_effect=clock), \
                    patch.object(cleanup.boundary, "Docker", return_value=docker), \
                    patch.object(cleanup.boundary, "verify_stopped"), \
                    patch.object(cleanup.boundary.subprocess, "run", observe):
                with self.assertRaisesRegex(TimeoutError, "shared stop deadline exhausted"):
                    cleanup.main()

            self.assertEqual(str(100.0 + cleanup.boundary.STOP_LIMIT), observe.call_args.args[0][-1])
            self.assertEqual(15.0, observe.call_args.kwargs["timeout"])
            self.assertFalse(private_input.exists())
            self.assertEqual({"ownerId": "a" * 32, "daemonId": "fixture-daemon",
                              "name": "appsurface-issue888-memory-" + "a" * 32},
                             json.loads((root / "active.json").read_text()))
            self.assertTrue((evidence / "retained-at-failure.json").is_file())
            self.assertTrue((evidence / "preclean.json").is_file())
            result = json.loads((evidence / "receipt.json").read_text())
            self.assertFalse(result["passed"])
            self.assertTrue(result["activeMarkerRetained"])
            self.assertTrue(result["retainedMarkerUnchanged"])
            self.assertTrue(result["privateInputRemovedAfterObservation"])
            self.assertEqual(["container-0", "container-1", "container-2", "container-3"], result["resourcesRemoved"])
            self.assertEqual(hashlib.sha256(original).hexdigest(), result["originalReceiptSha256"])
            self.assertEqual("verify-cleanup-completion", result["failure"]["step"]["operation"])
            self.assertEqual("TimeoutError", result["failure"]["type"])
            self.assertIsNone(result["failure"]["unconfirmedRemoval"])

    def test_lost_removal_acknowledgement_records_only_confirmed_resources(self):
        cleanup = self.cleanup
        with tempfile.TemporaryDirectory(prefix="i888-memory-run-") as temporary:
            root = Path(temporary).resolve()
            private_input, original, _, receipt, evidence = self.create_fixture(root)
            marker_before = (root / "active.json").read_bytes()
            argv = ["cleanup-stopped-memory-fixture.py", "--receipt", str(receipt),
                    "--evidence", str(evidence)]
            docker = Mock()
            resources = {f"container-{index}" for index in range(4)}
            observed = CompletedProcess([], 0, json.dumps(self.stopped_observation(root)), "")

            def remove_then_respond(*command, **kwargs):
                if command[0] == "rm":
                    resources.remove(command[1])
                    if command[1] == "container-2":
                        raise RuntimeError("lost container removal acknowledgement")
                else:
                    self.assertEqual("ps", command[0])
                return CompletedProcess(command, 0, "", "")

            docker.run.side_effect = remove_then_respond
            with patch("sys.argv", argv), patch.object(cleanup.os, "umask"), \
                    patch.object(cleanup.boundary, "MEMORY_FIXTURE_ROOT_PARENT", root.parent), \
                    patch.object(cleanup.boundary, "Docker", return_value=docker), \
                    patch.object(cleanup.boundary, "verify_stopped"), \
                    patch.object(cleanup.boundary.subprocess, "run", return_value=observed):
                with self.assertRaisesRegex(RuntimeError, "lost container removal acknowledgement"):
                    cleanup.main()

            self.assertEqual({"container-0", "container-1"}, resources)
            self.assertEqual(marker_before, (root / "active.json").read_bytes())
            self.assertTrue(private_input.is_file())
            result = json.loads((evidence / "receipt.json").read_text())
            self.assertFalse(result["passed"])
            self.assertTrue(result["activeMarkerRetained"])
            self.assertTrue(result["retainedMarkerUnchanged"])
            self.assertFalse(result["privateInputRemovedAfterObservation"])
            self.assertEqual(["container-3"], result["resourcesRemoved"])
            self.assertEqual(hashlib.sha256(original).hexdigest(), result["originalReceiptSha256"])
            step = {"operation": "remove-container", "target": "container-2"}
            self.assertEqual(step, result["failure"]["step"])
            self.assertEqual(step, result["failure"]["unconfirmedRemoval"])


if __name__ == "__main__":
    unittest.main()
