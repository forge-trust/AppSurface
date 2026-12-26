"""Protect the failed replay receipt and its independently observed stop evidence."""

from contextlib import nullcontext, redirect_stdout
from dataclasses import dataclass, replace
import fcntl
from functools import partial
import hashlib
import importlib.util
import io
import json
from pathlib import Path
from subprocess import CompletedProcess, TimeoutExpired
import sys
import tempfile
import unittest
from typing import Optional
from unittest.mock import MagicMock, Mock, call, patch

from replay_environment import NORMAL_REPLAY_APPHOST_DLL, prepared_file_manifest, supervised_lease_directory


STOPPED_STATE = {"Running": False, "Paused": False, "Restarting": False, "Pid": 0, "Status": "exited"}
SIMULATED_DRIFT_CASES = ("drift-client", "drift-mapper", "drift-broker")
FIXTURE_PRIVATE_FIELDS = {
    "sample": {"admin", "client", "user", "broker"},
    "neutral": {"admin", "user", "broker"},
    "skoolit": {"admin", "client", "user", "broker"},
}


def google_broker(*, issuer="omitted", enabled=True):
    """Independent fixture for the managed broker in the sample and consumer-shaped replay."""
    return {"providerId": "google", "enabled": enabled, "directIssuerState": issuer, "config": {
        "clientId": "synthetic-proof-client", "googleIssuerState": issuer,
        "managedEndpointOverridesSet": {"authorizationUrl": False, "tokenUrl": False,
                                        "userInfoUrl": False, "logoutUrl": False},
    }}


def load_driver(name, filename):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(filename))
    driver = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(driver)
    return driver


@dataclass(frozen=True)
class HostScenario:
    malformed_result: bool = False
    registration_staged: bool = False
    publish_registration_after_wait: bool = False
    terminate_error: Optional[BaseException] = None


@dataclass(frozen=True)
class WorkerScenario:
    reaches_checkpoint: bool = False
    seed_case: Optional[str] = None
    ready_value: object = True
    receipt: Optional[dict] = None


@dataclass(frozen=True)
class BrowserScenario:
    reaches_browser: bool = False
    exit_code: Optional[int] = None
    resources_closed: object = True
    stop_on: Optional[str] = None
    process_present: bool = False
    schema: int = 1


@dataclass(frozen=True)
class StopInventoryScenario:
    observation_delay: float = 0
    container_state: Optional[dict] = None
    marker_owner: Optional[str] = None
    name_found: bool = True
    id_found: bool = False
    id_recorded: bool = True
    inspect_output: Optional[str] = None
    omit_marker_field: Optional[str] = None
    owner_census: Optional[str] = None
    rejection_elapsed: Optional[float] = None


class StopLegacyProbe(RuntimeError):
    pass


