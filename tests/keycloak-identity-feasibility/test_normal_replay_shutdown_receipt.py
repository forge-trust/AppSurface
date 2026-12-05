"""Protect the failed replay receipt and its independently observed stop evidence."""

from contextlib import redirect_stdout
import fcntl
import importlib.util
import io
import json
from pathlib import Path
from subprocess import CompletedProcess
import sys
import tempfile
import unittest
from unittest.mock import MagicMock, Mock, patch

from replay_environment import supervised_lease_directory


def load_driver(name, filename):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    driver = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(driver)
    return driver


class NormalReplayShutdownReceiptTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.replay = load_driver("normal_replay", "run-normal-supervised.py")
        cls.cleanup = load_driver("normal_cleanup", "cleanup-stopped-normal.py")

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.run = self.root / "i888-normal-run-fixture"
        self.run.mkdir()
        self.evidence = self.root / "replay-evidence"
        self.receipt_path = self.evidence / "receipt.json"
        self.daemon = "fixture-daemon"
        prepared = self.root / "prepared"
        manifest = {"root": str(prepared)}
        for name in ("host", "payload", "browser", "dcp", "dashboard"):
            (prepared / name).mkdir(parents=True)
            manifest[name + "Manifest"] = {}
        self.preparation = self.root / "preparation.json"
        self.preparation.write_text(json.dumps(manifest))

    def run_replay(self, *, malformed_result, fail_at_registration, stage_registration=False, container_state=None,
                   stop_observation_delay=0, browser_exit_code=None, browser_resources_closed=True):
        host = Mock(returncode=None)
        reaches_browser = browser_exit_code is not None
        registration_json = None
        now = 100.0
        owner = "a" * 32
        container_id = "b" * 64
        container_name = f"appsurface-owned-{owner}-fixture"

        def launch(args, **kwargs):
            nonlocal registration_json
            self.case = Path(args[2])
            data = self.run / owner
            private = data / "private-inputs"
            private.mkdir(parents=True)
            (private / "value").write_text("synthetic input")
            if reaches_browser:
                (data / "state").mkdir()
                (data / "state/seed-result.json").write_text('{"expectedSubject":"fixture-user"}')
                (data / "public").mkdir()
                (data / "public/config.json").write_text("{}")
            registration_json = json.dumps({
                "OwnerId": owner, "RunDirectory": str(data), "staged": fail_at_registration,
            })
            if stage_registration:
                (self.case / "registration.pending").write_text('{"OwnerId":')
            else:
                (self.case / "registration.json").write_text(registration_json)
            self.volume = json.loads((self.case / "input.json").read_text())["VolumeName"]
            self.metadata = {"Name": self.volume, "CreatedAt": "fixture-created", "Mountpoint": "/fixture"}
            self.volume_identity = {**self.metadata, "Root": {"Inode": 42}}
            lease = supervised_lease_directory(self.run / "leases", self.daemon, self.volume)
            lease.mkdir()
            lock = (lease / "owner.lock").open("w+b")
            self.addCleanup(lock.close)
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            self.marker = lease / "active.json"
            self.marker.write_text(json.dumps({
                "OwnerId": owner, "DaemonId": self.daemon, "VolumeName": self.volume,
                "Volume": self.volume_identity,
                "Containers": [] if container_state is None else [
                    {"Name": container_name, "Id": container_id, "Role": "worker"},
                ],
            }))
            ready = self.case / "preclean.ready"
            release = self.case / "preclean.release"
            result = self.case / "host-result.json"

            def exit_host(stopped_observed):
                if malformed_result:
                    result.write_text('{"ExitCode":')
                else:
                    result.write_text('{"ExitCode":1,"ActiveRetained":false}')
                if stopped_observed:
                    self.marker.unlink()
                host.returncode = 1
                lock.close()

            def poll():
                nonlocal now
                if reaches_browser and (self.case / "stop.request").exists() and not ready.exists():
                    now += stop_observation_delay
                    ready.touch()
                if host.returncode is None and release.exists():
                    exit_host(stopped_observed=True)
                return host.returncode

            def terminate():
                nonlocal now
                if malformed_result and fail_at_registration:
                    exit_host(stopped_observed=False)
                else:
                    now += stop_observation_delay
                    ready.touch()

            host.poll.side_effect = poll
            host.terminate.side_effect = terminate
            if not fail_at_registration and not stage_registration and not reaches_browser:
                ready.touch()
            return host

        def sleep(seconds):
            nonlocal now
            now += seconds
            if not stage_registration:
                return
            pending = self.case / "registration.pending"
            if not pending.exists():
                return
            registration = self.case / "registration.json"
            self.assertFalse(registration.exists())
            pending.write_text(registration_json)
            pending.replace(registration)
            (self.case / "preclean.ready").touch()

        def run_command(args, **kwargs):
            nonlocal now
            if args[0] == "node" and reaches_browser:
                (Path(args[-1]) / "receipt.json").write_text(json.dumps({
                    "status": "passed", "resourcesClosed": browser_resources_closed,
                }))
                return CompletedProcess(args, browser_exit_code, "", "")
            command = args[3:]
            if command[0] == "info":
                return CompletedProcess(args, 0, self.daemon, "")
            if container_state is not None:
                if command == ["ps", "-aq", "--no-trunc", "--filter", f"name=^/{container_name}$"]:
                    return CompletedProcess(args, 0, container_id, "")
                if command == ["inspect", container_id]:
                    item = {"Config": {"Labels": {"appsurface.run": owner}}, "State": container_state}
                    return CompletedProcess(args, 0, json.dumps([item]), "")
                if command == ["top", container_id]:
                    if stop_observation_delay:
                        self.census_timeout = kwargs["timeout"]
                        now += self.census_timeout
                    return CompletedProcess(args, 1, "", "container is not running")
            self.fail(f"unexpected fixture command: {command}")

        argv = ["run-normal-supervised.py", "--preparation", str(self.preparation),
                "--evidence", str(self.evidence), "--pilot"]
        socket = MagicMock()
        socket.__enter__.return_value.getsockname.return_value = ("127.0.0.1", 12000)
        with patch.object(sys, "argv", argv), patch.object(self.replay.os, "umask"), \
                patch.object(self.replay, "docker_endpoint", return_value="unix:///fixture.sock"), \
                patch.object(self.replay, "dotnet_host", return_value=self.root / "sdk/dotnet"), \
                patch.object(self.replay.tempfile, "mkdtemp", return_value=str(self.run)), \
                patch.object(self.replay.socket, "socket", return_value=socket), \
                patch.object(self.replay.time, "sleep", side_effect=sleep), \
                patch.object(self.replay.time, "monotonic", side_effect=lambda: now), \
                patch.object(self.replay.subprocess, "run", side_effect=run_command), \
                patch.object(self.replay.subprocess, "Popen", side_effect=launch), redirect_stdout(io.StringIO()):
            self.assertEqual(1, self.replay.main())
        return host, json.loads(self.receipt_path.read_text())

    def test_live_reader_waits_for_published_registration(self):
        host, receipt = self.run_replay(
            malformed_result=True, fail_at_registration=False, stage_registration=True)

        self.assertIn({"name": "registration-effect-free", "passed": True}, receipt["assertions"])
        self.assertFalse((self.case / "registration.pending").exists())
        self.assertEqual(self.volume_identity, receipt["driverFailureShutdown"][0]["preclean"]["volumeIdentity"])
        host.terminate.assert_not_called()

    def test_partial_host_result_during_shutdown_preserves_original_failure_receipt(self):
        host, receipt = self.run_replay(malformed_result=True, fail_at_registration=True)

        host.terminate.assert_called_once_with()
        self.assertFalse(receipt["passed"])
        self.assertEqual("AssertionError: registration-effect-free", receipt["fault"])
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["preclean"])
        self.assertIsNone(shutdown["result"])
        self.assertEqual("JSONDecodeError", shutdown["resultReadError"])
        self.assertTrue(self.marker.exists())

    def test_failure_shutdown_stop_observation_qualifies_volume_after_marker_clear(self):
        host, receipt = self.run_replay(malformed_result=False, fail_at_registration=True)

        host.terminate.assert_called_once_with()
        self.assertEqual("AssertionError: registration-effect-free", receipt["fault"])
        self.assertFalse(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertLess(shutdown["seconds"], 30)
        self.assertEqual(self.volume_identity, shutdown["preclean"]["volumeIdentity"])
        self.assertFalse(shutdown["result"]["ActiveRetained"])
        self.assertEqual([], receipt["cases"])

        removals = []

        def docker(args, **kwargs):
            command = args[3:]
            if command[0] == "info":
                output = self.daemon
            elif command[0] == "ps":
                output = ""
            elif command[:2] == ["volume", "ls"]:
                output = self.volume
            elif command[:2] == ["volume", "inspect"]:
                output = json.dumps([{**self.metadata, "Driver": "local", "Scope": "local", "Options": None}])
            elif command[:2] == ["volume", "rm"]:
                removals.append(command[2])
                output = ""
            else:
                self.fail(f"unexpected fixture command: {command}")
            return CompletedProcess(args, 0, output, "")

        evidence = self.root / "cleanup-evidence"
        argv = ["cleanup-stopped-normal.py", "--receipt", str(self.receipt_path), "--evidence", str(evidence)]
        with patch.object(sys, "argv", argv), patch.object(self.cleanup.os, "umask"), \
                patch.object(self.cleanup, "FIXTURE_ROOT_PARENT", self.root), \
                patch.object(self.cleanup, "docker_endpoint", return_value="unix:///fixture.sock"), \
                patch.object(self.cleanup.subprocess, "run", side_effect=docker), redirect_stdout(io.StringIO()):
            self.cleanup.main()

        self.assertEqual([self.volume], removals)
        self.assertTrue(json.loads((evidence / "receipt.json").read_text())["volumeRemoved"])

    def test_failed_completion_reports_preclean_when_host_already_exited(self):
        host, receipt = self.run_replay(malformed_result=True, fail_at_registration=False)

        host.terminate.assert_not_called()
        self.assertTrue(receipt["fault"].startswith("JSONDecodeError:"))
        self.assertFalse(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["seconds"])
        self.assertEqual(self.volume_identity, shutdown["preclean"]["volumeIdentity"])
        self.assertIsNone(shutdown["result"])
        self.assertEqual("JSONDecodeError", shutdown["resultReadError"])

    def test_preclean_releases_after_a_definite_stop_and_empty_census(self):
        _, receipt = self.run_replay(malformed_result=True, fail_at_registration=False,
                                     container_state={"Running": False, "Paused": False, "Restarting": False,
                                                      "Pid": 0, "Status": "exited"})

        self.assertTrue((self.case / "preclean.release").exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual(0, shutdown["preclean"]["stopped"][0]["pid"])

    def test_census_uses_remaining_stop_budget_and_cannot_release_at_expiry(self):
        host, receipt = self.run_replay(
            malformed_result=False, fail_at_registration=True, stop_observation_delay=27,
            container_state={"Running": False, "Paused": False, "Restarting": False,
                             "Pid": 0, "Status": "exited"},
        )

        host.terminate.assert_called_once_with()
        self.assertEqual(3, self.census_timeout)
        self.assertFalse((self.case / "preclean.release").exists())
        self.assertTrue(self.marker.exists())
        self.assertEqual("AssertionError: registration-effect-free", receipt["fault"])
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual(30, shutdown["seconds"])
        self.assertIsNone(shutdown["preclean"])

    def test_stop_request_expiry_does_not_start_a_second_shutdown_budget(self):
        with patch.object(self.replay.urllib.request, "urlopen", return_value=io.StringIO('{"authenticated":false}')):
            host, receipt = self.run_replay(
                malformed_result=False, fail_at_registration=False, browser_exit_code=0, stop_observation_delay=27,
                container_state={"Running": False, "Paused": False, "Restarting": False,
                                 "Pid": 0, "Status": "exited"},
            )

        host.terminate.assert_not_called()
        self.assertTrue((self.case / "stop.request").exists())
        self.assertEqual(3, self.census_timeout)
        self.assertFalse((self.case / "preclean.release").exists())
        self.assertTrue(self.marker.exists())
        self.assertEqual("TimeoutError: normal replay stop deadline exhausted", receipt["fault"])
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual(30, shutdown["seconds"])
        self.assertIsNone(shutdown["preclean"])

    def assert_invalid_browser_result_stops_owner(self, exit_code, resources_closed, failed_assertion):
        with patch.object(self.replay.urllib.request, "urlopen", return_value=io.StringIO('{"authenticated":false}')):
            host, receipt = self.run_replay(
                malformed_result=False, fail_at_registration=False, browser_exit_code=exit_code,
                browser_resources_closed=resources_closed,
                container_state={"Running": False, "Paused": False, "Restarting": False,
                                 "Pid": 0, "Status": "exited"},
            )

        self.assertEqual(f"AssertionError: {failed_assertion}", receipt["fault"])
        self.assertIn({"name": failed_assertion, "passed": False}, receipt["assertions"])
        self.assertNotIn({"name": "real-oidc-browser:success", "passed": True}, receipt["assertions"])
        self.assertTrue((self.evidence / (self.case.name + "-browser") / "receipt.json").is_file())
        self.assertFalse((self.case / "stop.request").exists())
        host.terminate.assert_called_once_with()
        self.assertTrue((self.case / "preclean.release").is_file())
        self.assertFalse(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertLess(shutdown["seconds"], 30)
        self.assertEqual(1, shutdown["exit"])
        self.assertTrue(shutdown["preclean"]["leaseHeld"])
        self.assertEqual(0, shutdown["preclean"]["stopped"][0]["pid"])

    def test_nonzero_browser_exit_rejects_a_passing_receipt_and_stops_owner(self):
        self.assert_invalid_browser_result_stops_owner(1, True, "browser-exited-successfully")

    def test_browser_resources_closed_requires_a_boolean_and_stops_owner(self):
        self.assert_invalid_browser_result_stops_owner(0, "false", "real-oidc-browser:success")

    def assert_replay_refuses_inconsistent_stopped_state(self, flag):
        state = {"Running": False, "Paused": False, "Restarting": False, "Pid": 0, "Status": "exited"}
        state[flag] = True
        _, receipt = self.run_replay(malformed_result=False, fail_at_registration=False, container_state=state)

        self.assertEqual("AssertionError: preclean-stopped-owned", receipt["fault"])
        self.assertFalse((self.case / "preclean.release").exists())
        self.assertTrue(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["preclean"])

    def test_paused_state_cannot_release_preclean_even_with_pid_zero(self):
        self.assert_replay_refuses_inconsistent_stopped_state("Paused")

    def test_restarting_state_cannot_release_preclean_even_with_pid_zero(self):
        self.assert_replay_refuses_inconsistent_stopped_state("Restarting")


if __name__ == "__main__":
    unittest.main()
