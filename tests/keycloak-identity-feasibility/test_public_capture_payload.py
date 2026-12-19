"""Check staging, provenance, and cleanup for the Public CaptureAsync replay."""

from contextlib import redirect_stdout
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import shutil
from subprocess import CompletedProcess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch
import warnings
from xml.etree import ElementTree
from zipfile import ZipFile

import replay_environment
from worker_payload import PURE_LIBRARY, WORKER_DEPS_FILE, WORKER_PREFIX, WORKER_RUNTIME_CONFIG


class PublicCapturePayloadTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        script = Path(__file__).with_name("run-public-capture.py")
        spec = importlib.util.spec_from_file_location("run_public_capture", script)
        cls.driver = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.driver)

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.package = self.root / "candidate.nupkg"
        self.evidence = self.root / "evidence"
        self.isolated = self.root / "isolated"

    def run_driver(self, fixture_command):
        self.evidence.mkdir()
        self.isolated.mkdir()
        argv = ["run-public-capture.py", "--package", str(self.package), "--evidence-root", str(self.root)]
        with patch.object(sys, "argv", argv), patch.object(self.driver.os, "umask"), \
                patch.object(self.driver, "docker_endpoint", return_value="unix:///fixture.sock"), \
                patch.object(self.driver.tempfile, "mkdtemp", side_effect=[str(self.evidence), str(self.isolated)]), \
                patch.object(self.driver.subprocess, "run", side_effect=fixture_command), redirect_stdout(io.StringIO()):
            with self.assertRaises(SystemExit) as exit_status:
                self.driver.main()

        self.assertEqual(1, exit_status.exception.code)
        return json.loads((self.evidence / "receipt.json").read_text())

    def write_candidate_package(self):
        with ZipFile(self.package, "w") as archive:
            for member in (PURE_LIBRARY, "BouncyCastle.Cryptography.dll", "ZstdSharp.dll",
                           WORKER_DEPS_FILE, WORKER_RUNTIME_CONFIG):
                archive.writestr(WORKER_PREFIX + member, b"fixture file")

    def container_inspection(self, arguments, container_id, state):
        name = arguments[arguments.index("--name") + 1]
        label = next(value for value in arguments if value.startswith("appsurface.run="))
        return {
            "Id": container_id,
            "Name": "/" + name,
            "Config": {"Labels": {"appsurface.run": label.split("=", 1)[1]}, "Env": []},
            "HostConfig": {"ReadonlyRootfs": True, "Init": True, "NetworkMode": "none",
                           "RestartPolicy": {"Name": "no"}},
            "Mounts": [],
            "State": {"Running": False, "Paused": False, "Restarting": False, "Pid": 0, **state},
        }

    def test_stages_only_worker_files_with_their_relative_paths(self):
        nested = "runtimes/linux-arm64/native/worker.so"
        contents = {nested: b"native fixture", "worker.deps.json": b"fixture manifest"}
        with ZipFile(self.package, "w") as archive:
            for path, data in contents.items():
                archive.writestr(WORKER_PREFIX + path, data)
            archive.writestr("lib/net10.0/Other.dll", b"outside the worker closure")

        target = self.root / "worker"
        checks = {}
        manifest = self.driver.stage_worker_payload(self.package, target, checks.__setitem__)

        self.assertEqual({"safe-package-paths": True}, checks)
        self.assertEqual({name: hashlib.sha256(data).hexdigest() for name, data in contents.items()}, manifest)
        self.assertEqual(b"native fixture", (target / nested).read_bytes())
        self.assertFalse((self.root / "lib").exists())

    def test_driver_rejects_duplicate_worker_entry_before_build_or_launch(self):
        name = WORKER_PREFIX + PURE_LIBRARY
        with ZipFile(self.package, "w") as archive:
            archive.writestr(name, b"first entry")
            with warnings.catch_warnings():
                warnings.simplefilter("ignore", UserWarning)
                archive.writestr(name, b"second entry")
            for member in ("BouncyCastle.Cryptography.dll", "ZstdSharp.dll",
                           WORKER_DEPS_FILE, WORKER_RUNTIME_CONFIG):
                archive.writestr(WORKER_PREFIX + member, b"fixture file")

        def fixture_command(arguments, **kwargs):
            if arguments[0] == "docker":
                self.assertEqual("info", arguments[3])
                return CompletedProcess(arguments, 0, "fixture-daemon", "")
            self.assertEqual(["python3", "-c"], arguments[:2])
            return CompletedProcess(arguments, 0, "held-and-active", "")

        with patch.object(self.driver, "stage_frozen_fixtures") as stage_fixtures:
            receipt = self.run_driver(fixture_command)

        stage_fixtures.assert_not_called()
        self.assertEqual("ValueError: duplicate worker payload entry", receipt["failure"])
        self.assertEqual(hashlib.sha256(self.package.read_bytes()).hexdigest(), receipt["packageSha256"])
        self.assertIn("tests/keycloak-identity-feasibility/worker_payload.py", receipt["sourceHashes"])
        self.assertEqual([], receipt["cases"])
        self.assertFalse((self.evidence / "payload-manifest.json").exists())

    def test_receipt_and_staged_probe_use_the_same_bytes_after_checkout_file_changes(self):
        repository = self.root / "checkout"
        driver_dir = repository / "tests/keycloak-identity-feasibility"
        fixture_dir = driver_dir / "public-capture"
        fixture_dir.mkdir(parents=True)
        driver_path = driver_dir / "run-public-capture.py"
        for path in (driver_path, driver_dir / "replay_environment.py", driver_dir / "worker_payload.py"):
            path.write_text("# Synthetic source file\n")
        shutil.copytree(Path(__file__).with_name("public-capture") / "fixtures", fixture_dir / "fixtures")
        probe = fixture_dir / "PublicCaptureProbe.cs"
        original = b"// original probe\n"
        replacement = b"// replacement probe\n"
        probe.write_bytes(original)

        self.write_candidate_package()

        stage_fixtures = self.driver.stage_frozen_fixtures
        staged = []

        def replace_probe(source, target):
            probe.write_bytes(replacement)
            stage_fixtures(source, target)

        def fixture_command(arguments, **kwargs):
            if arguments[:2] == ["python3", "-c"]:
                return CompletedProcess(arguments, 0, "held-and-active", "")
            if arguments[3] == "info":
                return CompletedProcess(arguments, 0, "fixture-daemon", "")
            if arguments[3] == "ps":
                return CompletedProcess(arguments, 0, "", "")
            self.assertEqual("create", arguments[3])
            staged.append((self.isolated / "probe-source/Program.cs").read_bytes())
            raise RuntimeError("fixture stopped before launching")

        with patch.object(self.driver, "__file__", str(driver_path)), \
                patch.object(self.driver, "stage_frozen_fixtures", side_effect=replace_probe):
            receipt = self.run_driver(fixture_command)

        self.assertEqual("RuntimeError: fixture stopped before launching", receipt["failure"])
        self.assertEqual(replacement, probe.read_bytes())
        self.assertEqual([original], staged)
        self.assertEqual(hashlib.sha256(staged[0]).hexdigest(),
                         receipt["sourceHashes"][probe.relative_to(repository).as_posix()])

    def run_driver_through_restore(self, package_folders):
        self.write_candidate_package()
        identifiers = {"--info": "a" * 64, "restore": "b" * 64}
        containers = {}
        requested_steps = []

        def fixture_command(arguments, **kwargs):
            if arguments[:2] == ["python3", "-c"]:
                return CompletedProcess(arguments, 0, "held-and-active", "")
            action = arguments[3]
            if action == "info":
                output = "fixture-daemon"
            elif action == "create":
                step = arguments[arguments.index("public-capture") + 1]
                requested_steps.append(step)
                if step == "build":
                    raise RuntimeError("test stopped at build creation")
                output = identifiers[step]
                containers[output] = self.container_inspection(
                    arguments, output, {"Status": "exited", "ExitCode": 0})
            elif action == "start":
                if arguments[4] == identifiers["restore"]:
                    config = ElementTree.parse(self.isolated / "probe-source/NuGet.Config")
                    self.assertIsNotNone(config.find("packageSources/clear"))
                    self.assertIsNotNone(config.find("fallbackPackageFolders/clear"))
                    assets = self.isolated / "build/obj/project.assets.json"
                    assets.parent.mkdir()
                    assets.write_text(json.dumps({
                        "project": {"restore": {"sources": {}}}, "libraries": {},
                        "packageFolders": {folder: {} for folder in package_folders},
                    }))
                output = ""
            elif action == "inspect":
                output = json.dumps([containers[arguments[4]]])
            elif action == "top":
                return CompletedProcess(arguments, 1, "", "container is not running")
            elif action in ("logs", "ps", "rm"):
                output = ""
            else:
                self.fail(f"unexpected fixture command: {action}")
            return CompletedProcess(arguments, 0, output, "")

        return self.run_driver(fixture_command), requested_steps

    def test_restore_with_extra_package_folder_withholds_build_despite_zero_exit(self):
        receipt, steps = self.run_driver_through_restore(["/nuget", "/unexpected/fallback"])

        self.assertEqual(["--info", "restore"], steps)
        self.assertEqual("restore", receipt["cases"][-1]["case"])
        self.assertEqual(0, receipt["cases"][-1]["exit"])
        self.assertEqual("ValueError: offline restore recorded unexpected package folders", receipt["failure"])

    def test_verified_restore_allows_build(self):
        receipt, steps = self.run_driver_through_restore(["/nuget"])

        self.assertEqual(["--info", "restore", "build"], steps)
        self.assertIn({"name": "offline-restore-assets-verified", "passed": True}, receipt["assertions"])
        self.assertEqual("RuntimeError: test stopped at build creation", receipt["failure"])

    def cleanup_after_failed_launch(self, failure_at=None, *, state_overrides=None,
                                    post_stop_inspect_overrides=None, census_stdout="", change_marker_at=None,
                                    elapsed_at=None):
        """Exercise the real cleanup path after a mocked launch failure."""
        self.write_candidate_package()
        active = self.evidence / "active.json"
        container_id = "a" * 64
        inspected = {}
        order = []
        remove_tree = shutil.rmtree
        now = 100.0
        clock = SimpleNamespace(monotonic=lambda: now)

        def observe(stage):
            nonlocal now
            order.append(stage)
            if elapsed_at and stage in elapsed_at:
                now = 100.0 + elapsed_at[stage]
            if change_marker_at == stage:
                # Keep the parsed record identical while replacing the published byte snapshot.
                active.write_bytes(active.read_bytes() + b" \n")

        def fixture_command(arguments, **kwargs):
            if arguments[:2] == ["python3", "-c"]:
                self.assertTrue(active.exists())
                observe("stopped observation")
                return CompletedProcess(arguments, 0, "held-and-active", "")

            action = arguments[3]
            if action == "info":
                output = "fixture-daemon"
            elif action == "create":
                inspected.update(self.container_inspection(
                    arguments, container_id, {"Status": "created", **(state_overrides or {})}))
                if change_marker_at == "container creation":
                    observe("container creation")
                output = container_id
            elif action == "inspect":
                output = json.dumps([inspected])
            elif action == "start":
                return CompletedProcess(arguments, 1, "", "fixture launch failed")
            elif action == "stop":
                self.assertEqual(["--time", "3", container_id], arguments[4:])
                self.assertGreater(kwargs["timeout"], 0)
                self.assertLessEqual(kwargs["timeout"], 30)
                order.append("container stop")
                inspected["State"].update(Running=False, Status="exited", Pid=0)
                inspected.update(post_stop_inspect_overrides or {})
                output = ""
            elif action == "top":
                self.assertEqual(container_id, arguments[4])
                self.assertGreater(kwargs["timeout"], 0)
                self.assertLessEqual(kwargs["timeout"], 30)
                observe("process census")
                return CompletedProcess(arguments, 1, census_stdout, "container is not running")
            elif action == "rm":
                self.assertEqual(container_id, arguments[4])
                self.assertEqual(15, kwargs["timeout"])
                self.assertEqual(container_id, json.loads(active.read_text())["containers"][0]["id"])
                observe("container removal")
                if failure_at == "container removal":
                    return CompletedProcess(arguments, 1, "", "fixture removal failed")
                output = ""
            else:
                self.fail(f"unexpected fixture command: {action}")
            return CompletedProcess(arguments, 0, output, "")

        def remove_isolated_directory(path):
            self.assertEqual(self.isolated, path)
            self.assertTrue(active.exists())
            if failure_at == "directory removal":
                order.append("directory removal")
                raise OSError("fixture directory removal failed")
            remove_tree(path)
            observe("directory removal")

        with patch.object(self.driver, "time", clock), patch.object(replay_environment, "time", clock), \
                patch.object(self.driver.shutil, "rmtree", side_effect=remove_isolated_directory):
            receipt = self.run_driver(fixture_command)

        self.assertEqual("failed", receipt["status"])
        return receipt, order, active

    def test_cleanup_retains_fixture_when_post_stop_inspect_has_a_different_owner(self):
        receipt, order, active = self.cleanup_after_failed_launch(
            state_overrides={"Running": True, "Status": "running", "Pid": 42},
            post_stop_inspect_overrides={"Config": {"Labels": {"appsurface.run": "other-run"}}},
        )

        self.assertEqual(["container stop"], order)
        self.assertIn("cleanup:ValueError: container inspect lacks the exact ID, recorded owner, or state",
                      receipt["failure"])
        self.assertFalse(receipt["cleaned"])
        self.assertTrue(self.isolated.is_dir())
        self.assertTrue(active.exists())

    def test_cleanup_retains_fixture_when_container_has_a_pid(self):
        receipt, order, active = self.cleanup_after_failed_launch(state_overrides={"Pid": 42})

        self.assertEqual([], order)
        self.assertIn("runtime-facts:stopped-before-clean", receipt["failure"])
        self.assertFalse(receipt["cleaned"])
        self.assertTrue(self.isolated.is_dir())
        self.assertTrue(active.exists())

    def test_cleanup_retains_fixture_when_census_contains_processes(self):
        receipt, order, active = self.cleanup_after_failed_launch(census_stdout="PID\n42\n")

        self.assertEqual(["process census"], order)
        self.assertIn("runtime-facts:stopped-process-census", receipt["failure"])
        self.assertFalse(receipt["cleaned"])
        self.assertTrue(self.isolated.is_dir())
        self.assertTrue(active.exists())

    def test_changed_marker_during_create_is_not_overwritten_by_container_id(self):
        receipt, order, active = self.cleanup_after_failed_launch(change_marker_at="container creation")

        self.assertEqual(["container creation", "process census", "stopped observation"], order)
        self.assertTrue(receipt["failure"].startswith("RuntimeError: active record changed"))
        self.assertFalse(receipt["cleaned"])
        self.assertTrue(self.isolated.is_dir())
        retained = active.read_bytes()
        self.assertTrue(retained.endswith(b" \n"))
        self.assertIsNone(json.loads(retained)["containers"][0]["id"])
        self.assertEqual({active}, set(active.parent.glob("active*")))

    def test_changed_marker_after_stopped_observation_blocks_all_cleanup(self):
        receipt, order, active = self.cleanup_after_failed_launch(change_marker_at="stopped observation")

        self.assertEqual(["process census", "stopped observation"], order)
        self.assertIn("cleanup:RuntimeError: active record changed", receipt["failure"])
        self.assertFalse(receipt["cleaned"])
        self.assertTrue(self.isolated.is_dir())
        self.assertTrue(active.read_bytes().endswith(b" \n"))

    def test_changed_marker_during_container_removal_blocks_private_directory_cleanup(self):
        receipt, order, active = self.cleanup_after_failed_launch(change_marker_at="container removal")

        self.assertEqual(["process census", "stopped observation", "container removal"], order)
        self.assertIn("cleanup:RuntimeError: active record changed", receipt["failure"])
        self.assertFalse(receipt["cleaned"])
        self.assertTrue(self.isolated.is_dir())
        self.assertTrue(active.read_bytes().endswith(b" \n"))

    def test_changed_marker_during_private_directory_removal_blocks_marker_clear(self):
        receipt, order, active = self.cleanup_after_failed_launch(change_marker_at="directory removal")

        self.assertEqual(["process census", "stopped observation", "container removal", "directory removal"], order)
        self.assertIn("cleanup:RuntimeError: active record changed", receipt["failure"])
        self.assertFalse(receipt["cleaned"])
        self.assertTrue(receipt["privateRootRemoved"])
        self.assertTrue(active.read_bytes().endswith(b" \n"))

    def test_container_removal_failure_retains_marker_and_reports_incomplete_cleanup(self):
        receipt, order, active = self.cleanup_after_failed_launch("container removal")

        self.assertEqual(["process census", "stopped observation", "container removal"], order)
        self.assertIn("cleanup:RuntimeError", receipt["failure"])
        self.assertFalse(receipt["cleaned"])
        self.assertFalse(receipt["privateRootRemoved"])
        self.assertTrue(active.exists())

    def test_directory_removal_failure_retains_marker_and_reports_incomplete_cleanup(self):
        receipt, order, active = self.cleanup_after_failed_launch("directory removal")

        self.assertEqual(["process census", "stopped observation", "container removal", "directory removal"], order)
        self.assertIn("cleanup:OSError: fixture directory removal failed", receipt["failure"])
        self.assertFalse(receipt["cleaned"])
        self.assertFalse(receipt["privateRootRemoved"])
        self.assertTrue(active.exists())

    def test_cleanup_clears_marker_after_both_removals(self):
        receipt, order, active = self.cleanup_after_failed_launch()

        self.assertEqual(["process census", "stopped observation", "container removal", "directory removal"], order)
        self.assertIn("stop-under-30-seconds", {check["name"] for check in receipt["assertions"] if check["passed"]})
        self.assertNotIn("cleanup:", receipt["failure"])
        self.assertTrue(receipt["cleaned"])
        self.assertTrue(receipt["privateRootRemoved"])
        self.assertFalse(active.exists())

    def test_stop_observation_uses_raw_time_even_when_receipt_rounds_to_30(self):
        receipt, order, active = self.cleanup_after_failed_launch(
            elapsed_at={"stopped observation": 29.9999996, "container removal": 50.0})

        self.assertEqual(30, receipt["shutdownSeconds"])
        self.assertIn({"name": "stop-under-30-seconds", "passed": True}, receipt["assertions"])
        self.assertEqual(["process census", "stopped observation", "container removal", "directory removal"], order)
        self.assertTrue(receipt["cleaned"])
        self.assertFalse(active.exists())

    def test_expired_stop_observation_retains_fixture(self):
        receipt, order, active = self.cleanup_after_failed_launch(elapsed_at={"stopped observation": 30.0})

        self.assertEqual(30, receipt["shutdownSeconds"])
        self.assertIn({"name": "stop-under-30-seconds", "passed": False}, receipt["assertions"])
        self.assertIn("cleanup:AssertionError: stop-under-30-seconds", receipt["failure"])
        self.assertEqual(["process census", "stopped observation"], order)
        self.assertFalse(receipt["cleaned"])
        self.assertTrue(self.isolated.is_dir())
        self.assertTrue(active.exists())

    def test_expired_deadline_blocks_next_stop_command(self):
        receipt, order, active = self.cleanup_after_failed_launch(elapsed_at={"process census": 30.0})

        self.assertIsNone(receipt["shutdownSeconds"])
        self.assertIn("cleanup:TimeoutError: 30-second stop deadline", receipt["failure"])
        self.assertEqual(["process census"], order)
        self.assertFalse(receipt["cleaned"])
        self.assertTrue(self.isolated.is_dir())
        self.assertTrue(active.exists())


if __name__ == "__main__":
    unittest.main()