class ReplaySimulation:
    """Wire explicit lifecycle scenarios into the replay driver's process and Docker seams."""

    def __init__(self, test, host_scenario, worker_scenario, browser_scenario, stop_scenario, acceptance):
        self.test = test
        self.replay = test.replay
        self.host_scenario = host_scenario
        self.worker_scenario = worker_scenario
        self.browser_scenario = browser_scenario
        self.stop_scenario = stop_scenario
        self.acceptance = acceptance
        self.host = Mock(returncode=None)
        self.registration_json = None
        self.now = 100.0
        self.owner = "a" * 32
        self.container_id = "b" * 64
        self.container_name = f"appsurface-owned-{self.owner}-fixture"
        self.recorded_id_query_timeouts = []
        self.browser_wait_timeouts = []
        self.browser_signals = []
        self.browser_census_after_stop = []
        self.preclean_publications = []
        self.rejection_started = None

    def _write_stage_files(self, data):
        worker = self.worker_scenario
        browser = self.browser_scenario
        if browser.reaches_browser or worker.reaches_checkpoint:
            (data / "state").mkdir(parents=True)
            (data / "state/seed-result.json").write_text(json.dumps({
                "expectedSubject": "fixture-user",
                "code": "FixtureDriftWritten" if worker.seed_case in SIMULATED_DRIFT_CASES else "Seeded",
            }))
            (data / "public").mkdir()
            (data / "public/config.json").write_text("{}")
        if worker.reaches_checkpoint:
            receipt = worker.receipt if worker.receipt is not None else {
                "result": {
                    "Ready": worker.ready_value,
                    "RealmId": "realm-id",
                    "ClientInternalId": "client-id",
                },
            }
            (data / "state/worker-result.json").write_text(json.dumps(receipt))
            (self.case / "lifecycle-worker-completed.json").touch()

    def _launch_browser(self, args, kwargs):
        browser_scenario = self.browser_scenario
        self.test.assertTrue(browser_scenario.reaches_browser)
        self.test.assertEqual("/dev/stdin", args[3])
        self.test.assertIsNot(kwargs["stdin"], self.apphost_stdin)
        self.test.assertFalse((self.case / "browser-private.json").exists())
        browser_public_input = Path(args[2]).read_text()
        self.test.assertTrue(all(value not in browser_public_input for value in self.apphost_input.values()))
        self.browser_input = json.load(kwargs["stdin"])
        self.test.assertEqual(
            {"Username": "seeded-user", "UserPassword": self.apphost_input["user"]},
            self.browser_input,
        )
        output = Path(args[-1])
        (output / "partial.json").write_text('{"stage":"browser-flow"}\n')
        browser = Mock(pid=12345)

        def wait(timeout):
            self.browser_wait_timeouts.append(timeout)
            if browser_scenario.stop_on is not None and browser_scenario.stop_on not in self.browser_signals:
                self.now += timeout
                raise TimeoutExpired(args, timeout)
            (output / "receipt.json").write_text(json.dumps({
                "schema": browser_scenario.schema,
                "status": "passed",
                "resourcesClosed": browser_scenario.resources_closed,
            }))
            return browser_scenario.exit_code

        browser.wait.side_effect = wait
        browser.terminate.side_effect = lambda: self.browser_signals.append("terminate")
        browser.kill.side_effect = lambda: self.browser_signals.append("kill")
        return browser

    def _exit_host(self, stopped_observed):
        if self.host_scenario.malformed_result:
            self.result_path.write_text('{"ExitCode":')
        else:
            self.result_path.write_text(json.dumps({
                "ExitCode": self.host_exit_code,
                "ActiveRetained": False,
                "Code": "ASKEYC031" if self.worker_scenario.seed_case in SIMULATED_DRIFT_CASES else "Completed",
                "StopSeconds": 0,
            }))
        if stopped_observed:
            self.test.assertTrue(self.release_path.is_file())
            self.test.assertTrue(self.marker.is_file())
            self.test.assertTrue((self.private / "value").is_file())
            self.test.assertFalse(self.lock.closed)
            self.marker.unlink()
            (self.private / "value").unlink()
            self.private.rmdir()
        self.host.returncode = self.host_exit_code
        self.lock.close()

    def _poll_host(self):
        worker = self.worker_scenario
        if worker.seed_case and (self.case / "worker-completed.release").exists():
            (self.case / "lifecycle-seeds-completed.json").touch()
            if worker.seed_case in SIMULATED_DRIFT_CASES and (self.case / "seeds-completed.release").exists():
                self.ready_path.touch()
        if (self.browser_scenario.reaches_browser and (self.case / "stop.request").exists()
                and not self.ready_path.exists()):
            self.now += self.stop_scenario.observation_delay
            self.ready_path.touch()
        if self.host.returncode is None and self.release_path.exists():
            self._exit_host(stopped_observed=True)
        return self.host.returncode

    def _terminate_host(self):
        if self.host_scenario.terminate_error is not None:
            raise self.host_scenario.terminate_error
        if self.host_scenario.malformed_result and self.host_scenario.registration_staged:
            self._exit_host(stopped_observed=False)
        else:
            self.now += self.stop_scenario.observation_delay
            self.ready_path.touch()

    def _launch_host(self, args, kwargs):
        self.test.assertEqual(str(self.test.apphost), args[1])
        self.test.assertEqual(self.test.apphost.parent, kwargs["cwd"])
        self.case = Path(args[2])
        self.test.assertEqual("--fixture-credentials-stdin", args[4])
        self.apphost_input = json.load(kwargs["stdin"])
        self.apphost_stdin = kwargs["stdin"]
        self.test.assertFalse((self.case / "private").exists())
        inputs = json.loads((self.case / "input.json").read_text())
        scenario = args[3]
        self.test.assertEqual(inputs["Scenario"], scenario)
        scenario_family = scenario.partition("-")[0]
        expected_fixture = {
            "neutral": "neutral",
            "skoolit": "skoolit",
            "legacy": "neutral",
        }.get(scenario_family, "sample")
        self.test.assertEqual(expected_fixture, inputs["Fixture"])
        self.test.assertEqual(FIXTURE_PRIVATE_FIELDS[expected_fixture], set(self.apphost_input))
        self.test.assertTrue(all(isinstance(value, str) and value for value in self.apphost_input.values()))
        public_input = json.dumps(inputs)
        self.test.assertTrue(all(value not in public_input for value in self.apphost_input.values()))
        if self.acceptance == "legacy" and scenario == "legacy-name":
            raise StopLegacyProbe("legacy-name launch contract inspected")
        data = self.test.run / self.owner
        self.private = data / "private-inputs"
        self.private.mkdir(parents=True)
        (self.private / "value").write_text("synthetic input")
        self._write_stage_files(data)
        self.registration_json = json.dumps({
            "OwnerId": self.owner,
            "RunDirectory": str(data),
            "staged": self.host_scenario.registration_staged,
        })
        if self.host_scenario.publish_registration_after_wait:
            (self.case / "registration.pending").write_text('{"OwnerId":')
        else:
            (self.case / "registration.json").write_text(self.registration_json)
        self.test.assertIs(
            inputs["HoldForManagedReadback"],
            self.worker_scenario.seed_case is not None or self.acceptance is not None,
        )
        self.volume = inputs["VolumeName"]
        metadata = {
            "Name": self.volume,
            "CreatedAt": "fixture-created",
            "Mountpoint": "/fixture",
        }
        self.metadata = metadata
        self.volume_identity = {**metadata, "Root": {"Inode": 42}}
        lease = supervised_lease_directory(self.test.run / "leases", self.test.daemon, self.volume)
        lease.mkdir()
        self.lock = (lease / "owner.lock").open("w+b")
        self.test.addCleanup(self.lock.close)
        fcntl.flock(self.lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        self.marker = lease / "active.json"
        marker = {
            "OwnerId": (self.owner if self.stop_scenario.marker_owner is None
                        else self.stop_scenario.marker_owner),
            "DaemonId": self.test.daemon,
            "VolumeName": self.volume,
            "Volume": self.volume_identity,
            "Containers": [] if self.stop_scenario.container_state is None else [
                {"Name": self.container_name, "Role": "worker",
                 "Id": self.container_id if self.stop_scenario.id_recorded else None},
            ],
        }
        if self.stop_scenario.omit_marker_field is not None:
            del marker[self.stop_scenario.omit_marker_field]
        self.marker.write_text(json.dumps(marker))
        self.ready_path = self.case / "preclean.ready"
        self.release_path = self.case / "preclean.release"
        self.result_path = self.case / "host-result.json"
        self.host_exit_code = 0 if self.worker_scenario.seed_case == "post-seed-clean" else 1
        self.host.poll.side_effect = self._poll_host
        self.host.terminate.side_effect = self._terminate_host
        if (not self.host_scenario.registration_staged
                and not self.host_scenario.publish_registration_after_wait
                and not self.browser_scenario.reaches_browser
                and not self.worker_scenario.reaches_checkpoint):
            self.ready_path.touch()
        return self.host

    def _launch(self, args, **kwargs):
        if args[0] == "node":
            return self._launch_browser(args, kwargs)
        return self._launch_host(args, kwargs)

    def _sleep(self, seconds):
        if self.stop_scenario.rejection_elapsed is not None and self.release_path.exists():
            self.test.assertIsNotNone(self.rejection_started)
            self.test.assertGreaterEqual(self.rejection_started + self.stop_scenario.rejection_elapsed, self.now)
            self.now = self.rejection_started + self.stop_scenario.rejection_elapsed
            self.simulated_rejection_seconds = self.now - self.rejection_started
        else:
            self.now += seconds
        if not self.host_scenario.publish_registration_after_wait:
            return
        pending = self.case / "registration.pending"
        if not pending.exists():
            return
        registration = self.case / "registration.json"
        self.test.assertFalse(registration.exists())
        pending.write_text(self.registration_json)
        pending.replace(registration)
        self.ready_path.touch()

    def _run_command(self, args, **kwargs):
        if args == ["/bin/ps", "-ax", "-o", "command="]:
            self.browser_census_after_stop.append(
                self.host.terminate.called or (self.case / "stop.request").exists()
            )
            stdout = str(self.test.root / "prepared/browser/engine") if self.browser_scenario.process_present else ""
            return CompletedProcess(args, 0, stdout, "")
        command = args[3:]
        if command[0] == "info":
            return CompletedProcess(args, 0, self.test.daemon, "")
        if command == ["ps", "-aq", "--no-trunc", "--filter", f"label=appsurface.run={self.owner}"]:
            observed = self.stop_scenario.owner_census
            if observed is None:
                observed = (self.container_id if self.stop_scenario.container_state is not None
                            and (self.stop_scenario.name_found or self.stop_scenario.id_found) else "")
            return CompletedProcess(args, 0, observed, "")
        if self.stop_scenario.container_state is not None:
            if command == ["ps", "-aq", "--no-trunc", "--filter", f"name=^/{self.container_name}$"]:
                found = self.container_id if self.stop_scenario.name_found else ""
                return CompletedProcess(args, 0, found, "")
            if command == ["ps", "-aq", "--no-trunc", "--filter", f"id={self.container_id}"]:
                self.recorded_id_query_timeouts.append(kwargs["timeout"])
                found = self.container_id if self.stop_scenario.id_found else ""
                return CompletedProcess(args, 0, found, "")
            if command == ["inspect", self.container_id]:
                item = {
                    "Id": self.container_id,
                    "Config": {"Labels": {"appsurface.run": self.owner}},
                    "State": self.stop_scenario.container_state,
                }
                output = (json.dumps([item]) if self.stop_scenario.inspect_output is None
                          else self.stop_scenario.inspect_output)
                return CompletedProcess(args, 0, output, "")
            if command == ["top", self.container_id]:
                if self.stop_scenario.observation_delay:
                    self.census_timeout = kwargs["timeout"]
                    self.now += self.census_timeout
                return CompletedProcess(args, 1, "", "container is not running")
        raise AssertionError(f"unexpected fixture command: {command}")

    def run(self):
        argv = ["run-normal-supervised.py", "--preparation", str(self.test.preparation),
                "--evidence", str(self.test.evidence)]
        if self.acceptance:
            argv.extend(["--acceptance", self.acceptance])
        else:
            argv.extend(["--post-seed", self.worker_scenario.seed_case]
                        if self.worker_scenario.seed_case else ["--pilot"])
        socket = MagicMock()
        socket.__enter__.return_value.getsockname.return_value = ("127.0.0.1", 12000)
        publish = self.replay.publish_checkpoint_release

        def observe_publication(target, value, *, deadline=None):
            if target.name == "seeds-completed.release" and value == "drift":
                self.rejection_started = self.now
            if target.name == "preclean.release":
                self.test.assertEqual(self.case, target.parent)
                self.test.assertEqual("independently-observed-stopped", value)
                self.test.assertIsNotNone(deadline)
                self.test.assertFalse(target.exists())
                self.test.assertTrue(self.marker.is_file())
                self.test.assertTrue((self.private / "value").is_file())
                with (self.marker.parent / "owner.lock").open("r+b") as contender:
                    with self.test.assertRaises(BlockingIOError):
                        fcntl.flock(contender, fcntl.LOCK_EX | fcntl.LOCK_NB)
                self.preclean_publications.append(target)
            return publish(target, value, deadline=deadline)

        with patch.object(sys, "argv", argv), patch.object(self.replay.os, "umask"), \
                patch.object(self.replay, "publish_checkpoint_release", side_effect=observe_publication), \
                patch.object(self.replay, "docker_endpoint", return_value="unix:///fixture.sock"), \
                patch.object(self.replay, "dotnet_host", return_value=self.test.root / "sdk/dotnet"), \
                patch.object(self.replay.tempfile, "mkdtemp", return_value=str(self.test.run)), \
                patch.object(self.replay.socket, "socket", return_value=socket), \
                patch.object(self.replay.time, "sleep", side_effect=self._sleep), \
                patch.object(self.replay.time, "monotonic", side_effect=lambda: self.now), \
                patch.object(self.replay.subprocess, "run", side_effect=self._run_command), \
                patch.object(self.replay.subprocess, "Popen", side_effect=self._launch), \
                redirect_stdout(io.StringIO()):
            return self.replay.main()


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


    def run_replay(self, *, host=HostScenario(), worker=WorkerScenario(), browser=BrowserScenario(),
                   stop=StopInventoryScenario(), acceptance=None, expected_exit=1):
        simulation = ReplaySimulation(self, host, worker, browser, stop, acceptance)
        return self.run_simulation(simulation, expected_exit=expected_exit)

    def run_simulation(self, simulation, *, expected_exit=1):
        exit_code = simulation.run()
        receipt = json.loads(self.receipt_path.read_text())
        self.assertEqual(expected_exit, exit_code, receipt["fault"])
        return simulation, receipt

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

    def run_startup_failure(self, *, verify=None, docker=None):
        argv = ["run-normal-supervised.py", "--preparation", str(self.preparation),
                "--evidence", str(self.evidence), "--pilot"]
        with patch.object(sys, "argv", argv), patch.object(self.replay.os, "umask"), \
                patch.object(self.replay, "dotnet_host", return_value=self.root / "sdk/dotnet"), \
                patch.object(self.replay, "docker_endpoint", return_value="unix:///fixture.sock"), \
                patch.object(self.replay.tempfile, "mkdtemp", return_value=str(self.run)), \
                patch.object(self.replay, "verify_prepared_closure",
                             wraps=self.replay.verify_prepared_closure, side_effect=verify) as closure, \
                patch.object(self.replay.subprocess, "run", side_effect=docker) as command, \
                patch.object(self.replay.subprocess, "Popen") as launch, redirect_stdout(io.StringIO()):
            status = self.replay.main()
        self.assertEqual(1, status)
        launch.assert_not_called()
        receipt = json.loads(self.receipt_path.read_text())
        self.assertIs(receipt["passed"], False)
        self.assertEqual([], receipt["cases"])
        self.assertFalse(receipt.get("driverFailureShutdown"))
        self.assertEqual((json.dumps(receipt, indent=2) + "\n").encode("utf-8"), self.receipt_path.read_bytes())
        self.assertEqual(hashlib.sha256(self.preparation.read_bytes()).hexdigest(),
                         receipt["preparationSha256"])
        return receipt, closure, command

    def test_changed_prepared_closure_records_failure_before_docker_or_launch(self):
        # The receipt was valid when written. Change the staged bytes afterwards.
        self.apphost.write_bytes(b"changed after preparation")
        receipt, closure, command = self.run_startup_failure()

        self.assertTrue(receipt["fault"].startswith("ValueError:"))
        self.assertIn({"name": "prepared-host-closure", "passed": False}, receipt["assertions"])
        self.assertIsNone(receipt["daemon"])
        closure.assert_called_once()
        command.assert_not_called()

    def test_replay_refuses_to_replace_a_receipt_published_after_reservation(self):
        existing = b'{"schema":1,"passed":false,"fault":"existing"}'

        def occupy_receipt(_path, _manifest):
            self.receipt_path.write_bytes(existing)
            raise ValueError("prepared closure changed")

        with self.assertRaises(FileExistsError):
            self.run_startup_failure(verify=occupy_receipt)

        self.assertEqual(existing, self.receipt_path.read_bytes())
        self.assertEqual([self.receipt_path], list(self.evidence.iterdir()))

    def test_docker_info_timeout_records_failure_without_cleanup_authority(self):
        timeout = TimeoutExpired(["docker", "info"], 8)
        prepared = json.loads(self.preparation.read_text())
        names = ("host", "payload", "browser", "dcp", "dashboard")
        verified = []
        verify = self.replay.verify_prepared_closure

        def record_verification(root, manifest):
            result = verify(root, manifest)
            verified.append((root, manifest))
            return result

        def docker_timeout(args, **_kwargs):
            self.assertEqual(["docker", "--host", "unix:///fixture.sock", "info", "--format", "{{.ID}}"], args)
            self.assertCountEqual(
                [(Path(prepared["root"]) / name, prepared[name + "Manifest"]) for name in names],
                verified,
            )
            raise timeout

        receipt, _, command = self.run_startup_failure(verify=record_verification, docker=docker_timeout)

        self.assertTrue(receipt["fault"].startswith("TimeoutExpired:"))
        self.assertIsNone(receipt["daemon"])
        command.assert_called_once()

        # Cleanup classifies the setup-only receipt before querying the daemon.
        cleanup_evidence = self.root / "cleanup-after-timeout"
        argv = ["cleanup-stopped-normal.py", "--receipt", str(self.receipt_path),
                "--evidence", str(cleanup_evidence)]
        with patch.object(sys, "argv", argv), patch.object(self.cleanup.os, "umask"), \
                patch.object(self.cleanup, "FIXTURE_ROOT_PARENT", self.root), \
                patch.object(self.cleanup, "docker_endpoint") as endpoint, \
                patch.object(self.cleanup.subprocess, "run") as cleanup_command:
            with self.assertRaisesRegex(ValueError, "no confirmed Docker daemon identity"):
                self.cleanup.main()
        endpoint.assert_not_called()
        cleanup_command.assert_not_called()
        self.assertFalse(cleanup_evidence.exists())

    def test_closure_changed_after_completed_case_records_failure(self):
        verify = self.replay.verify_prepared_closure
        host_verifications = 0

        def change_on_recheck(root, manifest):
            nonlocal host_verifications
            if root.name == "host":
                host_verifications += 1
                if host_verifications == 2:
                    self.apphost.write_bytes(b"changed during replay")
            return verify(root, manifest)

        baseline = self.sample_managed_baseline()
        with patch.object(self.replay, "verify_prepared_closure", side_effect=change_on_recheck), \
                patch.object(self.replay.readback, "observe", side_effect=[baseline, baseline]), \
                patch.object(self.replay.urllib.request, "urlopen",
                             return_value=io.StringIO('{"authenticated":false}')):
            simulation, receipt = self.run_replay(
                worker=WorkerScenario(reaches_checkpoint=True, seed_case="post-seed-clean"),
                browser=BrowserScenario(reaches_browser=True, exit_code=0),
            )

        self.assertFalse(receipt["passed"])
        self.assertTrue(receipt["fault"].startswith("ValueError:"))
        self.assertIn({"name": "unchanged-host-closure", "passed": False}, receipt["assertions"])
        case, = receipt["cases"]
        self.assertTrue(case["preclean"]["leaseHeld"])
        self.assertTrue(case["preclean"]["activeHeld"])
        self.assertIn({"name": "stop-under30:" + case["scenario"], "passed": True}, receipt["assertions"])
        self.assertFalse(simulation.marker.exists())

    def assert_unusable_host_result_fails(self, result_text, assertion):
        simulation = ReplaySimulation(self, HostScenario(), WorkerScenario(),
                                      BrowserScenario(reaches_browser=True, exit_code=0),
                                      StopInventoryScenario(container_state=STOPPED_STATE), None)
        exit_host = simulation._exit_host

        def exit_with_unusable_result(stopped_observed):
            exit_host(stopped_observed)
            simulation.host.returncode = 0
            if result_text is None:
                simulation.result_path.unlink()
            else:
                simulation.result_path.write_text(result_text)

        with patch.object(simulation, "_exit_host", side_effect=exit_with_unusable_result), \
                patch.object(self.replay.urllib.request, "urlopen",
                             return_value=io.StringIO('{"authenticated":false}')):
            _, receipt = self.run_simulation(simulation)

        self.assertIs(receipt["passed"], False)
        self.assertEqual(f"AssertionError: {assertion}", receipt["fault"])
        self.assertIn({"name": "host-exit:success-0", "passed": True}, receipt["assertions"])
        self.assertIn({"name": assertion, "passed": False}, receipt["assertions"])
        self.assertEqual([], receipt["cases"])
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual(0, shutdown["exit"])
        self.assertIsNone(shutdown["result"])
        self.assertEqual(simulation.volume_identity, shutdown["preclean"]["volumeIdentity"])
        self.assertTrue(shutdown["preclean"]["leaseHeld"])
        self.assertEqual([simulation.release_path], simulation.preclean_publications)
        simulation.host.terminate.assert_not_called()

    def test_success_exit_without_host_result_fails_and_retains_the_stop_observation(self):
        self.assert_unusable_host_result_fails(None, "host-result-present:success-0")

    def test_success_exit_with_null_host_result_fails_and_retains_the_stop_observation(self):
        self.assert_unusable_host_result_fails("null", "host-result-object:success-0")

    def write_fixture_host_trace(self, case):
        host = self.apphost.parent
        (case / "host.trace").write_text(
            f"Property APP_CONTEXT_BASE_DIRECTORY = {host}\n"
            f"Property PROBING_DIRECTORIES = {host}\n"
            f"Property TRUSTED_PLATFORM_ASSEMBLIES = {self.apphost}\n"
            f"Launch host: {self.root / 'sdk/dotnet'}, app: {self.apphost}, argc: 3\n"
        )

    def test_preflight_rejection_uses_its_own_receipt_before_the_supervised_lifecycle(self):
        scenario = "skoolit-google-id-only"
        profile = replace(self.replay.ACCEPTANCE_PROFILES["skoolit"], scenarios=(scenario,))
        simulation = ReplaySimulation(self, HostScenario(), WorkerScenario(), BrowserScenario(),
                                      StopInventoryScenario(), "skoolit")

        def reject_before_build(args, _kwargs):
            case = Path(args[2])
            self.assertEqual(scenario, args[3])
            (case / "registration-rejection.json").write_text(json.dumps({"Code": "ASKEYC027"}))
            self.write_fixture_host_trace(case)
            return Mock(returncode=44, **{"poll.return_value": 44})

        with patch.dict(self.replay.ACCEPTANCE_PROFILES, {"skoolit": profile}), \
                patch.object(simulation, "_launch_host", side_effect=reject_before_build):
            _, receipt = self.run_simulation(simulation, expected_exit=0)

        self.assertIs(receipt["passed"], True)
        case, = receipt["cases"]
        self.assertEqual(44, case["exit"])
        self.assertIsNone(case["result"])
        self.assertIsNone(case["preclean"])
        self.assertIn({"name": "pregraph-binding-or-issuer-rejection", "passed": True}, receipt["assertions"])
        self.assertIn({"name": "pregraph-no-preclean-needed", "passed": True}, receipt["assertions"])

    def test_live_reader_waits_for_published_registration(self):
        simulation, receipt = self.run_replay(
            host=HostScenario(malformed_result=True, publish_registration_after_wait=True))

        self.assertIn({"name": "registration-effect-free", "passed": True}, receipt["assertions"])
        self.assertFalse((simulation.case / "registration.pending").exists())
        self.assertEqual(simulation.volume_identity, receipt["driverFailureShutdown"][0]["preclean"]["volumeIdentity"])
        simulation.host.terminate.assert_not_called()

    def test_legacy_name_launch_uses_neutral_fixture_before_provisioning(self):
        simulation, receipt = self.run_replay(acceptance="legacy")

        self.assertEqual("StopLegacyProbe: legacy-name launch contract inspected", receipt["fault"])
        self.assertEqual([], receipt["cases"])
        self.assertEqual("legacy-name", json.loads((simulation.case / "input.json").read_text())["Scenario"])
        self.assertEqual("neutral", json.loads((simulation.case / "input.json").read_text())["Fixture"])
        self.assertFalse((simulation.case / "registration.json").exists())
        self.assertFalse((simulation.case / "legacy-name.json").exists())
        self.assertFalse((self.run / ("a" * 32)).exists())
        self.assertEqual([], list((self.run / "leases").rglob("active.json")))

    def test_failed_legacy_bootstrap_check_preserves_identity_in_receipt(self):
        bootstrap = {"volume": "fixture-original", "label": "fixture-label", "createdAt": "fixture-created",
                     "activeCleared": True, "stopSeconds": 30}
        legacy = Mock()
        legacy.prime.return_value = bootstrap
        simulation = ReplaySimulation(self, HostScenario(), WorkerScenario(), BrowserScenario(),
                                      StopInventoryScenario(), "legacy")

        def launch_host(args, _kwargs):
            case = Path(args[2])
            if args[3] == "legacy-name":
                volume = "fixture-original" if case.name.startswith("legacy-original-name") else "fixture-moved"
                (case / "realm.json").write_text("{}")
                (case / "legacy-name.json").write_text(json.dumps({"volume": volume, "importPath": str(case / "realm.json")}))
                code = 0
            else:
                self.assertEqual("legacy-missing", args[3])
                (case / "registration.json").write_text(json.dumps({"RunDirectory": str(self.run / "absent")}))
                (case / "host-result.json").write_text(json.dumps({
                    "Code": "ASKEYC028", "ActiveRetained": False, "StopSeconds": 0,
                }))
                self.write_fixture_host_trace(case)
                code = 1
            return Mock(returncode=code, **{"poll.return_value": code, "wait.return_value": code})

        def docker(args, **_kwargs):
            if args[3:] == ["info", "--format", "{{.ID}}"]:
                return CompletedProcess(args, 0, self.daemon, "")
            self.assertEqual(["volume", "ls", "--format", "{{.Name}}"], args[3:])
            return CompletedProcess(args, 0, "", "")

        with patch.object(simulation, "_launch_host", side_effect=launch_host), \
                patch.object(simulation, "_run_command", side_effect=docker), \
                patch.object(self.replay.importlib.util, "module_from_spec", return_value=legacy), \
                patch.object(self.replay._legacy_spec.loader, "exec_module"):
            _, receipt = self.run_simulation(simulation)

        self.assertIs(receipt["passed"], False)
        self.assertEqual("AssertionError: legacy-bootstrap-stopped-before-clean", receipt["fault"])
        legacy.prime.assert_called_once()
        self.assertIn({"name": "legacy-bootstrap-stopped-before-clean", "passed": False}, receipt["assertions"])
        self.assertEqual({key: bootstrap[key] for key in ("volume", "label", "createdAt", "activeCleared")},
                         receipt["legacyBootstrap"])
        self.assertFalse((self.evidence / "legacy-bootstrap.json").exists())

    def test_partial_host_result_during_shutdown_preserves_original_failure_receipt(self):
        simulation, receipt = self.run_replay(host=HostScenario(malformed_result=True, registration_staged=True))

        simulation.host.terminate.assert_called_once_with()
        self.assertFalse(receipt["passed"])
        self.assertEqual("AssertionError: registration-effect-free", receipt["fault"])
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["preclean"])
        self.assertIsNone(shutdown["result"])
        self.assertEqual("JSONDecodeError", shutdown["resultReadError"])
        self.assertNotIn("stopError", shutdown)
        self.assertTrue(simulation.marker.exists())

    def test_signal_failure_is_recorded_without_replacing_the_original_failure(self):
        simulation, receipt = self.run_replay(host=HostScenario(
            registration_staged=True, terminate_error=ProcessLookupError("synthetic signal failure")))

        simulation.host.terminate.assert_called_once_with()
        self.assertEqual("AssertionError: registration-effect-free", receipt["fault"])
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual({"stage": "signal-host", "type": "ProcessLookupError"}, shutdown["stopError"])
        self.assertIsNone(shutdown["preclean"])
        self.assertFalse((simulation.case / "preclean.release").exists())
        self.assertTrue(simulation.marker.exists())

    def test_failure_shutdown_stop_observation_qualifies_volume_after_marker_clear(self):
        simulation, receipt = self.run_replay(host=HostScenario(registration_staged=True))

        simulation.host.terminate.assert_called_once_with()
        self.assertEqual("AssertionError: registration-effect-free", receipt["fault"])
        self.assertFalse(simulation.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertLess(shutdown["seconds"], 30)
        self.assertEqual(simulation.volume_identity, shutdown["preclean"]["volumeIdentity"])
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
                output = simulation.volume
            elif command[:2] == ["volume", "inspect"]:
                output = json.dumps([{**simulation.metadata, "Driver": "local", "Scope": "local", "Options": None}])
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

        self.assertEqual([simulation.volume], removals)
        self.assertTrue(json.loads((evidence / "receipt.json").read_text())["volumeRemoved"])

    def test_failed_completion_reports_preclean_when_host_already_exited(self):
        simulation, receipt = self.run_replay(host=HostScenario(malformed_result=True))

        simulation.host.terminate.assert_not_called()
        self.assertTrue(receipt["fault"].startswith("JSONDecodeError:"))
        self.assertFalse(simulation.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["seconds"])
        self.assertEqual(simulation.volume_identity, shutdown["preclean"]["volumeIdentity"])
        self.assertIsNone(shutdown["result"])
        self.assertEqual("JSONDecodeError", shutdown["resultReadError"])

    def test_preclean_releases_after_a_definite_stop_and_empty_census(self):
        simulation, receipt = self.run_replay(
            host=HostScenario(malformed_result=True),
            stop=StopInventoryScenario(container_state=STOPPED_STATE),
        )

        self.assertTrue((simulation.case / "preclean.release").exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual(0, shutdown["preclean"]["stopped"][0]["pid"])

    def test_preclean_withholds_release_when_an_unrecorded_owner_helper_is_present(self):
        simulation, receipt = self.run_replay(
            host=HostScenario(registration_staged=True),
            stop=StopInventoryScenario(
                container_state=STOPPED_STATE, owner_census=f"{'b' * 64}\n{'c' * 64}\n",
            ),
        )

        self.assertIn({"name": "preclean-exact-owner-census", "passed": False}, receipt["assertions"])
        self.assertFalse((simulation.case / "preclean.release").exists())
        self.assertTrue(simulation.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["preclean"])
        self.assertEqual({"stage": "observe-stopped", "type": "AssertionError"}, shutdown["stopError"])

    def test_pilot_preclean_withholds_release_when_recorded_id_still_exists(self):
        simulation, receipt = self.run_replay(
            host=HostScenario(registration_staged=True),
            stop=StopInventoryScenario(
                observation_delay=27, container_state=STOPPED_STATE, name_found=False, id_found=True,
            ),
        )

        self.assertEqual([3], simulation.recorded_id_query_timeouts)
        self.assertIn({"name": "preclean-recorded-container-absent", "passed": False}, receipt["assertions"])
        self.assertFalse((simulation.case / "preclean.release").exists())
        self.assertTrue(simulation.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["preclean"])
        self.assertEqual({"stage": "observe-stopped", "type": "AssertionError"}, shutdown["stopError"])

    def test_acceptance_preclean_requires_a_recorded_id_when_the_name_is_absent(self):
        simulation, receipt = self.run_replay(
            host=HostScenario(registration_staged=True),
            stop=StopInventoryScenario(container_state=STOPPED_STATE, name_found=False, id_recorded=False),
            acceptance="cold",
        )

        self.assertEqual([], simulation.recorded_id_query_timeouts)
        self.assertIn({"name": "preclean-recorded-container-absent", "passed": False}, receipt["assertions"])
        self.assertFalse((simulation.case / "preclean.release").exists())
        self.assertTrue(simulation.marker.exists())

    def test_pilot_preclean_allows_an_absent_name_without_a_recorded_id(self):
        simulation, receipt = self.run_replay(
            host=HostScenario(registration_staged=True),
            stop=StopInventoryScenario(container_state=STOPPED_STATE, name_found=False, id_recorded=False),
        )

        self.assertEqual([], simulation.recorded_id_query_timeouts)
        self.assertTrue((simulation.case / "preclean.release").exists())
        self.assertFalse(simulation.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual([], shutdown["preclean"]["stopped"])

    def test_pilot_preclean_releases_when_name_and_recorded_id_are_absent(self):
        simulation, receipt = self.run_replay(
            host=HostScenario(registration_staged=True),
            stop=StopInventoryScenario(
                observation_delay=27, container_state=STOPPED_STATE, name_found=False,
            ),
        )

        self.assertEqual([3], simulation.recorded_id_query_timeouts)
        self.assertIn({"name": "preclean-recorded-container-absent", "passed": True}, receipt["assertions"])
        self.assertTrue((simulation.case / "preclean.release").exists())
        self.assertFalse(simulation.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual([], shutdown["preclean"]["stopped"])

    def assert_inspect_rejection_preserves_failure_receipt(self, inspect_output, *, acceptance=None):
        simulation, receipt = self.run_replay(
            host=HostScenario(registration_staged=True),
            stop=StopInventoryScenario(container_state=STOPPED_STATE, inspect_output=inspect_output),
            acceptance=acceptance,
        )

        self.assertEqual("AssertionError: registration-effect-free", receipt["fault"])
        self.assertFalse((simulation.case / "preclean.release").exists())
        self.assertTrue(simulation.marker.exists())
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
        simulation, receipt = self.run_replay(
            host=HostScenario(registration_staged=True),
            stop=StopInventoryScenario(container_state=STOPPED_STATE, inspect_output=inspect_output),
            acceptance="cold",
        )

        self.assertIn({"name": "preclean-no-checkout-mounts", "passed": True}, receipt["assertions"])
        self.assertTrue((simulation.case / "preclean.release").exists())
        self.assertFalse(simulation.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual([{"role": "worker", "id": "b" * 64, "pid": 0}], shutdown["preclean"]["stopped"])

    def test_missing_volume_identity_preserves_failure_receipt_and_withholds_release(self):
        simulation, receipt = self.run_replay(
            host=HostScenario(registration_staged=True),
            stop=StopInventoryScenario(omit_marker_field="Volume"),
        )

        self.assertEqual("AssertionError: registration-effect-free", receipt["fault"])
        self.assertFalse((simulation.case / "preclean.release").exists())
        self.assertTrue(simulation.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["preclean"])
        self.assertEqual({"stage": "observe-stopped", "type": "ValueError"}, shutdown["stopError"])

    def test_preclean_withholds_release_when_the_marker_names_a_different_owner(self):
        simulation, receipt = self.run_replay(stop=StopInventoryScenario(marker_owner="c" * 32))

        simulation.host.terminate.assert_not_called()
        self.assertEqual("AssertionError: preclean-exact-owner", receipt["fault"])
        self.assertIn({"name": "preclean-exact-owner", "passed": False}, receipt["assertions"])
        self.assertFalse((simulation.case / "preclean.release").exists())
        self.assertTrue(simulation.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertIsNone(shutdown["preclean"])
        self.assertEqual({"stage": "observe-stopped", "type": "AssertionError"}, shutdown["stopError"])

    def test_census_uses_remaining_stop_budget_and_cannot_release_at_expiry(self):
        simulation, receipt = self.run_replay(
            host=HostScenario(registration_staged=True),
            stop=StopInventoryScenario(
                observation_delay=27,
                container_state={"Running": False, "Paused": False, "Restarting": False,
                                 "Pid": 0, "Status": "exited"},
            ),
        )

        simulation.host.terminate.assert_called_once_with()
        self.assertEqual(3, simulation.census_timeout)
        self.assertFalse((simulation.case / "preclean.release").exists())
        self.assertTrue(simulation.marker.exists())
        self.assertEqual("AssertionError: registration-effect-free", receipt["fault"])
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual(30, shutdown["seconds"])
        self.assertIsNone(shutdown["preclean"])
        self.assertEqual({"stage": "observe-stopped", "type": "TimeoutError"}, shutdown["stopError"])

    def test_stop_request_expiry_does_not_start_a_second_shutdown_budget(self):
        with patch.object(self.replay.urllib.request, "urlopen", return_value=io.StringIO('{"authenticated":false}')):
            simulation, receipt = self.run_replay(
                browser=BrowserScenario(reaches_browser=True, exit_code=0),
                stop=StopInventoryScenario(
                    observation_delay=27,
                    container_state={"Running": False, "Paused": False, "Restarting": False,
                                     "Pid": 0, "Status": "exited"},
                ),
            )

        simulation.host.terminate.assert_not_called()
        self.assertTrue((simulation.case / "stop.request").exists())
        self.assertEqual(3, simulation.census_timeout)
        self.assertFalse((simulation.case / "preclean.release").exists())
        self.assertTrue(simulation.marker.exists())
        self.assertEqual("TimeoutError: normal replay stop deadline exhausted", receipt["fault"])
        shutdown, = receipt["driverFailureShutdown"]
        self.assertEqual(30, shutdown["seconds"])
        self.assertIsNone(shutdown["preclean"])
        self.assertEqual({"stage": "wait-for-host", "type": "TimeoutError"}, shutdown["stopError"])

    def test_preclean_uses_the_first_hosts_lease_and_uid_expectation_after_another_launch(self):
        def launch_with_held_marker(volume, owner, container_id, inode, policy):
            case = self.run / volume
            private = case / "private-worker"
            private.mkdir(parents=True)
            (private / "bindings.json").write_text("{}")
            (case / "registration.json").write_text(json.dumps({"OwnerId": owner, "RunDirectory": str(case)}))
            lease = self.replay.LeaseTarget(self.run / "leases", self.daemon, volume)
            lease.directory.mkdir(parents=True)
            lock = (lease.directory / "owner.lock").open("w+b")
            self.addCleanup(lock.close)
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            marker = {
                "OwnerId": owner, "DaemonId": self.daemon, "VolumeName": volume,
                "Volume": {"Name": volume, "CreatedAt": "fixture-created",
                           "Mountpoint": f"/volumes/{volume}", "Root": {"Inode": inode}},
                "Containers": [{
                    "Name": f"{volume}-keycloak", "Id": container_id, "Role": "keycloak",
                    "HistoricalServerUser": policy.require_historical_server_user,
                }],
            }
            (lease.directory / "active.json").write_text(json.dumps(marker))
            return self.replay.HostRun(case, {"VolumeName": volume}, Mock(), io.StringIO(), lease,
                                       preclean_acceptance=policy)

        historical = self.replay.PrecleanAcceptance(
            confidential_client=False, historical_uid=True, require_historical_server_user=True, theme_directory=None,
        )
        later_policy = replace(historical, require_historical_server_user=False)
        first_owner, first_id = "a" * 32, "b" * 64
        first = launch_with_held_marker("original-volume", first_owner, first_id, 42, historical)
        second = launch_with_held_marker("moved-volume", "c" * 32, "d" * 64, 43, later_policy)
        self.assertNotEqual(first.lease.directory, second.lease.directory)
        mounts = [
            {"Type": "volume", "Name": first.lease.volume_name,
             "Source": "/fixture", "Destination": "/opt/keycloak/data"},
            {"Type": "bind", "Source": "/volumes/original-volume",
             "Destination": "/volume-observer", "RW": False},
            {"Type": "bind", "Source": str(first.case / "private-server"),
             "Destination": "/proof/server", "RW": False},
        ]

        for user in ("0:0", "1000:0"):
            with self.subTest(user=user):
                stopped_command = Mock(side_effect=[
                    CompletedProcess([], 0, first_id, ""),
                    CompletedProcess([], 0, json.dumps([{
                        "Id": first_id, "State": STOPPED_STATE, "Mounts": mounts,
                        "Config": {"Labels": {"appsurface.run": first_owner}, "User": user,
                                   "Image": self.replay.KEYCLOAK_IMAGE},
                    }]), ""),
                    CompletedProcess([], 1, "", "container is not running"),
                    CompletedProcess([], 0, first_id, ""),
                ])
                checks = []
                if user != "1000:0":
                    with self.assertRaisesRegex(AssertionError, "recorded-historical-server-user-and-private-mount"):
                        self.replay.observe_stopped_owner(first, stopped_command=stopped_command, checks=checks)
                    self.assertEqual(3, stopped_command.call_count)
                    self.assertTrue((first.lease.directory / "active.json").exists())
                    continue

                observed = self.replay.observe_stopped_owner(first, stopped_command=stopped_command, checks=checks)
                self.assertEqual("original-volume", observed["volumeIdentity"]["Name"])
                self.assertEqual({"Inode": 42}, observed["volumeIdentity"]["Root"])
                self.assertEqual([{"role": "keycloak", "id": first_id, "pid": 0}], observed["stopped"])
                self.assertEqual([
                    call("ps", "-aq", "--no-trunc", "--filter", "name=^/original-volume-keycloak$"),
                    call("inspect", first_id),
                    call("top", first_id, allowed=(0, 1)),
                    call("ps", "-aq", "--no-trunc", "--filter", f"label=appsurface.run={first_owner}"),
                ], stopped_command.call_args_list)
                self.assertIn({"name": "recorded-historical-server-user-and-private-mount", "passed": True}, checks)
                self.assertIn({"name": "preclean-exact-owner-census", "passed": True}, checks)

    def test_preclean_volume_bind_requires_the_exact_qualified_mountpoint(self):
        expectations = self.replay.PrecleanAcceptance(
            confidential_client=False, historical_uid=False,
            require_historical_server_user=False, theme_directory=None,
        )
        for source, passed in (("/volumes/custom/data", True),
                               ("/var/lib/docker/volumes/fixture-volume/_data", False),
                               ("/volumes/custom/data/", False),
                               ("/volumes/other/data", False)):
            with self.subTest(source=source):
                checks = []
                outcome = nullcontext() if passed else self.assertRaisesRegex(AssertionError, "preclean-no-checkout-mounts")
                with outcome:
                    self.replay.verify_acceptance_preclean_container(
                        {"Role": "worker"},
                        {"Mounts": [{"Type": "bind", "Source": source, "Destination": "/proof/volume", "RW": False}]},
                        expectations, run_directory=self.run, owner_fence_established=True,
                        volume_name="fixture-volume", volume_mountpoint="/volumes/custom/data",
                        check=partial(self.replay.record_check, checks),
                    )
                self.assertIn({"name": "preclean-no-checkout-mounts", "passed": passed}, checks)

    def test_preclean_anchor_private_mount_matches_the_launch_client_mode(self):
        private_mount = {"Type": "bind", "Source": str(self.run / "private-anchor"),
                         "Destination": "/proof/private", "RW": False}
        for confidential in (False, True):
            for has_mount in (False, True):
                with self.subTest(confidential=confidential, has_mount=has_mount):
                    expectations = self.replay.PrecleanAcceptance(
                        confidential_client=confidential, historical_uid=False,
                        require_historical_server_user=False, theme_directory=None,
                    )
                    checks = []
                    passed = has_mount == confidential
                    assertion = "anchor-private-mount-only-for-confidential"
                    outcome = nullcontext() if passed else self.assertRaisesRegex(AssertionError, assertion)
                    with outcome:
                        self.replay.verify_acceptance_preclean_container(
                            {"Role": "anchor"}, {"Mounts": [private_mount] if has_mount else []}, expectations,
                            run_directory=self.run, owner_fence_established=True, volume_name="fixture-volume",
                            volume_mountpoint="/fixture",
                            check=partial(self.replay.record_check, checks),
                        )
                    self.assertIn({"name": assertion, "passed": passed}, checks)

    def test_host_run_uses_its_first_stop_start_for_deadline_and_elapsed_time(self):
        lease = self.replay.LeaseTarget(self.run / "leases", self.daemon, "fixture-volume")
        host_run = self.replay.HostRun(self.run, {}, Mock(), io.StringIO(), lease)
        self.assertIsNone(host_run.stop_deadline)
        self.assertTrue(host_run.start_stop(100))
        self.assertFalse(host_run.start_stop(127))
        self.assertFalse(host_run.start_stop(130))

        self.assertEqual(130, host_run.stop_deadline)
        self.assertEqual(30, host_run.stop_elapsed(130))

    def test_preclean_discovered_before_discovery_expiry_uses_the_stop_deadline(self):
        ready = self.run / "preclean.ready"
        release = self.run / "preclean.release"
        lease = self.replay.LeaseTarget(self.run / "leases", self.daemon, "fixture-volume")
        process = Mock()
        process.poll.side_effect = lambda: 0 if release.is_file() else None
        host_run = self.replay.HostRun(self.run, {}, process, io.StringIO(), lease)
        now = 100.0
        observation = {"stopped": []}

        def advance_sleep(seconds):
            nonlocal now
            if not ready.is_file():
                now = 249.5
                ready.touch()
            else:
                now += seconds

        def docker(*args, **kwargs):
            nonlocal now
            now = 251.0
            return CompletedProcess(args, 0, "", "")

        def observe(run, *, stopped_command, checks):
            stopped_command("info")
            return observation

        docker_command = Mock(side_effect=docker)
        with patch.object(self.replay.time, "monotonic", side_effect=lambda: now), \
                patch.object(self.replay.time, "sleep", side_effect=advance_sleep), \
                patch.object(self.replay, "observe_stopped_owner", side_effect=observe):
            self.replay.wait_for_host(host_run, docker_command=docker_command, checks=[])

        docker_command.assert_called_once_with("info", timeout=8, allowed=(0,))
        self.assertEqual(279.5, host_run.stop_deadline)
        self.assertIs(observation, host_run.stopped_observation)
        self.assertEqual("independently-observed-stopped", release.read_text())

    @staticmethod
    def sample_managed_baseline():
        return {
            "realm": {"id": "realm-id"},
            "client": {"id": "client-id", "publicClient": False,
                       "redirectUris": ["http://localhost:12000/signin-oidc"]},
            "mappers": {"managed-role": {"config": {"claim.value": "viewer"}}},
            "brokers": {"google": google_broker()},
        }

    @staticmethod
    def sample_post_seed_observations():
        # Hand-authored observations keep the test independent of the driver's expected state.
        return {
            "drift-client": {
                "realm": {"id": "realm-id"},
                "client": {"id": "client-id", "publicClient": False,
                           "redirectUris": ["http://127.0.0.1:19999/adversarial-callback"]},
                "mappers": {"managed-role": {"config": {"claim.value": "viewer"}}},
                "brokers": {"google": google_broker()},
            },
            "drift-mapper": {
                "realm": {"id": "realm-id"},
                "client": {"id": "client-id", "publicClient": False,
                           "redirectUris": ["http://localhost:12000/signin-oidc"]},
                "mappers": {"managed-role": {"config": {"claim.value": "adversarial"}}},
                "brokers": {"google": google_broker()},
            },
            "drift-broker": {
                "realm": {"id": "realm-id"},
                "client": {"id": "client-id", "publicClient": False,
                           "redirectUris": ["http://localhost:12000/signin-oidc"]},
                "mappers": {"managed-role": {"config": {"claim.value": "viewer"}}},
                "brokers": {"google": google_broker(enabled=False)},
            },
            "unexpected": {
                "realm": {"id": "realm-id"},
                "client": {"id": "client-id", "publicClient": False,
                           "redirectUris": ["http://127.0.0.1:19999/adversarial-callback"]},
                "mappers": {"managed-role": {"config": {"claim.value": "adversarial"}}},
                "brokers": {"google": google_broker()},
            },
        }

    def assert_post_seed_readback(self, scenario, after_seed, seed_release, outcome, *, rejection_elapsed=None):
        baseline = self.sample_managed_baseline()
        original_seed_bytes = None
        reaches_browser = seed_release == "unchanged"
        simulation = ReplaySimulation(
            self, HostScenario(), WorkerScenario(reaches_checkpoint=True, seed_case=scenario),
            BrowserScenario(reaches_browser=reaches_browser, exit_code=0 if reaches_browser else None),
            (StopInventoryScenario(container_state=STOPPED_STATE, rejection_elapsed=rejection_elapsed)
             if not reaches_browser else StopInventoryScenario()), None,
        )

        def web_state(*args, **kwargs):
            nonlocal original_seed_bytes
            if not (simulation.case / "seeds-completed.release").exists():
                raise OSError("fixture web is waiting for readback")
            registration = json.loads((simulation.case / "registration.json").read_text())
            seed_path = Path(registration["RunDirectory"]) / "state/seed-result.json"
            original_seed_bytes = seed_path.read_bytes()
            replacement = json.loads(original_seed_bytes)
            replacement["expectedSubject"] = "replacement-user"
            seed_path.write_text(json.dumps(replacement))
            return io.StringIO('{"authenticated":false}')

        with patch.object(self.replay.readback, "observe", side_effect=[baseline, after_seed]) as readback, \
                patch.object(self.replay.urllib.request, "urlopen", side_effect=web_state) as web, \
                patch.object(self.replay, "run_browser", wraps=self.replay.run_browser) as browser, \
                patch.object(self.replay.secrets, "token_urlsafe",
                             side_effect=["fixture-admin", "fixture-client", "fixture-user-password", "fixture-broker"]):
            _, receipt = self.run_simulation(simulation, expected_exit=0)

        self.assertTrue(receipt["passed"])
        self.assertEqual("unchanged", (simulation.case / "worker-completed.release").read_text())
        self.assertEqual(seed_release, (simulation.case / "seeds-completed.release").read_text())
        self.assertEqual(["fixture-admin", "fixture-admin"], [call.args[2] for call in readback.call_args_list])
        self.assertEqual([False, False], [call.kwargs["seed"] for call in readback.call_args_list])
        self.assertEqual(readback.call_args_list[0].args, readback.call_args_list[1].args)
        self.assertEqual(readback.call_args_list[0].kwargs, readback.call_args_list[1].kwargs)
        self.assertIn({"name": outcome, "passed": True}, receipt["assertions"])
        self.assertIn({"name": "web-withheld-before-readback", "passed": True}, receipt["assertions"])
        self.assertIn({"name": "post-seed-observation-complete", "passed": True}, receipt["assertions"])
        case, = receipt["cases"]
        self.assertEqual([simulation.case / "preclean.release"], simulation.preclean_publications)
        self.assertTrue(case["preclean"]["leaseHeld"])
        self.assertTrue(case["preclean"]["activeHeld"])
        self.assertEqual(simulation.volume_identity, case["preclean"]["volumeIdentity"])
        self.assertLess(case["result"]["StopSeconds"], 30)
        self.assertIn({"name": "stop-under30:" + case["scenario"], "passed": True}, receipt["assertions"])
        if rejection_elapsed is not None:
            self.assertAlmostEqual(rejection_elapsed, simulation.simulated_rejection_seconds)
        self.assertFalse(simulation.marker.exists())
        self.assertFalse((self.run / ("a" * 32) / "private-inputs").exists())
        if reaches_browser:
            browser.assert_called_once()
            self.assertIsNotNone(original_seed_bytes)
            expected_digest = hashlib.sha256(original_seed_bytes).hexdigest()
            self.assertEqual(expected_digest, receipt["cases"][0]["seedReceiptSha256"])
            readback_evidence = json.loads((self.evidence / "managed-readback.json").read_text())
            self.assertEqual(expected_digest, readback_evidence["seedReceiptSha256"])
            self.assertEqual("fixture-user", json.loads((simulation.case / "browser.json").read_text())["ExpectedSubject"])
            self.assertFalse((simulation.case / "browser-private.json").exists())
        else:
            web.assert_not_called()
            browser.assert_not_called()
            simulation.host.terminate.assert_not_called()
            self.assertEqual(scenario + "-0", case["scenario"])
            self.assertEqual(1, case["exit"])
            self.assertEqual("ASKEYC031", case["result"]["Code"])
            self.assertIs(case["result"]["ActiveRetained"], False)
            self.assertEqual([{"role": "worker", "id": "b" * 64, "pid": 0}], case["preclean"]["stopped"])
            self.assertIn({"name": "preclean-stopped-owned", "passed": True}, receipt["assertions"])
            self.assertIn({"name": "post-seed-rejection-latched", "passed": True}, receipt["assertions"])
            self.assertIn({"name": "drift-rejection-under30", "passed": True}, receipt["assertions"])
            self.assertIn({"name": "web-never-launched", "passed": True}, receipt["assertions"])
            self.assertFalse((simulation.case / "lifecycle-real-web-intent.json").exists())
            self.assertFalse((simulation.case / "stop.request").exists())
            registration = json.loads((simulation.case / "registration.json").read_text())
            seed_path = Path(registration["RunDirectory"]) / "state/seed-result.json"
            self.assertEqual("FixtureDriftWritten", json.loads(seed_path.read_text())["code"])
            self.assertEqual(hashlib.sha256(seed_path.read_bytes()).hexdigest(), case["seedReceiptSha256"])
            readback_evidence = json.loads((self.evidence / "managed-readback.json").read_text())
            self.assertEqual(baseline, readback_evidence["before"])
            self.assertEqual(after_seed, readback_evidence["after"])
            self.assertEqual(case["seedReceiptSha256"], readback_evidence["seedReceiptSha256"])

    def test_unchanged_managed_state_releases_both_pauses_and_reuses_verified_seed_receipt(self):
        self.assert_post_seed_readback("post-seed-clean", self.sample_managed_baseline(),
                                       "unchanged", "managed-state-unchanged")

    def test_observed_client_drift_rejects_before_web_starts(self):
        self.assert_post_seed_readback("drift-client", self.sample_post_seed_observations()["drift-client"],
                                       "drift", "single-declared-change", rejection_elapsed=29.999)

    def test_observed_mapper_drift_rejects_before_web_starts(self):
        self.assert_post_seed_readback("drift-mapper", self.sample_post_seed_observations()["drift-mapper"],
                                       "drift", "single-declared-change")

    def test_observed_broker_drift_rejects_before_web_starts(self):
        self.assert_post_seed_readback("drift-broker", self.sample_post_seed_observations()["drift-broker"],
                                       "drift", "single-declared-change")

    def assert_unexpected_post_seed_state(self, scenario, fault, *, changed=None):
        baseline = self.sample_managed_baseline()
        if changed is None:
            changed = self.sample_post_seed_observations()["unexpected"]
        with patch.object(self.replay.readback, "observe", side_effect=[baseline, changed]), \
                patch.object(self.replay.urllib.request, "urlopen",
                             return_value=io.StringIO('{"authenticated":false}')) as web, \
                patch.object(self.replay, "run_browser", wraps=self.replay.run_browser) as browser:
            simulation, receipt = self.run_replay(
                worker=WorkerScenario(reaches_checkpoint=True, seed_case=scenario),
                stop=StopInventoryScenario(container_state=STOPPED_STATE),
            )

        self.assertEqual("AssertionError: " + fault, receipt["fault"])
        self.assertIn({"name": fault, "passed": False}, receipt["assertions"])
        self.assertTrue((simulation.case / "worker-completed.release").is_file())
        self.assertFalse((simulation.case / "seeds-completed.release").exists())
        self.assertFalse((self.evidence / "managed-readback.json").exists())
        self.assertFalse((simulation.case / "lifecycle-real-web-intent.json").exists())
        self.assertFalse((simulation.case / "stop.request").exists())
        web.assert_not_called()
        browser.assert_not_called()
        simulation.host.terminate.assert_called_once_with()
        self.assertEqual([simulation.case / "preclean.release"], simulation.preclean_publications)
        self.assertTrue((simulation.case / "preclean.release").is_file())
        self.assertFalse(simulation.marker.exists())
        self.assertFalse((self.run / ("a" * 32) / "private-inputs").exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertLess(shutdown["seconds"], 30)
        self.assertTrue(shutdown["preclean"]["leaseHeld"])
        self.assertTrue(shutdown["preclean"]["activeHeld"])
        self.assertEqual(simulation.volume_identity, shutdown["preclean"]["volumeIdentity"])
        self.assertEqual([{"role": "worker", "id": "b" * 64, "pid": 0}], shutdown["preclean"]["stopped"])

    def test_unexpected_post_seed_state_withholds_web_release_and_stops_owner(self):
        self.assert_unexpected_post_seed_state("post-seed-clean", "managed-state-unchanged")

    def test_allowed_issuer_transition_withholds_web_release_and_stops_owner(self):
        """protects=seed boundary fails_when=omitted to canonical drift releases web no_claim=live shutdown"""
        changed = self.sample_managed_baseline()
        changed["brokers"]["google"] = google_broker(issuer="canonical")
        self.assert_unexpected_post_seed_state("post-seed-clean", "managed-state-unchanged", changed=changed)

    def test_invalid_issuer_after_seed_withholds_web_release_and_stops_owner(self):
        """protects=seed boundary fails_when=an invalid issuer releases web no_claim=live shutdown"""
        changed = self.sample_managed_baseline()
        changed["brokers"]["google"] = google_broker(issuer="invalid")
        self.assert_unexpected_post_seed_state("post-seed-clean", "google-issuer-after-invalid", changed=changed)

    def test_client_drift_with_an_additional_mapper_change_is_rejected(self):
        self.assert_unexpected_post_seed_state("drift-client", "single-declared-change")

    def test_mapper_drift_with_an_additional_client_change_is_rejected(self):
        self.assert_unexpected_post_seed_state("drift-mapper", "single-declared-change")

    def test_broker_drift_rejects_a_different_pair_of_changes(self):
        self.assert_unexpected_post_seed_state("drift-broker", "single-declared-change")

    def test_drift_rejection_at_thirty_seconds_exceeds_the_bound(self):
        baseline = self.sample_managed_baseline()
        changed = self.sample_post_seed_observations()["drift-client"]
        with patch.object(self.replay.readback, "observe", side_effect=[baseline, changed]), \
                patch.object(self.replay.urllib.request, "urlopen") as web, \
                patch.object(self.replay, "run_browser", wraps=self.replay.run_browser) as browser:
            simulation, receipt = self.run_replay(
                worker=WorkerScenario(reaches_checkpoint=True, seed_case="drift-client"),
                stop=StopInventoryScenario(container_state=STOPPED_STATE, rejection_elapsed=30),
            )

        self.assertEqual(30, simulation.simulated_rejection_seconds)
        self.assertEqual("AssertionError: drift-rejection-under30", receipt["fault"])
        self.assertIn({"name": "drift-rejection-under30", "passed": False}, receipt["assertions"])
        self.assertEqual([simulation.case / "preclean.release"], simulation.preclean_publications)
        self.assertFalse(simulation.marker.exists())
        simulation.host.terminate.assert_not_called()
        web.assert_not_called()
        browser.assert_not_called()

    def assert_google_baseline_rejected(self, broker, fault):
        origins = {f"http://{host}:{port}" for host in ("localhost", "127.0.0.1") for port in (12000, 5000, 5055)}
        origins.add("https://app-dev.getskoolit.com")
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
            "brokers": {"google": broker},
        }
        # Both observations would agree if the driver let the seed proceed.
        profile = replace(self.replay.ACCEPTANCE_PROFILES["skoolit"], scenarios=("skoolit-google",))
        with patch.dict(self.replay.ACCEPTANCE_PROFILES, {"skoolit": profile}), \
                patch.object(self.replay.readback, "observe", return_value=baseline) as observe, \
                patch.object(self.replay.urllib.request, "urlopen") as web:
            simulation, receipt = self.run_replay(
                worker=WorkerScenario(reaches_checkpoint=True), acceptance="skoolit",
            )

        self.assertEqual("AssertionError: " + fault, receipt["fault"])
        self.assertIn({"name": "google-configured-local-readback", "passed": True}, receipt["assertions"])
        self.assertIn({"name": fault, "passed": False}, receipt["assertions"])
        self.assertFalse((simulation.case / "worker-completed.release").exists())
        self.assertFalse((simulation.case / "seeds-completed.release").exists())
        observe.assert_called_once()
        web.assert_not_called()
        simulation.host.terminate.assert_called_once_with()
        self.assertTrue((simulation.case / "preclean.release").is_file())
        self.assertFalse(simulation.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertLess(shutdown["seconds"], 30)

    def test_google_baseline_override_withholds_worker_release_and_stops_owner(self):
        """protects=endpoint policy fails_when=canonical issuer masks an override no_claim=real provider"""
        broker = google_broker(issuer="canonical")
        broker["config"]["managedEndpointOverridesSet"]["tokenUrl"] = True
        self.assert_google_baseline_rejected(broker, "google-managed-endpoint-overrides-absent")

    def test_google_baseline_invalid_issuer_withholds_worker_release_and_stops_owner(self):
        """protects=worker pause fails_when=stable invalid readbacks release seed no_claim=real provider"""
        self.assert_google_baseline_rejected(google_broker(issuer="invalid"), "google-issuer-before-invalid")

    def test_pure_library_aspire_hosting_reference_withholds_worker_release_and_stops_owner(self):
        origins = ["http://localhost:12000", "http://127.0.0.1:12000"]
        baseline = {
            "realm": {"id": "realm-id", "realm": "appsurface-dev"},
            "client": {
                "id": "client-id", "clientId": "appsurface-web", "publicClient": True,
                "redirectUris": [origin + "/signin-appsurface-oidc" for origin in origins],
                "logout": "##".join(origin + "/signout-callback-appsurface-oidc" for origin in origins),
                "webOrigins": origins, "standardFlowEnabled": True, "implicitFlowEnabled": False,
                "directAccessGrantsEnabled": False, "serviceAccountsEnabled": False,
            },
            "brokers": {},
        }
        worker_receipt = {
            "result": {"Ready": True, "RealmId": "realm-id", "ClientInternalId": "client-id",
                       "Writes": 0, "Readbacks": 1, "Retries": 0, "UnknownWrites": 0},
            "reconciliationSeconds": 1.0,
            "assemblies": [{"location": "/proof/code/ForgeTrust.AppSurface.Auth.Keycloak.dll"}],
            "workerReferences": ["System.Runtime", "ForgeTrust.AppSurface.Auth.Keycloak"],
            "pureReferences": ["System.Runtime", "Aspire.Hosting.Keycloak"],
        }

        with patch.object(self.replay.readback, "observe", return_value=baseline), \
                patch.object(self.replay.urllib.request, "urlopen") as web:
            simulation, receipt = self.run_replay(
                worker=WorkerScenario(reaches_checkpoint=True, receipt=worker_receipt), acceptance="cold",
            )

        self.assertEqual("AssertionError: extracted-worker-only", receipt["fault"])
        self.assertIn({"name": "extracted-worker-only", "passed": False}, receipt["assertions"])
        self.assertFalse((simulation.case / "worker-completed.release").exists())
        web.assert_not_called()
        simulation.host.terminate.assert_called_once_with()
        self.assertTrue((simulation.case / "preclean.release").is_file())
        self.assertFalse(simulation.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertLess(shutdown["seconds"], 30)

    def test_non_boolean_worker_ready_withholds_seed_release_and_stops_owner(self):
        with patch.object(self.replay.readback, "observe") as observe, \
                patch.object(self.replay.urllib.request, "urlopen") as web:
            simulation, receipt = self.run_replay(
                worker=WorkerScenario(reaches_checkpoint=True, seed_case="post-seed-clean", ready_value="true"),
            )

        self.assertEqual("AssertionError: worker-ready-before-seed", receipt["fault"])
        self.assertIn({"name": "worker-ready-before-seed", "passed": False}, receipt["assertions"])
        self.assertFalse((simulation.case / "worker-completed.release").exists())
        self.assertFalse((simulation.case / "seeds-completed.release").exists())
        observe.assert_not_called()
        web.assert_not_called()
        simulation.host.terminate.assert_called_once_with()
        self.assertTrue((simulation.case / "preclean.release").is_file())
        self.assertFalse(simulation.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertLess(shutdown["seconds"], 30)

    def assert_invalid_browser_result_stops_owner(self, browser, failed_assertion):
        with patch.object(self.replay.urllib.request, "urlopen", return_value=io.StringIO('{"authenticated":false}')):
            simulation, receipt = self.run_replay(
                browser=browser,
                stop=StopInventoryScenario(container_state=STOPPED_STATE),
            )

        self.assertEqual(f"AssertionError: {failed_assertion}", receipt["fault"])
        self.assertIn({"name": failed_assertion, "passed": False}, receipt["assertions"])
        self.assertNotIn({"name": "real-oidc-browser:success", "passed": True}, receipt["assertions"])
        browser_evidence = self.evidence / (simulation.case.name + "-browser")
        self.assertTrue((browser_evidence / "partial.json").is_file())
        self.assertEqual(browser.stop_on != "unobserved",
                         (browser_evidence / "receipt.json").is_file())
        self.assertFalse((simulation.case / "stop.request").exists())
        simulation.host.terminate.assert_called_once_with()
        self.assertTrue((simulation.case / "preclean.release").is_file())
        self.assertFalse(simulation.marker.exists())
        shutdown, = receipt["driverFailureShutdown"]
        self.assertLess(shutdown["seconds"], 30)
        self.assertEqual(1, shutdown["exit"])
        self.assertTrue(shutdown["preclean"]["leaseHeld"])
        self.assertEqual(0, shutdown["preclean"]["stopped"][0]["pid"])
        self.assertEqual([True], simulation.browser_census_after_stop)
        registration = json.loads((simulation.case / "registration.json").read_text())
        seed_path = Path(registration["RunDirectory"]) / "state/seed-result.json"
        self.assertEqual(hashlib.sha256(seed_path.read_bytes()).hexdigest(), shutdown["seedReceiptSha256"])
        return simulation, shutdown["browserHarness"]

    def test_nonzero_browser_exit_rejects_a_passing_receipt_and_stops_owner(self):
        self.assert_invalid_browser_result_stops_owner(
            BrowserScenario(reaches_browser=True, exit_code=1), "browser-exited-successfully",
        )

    def test_browser_resources_closed_requires_a_boolean_and_stops_owner(self):
        self.assert_invalid_browser_result_stops_owner(
            BrowserScenario(reaches_browser=True, exit_code=0, resources_closed="false"),
            "real-oidc-browser:success",
        )

    def test_unsupported_browser_receipt_schema_stops_owner_before_clean(self):
        self.assert_invalid_browser_result_stops_owner(
            BrowserScenario(reaches_browser=True, exit_code=0, schema=2), "real-oidc-browser:success",
        )


    def test_unexpected_browser_exit_saves_artifacts_and_observes_copied_processes(self):
        simulation, browser = self.assert_invalid_browser_result_stops_owner(
            BrowserScenario(reaches_browser=True, exit_code=-15), "browser-exited-successfully",
        )

        self.assertEqual(-15, browser["exit"])
        self.assertFalse(browser["timedOut"])
        self.assertTrue(browser["artifactsCopied"])
        self.assertIs(browser["copiedProcessesAbsent"], True)
        self.assertEqual([], simulation.browser_signals)

    def test_browser_timeout_terminates_within_original_watchdog_and_rejects_late_success(self):
        simulation, browser = self.assert_invalid_browser_result_stops_owner(
            BrowserScenario(reaches_browser=True, exit_code=0, stop_on="terminate"),
            "browser-within-watchdog",
        )

        self.assertEqual(["terminate"], simulation.browser_signals)
        self.assertEqual([64, 10], simulation.browser_wait_timeouts)
        self.assertTrue(browser["timedOut"])
        self.assertEqual(0, browser["exit"])
        self.assertIs(browser["copiedProcessesAbsent"], True)

    def test_browser_timeout_records_unobserved_exit_and_retains_partial_artifacts(self):
        simulation, browser = self.assert_invalid_browser_result_stops_owner(
            BrowserScenario(reaches_browser=True, exit_code=-9, resources_closed=False,
                            stop_on="unobserved", process_present=True),
            "browser-within-watchdog",
        )

        self.assertEqual(["terminate", "kill"], simulation.browser_signals)
        self.assertEqual([64, 10, 1], simulation.browser_wait_timeouts)
        self.assertTrue(browser["timedOut"])
        self.assertIsNone(browser["exit"])
        self.assertTrue(browser["artifactsCopied"])
        self.assertIs(browser["copiedProcessesAbsent"], False)

    def assert_replay_refuses_inconsistent_stopped_state(self, field, value):
        state = {"Running": False, "Paused": False, "Restarting": False, "Pid": 0, "Status": "exited"}
        state[field] = value
        simulation, receipt = self.run_replay(stop=StopInventoryScenario(container_state=state))

        self.assertEqual("AssertionError: preclean-stopped-owned", receipt["fault"])
        self.assertFalse((simulation.case / "preclean.release").exists())
        self.assertTrue(simulation.marker.exists())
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


class NormalReplayValidationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.replay = load_driver("normal_replay_validation", "run-normal-supervised.py")

    def browser_receipt_path(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        return Path(scratch.name) / "browser-receipt.json"

    def check_broker(self, broker, phase, checks):
        self.replay.check_google_broker({"google": broker}, partial(self.replay.record_check, checks), phase=phase)

    def test_google_requires_complete_categorical_evidence_at_both_pauses(self):
        """protects=fail-closed evidence fails_when=missing or stale categories qualify no_claim=Admin API"""
        for phase in ("before", "after"):
            for issuer in ("omitted", "canonical"):
                checks = []
                self.check_broker(google_broker(issuer=issuer), phase, checks)
                self.assertIn({"name": f"google-issuer-{phase}-{issuer}", "passed": True}, checks)
            for issuer in (None, "", "invalid", "canonical ", "sensitive-value", False, 0, [], {}):
                checks = []
                with self.subTest(phase=phase, issuer=issuer), self.assertRaisesRegex(
                    AssertionError, f"^google-issuer-{phase}-invalid$"
                ):
                    self.check_broker(google_broker(issuer=issuer), phase, checks)
                self.assertNotIn("sensitive-value", json.dumps(checks))
            broker = google_broker()
            del broker["config"]["googleIssuerState"]
            with self.assertRaisesRegex(AssertionError, f"^google-issuer-{phase}-invalid$"):
                self.check_broker(broker, phase, [])

    def test_only_google_with_four_explicitly_clear_controls_qualifies(self):
        """protects=endpoint controls fails_when=malformed flags or provider substitution pass no_claim=real login"""
        for phase in ("before", "after"):
            for key in ("authorizationUrl", "tokenUrl", "userInfoUrl", "logoutUrl"):
                for value in (True, 0, None, "false"):
                    broker = google_broker(issuer="canonical")
                    flags = broker["config"]["managedEndpointOverridesSet"]
                    if value is None:
                        del flags[key]
                    else:
                        flags[key] = value
                    with self.subTest(phase=phase, key=key, value=value), self.assertRaisesRegex(
                        AssertionError, "^google-managed-endpoint-overrides-absent$"
                    ):
                        self.check_broker(broker, phase, [])
            broker = google_broker(issuer="canonical")
            broker["providerId"] = "oidc"
            with self.assertRaisesRegex(AssertionError, "^google-configured-local-readback$"):
                self.check_broker(broker, phase, [])

    def test_issuer_category_must_survive_the_seed_even_in_drift_controls(self):
        """protects=strict comparison fails_when=allowed representations are interchangeable no_claim=live seed"""
        receipt = self.replay.JsonReceiptSnapshot({"code": "Seeded"}, "seed-digest")
        for before, after in (("canonical", "omitted"), ("omitted", "canonical")):
            for scenario in ("skoolit-google", "post-seed-clean", "drift-broker"):
                drift = scenario == "drift-broker"
                baseline = {"brokers": {"google": google_broker(issuer=before)}}
                observed = {"brokers": {"google": google_broker(issuer=after, enabled=not drift)}}
                fault = "single-declared-change" if drift else "managed-state-unchanged"
                with self.subTest(before=before, scenario=scenario), self.assertRaisesRegex(AssertionError, fault):
                    self.replay.verify_post_seed_readback(
                        baseline, observed, receipt, scenario=scenario, drift=drift,
                        acceptance_realm=None, check=partial(self.replay.record_check, []),
                    )

    def test_post_seed_readback_uses_launched_host_drift_expectation(self):
        """protects=launched drift policy fails_when=table changes reinterpret the seed no_claim=real worker"""
        for scenario, drift, table_expectation in (
            ("drift-client", True, self.replay.CaseExpectation()),
            ("success", False, self.replay.CaseExpectation(startup=self.replay.StartupOutcome.DRIFT_REJECTED)),
        ):
            with self.subTest(scenario=scenario):
                baseline = {"state": "before", "brokers": {"google": google_broker(issuer="canonical")}}
                observed = {**baseline, "state": "after"} if drift else baseline.copy()
                receipt = self.replay.JsonReceiptSnapshot({"code": "seeded"}, "seed-digest")
                checks = []

                def check(name, passed):
                    checks.append(name)
                    self.assertTrue(passed, name)

                with patch.dict(self.replay.CASE_EXPECTATIONS, {scenario: table_expectation}), \
                        patch.object(self.replay.readback, "expected_after", return_value=observed) as expected_after:
                    result = self.replay.verify_post_seed_readback(
                        baseline, observed, receipt, scenario=scenario, drift=drift, acceptance_realm=None, check=check,
                    )

                expected_after.assert_called_once_with(baseline, scenario)
                self.assertEqual(["google-configured-local-readback", "google-issuer-after-canonical",
                                  "google-managed-endpoint-overrides-absent", "single-declared-change"]
                                 if drift else ["managed-state-unchanged"], checks)
                self.assertEqual(observed, result["after"])

    def test_qualified_worker_reconciliation_seconds(self):
        cases = (
            ({"reconciliationSeconds": 7.5, "elapsedSeconds": 31.0, "workerExecutionSeconds": 45.0}, 7.5),
            ({"reconciliationSeconds": 31.0, "elapsedSeconds": 7.5}, None),
            ({"elapsedSeconds": 12.0, "workerExecutionSeconds": 40.0}, 12.0),
            ({"workerExecutionSeconds": 1.0}, None),
            ({"reconciliationSeconds": None, "elapsedSeconds": 12.0}, None),
            ({"reconciliationSeconds": True, "elapsedSeconds": 12.0}, None),
            ({"reconciliationSeconds": "12", "elapsedSeconds": 12.0}, None),
            ({"reconciliationSeconds": float("nan"), "elapsedSeconds": 12.0}, None),
            ({"reconciliationSeconds": float("inf"), "elapsedSeconds": 12.0}, None),
            ({"reconciliationSeconds": 0}, None),
            ({"reconciliationSeconds": -0.1}, None),
            ({"reconciliationSeconds": 29.999}, 29.999),
            ({"reconciliationSeconds": 30}, None),
            ({"reconciliationSeconds": 4}, 4),
            ({}, None),
        )

        for envelope, expected in cases:
            with self.subTest(envelope=envelope):
                self.assertEqual(expected, self.replay.qualified_worker_reconciliation_seconds(envelope))

    def test_worker_reference_inventories_are_required_and_aspire_hosting_free(self):
        valid = {"workerReferences": ["ForgeTrust.AppSurface.Auth.Keycloak"], "pureReferences": ["System.Runtime"]}
        self.assertTrue(self.replay.has_no_aspire_hosting_references(valid))
        for field in valid:
            with self.subTest(field=field, missing=True):
                self.assertFalse(self.replay.has_no_aspire_hosting_references(
                    {name: references for name, references in valid.items() if name != field}))
            for invalid in ([], "System.Runtime", [None], [" "], ["aspire.hosting.Keycloak"]):
                with self.subTest(field=field, references=invalid):
                    self.assertFalse(self.replay.has_no_aspire_hosting_references({**valid, field: invalid}))

    def test_browser_receipt_requires_a_passing_schema_one_object(self):
        path = self.browser_receipt_path()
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
        path = self.browser_receipt_path()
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
        path = self.browser_receipt_path()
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


if __name__ == "__main__":
    unittest.main()
