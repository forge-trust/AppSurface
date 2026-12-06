"""Check supervisor records and the standalone controller handoff."""

from contextlib import redirect_stdout
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

import memory_fixture
from memory_fixture import Docker, STOP_LIMIT, commit_active_marker_clear, durable_new, held_lock


class DurableRecordTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.driver_source = Path(__file__).with_name("run-supervised-boundary.py")
        spec = importlib.util.spec_from_file_location("run_supervised_boundary", cls.driver_source)
        cls.driver = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.driver)

    def test_stop_limit_remains_thirty_seconds(self):
        self.assertEqual(30.0, STOP_LIMIT)

    def test_durable_new_publishes_complete_json_without_overwriting(self):
        with tempfile.TemporaryDirectory() as temporary:
            target = Path(temporary) / "controller.ready"
            value = {"containerId": "a" * 64, "ready": True}

            durable_new(target, value)

            self.assertEqual(value, json.loads(target.read_text()))
            original = target.read_bytes()
            with self.assertRaises(FileExistsError):
                durable_new(target, {"ready": False})
            self.assertEqual(original, target.read_bytes())
            self.assertEqual([target], list(Path(temporary).iterdir()))

    def test_marker_clear_reports_completion_after_sync(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            marker = root / "active.json"
            expected = {"ownerId": "fixture-owner"}
            durable_new(marker, expected)
            sync_directory = memory_fixture.sync_directory

            def sync_cleared_marker(path):
                self.assertFalse(marker.exists())
                sync_directory(path)

            with held_lock(root), \
                    patch.object(memory_fixture, "sync_directory", side_effect=sync_cleared_marker), \
                    patch.object(memory_fixture.time, "monotonic", side_effect=[100.0, 105.0]):
                self.assertEqual(105.0, commit_active_marker_clear(marker, expected, 130.0))

            self.assertFalse(marker.exists())

    def test_marker_clear_preserves_changed_or_expired_record(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            marker = root / "active.json"
            recorded = {"ownerId": "fixture-owner"}
            durable_new(marker, recorded)
            original = marker.read_bytes()

            with held_lock(root), patch.object(memory_fixture, "sync_directory") as sync, \
                    patch.object(memory_fixture.time, "monotonic", return_value=130.0):
                with self.assertRaisesRegex(RuntimeError, "active record changed"):
                    commit_active_marker_clear(marker, {"ownerId": "wrong-owner"}, 130.0)
                with self.assertRaisesRegex(TimeoutError, "shared stop deadline exhausted"):
                    commit_active_marker_clear(marker, recorded, 130.0)

            self.assertEqual(original, marker.read_bytes())
            sync.assert_not_called()

    def test_marker_clear_restores_original_after_uncertain_commit(self):
        for error in (OSError("sync failed"), TimeoutError("injected expiry"), None):
            with self.subTest(error=error), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                marker = root / "active.json"
                expected = {"ownerId": "fixture-owner"}
                durable_new(marker, expected)
                original = marker.read_bytes()
                sync_directory = memory_fixture.sync_directory
                sync_calls = []

                def observe_sync(path):
                    sync_calls.append(marker.exists())
                    if len(sync_calls) == 1 and isinstance(error, OSError) and not isinstance(error, TimeoutError):
                        raise error
                    sync_directory(path)

                with held_lock(root), patch.object(memory_fixture, "sync_directory", side_effect=observe_sync), \
                        patch.object(memory_fixture.time, "monotonic", side_effect=[100.0, 130.0]):
                    injected_failure = error if isinstance(error, TimeoutError) else None
                    with self.assertRaisesRegex(type(error) if error is not None else TimeoutError,
                                                str(error) if error is not None else "shared stop deadline exhausted"):
                        commit_active_marker_clear(marker, expected, 130.0, injected_failure=injected_failure)

                self.assertEqual([False, True], sync_calls)
                self.assertEqual(original, marker.read_bytes())

    def test_staged_controller_starts_with_its_own_support_modules(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            script, source_hashes = self.driver.stage_controller(root)
            result = subprocess.run([sys.executable, "-E", "-s", "-B", str(script), "--help"],
                                    cwd=root, capture_output=True, text=True, timeout=10)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertIn("--evidence-root", result.stdout)
            staged = {self.driver_source.name: script, "memory_fixture.py": root / "memory_fixture.py",
                      "replay_environment.py": root / "replay_environment.py"}
            self.assertEqual(set(staged.values()), set(root.iterdir()))
            self.assertEqual({name: hashlib.sha256(file.read_bytes()).hexdigest() for name, file in staged.items()},
                             source_hashes)

    def test_docker_wrapper_accepts_only_qualified_sockets(self):
        desktop = "unix://" + str(Path.home() / ".docker/run/docker.sock")
        system = "unix:///var/run/docker.sock"
        self.assertEqual(desktop, Docker().endpoint)
        for endpoint in (desktop, system):
            with self.subTest(endpoint=endpoint):
                self.assertEqual(["docker", "--host", endpoint], Docker(endpoint).prefix)
        with self.assertRaisesRegex(ValueError, "unqualified Docker endpoint"):
            Docker("unix:///unqualified.sock")

    def test_controller_config_records_the_socket_used_by_the_parent(self):
        desktop = "unix://" + str(Path.home() / ".docker/run/docker.sock")
        system = "unix:///var/run/docker.sock"
        for requested, expected in (([], desktop), (["--docker-endpoint", system], system)):
            with self.subTest(expected=expected), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                isolated = root / "isolated"
                evidence = root / "evidence"
                isolated.mkdir()
                evidence.mkdir()
                parent_sockets = []
                child_sockets = []

                def daemon(docker):
                    parent_sockets.append(docker.prefix[-1])
                    return "fixture-daemon"

                def intercept_launch(command, **kwargs):
                    config = json.loads(Path(command[-1]).read_text())
                    child_sockets.append(config["endpoint"])
                    raise OSError("fixture stopped before launching the controller")

                args = [str(self.driver_source), "--evidence-root", str(root), "--scenario", "success", *requested]
                image = {"Os": "linux", "Architecture": "arm64", "Id": "fixture-image"}
                with patch.object(sys, "argv", args), patch.object(self.driver.os, "umask"), \
                        patch.object(self.driver.tempfile, "mkdtemp", side_effect=[str(isolated), str(evidence)]), \
                        patch.object(Docker, "daemon", autospec=True, side_effect=daemon), \
                        patch.object(Docker, "inspect", return_value=image), \
                        patch.object(self.driver.subprocess, "Popen", side_effect=intercept_launch), \
                        redirect_stdout(io.StringIO()):
                    self.assertEqual(1, self.driver.main())

                self.assertEqual([expected], parent_sockets)
                self.assertEqual([expected], child_sockets)

    def test_boundary_controller_declares_shell_anchor_and_joined_members(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            config_path = root / "config.json"
            config_path.write_text(json.dumps({
                "root": str(root), "name": "boundary", "runId": "fixture-run", "scenario": "members",
                "endpoint": "unix:///var/run/docker.sock", "daemonId": "fixture-daemon",
            }))
            (root / "stop.request").touch()
            anchor_id = "a" * 64
            container_ids = iter((anchor_id, "worker-id", "web-id"))
            declarations = []

            def run(*command):
                if command[0] == "create":
                    declarations.append(command)
                    return subprocess.CompletedProcess(command, 0, next(container_ids), "")
                self.assertEqual("start", command[0])
                return subprocess.CompletedProcess(command, 0, "", "")

            with patch.object(self.driver, "Docker") as docker_factory, \
                    patch.object(self.driver, "inspect_profile", side_effect=lambda item, *_: item), \
                    patch.object(self.driver.signal, "signal"), \
                    patch.object(self.driver, "stop_owned", side_effect=RuntimeError("injected stop failure")):
                docker = docker_factory.return_value
                docker.daemon.return_value = "fixture-daemon"
                docker.inspect.side_effect = lambda identifier: {"Id": identifier}
                docker.run.side_effect = run
                self.assertEqual(43, self.driver.controller(config_path))

            self.assertTrue((root / "active.json").is_file())
            self.assertEqual(3, len(declarations))
            mounts = [
                f"type=bind,source={root / 'code'},target=/proof/code,readonly",
                f"type=bind,source={root / 'state'},target=/proof/state",
                f"type=bind,source={root / 'empty-nuget'},target=/nuget,readonly",
            ]
            for role, command in zip(("anchor", "worker", "web"), declarations):
                with self.subTest(role=role):
                    expected_name = "boundary" if role == "anchor" else "boundary-" + role
                    self.assertEqual(("create", "--name", expected_name), command[:3])
                    self.assertNotIn("--interactive", command)
                    self.assertCountEqual(mounts, [command[index + 1] for index, value in enumerate(command)
                                                  if value == "--mount"])
                    entrypoint = command.index("--entrypoint")
                    launch = ("/proof/code/root.sh", "members") if role == "anchor" else ("/proof/code/member.sh", role)
                    self.assertEqual(("/bin/sh", self.driver.SDK, *launch), command[entrypoint + 1:])
                    if role == "anchor":
                        self.assertIn("--init", command)
                        self.assertNotIn("--pid", command)
                    else:
                        self.assertNotIn("--init", command)
                        self.assertEqual("container:" + anchor_id, command[command.index("--pid") + 1])

    def test_production_drivers_import_and_pin_the_shared_fixture_module(self):
        directory = Path(__file__).parent
        source_contracts = {
            "cleanup-stopped-memory-fixture.py": (
                "import memory_fixture as boundary",
                '"sourceHashes": source_hashes',
            ),
            "run-sealed-memory.py": (
                "import memory_fixture as boundary",
                '"sourceHashes": sources',
            ),
            "run-supervised-boundary.py": (
                "from memory_fixture import",
                '"sourceHashes": source_hashes',
            ),
        }

        for name, (fixture_import, receipt_hashes) in source_contracts.items():
            with self.subTest(script=name):
                source = (directory / name).read_text()
                self.assertNotIn("importlib.util", source)
                self.assertIn("memory_fixture.py", source)
                self.assertIn("replay_environment.py", source)
                self.assertIn(fixture_import, source)
                self.assertIn(receipt_hashes, source)


if __name__ == "__main__":
    unittest.main()
