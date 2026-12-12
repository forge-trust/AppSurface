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
import replay_environment
from memory_fixture import Docker, STOP_LIMIT, commit_active_marker_clear, durable_new, held_lock
from worker_payload import WORKER_DLL, WORKER_OUTPUT_DIRECTORY


class DurableRecordTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.driver_source = Path(__file__).with_name("run-supervised-boundary.py")
        spec = importlib.util.spec_from_file_location("run_supervised_boundary", cls.driver_source)
        cls.driver = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.driver)
        cls.legacy_source = Path(__file__).with_name("prime-legacy-volume.py")
        legacy_spec = importlib.util.spec_from_file_location("prime_legacy_volume", cls.legacy_source)
        cls.legacy = importlib.util.module_from_spec(legacy_spec)
        legacy_spec.loader.exec_module(cls.legacy)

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
            sync_directory = replay_environment.sync_directory

            def sync_cleared_marker(path):
                self.assertFalse(marker.exists())
                sync_directory(path)

            with held_lock(root), \
                    patch.object(replay_environment, "sync_directory", side_effect=sync_cleared_marker), \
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

            with held_lock(root), patch.object(replay_environment, "sync_directory") as sync, \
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
                sync_directory = replay_environment.sync_directory
                sync_calls = []

                def observe_sync(path):
                    sync_calls.append(marker.exists())
                    if len(sync_calls) == 1 and isinstance(error, OSError) and not isinstance(error, TimeoutError):
                        raise error
                    sync_directory(path)

                with held_lock(root), patch.object(replay_environment, "sync_directory", side_effect=observe_sync), \
                        patch.object(memory_fixture.time, "monotonic", side_effect=[100.0, 130.0]):
                    injected_failure = error if isinstance(error, TimeoutError) else None
                    with self.assertRaisesRegex(type(error) if error is not None else TimeoutError,
                                                str(error) if error is not None else "shared stop deadline exhausted"):
                        commit_active_marker_clear(marker, expected, 130.0, injected_failure=injected_failure)

                self.assertEqual([False, True], sync_calls)
                self.assertEqual(original, marker.read_bytes())

    def test_marker_clear_restores_noncanonical_bytes_when_directory_sync_expires_deadline(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            marker = root / "active.json"
            original = b'{ "ownerId" : "fixture-owner" }\n'
            marker.write_bytes(original)
            sync_directory = replay_environment.sync_directory
            sync_calls = []

            def observe_sync(path):
                sync_calls.append(marker.exists())
                sync_directory(path)

            with held_lock(root), \
                    patch.object(replay_environment, "sync_directory", side_effect=observe_sync), \
                    patch.object(replay_environment.time, "monotonic", side_effect=[100.0, 130.0]):
                with self.assertRaisesRegex(TimeoutError, "shared stop deadline exhausted"):
                    commit_active_marker_clear(
                        marker, {"ownerId": "fixture-owner"}, 130.0, expected_bytes=original)

            self.assertEqual([False, True], sync_calls)
            self.assertEqual(original, marker.read_bytes())

    def test_marker_clear_never_replaces_a_new_marker_during_rollback(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            marker = root / "active.json"
            expected = {"ownerId": "fixture-owner"}
            replacement = b'{"ownerId":"replacement"}\n'
            durable_new(marker, expected)

            def publish_replacement(path):
                self.assertFalse(marker.exists())
                marker.write_bytes(replacement)
                raise OSError("injected directory sync failure")

            with held_lock(root), \
                    patch.object(replay_environment, "sync_directory", side_effect=publish_replacement), \
                    patch.object(replay_environment.time, "monotonic", return_value=100.0):
                with self.assertRaises(FileExistsError):
                    commit_active_marker_clear(marker, expected, 130.0)

            self.assertEqual(replacement, marker.read_bytes())

    def test_legacy_prime_uses_qualified_marker_commit_and_preserves_record_shape(self):
        for historical_uid, replace_marker in ((True, False), (True, True), (False, False)):
            with self.subTest(historical_uid=historical_uid, replace_marker=replace_marker), \
                    tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary).resolve()
                import_directory = root / "import"
                import_directory.mkdir()
                import_path = import_directory / "realm.json"
                import_path.write_text("{}")
                volume = "legacy-fixture-volume"
                volume_label = "legacy-fixture-label"
                docker_prefix = ["docker", "--host", "unix:///var/run/docker.sock"]
                running = set()
                created = {}
                stopped_before_remove = []
                replacement_bytes = b'{"ownerId":"foreign-replacement"}\n'
                marker_path = root / "legacy-bootstrap" / "active.json"

                def container_record(container_id):
                    declaration = created[container_id]
                    is_running = container_id in running
                    return {
                        "Id": container_id,
                        "Name": "/" + declaration["name"],
                        "Config": {
                            "Image": declaration["image"],
                            "Labels": {"appsurface.issue888.legacy": volume_label},
                        },
                        "Mounts": [{"Type": "volume", "Name": volume}],
                        "State": {
                            "Running": is_running,
                            "Paused": False,
                            "Restarting": False,
                            "Status": "running" if is_running else "exited",
                            "Pid": 123 if is_running else 0,
                        },
                    }

                def fake_run(command, **_kwargs):
                    arguments = list(command)
                    if arguments[0] == "/usr/bin/openssl":
                        (root / "legacy-bootstrap" / "private" / "server.key").write_bytes(b"key")
                        (root / "legacy-bootstrap" / "private" / "server.crt").write_bytes(b"cert")
                        return subprocess.CompletedProcess(arguments, 0, "", "")

                    docker_arguments = arguments[len(docker_prefix):]
                    operation = docker_arguments[0]
                    if docker_arguments[:2] == ["volume", "ls"]:
                        return subprocess.CompletedProcess(arguments, 0, "", "")
                    if docker_arguments[:2] == ["volume", "create"]:
                        return subprocess.CompletedProcess(arguments, 0, volume + "\n", "")
                    if docker_arguments[:2] == ["volume", "inspect"]:
                        inspected = {
                            "Name": volume,
                            "Driver": "local",
                            "Scope": "local",
                            "Labels": {"appsurface.issue888.legacy": volume_label},
                            "CreatedAt": "2026-12-06T12:00:00Z",
                        }
                        return subprocess.CompletedProcess(arguments, 0, json.dumps([inspected]), "")
                    if docker_arguments[:2] == ["image", "inspect"]:
                        return subprocess.CompletedProcess(arguments, 0, "1000\n", "")
                    if operation == "create":
                        name = docker_arguments[docker_arguments.index("--name") + 1]
                        image = docker_arguments[docker_arguments.index("--entrypoint") + 2]
                        container_id = f"{len(created) + 1:064x}"
                        created[container_id] = {"name": name, "image": image, "arguments": docker_arguments}
                        return subprocess.CompletedProcess(arguments, 0, container_id + "\n", "")
                    if operation == "inspect":
                        inspected = container_record(docker_arguments[1])
                        return subprocess.CompletedProcess(arguments, 0, json.dumps([inspected]), "")
                    if operation == "start":
                        running.add(docker_arguments[1])
                    elif operation == "wait":
                        running.remove(docker_arguments[1])
                        return subprocess.CompletedProcess(arguments, 0, "0\n", "")
                    elif operation == "stop":
                        running.remove(docker_arguments[-1])
                    elif operation == "top":
                        self.assertNotIn(docker_arguments[1], running)
                        return subprocess.CompletedProcess(arguments, 1, "", "Error: container is not running")
                    elif operation == "exec" and docker_arguments[2:] == ["id", "-u"]:
                        return subprocess.CompletedProcess(arguments, 0, "1000\n", "")
                    elif operation == "exec" and docker_arguments[2:4] == ["stat", "-c"]:
                        return subprocess.CompletedProcess(
                            arguments, 0, "1000 0 755 1\n1000 0 600 2\n", "")
                    elif operation == "rm":
                        stopped_before_remove.append(not running)
                        if replace_marker:
                            marker_path.write_bytes(replacement_bytes)
                    return subprocess.CompletedProcess(arguments, 0, "", "")

                observe = lambda *_args: {"realm": "ready"}
                with patch.object(self.legacy.subprocess, "run", side_effect=fake_run):
                    if replace_marker:
                        with self.assertRaisesRegex(RuntimeError, "active record changed"):
                            self.legacy.prime(
                                docker_prefix, root, root, volume, volume_label, import_path, 8443, "secret", observe,
                                historical_uid=historical_uid)
                        self.assertEqual(replacement_bytes, marker_path.read_bytes())
                    else:
                        result = self.legacy.prime(
                            docker_prefix, root, root, volume, volume_label, import_path, 8443, "secret", observe,
                            historical_uid=historical_uid)

                if not replace_marker:
                    self.assertEqual({
                        "volume", "label", "createdAt", "observedBeforeMigration", "stoppedBeforeClean",
                        "stopSeconds", "activeCleared", "ownership",
                    }, set(result))
                    self.assertEqual({"id", "state", "pid"}, set(result["stoppedBeforeClean"][0]))
                    declarations = list(created.values())
                    self.assertEqual(1 if historical_uid else 2, len(declarations))
                    self.assertEqual([True] * len(declarations), stopped_before_remove)
                    self.assertLess(result["stopSeconds"], 30.0)
                    self.assertTrue(result["activeCleared"])
                    self.assertFalse(marker_path.exists())
                    server = declarations[-1]["arguments"]
                    if historical_uid:
                        self.assertNotIn("--user", server)
                    else:
                        initializer = declarations[0]["arguments"]
                        entrypoint = initializer.index("--entrypoint")
                        self.assertEqual(
                            [f"/proof/code/{WORKER_DLL}", "--appsurface-keycloak-initialize-volume"],
                            initializer[entrypoint + 3:entrypoint + 5],
                        )
                        self.assertIn(
                            f"type=bind,source={root / 'host' / WORKER_OUTPUT_DIRECTORY},target=/proof/code,readonly",
                            initializer,
                        )
                    self.assertIn(
                        f"type=bind,source={import_directory},target=/opt/keycloak/data/import,readonly",
                        server,
                    )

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

    def test_exact_name_lookup_keeps_full_ids_and_forwards_the_stop_deadline(self):
        identifiers = "\n".join(("a" * 64, "b" * 64))
        docker = Docker("unix:///var/run/docker.sock")
        result = subprocess.CompletedProcess([], 0, identifiers + "\n", "")
        with patch.object(docker, "run", return_value=result) as run:
            found = memory_fixture.container_ids_by_exact_name(docker, "fixture-worker", deadline=130.0)

        self.assertEqual(identifiers, found)
        run.assert_called_once_with("ps", "-aq", "--no-trunc", "--filter", "name=^/fixture-worker$", deadline=130.0)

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
