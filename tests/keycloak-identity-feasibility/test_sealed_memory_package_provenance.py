"""Verify worker-anchor replay binds the preparation receipt and archive snapshots."""

import contextlib
import hashlib
import importlib.util
import io
import json
from pathlib import Path
from subprocess import CompletedProcess
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch
from zipfile import ZipFile

from replay_environment import prepared_file_manifest
from worker_payload import PURE_LIBRARY, WORKER_ENTRYPOINT_FILES, WORKER_PREFIX, WORKER_RUNTIME_CONFIG


SCRIPT_DIRECTORY = Path(__file__).resolve().parent
SCRIPT = SCRIPT_DIRECTORY / "run-sealed-memory.py"


class SealedMemoryPackageProvenanceTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        spec = importlib.util.spec_from_file_location("run_sealed_memory", SCRIPT)
        cls.runner = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.runner)

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.fixture_parent = Path(temporary.name).resolve()
        self.prepared = self.fixture_parent / "i888-memory-prepared-fixture"
        code = self.prepared / "code"
        source = self.prepared / "source"
        code.mkdir(parents=True)
        source.mkdir()
        (source / "Program.cs").write_bytes((SCRIPT_DIRECTORY / "memory-library-probe/Program.cs").read_bytes())

        self.assembly = "ForgeTrust.AppSurface.Auth.Keycloak.Tests"
        self.reader = code / (self.assembly + ".dll")
        self.reader.write_bytes(b"synthetic compiled reader")
        (code / (self.assembly + ".deps.json")).write_text(json.dumps({
            "libraries": {self.assembly + "/1.0.0": {}}
        }))
        self.reader_runtimeconfig = code / (self.assembly + ".runtimeconfig.json")
        self.reader_runtimeconfig.write_text("{}")
        self.closure = {name: name.encode() for name in WORKER_ENTRYPOINT_FILES}
        self.closure[PURE_LIBRARY] = b"synthetic pure library"
        for name, data in self.closure.items():
            (code / name).write_bytes(data)

        self.package_path = self.prepared / "pure.nupkg"
        with ZipFile(self.package_path, "w") as package:
            package.writestr("lib/net10.0/" + PURE_LIBRARY, self.closure[PURE_LIBRARY])

        self.adapter_path = self.prepared / "adapter.nupkg"
        self.preparation_path = self.prepared / "preparation.json"
        self.evidence = self.prepared / "evidence"
        self.docker = Mock()
        self.docker.daemon.return_value = "fixture-daemon"
        self.docker.inspect.return_value = {"Id": "sha256:fixture-image"}
        self.docker.run.side_effect = AssertionError("unexpected Docker command")

    def write_adapter(self, payload):
        with ZipFile(self.adapter_path, "w") as package:
            for name, data in payload.items():
                package.writestr(WORKER_PREFIX + name, data)

    def write_preparation(self, *, passed=True):
        receipt = {
            "schema": 1,
            "kind": "extracted-worker-anchor-preparation",
            "passed": passed,
            "preparedRoot": str(self.prepared),
            "runtimePayload": prepared_file_manifest(self.prepared / "code"),
            "probeSourceSha256": hashlib.sha256((self.prepared / "source/Program.cs").read_bytes()).hexdigest(),
            "packageSha256": hashlib.sha256(self.package_path.read_bytes()).hexdigest(),
            "adapterPackageSha256": hashlib.sha256(self.adapter_path.read_bytes()).hexdigest(),
        }
        data = json.dumps(receipt).encode()
        self.preparation_path.write_bytes(data)
        return hashlib.sha256(data).hexdigest()

    def run_replay(self):
        arguments = [
            str(SCRIPT),
            "--prepared-root", str(self.prepared),
            "--preparation", str(self.preparation_path),
            "--evidence", str(self.evidence),
            "--assembly", self.assembly,
            "--package", str(self.package_path),
            "--adapter-package", str(self.adapter_path),
            "--joined-members",
            "--worker-anchor",
        ]
        with patch.object(self.runner.boundary, "MEMORY_FIXTURE_ROOT_PARENT", self.fixture_parent), \
                patch.object(self.runner.boundary, "Docker", return_value=self.docker), \
                patch.object(self.runner.os, "umask"), patch.object(sys, "argv", arguments), \
                contextlib.redirect_stdout(io.StringIO()):
            result = self.runner.main()
        return result, json.loads((self.evidence / "receipt.json").read_text())

    def test_failure_receipt_keeps_digests_of_archives_used_for_staging(self):
        self.write_adapter(self.closure)
        preparation_sha256 = self.write_preparation()
        package_sha256 = hashlib.sha256(self.package_path.read_bytes()).hexdigest()
        adapter_sha256 = hashlib.sha256(self.adapter_path.read_bytes()).hexdigest()

        def fail_launch(*command):
            self.assertEqual("create", command[0])
            self.package_path.unlink()
            self.adapter_path.write_bytes(b"replacement adapter archive")
            self.preparation_path.write_bytes(b"replacement preparation receipt")
            raise RuntimeError("injected launch failure")

        self.docker.run.side_effect = fail_launch
        result, receipt = self.run_replay()

        self.assertEqual(1, result)
        self.assertFalse(receipt["passed"])
        self.assertEqual("RuntimeError: injected launch failure", receipt["fault"])
        self.assertTrue(receipt["activeMarkerRetained"])
        assertions = {check["name"]: check["passed"] for check in receipt["assertions"]}
        self.assertTrue(assertions["reader-is-extracted-package-byte-for-byte"])
        self.assertTrue(assertions["complete-worker-payload-is-extracted-candidate"])
        self.assertTrue(assertions["runtime-payload-matches-preparation"])
        self.assertTrue(assertions["archive-digests-match-preparation"])
        self.assertEqual(package_sha256, receipt["packageSha256"])
        self.assertEqual(adapter_sha256, receipt["adapterPackageSha256"])
        self.assertEqual(preparation_sha256, receipt["preparationSha256"])
        self.assertFalse(self.package_path.exists())
        self.assertEqual(b"replacement adapter archive", self.adapter_path.read_bytes())

    def test_missing_adapter_runtimeconfig_rejects_before_launch(self):
        # The staged tree still has the runtimeconfig. It cannot supply a missing package member.
        incomplete = self.closure.copy()
        del incomplete[WORKER_RUNTIME_CONFIG]
        self.write_adapter(incomplete)
        self.write_preparation()
        result, receipt = self.run_replay()

        self.docker.run.assert_not_called()
        self.assertEqual(1, result)
        self.assertFalse(receipt["passed"])
        self.assertEqual("ValueError: packed worker is missing entry-point files: " + WORKER_RUNTIME_CONFIG, receipt["fault"])
        self.assertNotIn("complete-worker-payload-is-extracted-candidate",
                         {check["name"] for check in receipt["assertions"] if check["passed"]})

    def test_changed_compiled_reader_rejects_before_launch(self):
        self.write_adapter(self.closure)
        preparation_sha256 = self.write_preparation()
        self.reader.write_bytes(b"changed compiled reader")
        result, receipt = self.run_replay()

        self.docker.run.assert_not_called()
        self.assertEqual(1, result)
        self.assertFalse(receipt["passed"])
        self.assertEqual("ValueError: prepared closure changed", receipt["fault"])
        self.assertEqual(preparation_sha256, receipt["preparationSha256"])

    def test_worker_anchor_launch_declares_each_container_custody_profile(self):
        self.write_adapter(self.closure)
        self.write_preparation()
        self.docker.prefix = ["docker-fixture"]
        anchor_id = "a" * 64
        container_ids = [anchor_id, "worker-id", "web-id", "foreign-id"]
        attachment = Mock()
        attachment.poll.side_effect = [None, 0]
        declarations = []

        def create_container(*command):
            index = len(declarations)
            declarations.append(command)
            if index == 0:
                state_mount = next(value for value in command if value.endswith(",target=/proof/state"))
                state = Path(state_mount.removeprefix("type=bind,source=").removesuffix(",target=/proof/state"))
                run_label = next(value for value in command if value.startswith("appsurface.run="))
                (state / "client-reference.json").write_text(json.dumps({
                    "RunDirectory": str(state), "RunId": run_label.removeprefix("appsurface.run="),
                    "Authority": "https://identity.example/realms/sample", "ClientId": "sample-web",
                    "MemoryIdentity": "synthetic identity",
                }))
            return CompletedProcess(command, 0, container_ids[index], "")

        def read_descriptor(command, **kwargs):
            accepted = command[-1] != "foreign-id"
            observation = {"accepted": accepted, "failureStage": "none" if accepted else "parent-identity"}
            return CompletedProcess(command, 0 if accepted else 20, json.dumps(observation), "")

        self.docker.run.side_effect = create_container
        boundary = self.runner.boundary
        with patch.object(self.runner.subprocess, "Popen", return_value=attachment), \
                patch.object(self.runner.subprocess, "run", side_effect=read_descriptor), \
                patch.object(boundary, "inspect_profile", return_value={}), \
                patch.object(boundary, "verify_stopped"), \
                patch.object(boundary, "stop_owned", side_effect=RuntimeError("injected stop failure")):
            status, receipt = self.run_replay()

        self.assertEqual(1, status)
        self.assertEqual("RuntimeError: injected stop failure", receipt["fault"])
        self.assertTrue(receipt["probe"]["passed"])
        self.assertTrue(receipt["activeMarkerRetained"])
        self.assertEqual(4, len(declarations))
        root = Path(receipt["runtimeRoot"])
        shared_mounts = {
            f"type=bind,source={root / 'code'},target=/proof/code,readonly",
            f"type=bind,source={root / 'state'},target=/proof/state",
            f"type=bind,source={root / 'empty-nuget'},target=/nuget,readonly",
        }
        anchor_name = declarations[0][2]
        for suffix, command in zip(("", "-worker", "-web", "-foreign"), declarations):
            with self.subTest(role=suffix or "anchor"):
                self.assertEqual(("create", "--name", anchor_name + suffix), command[:3])
                self.assertIn("--interactive", command)
                entrypoint = command.index("--entrypoint")
                self.assertEqual(("/usr/share/dotnet/dotnet", boundary.SDK), command[entrypoint + 1:entrypoint + 3])
                mounts = [command[index + 1] for index, value in enumerate(command) if value == "--mount"]
                expected_mounts = shared_mounts
                if not suffix:
                    expected_mounts = shared_mounts | {
                        f"type=bind,source={root / 'private-input.json'},target=/run/appsurface/client-input.json,readonly",
                    }
                self.assertCountEqual(expected_mounts, mounts)
                if suffix in ("-worker", "-web"):
                    self.assertEqual("container:" + anchor_id, command[command.index("--pid") + 1])
                    self.assertNotIn("--init", command)
                else:
                    self.assertIn("--init", command)
                    self.assertNotIn("--pid", command)

    def test_incomplete_reader_with_matching_receipt_rejects_before_launch(self):
        self.write_adapter(self.closure)
        self.reader_runtimeconfig.unlink()
        preparation_sha256 = self.write_preparation()

        result, receipt = self.run_replay()

        self.docker.run.assert_not_called()
        self.assertEqual(1, result)
        self.assertFalse(receipt["passed"])
        self.assertEqual("ValueError: memory reader is missing entry-point files: " + self.reader_runtimeconfig.name,
                         receipt["fault"])
        self.assertEqual(preparation_sha256, receipt["preparationSha256"])

    def test_repacked_archive_with_same_payload_rejects_before_launch(self):
        self.write_adapter(self.closure)
        self.write_preparation()
        with ZipFile(self.adapter_path, "a") as adapter:
            adapter.writestr("package-note.txt", b"changed archive without changing the worker")
        result, receipt = self.run_replay()

        self.docker.run.assert_not_called()
        self.assertEqual(1, result)
        self.assertFalse(receipt["passed"])
        self.assertEqual("AssertionError: archive-digests-match-preparation", receipt["fault"])

    def test_failed_preparation_receipt_rejects_before_launch(self):
        self.write_adapter(self.closure)
        self.write_preparation(passed=False)
        result, receipt = self.run_replay()

        self.docker.run.assert_not_called()
        self.assertEqual(1, result)
        self.assertFalse(receipt["passed"])
        self.assertEqual("AssertionError: successful-preparation-for-exact-root", receipt["fault"])


if __name__ == "__main__":
    unittest.main()
