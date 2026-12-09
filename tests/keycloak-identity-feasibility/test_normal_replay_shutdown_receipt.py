"""Protect the failed replay receipt and its independently observed stop evidence."""

from contextlib import redirect_stdout
import fcntl
import hashlib
import importlib.util
import io
import json
from pathlib import Path
from subprocess import CompletedProcess, TimeoutExpired
import sys
import tempfile
import unittest
from unittest.mock import MagicMock, Mock, patch

from replay_environment import NORMAL_REPLAY_APPHOST_DLL, prepared_file_manifest, supervised_lease_directory


STOPPED_STATE = {"Running": False, "Paused": False, "Restarting": False, "Pid": 0, "Status": "exited"}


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
        manifest = {"schema": 1, "passed": True, "root": str(prepared)}
        for name in ("host", "payload", "browser", "dcp", "dashboard"):
            (prepared / name).mkdir(parents=True)
            if name == "host":
                self.apphost = prepared / name / NORMAL_REPLAY_APPHOST_DLL
                self.apphost.write_bytes(b"prepared fixture")
            manifest[name + "Manifest"] = prepared_file_manifest(prepared / name)
        self.preparation = self.root / "preparation.json"
        self.preparation.write_text(json.dumps(manifest))

    def run_replay(self, *, malformed_result, fail_at_registration, stage_registration=False, container_state=None,
                   stop_observation_delay=0, browser_exit_code=None, browser_resources_closed=True,
                   browser_stop_on=None, browser_process_present=False, browser_schema=1,
                   marker_owner=None, post_seed=None, terminate_error=None, name_found=True, id_found=False,
                   inspect_output=None, omit_marker_field=None, acceptance=None, worker_ready=True,
                   worker_checkpoint=False, owner_census=None):
        host = Mock(returncode=None)
        reaches_browser = browser_exit_code is not None
        reaches_worker_checkpoint = post_seed is not None or worker_checkpoint
        drift = post_seed == "drift-client"
        host_exit_code = 0 if post_seed == "post-seed-clean" else 1
        registration_json = None
        now = 100.0
        owner = "a" * 32
        container_id = "b" * 64
        container_name = f"appsurface-owned-{owner}-fixture"
        self.recorded_id_query_timeouts = []
        self.browser_wait_timeouts = []
        self.browser_signals = []
        self.browser_census_after_stop = []

        def launch_browser(args):
            self.assertTrue(reaches_browser)
            browser_private = json.loads(Path(args[3]).read_text())
            self.assertEqual((self.case / "private" / "user").read_text(), browser_private["UserPassword"])
            output = Path(args[-1])
            (output / "partial.json").write_text('{"stage":"browser-flow"}\n')
            browser = Mock(pid=12345)

            def wait(timeout):
                nonlocal now
                self.browser_wait_timeouts.append(timeout)
                if browser_stop_on is not None and browser_stop_on not in self.browser_signals:
                    now += timeout
                    raise TimeoutExpired(args, timeout)
                (output / "receipt.json").write_text(json.dumps({
                    "schema": browser_schema, "status": "passed", "resourcesClosed": browser_resources_closed,
                }))
                return browser_exit_code

            browser.wait.side_effect = wait
            browser.terminate.side_effect = lambda: self.browser_signals.append("terminate")
            browser.kill.side_effect = lambda: self.browser_signals.append("kill")
            return browser

        def launch(args, **kwargs):
            nonlocal registration_json
            if args[0] == "node":
                return launch_browser(args)
            self.assertEqual(str(self.apphost), args[1])
            self.assertEqual(self.apphost.parent, kwargs["cwd"])
            self.case = Path(args[2])
            data = self.run / owner
            private = data / "private-inputs"
            private.mkdir(parents=True)
            (private / "value").write_text("synthetic input")
            if reaches_browser or reaches_worker_checkpoint:
                (data / "state").mkdir()
                (data / "state/seed-result.json").write_text(json.dumps({
                    "expectedSubject": "fixture-user", "code": "FixtureDriftWritten" if drift else "Seeded",
                }))
                (data / "public").mkdir()
                (data / "public/config.json").write_text("{}")
            if reaches_worker_checkpoint:
                (data / "state/worker-result.json").write_text(json.dumps({
                    "result": {"Ready": worker_ready, "RealmId": "realm-id", "ClientInternalId": "client-id"},
                }))
                (self.case / "lifecycle-worker-completed.json").touch()
            registration_json = json.dumps({
                "OwnerId": owner, "RunDirectory": str(data), "staged": fail_at_registration,
            })
            if stage_registration:
                (self.case / "registration.pending").write_text('{"OwnerId":')
            else:
                (self.case / "registration.json").write_text(registration_json)
            inputs = json.loads((self.case / "input.json").read_text())
            self.assertIs(inputs["HoldForManagedReadback"], post_seed is not None or acceptance is not None)
            self.volume = inputs["VolumeName"]
            self.metadata = {"Name": self.volume, "CreatedAt": "fixture-created", "Mountpoint": "/fixture"}
            self.volume_identity = {**self.metadata, "Root": {"Inode": 42}}
            lease = supervised_lease_directory(self.run / "leases", self.daemon, self.volume)
            lease.mkdir()
            lock = (lease / "owner.lock").open("w+b")
            self.addCleanup(lock.close)
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            self.marker = lease / "active.json"
            marker = {
                "OwnerId": owner if marker_owner is None else marker_owner,
                "DaemonId": self.daemon, "VolumeName": self.volume,
                "Volume": self.volume_identity,
                "Containers": [] if container_state is None else [
                    {"Name": container_name, "Id": container_id, "Role": "worker"},
                ],
            }
            if omit_marker_field is not None:
                del marker[omit_marker_field]
            self.marker.write_text(json.dumps(marker))
            ready = self.case / "preclean.ready"
            release = self.case / "preclean.release"
            result = self.case / "host-result.json"

            def exit_host(stopped_observed):
                if malformed_result:
                    result.write_text('{"ExitCode":')
                else:
                    result.write_text(json.dumps({
                        "ExitCode": host_exit_code, "ActiveRetained": False,
                        "Code": "ASKEYC031" if drift else "Completed", "StopSeconds": 0,
                    }))
                if stopped_observed:
                    self.marker.unlink()
                    (private / "value").unlink()
                    private.rmdir()
                host.returncode = host_exit_code
                lock.close()

            def poll():
                nonlocal now
                if post_seed and (self.case / "worker-completed.release").exists():
                    (self.case / "lifecycle-seeds-completed.json").touch()
                    if drift and (self.case / "seeds-completed.release").exists():
                        ready.touch()
                if reaches_browser and (self.case / "stop.request").exists() and not ready.exists():
                    now += stop_observation_delay
                    ready.touch()
                if host.returncode is None and release.exists():
                    exit_host(stopped_observed=True)
                return host.returncode

            def terminate():
                nonlocal now
                if terminate_error is not None:
                    raise terminate_error
                if malformed_result and fail_at_registration:
                    exit_host(stopped_observed=False)
                else:
                    now += stop_observation_delay
                    ready.touch()

            host.poll.side_effect = poll
            host.terminate.side_effect = terminate
            if not fail_at_registration and not stage_registration and not reaches_browser and not reaches_worker_checkpoint:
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
            if args == ["/bin/ps", "-ax", "-o", "command="]:
                self.browser_census_after_stop.append(host.terminate.called or (self.case / "stop.request").exists())
                stdout = str(self.root / "prepared/browser/engine") if browser_process_present else ""
                return CompletedProcess(args, 0, stdout, "")
            command = args[3:]
            if command[0] == "info":
                return CompletedProcess(args, 0, self.daemon, "")
            if command == ["ps", "-aq", "--no-trunc", "--filter", f"label=appsurface.run={owner}"]:
                observed = owner_census
                if observed is None:
                    observed = container_id if container_state is not None and (name_found or id_found) else ""
                return CompletedProcess(args, 0, observed, "")
            if container_state is not None:
                if command == ["ps", "-aq", "--no-trunc", "--filter", f"name=^/{container_name}$"]:
                    return CompletedProcess(args, 0, container_id if name_found else "", "")
                if command == ["ps", "-aq", "--no-trunc", "--filter", f"id={container_id}"]:
                    self.recorded_id_query_timeouts.append(kwargs["timeout"])
                    return CompletedProcess(args, 0, container_id if id_found else "", "")
                if command == ["inspect", container_id]:
                    item = {"Id": container_id, "Config": {"Labels": {"appsurface.run": owner}}, "State": container_state}
                    return CompletedProcess(args, 0, json.dumps([item]) if inspect_output is None else inspect_output, "")
                if command == ["top", container_id]:
                    if stop_observation_delay:
                        self.census_timeout = kwargs["timeout"]
                        now += self.census_timeout
                    return CompletedProcess(args, 1, "", "container is not running")
            self.fail(f"unexpected fixture command: {command}")

        argv = ["run-normal-supervised.py", "--preparation", str(self.preparation), "--evidence", str(self.evidence)]
        if acceptance:
            argv.extend(["--acceptance", acceptance])
        else:
            argv.extend(["--post-seed", post_seed] if post_seed else ["--pilot"])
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
            exit_code = self.replay.main()
        receipt = json.loads(self.receipt_path.read_text())
        self.assertEqual(0 if post_seed and worker_ready is True else 1, exit_code, receipt["fault"])
        return host, receipt

    def test_invalid_normal_preparation_receipt_stops_before_replay(self):
        receipt = json.loads(self.preparation.read_text())
        for index, invalid in enumerate(({"passed": False}, {"passed": 1}, {"schema": 2}, {"schema": True})):
            with self.subTest(invalid=invalid):
                self.preparation.write_text(json.dumps({**receipt, **invalid}))
                argv = ["run-normal-supervised.py", "--preparation", str(self.preparation),
                        "--evidence", str(self.root / f"invalid-{index}")]
                with patch.object(sys, "argv", argv), patch.object(self.replay.os, "umask"), \
                        patch.object(self.replay, "dotnet_host") as sdk, \
                        patch.object(self.replay.subprocess, "run") as command, \
                        patch.object(self.replay.subprocess, "Popen") as launch:
                    with self.assertRaisesRegex(ValueError, "normal preparation receipt"):
                        self.replay.main()
                sdk.assert_not_called()
                command.assert_not_called()
                launch.assert_not_called()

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
        self.assertNotIn("stopError", shutdown)
        self.assertTrue(self.marker.exists())

    def test_signal_failure_is_recorded_without_replacing_the_original_failure(self):
        host, receipt = self.run_replay(malformed_result=False, fail_at_registration=True,
                                        terminate_error=ProcessLookupError("synthetic signal failure"))

        host.terminate.assert_called_once_with()
        self.assertEqual("AssertionError: registration-effect-free", receipt["fault"])
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual({"stage": "signal-host", "type": "ProcessLookupError"}, shutdown["stopError"])
        self.assertIsNone(shutdown["preclean"])
        self.assertFalse((self.case / "preclean.release").exists())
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
                                     container_state=STOPPED_STATE)

        self.assertTrue((self.case / "preclean.release").exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual(0, shutdown["preclean"]["stopped"][0]["pid"])

    def test_preclean_withholds_release_when_an_unrecorded_owner_helper_is_present(self):
        _, receipt = self.run_replay(
            malformed_result=False, fail_at_registration=True,
            container_state=STOPPED_STATE, owner_census=f"{'b' * 64}\n{'c' * 64}\n",
        )

        self.assertIn({"name": "preclean-exact-owner-census", "passed": False}, receipt["assertions"])
        self.assertFalse((self.case / "preclean.release").exists())
        self.assertTrue(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["preclean"])
        self.assertEqual({"stage": "observe-stopped", "type": "AssertionError"}, shutdown["stopError"])

    def test_pilot_preclean_withholds_release_when_recorded_id_still_exists(self):
        _, receipt = self.run_replay(
            malformed_result=False, fail_at_registration=True, stop_observation_delay=27,
            container_state=STOPPED_STATE, name_found=False, id_found=True,
        )

        self.assertEqual([3], self.recorded_id_query_timeouts)
        self.assertIn({"name": "preclean-recorded-container-absent", "passed": False}, receipt["assertions"])
        self.assertFalse((self.case / "preclean.release").exists())
        self.assertTrue(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["preclean"])
        self.assertEqual({"stage": "observe-stopped", "type": "AssertionError"}, shutdown["stopError"])

    def test_pilot_preclean_releases_when_name_and_recorded_id_are_absent(self):
        _, receipt = self.run_replay(
            malformed_result=False, fail_at_registration=True, stop_observation_delay=27,
            container_state=STOPPED_STATE, name_found=False,
        )

        self.assertEqual([3], self.recorded_id_query_timeouts)
        self.assertIn({"name": "preclean-recorded-container-absent", "passed": True}, receipt["assertions"])
        self.assertTrue((self.case / "preclean.release").exists())
        self.assertFalse(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual([], shutdown["preclean"]["stopped"])

    def assert_inspect_rejection_preserves_failure_receipt(self, inspect_output, *, acceptance=None):
        _, receipt = self.run_replay(malformed_result=False, fail_at_registration=True,
                                     container_state=STOPPED_STATE, inspect_output=inspect_output,
                                     acceptance=acceptance)

        self.assertEqual("AssertionError: registration-effect-free", receipt["fault"])
        self.assertFalse((self.case / "preclean.release").exists())
        self.assertTrue(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["preclean"])
        self.assertEqual({"stage": "observe-stopped", "type": "ValueError"}, shutdown["stopError"])

    def test_empty_inspect_preserves_failure_receipt_and_withholds_release(self):
        self.assert_inspect_rejection_preserves_failure_receipt("[]")

    def test_incomplete_inspect_preserves_failure_receipt_and_withholds_release(self):
        self.assert_inspect_rejection_preserves_failure_receipt("[{}]")

    def test_preclean_withholds_release_when_inspect_returns_a_different_id(self):
        self.assert_inspect_rejection_preserves_failure_receipt(json.dumps([{
            "Id": "c" * 64,
            "Config": {"Labels": {"appsurface.run": "a" * 32}},
            "State": STOPPED_STATE,
        }]))

    def test_acceptance_preclean_requires_mount_inventory(self):
        self.assert_inspect_rejection_preserves_failure_receipt(json.dumps([{
            "Id": "b" * 64,
            "Config": {"Labels": {"appsurface.run": "a" * 32}},
            "State": STOPPED_STATE,
        }]), acceptance="cold")

    def test_acceptance_preclean_releases_after_owned_stopped_mount_inventory(self):
        inspect_output = json.dumps([{
            "Id": "b" * 64,
            "Config": {"Labels": {"appsurface.run": "a" * 32}},
            "State": STOPPED_STATE,
            "Mounts": [{
                "Type": "bind", "Source": str(self.run / ("a" * 32) / "public"),
                "Destination": "/proof/public", "RW": False,
            }],
        }])
        _, receipt = self.run_replay(
            malformed_result=False, fail_at_registration=True, container_state=STOPPED_STATE,
            inspect_output=inspect_output, acceptance="cold",
        )

        self.assertIn({"name": "preclean-no-checkout-mounts", "passed": True}, receipt["assertions"])
        self.assertTrue((self.case / "preclean.release").exists())
        self.assertFalse(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual([{"role": "worker", "id": "b" * 64, "pid": 0}], shutdown["preclean"]["stopped"])

    def test_missing_volume_identity_preserves_failure_receipt_and_withholds_release(self):
        _, receipt = self.run_replay(malformed_result=False, fail_at_registration=True, omit_marker_field="Volume")

        self.assertEqual("AssertionError: registration-effect-free", receipt["fault"])
        self.assertFalse((self.case / "preclean.release").exists())
        self.assertTrue(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["preclean"])
        self.assertEqual({"stage": "observe-stopped", "type": "ValueError"}, shutdown["stopError"])

    def test_preclean_withholds_release_when_the_marker_names_a_different_owner(self):
        host, receipt = self.run_replay(malformed_result=False, fail_at_registration=False, marker_owner="c" * 32)

        host.terminate.assert_not_called()
        self.assertEqual("AssertionError: preclean-exact-owner", receipt["fault"])
        self.assertIn({"name": "preclean-exact-owner", "passed": False}, receipt["assertions"])
        self.assertFalse((self.case / "preclean.release").exists())
        self.assertTrue(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["preclean"])
        self.assertEqual({"stage": "observe-stopped", "type": "AssertionError"}, shutdown["stopError"])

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
        self.assertEqual({"stage": "observe-stopped", "type": "TimeoutError"}, shutdown["stopError"])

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
        self.assertEqual({"stage": "wait-for-host", "type": "TimeoutError"}, shutdown["stopError"])

    def test_host_run_uses_its_first_stop_start_for_deadline_and_elapsed_time(self):
        host_run = self.replay.HostRun(self.run, {}, Mock(), io.StringIO())
        self.assertIsNone(host_run.stop_deadline)
        self.assertTrue(host_run.start_stop(100))
        self.assertFalse(host_run.start_stop(127))
        self.assertFalse(host_run.start_stop(130))

        self.assertEqual(130, host_run.stop_deadline)
        self.assertEqual(30, host_run.stop_elapsed(130))

    def assert_post_seed_readback(self, scenario, seed_release, outcome):
        baseline = {
            "realm": {"id": "realm-id"},
            "client": {"id": "client-id", "publicClient": False,
                       "redirectUris": ["http://localhost:12000/signin-oidc"]},
            "mappers": {"managed-role": {"config": {"claim.value": "viewer"}}},
            "brokers": {"google": {"enabled": True}},
        }
        after_seed = self.replay.readback.expected_after(baseline, scenario)
        original_seed_bytes = None

        def web_state(*args, **kwargs):
            nonlocal original_seed_bytes
            if not (self.case / "seeds-completed.release").exists():
                raise OSError("fixture web is waiting for readback")
            registration = json.loads((self.case / "registration.json").read_text())
            seed_path = Path(registration["RunDirectory"]) / "state/seed-result.json"
            original_seed_bytes = seed_path.read_bytes()
            replacement = json.loads(original_seed_bytes)
            replacement["expectedSubject"] = "replacement-user"
            seed_path.write_text(json.dumps(replacement))
            return io.StringIO('{"authenticated":false}')

        reaches_browser = seed_release == "unchanged"
        with patch.object(self.replay.readback, "observe", side_effect=[baseline, after_seed]) as readback, \
                patch.object(self.replay.urllib.request, "urlopen", side_effect=web_state) as web, \
                patch.object(self.replay.secrets, "token_urlsafe",
                             side_effect=["fixture-admin", "fixture-client", "fixture-user-password", "fixture-broker"]):
            _, receipt = self.run_replay(malformed_result=False, fail_at_registration=False,
                                         post_seed=scenario, browser_exit_code=0 if reaches_browser else None)

        self.assertTrue(receipt["passed"])
        self.assertEqual("unchanged", (self.case / "worker-completed.release").read_text())
        self.assertEqual(seed_release, (self.case / "seeds-completed.release").read_text())
        self.assertEqual(["fixture-admin", "fixture-admin"], [call.args[2] for call in readback.call_args_list])
        self.assertIn({"name": outcome, "passed": True}, receipt["assertions"])
        self.assertIn({"name": "web-withheld-before-readback", "passed": True}, receipt["assertions"])
        self.assertIn({"name": "post-seed-observation-complete", "passed": True}, receipt["assertions"])
        if reaches_browser:
            self.assertIsNotNone(original_seed_bytes)
            expected_digest = hashlib.sha256(original_seed_bytes).hexdigest()
            self.assertEqual(expected_digest, receipt["cases"][0]["seedReceiptSha256"])
            readback_evidence = json.loads((self.evidence / "managed-readback.json").read_text())
            self.assertEqual(expected_digest, readback_evidence["seedReceiptSha256"])
            self.assertEqual("fixture-user", json.loads((self.case / "browser.json").read_text())["ExpectedSubject"])
            self.assertEqual("fixture-user-password",
                             json.loads((self.case / "browser-private.json").read_text())["UserPassword"])
        else:
            web.assert_not_called()
            self.assertIn({"name": "web-never-launched", "passed": True}, receipt["assertions"])

    def test_unchanged_managed_state_releases_both_pauses_and_reuses_verified_seed_receipt(self):
        self.assert_post_seed_readback("post-seed-clean", "unchanged", "managed-state-unchanged")

    def test_observed_drift_rejects_before_web_starts(self):
        self.assert_post_seed_readback("drift-client", "drift", "single-declared-change")

    def test_google_baseline_override_withholds_worker_release_and_stops_owner(self):
        origins = {f"http://{host}:{port}" for host in ("localhost", "127.0.0.1") for port in (12000, 5000, 5055)}
        origins.add("https://app-dev.getskoolit.com")
        overrides = dict.fromkeys(self.replay.readback.MANAGED_GOOGLE_ENDPOINTS, False)
        overrides["tokenUrl"] = True
        baseline = {
            "realm": {"id": "realm-id", "realm": "skoolit"},
            "client": {
                "id": "client-id", "clientId": "skoolit-web", "publicClient": False,
                "redirectUris": sorted(origin + "/signin-oidc" for origin in origins),
                "logout": "##".join(sorted(origin + "/signout-callback-oidc" for origin in origins)),
                "webOrigins": sorted(origins), "standardFlowEnabled": True, "implicitFlowEnabled": False,
                "directAccessGrantsEnabled": False, "serviceAccountsEnabled": False,
            },
            "mappers": {
                "skoolit app user id": {
                    "protocolMapper": "oidc-usermodel-attribute-mapper",
                    "config": {"user.attribute": "skoolit_app_user_id", "claim.name": "appsurface.subject_id"},
                },
                "skoolit identity provider alias": {
                    "protocolMapper": "oidc-usersessionmodel-note-mapper",
                    "config": {"user.session.note": "identity_provider", "claim.name": "identity_provider"},
                },
            },
            "brokers": {"google": {"providerId": "google", "enabled": True, "config": {
                "clientId": "synthetic-proof-client", "managedEndpointOverridesSet": overrides,
            }}},
        }
        # Both observations would agree if the driver let the seed proceed.
        with patch.dict(self.replay.ACCEPTANCE_CASES, {"skoolit": ("skoolit-google",)}), \
                patch.object(self.replay.readback, "observe", return_value=baseline) as observe, \
                patch.object(self.replay.urllib.request, "urlopen") as web:
            host, receipt = self.run_replay(malformed_result=False, fail_at_registration=False,
                                            acceptance="skoolit", worker_checkpoint=True)

        self.assertEqual("AssertionError: google-managed-endpoint-overrides-absent", receipt["fault"])
        self.assertIn({"name": "google-configured-local-readback", "passed": True}, receipt["assertions"])
        self.assertIn({"name": "google-managed-endpoint-overrides-absent", "passed": False}, receipt["assertions"])
        self.assertFalse((self.case / "worker-completed.release").exists())
        self.assertFalse((self.case / "seeds-completed.release").exists())
        observe.assert_called_once()
        web.assert_not_called()
        host.terminate.assert_called_once_with()
        self.assertTrue((self.case / "preclean.release").is_file())
        self.assertFalse(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertLess(shutdown["seconds"], 30)

    def test_non_boolean_worker_ready_withholds_seed_release_and_stops_owner(self):
        with patch.object(self.replay.readback, "observe") as observe, \
                patch.object(self.replay.urllib.request, "urlopen") as web:
            host, receipt = self.run_replay(malformed_result=False, fail_at_registration=False,
                                            post_seed="post-seed-clean", worker_ready="true")

        self.assertEqual("AssertionError: worker-ready-before-seed", receipt["fault"])
        self.assertIn({"name": "worker-ready-before-seed", "passed": False}, receipt["assertions"])
        self.assertFalse((self.case / "worker-completed.release").exists())
        self.assertFalse((self.case / "seeds-completed.release").exists())
        observe.assert_not_called()
        web.assert_not_called()
        host.terminate.assert_called_once_with()
        self.assertTrue((self.case / "preclean.release").is_file())
        self.assertFalse(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertLess(shutdown["seconds"], 30)

    def assert_invalid_browser_result_stops_owner(self, exit_code, resources_closed, failed_assertion, **browser_options):
        with patch.object(self.replay.urllib.request, "urlopen", return_value=io.StringIO('{"authenticated":false}')):
            host, receipt = self.run_replay(
                malformed_result=False, fail_at_registration=False, browser_exit_code=exit_code,
                browser_resources_closed=resources_closed,
                container_state={"Running": False, "Paused": False, "Restarting": False,
                                 "Pid": 0, "Status": "exited"},
                **browser_options,
            )

        self.assertEqual(f"AssertionError: {failed_assertion}", receipt["fault"])
        self.assertIn({"name": failed_assertion, "passed": False}, receipt["assertions"])
        self.assertNotIn({"name": "real-oidc-browser:success", "passed": True}, receipt["assertions"])
        browser_evidence = self.evidence / (self.case.name + "-browser")
        self.assertTrue((browser_evidence / "partial.json").is_file())
        self.assertEqual(browser_options.get("browser_stop_on") != "unobserved",
                         (browser_evidence / "receipt.json").is_file())
        self.assertFalse((self.case / "stop.request").exists())
        host.terminate.assert_called_once_with()
        self.assertTrue((self.case / "preclean.release").is_file())
        self.assertFalse(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertLess(shutdown["seconds"], 30)
        self.assertEqual(1, shutdown["exit"])
        self.assertTrue(shutdown["preclean"]["leaseHeld"])
        self.assertEqual(0, shutdown["preclean"]["stopped"][0]["pid"])
        self.assertEqual([True], self.browser_census_after_stop)
        registration = json.loads((self.case / "registration.json").read_text())
        seed_path = Path(registration["RunDirectory"]) / "state/seed-result.json"
        self.assertEqual(hashlib.sha256(seed_path.read_bytes()).hexdigest(), shutdown["seedReceiptSha256"])
        return shutdown["browserHarness"]

    def test_nonzero_browser_exit_rejects_a_passing_receipt_and_stops_owner(self):
        self.assert_invalid_browser_result_stops_owner(1, True, "browser-exited-successfully")

    def test_browser_resources_closed_requires_a_boolean_and_stops_owner(self):
        self.assert_invalid_browser_result_stops_owner(0, "false", "real-oidc-browser:success")

    def test_unsupported_browser_receipt_schema_stops_owner_before_clean(self):
        self.assert_invalid_browser_result_stops_owner(0, True, "real-oidc-browser:success", browser_schema=2)

    def test_browser_receipt_requires_a_passing_schema_one_object(self):
        path = self.root / "browser-receipt.json"
        self.assertIsNone(self.replay.read_passing_browser_receipt(path, cold=False, tunnel=False))
        passing = {"schema": 1, "status": "passed", "resourcesClosed": True}
        for raw in (b'{"schema":', b'\xff', b'[]',
                    json.dumps({"status": "passed", "resourcesClosed": True}).encode(),
                    json.dumps({**passing, "schema": True}).encode(),
                    json.dumps({**passing, "schema": 1.0}).encode(),
                    json.dumps({**passing, "status": "failed"}).encode()):
            with self.subTest(raw=raw):
                path.write_bytes(raw)
                self.assertIsNone(self.replay.read_passing_browser_receipt(path, cold=False, tunnel=False))

        path.write_text(json.dumps(passing))
        self.assertEqual(passing, self.replay.read_passing_browser_receipt(path, cold=False, tunnel=False))

    def test_cold_browser_receipt_requires_a_positive_finite_number(self):
        path = self.root / "browser-receipt.json"
        passing = {"schema": 1, "status": "passed", "resourcesClosed": True}
        path.write_text(json.dumps(passing))
        self.assertIsNone(self.replay.read_passing_browser_receipt(path, cold=True, tunnel=False))

        for value, accepted in (
                (True, False), (False, False), ("1", False), (None, False), (0, False), (-1, False),
                (float("nan"), False), (float("inf"), False), (1, True), (0.75, True)):
            with self.subTest(value=value):
                receipt = {**passing, "loginVerifiedSeconds": value}
                path.write_text(json.dumps(receipt))
                result = self.replay.read_passing_browser_receipt(path, cold=True, tunnel=False)
                self.assertEqual(receipt if accepted else None, result)

    def test_tunnel_browser_receipt_requires_route_fields_used_by_the_proof(self):
        path = self.root / "browser-receipt.json"
        passing = {"schema": 1, "status": "passed", "resourcesClosed": True}
        path.write_text(json.dumps(passing))
        self.assertIsNone(self.replay.read_passing_browser_receipt(path, cold=False, tunnel=True))

        route = {"origin": "https://app-dev.getskoolit.com", "transport": "CONNECT", "localAddress": "127.0.0.1"}
        for routes in ({}, [None], [{"origin": route["origin"], "transport": route["transport"]}],
                       [{**route, "localAddress": 127}]):
            with self.subTest(routes=routes):
                path.write_text(json.dumps({**passing, "localRoutes": routes}))
                self.assertIsNone(self.replay.read_passing_browser_receipt(path, cold=False, tunnel=True))

        receipt = {**passing, "localRoutes": [route]}
        path.write_text(json.dumps(receipt))
        self.assertEqual(receipt, self.replay.read_passing_browser_receipt(path, cold=False, tunnel=True))

    def test_unexpected_browser_exit_saves_artifacts_and_observes_copied_processes(self):
        browser = self.assert_invalid_browser_result_stops_owner(-15, True, "browser-exited-successfully")

        self.assertEqual(-15, browser["exit"])
        self.assertFalse(browser["timedOut"])
        self.assertTrue(browser["artifactsCopied"])
        self.assertIs(browser["copiedProcessesAbsent"], True)
        self.assertEqual([], self.browser_signals)

    def test_browser_timeout_terminates_within_original_watchdog_and_rejects_late_success(self):
        browser = self.assert_invalid_browser_result_stops_owner(
            0, True, "browser-within-watchdog", browser_stop_on="terminate",
        )

        self.assertEqual(["terminate"], self.browser_signals)
        self.assertEqual([64, 10], self.browser_wait_timeouts)
        self.assertTrue(browser["timedOut"])
        self.assertEqual(0, browser["exit"])
        self.assertIs(browser["copiedProcessesAbsent"], True)

    def test_browser_timeout_records_unobserved_exit_and_retains_partial_artifacts(self):
        browser = self.assert_invalid_browser_result_stops_owner(
            -9, False, "browser-within-watchdog", browser_stop_on="unobserved", browser_process_present=True,
        )

        self.assertEqual(["terminate", "kill"], self.browser_signals)
        self.assertEqual([64, 10, 1], self.browser_wait_timeouts)
        self.assertTrue(browser["timedOut"])
        self.assertIsNone(browser["exit"])
        self.assertTrue(browser["artifactsCopied"])
        self.assertIs(browser["copiedProcessesAbsent"], False)

    def assert_replay_refuses_inconsistent_stopped_state(self, field, value):
        state = {"Running": False, "Paused": False, "Restarting": False, "Pid": 0, "Status": "exited"}
        state[field] = value
        _, receipt = self.run_replay(malformed_result=False, fail_at_registration=False, container_state=state)

        self.assertEqual("AssertionError: preclean-stopped-owned", receipt["fault"])
        self.assertFalse((self.case / "preclean.release").exists())
        self.assertTrue(self.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["preclean"])

    def test_paused_state_cannot_release_preclean_even_with_pid_zero(self):
        self.assert_replay_refuses_inconsistent_stopped_state("Paused", True)

    def test_restarting_state_cannot_release_preclean_even_with_pid_zero(self):
        self.assert_replay_refuses_inconsistent_stopped_state("Restarting", True)

    def test_null_running_flag_cannot_release_preclean(self):
        self.assert_replay_refuses_inconsistent_stopped_state("Running", None)

    def test_noninteger_pid_cannot_release_preclean(self):
        self.assert_replay_refuses_inconsistent_stopped_state("Pid", 0.0)


if __name__ == "__main__":
    unittest.main()
