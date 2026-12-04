"""Portable checks for coverage transport. Fixtures grant no native coverage."""

import importlib.util
import os
from pathlib import Path
import struct
import subprocess
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import binding
import observation_worker_hits as worker_hits


spec = importlib.util.spec_from_file_location(
    "observation_coverage", Path(__file__).with_name("observation-coverage.py"))
coverage = importlib.util.module_from_spec(spec)
spec.loader.exec_module(coverage)
NONE_COMPOSED_REPORT = b"""<coverage><packages><package><classes>
  <class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxWorkerProcess"><lines><line hits="1"/></lines></class>
  <class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxEmptyObservationExecution/&lt;RunCoreAsync&gt;d__0"><lines><line hits="1"/></lines></class>
  <class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxControlConnection"><lines><line hits="1"/></lines></class>
  <class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxProtectedDeployment"><lines><line hits="1"/></lines></class>
  <class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxProtectedNode"><lines><line hits="1"/></lines></class>
  <class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxRunAccountNss"><lines><line hits="1"/></lines></class>
  <class name="ForgeTrust.AppSurface.Evidence.Contracts.EvidenceWorkerExecution"><lines><line hits="1"/></lines></class>
  <class name="ForgeTrust.AppSurface.Evidence.Contracts.EvidenceLinuxWorkerSupervisor"><lines><line hits="1"/></lines></class>
</classes></package></packages></coverage>"""
NEGATIVE_SUPERVISOR_REPORT = b"""<coverage><packages><package><classes>
  <class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxWorkerProcess"><lines><line hits="1"/></lines></class>
</classes></package></packages></coverage>"""

SUPERVISOR_REPLAY_TYPES = (
    "EvidenceProtectedLaunchInput", "LinuxAccountUtility", "LinuxCgroupProbe",
    "LinuxControlListener", "LinuxEmptyObservationControlServer", "LinuxOutputPipes",
    "LinuxOwnerActivation", "LinuxOwnerGuard", "LinuxProcessIdentity", "LinuxRunAccounts",
    "LinuxRunWorkspace", "LinuxSystemdBackend", "LinuxWorkerProcess",
)
NEGATIVE_SUPERVISOR_REPLAY_TYPES = SUPERVISOR_REPLAY_TYPES + (
    "LinuxN04CheckpointOwner", "LinuxN07CheckpointOwner", "LinuxN10PendingStartCheckpoint",
    "LinuxN12LeaderExitObservation",
)
WORKER_REPLAY_TYPES = (
    "EvidenceAdmissionResult", "EvidenceLinuxArtifactRoot", "EvidenceWorkerExecution",
    "EvidenceLinuxWorkerSupervisor",
)
ROOT_TYPES_REQUIRED_IN_NONE_REPORT = (
    "LinuxEmptyObservationExecution", "LinuxControlConnection", "LinuxProtectedDeployment",
    "LinuxProtectedNode", "LinuxRunAccountNss",
)


class ObservationCoverageTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.inputs = self.root / "inputs"
        self.inputs.mkdir()
        self.evidence = self.root / "evidence"
        (self.evidence / "native" / "retained").mkdir(parents=True)
        self.replay = self.inputs / "coverage-replay"
        self.artifact = self.root / "observation-coverage"
        self.commit = "a" * 40
        self.tree = "b" * 40
        self.build = {"sdk_version": "10.0.402", "tool": {
            "directories": {}, "files": {coverage.MODULE + ".dll": {"sha256": "original"}}}}
        coverage.save(self.evidence / "source.json", {"tree": self.tree})
        coverage.save(self.evidence / "build.json", self.build)
        coverage.save(self.evidence / "native" / "result.json", {
            "selector": "None",
            "build_receipt_sha256": binding.digest((self.evidence / "build.json").read_bytes()),
        })
        (self.evidence / "native" / "retained" / "fixture-result.json").write_bytes(b"joined pristine fixture")
        environment = patch.dict(os.environ, {
            "C1_INPUTS": str(self.inputs), "C1_EVIDENCE": str(self.evidence),
            "C1_SOURCE": self.commit, "C1_SELECTOR": "None", "RUNNER_TEMP": str(self.root),
            "GITHUB_REPOSITORY": "forge-trust/AppSurface", "GITHUB_RUN_ID": "101",
            "GITHUB_RUN_ATTEMPT": "2",
        })
        environment.start()
        self.addCleanup(environment.stop)

    def fake_coverlet(self, args, **kwargs):
        if args[-2] == "retain-completed-fixture":
            self.assertEqual(binding.digest(b"joined pristine fixture"), args[-1])
            return
        artifact = Path(args[args.index("--output") + 1])
        selector = os.environ["C1_SELECTOR"]
        worker = artifact.parent.name == "worker"
        self.assertEqual("/tmp" if worker else str(self.replay / "hits"), kwargs["env"]["TMPDIR"])
        includes = [args[index + 1] for index, arg in enumerate(args) if arg == "--include"]
        excludes = [args[index + 1] for index, arg in enumerate(args) if arg == "--exclude-by-file"]
        prefix = "[ForgeTrust.AppSurface.Evidence.Supervision]ForgeTrust.AppSurface.Evidence."
        if worker:
            namespace = "Contracts"
            types = WORKER_REPLAY_TYPES
        else:
            namespace = "Supervision"
            selected = SUPERVISOR_REPLAY_TYPES if selector == "None" else NEGATIVE_SUPERVISOR_REPLAY_TYPES
            types = selected + ROOT_TYPES_REQUIRED_IN_NONE_REPORT
        self.assertEqual([f"{prefix}{namespace}.{name}*" for name in types], includes,
                         "Replay instrumentation filters")
        self.assertEqual(worker, "--single-hit" in args)
        self.assertEqual(["**/obj/**/LibraryImports.g.cs", "**/LinuxEmptyObservationExecution.Entry.cs",
                          "**/LinuxProtectedDeployment.Platform.cs",
                          "**/Worker/EvidenceLinuxWorkerSupervisor.cs"], excludes)
        if worker:
            self.assertEqual(str(self.replay / "supervisor.json"), args[args.index("--merge-with") + 1])
            report = NONE_COMPOSED_REPORT
        else:
            report = b"{}" if selector == "None" else NEGATIVE_SUPERVISOR_REPORT
        artifact.write_bytes(report)
        work = artifact.parent
        (work / "plan").mkdir()
        (work / "build.json").write_bytes(b"instrumented build")
        (work / "plan" / "plan.json").write_bytes(b"instrumented plan")
        coverage.save(work / "result.json", {
            "selector": selector, "build_receipt_sha256": binding.digest(b"instrumented build"),
            "plan_sha256": binding.digest(b"instrumented plan"),
        })

    def test_report_binds_commit_tree_run_attempt_and_exact_bytes(self):
        with (patch.object(binding, "verify_build") as verify,
              patch.object(binding, "validate_result"),
              patch.object(subprocess, "run", side_effect=self.fake_coverlet)):
            coverage.capture()
        byte_content = (self.artifact / "coverage.cobertura.xml").read_bytes()
        replay = (self.artifact / "result.json").read_bytes()
        self.assertEqual(NONE_COMPOSED_REPORT, byte_content)
        self.assertEqual((self.replay / "worker" / "result.json").read_bytes(), replay)
        self.assertEqual(verify.call_count, 3)
        self.assertEqual(binding.decode((self.artifact / "receipt.json").read_bytes()), {
            "schemaVersion": 2, "selector": "None", "commit": self.commit, "tree": self.tree,
            "sdk": "10.0.402", "repository": "forge-trust/AppSurface",
            "runId": "101", "runAttempt": "2", "reportSha256": binding.digest(byte_content),
            "sourceCaptureSha256": binding.digest((self.evidence / "source.json").read_bytes()),
            "replayResultSha256": binding.digest(replay),
        })

    def capture_negative_selector(self, selector, flushed, *, completed_selector=None):
        def run(args, **kwargs):
            self.fake_coverlet(args, **kwargs)
            (self.replay / "supervisor-flush").write_bytes(flushed)
            if completed_selector:
                path = self.replay / "result.json"
                value = binding.decode(path.read_bytes())
                path.write_bytes(binding.canonical({**value, "selector": completed_selector}))

        with (patch.dict(os.environ, {"C1_SELECTOR": selector}),
              patch.object(coverage, "retain_pristine_fixture") as retain,
              patch.object(binding, "verify_build") as verify,
              patch.object(binding, "validate_result"),
              patch.object(subprocess, "run", side_effect=run) as command):
            coverage.capture()
        retain.assert_not_called()
        command.assert_called_once()
        self.assertEqual([selector, selector], [call.args[3] for call in verify.call_args_list])

    def test_negative_selector_binds_the_exact_completed_supervisor_replay(self):
        self.capture_negative_selector("N04", b"1")
        receipt = binding.decode((self.artifact / "receipt.json").read_bytes())
        self.assertEqual("N04", receipt["selector"])
        report = (self.artifact / "coverage.cobertura.xml").read_bytes()
        self.assertEqual(NEGATIVE_SUPERVISOR_REPORT, report)
        self.assertEqual(binding.digest(report), receipt["reportSha256"])
        self.assertEqual(binding.digest((self.replay / "result.json").read_bytes()), receipt["replayResultSha256"])

    def test_owner_death_without_a_flush_records_no_coverage_report(self):
        self.capture_negative_selector("N13", b"0")
        receipt = binding.decode((self.artifact / "receipt.json").read_bytes())
        self.assertIsNone(receipt["reportSha256"])
        self.assertEqual({"receipt.json", "result.json"}, {path.name for path in self.artifact.iterdir()})

    def test_missing_flush_on_other_selectors_fails_closed(self):
        with self.assertRaisesRegex(binding.Rejected, "coverage-supervisor-flush"):
            self.capture_negative_selector("N04", b"0")
        self.assertFalse(self.artifact.exists())

    def test_a_different_selector_cannot_supply_hits(self):
        with self.assertRaisesRegex(binding.Rejected, "coverage-replay-binding"):
            self.capture_negative_selector("N04", b"1", completed_selector="N05")
        self.assertFalse(self.artifact.exists())

    def test_pristine_result_with_a_stale_build_digest_cannot_start_replay(self):
        actual_build = self.evidence / "build.json"
        actual_build.write_bytes(actual_build.read_bytes() + b"\n")
        with (patch.object(binding, "verify_build"),
              patch.object(binding, "validate_result"),
              patch.object(subprocess, "run") as command):
            with self.assertRaisesRegex(binding.Rejected, "coverage-original-binding"):
                coverage.capture()
        self.assertFalse(self.artifact.exists())
        command.assert_not_called()

    def test_failed_replay_does_not_publish_any_coverage(self):
        with (patch.object(binding, "verify_build"),
              patch.object(binding, "validate_result"),
              patch.object(subprocess, "run", side_effect=subprocess.CalledProcessError(1, "coverlet"))):
            with self.assertRaises(subprocess.CalledProcessError):
                coverage.capture()
        self.assertFalse(self.artifact.exists())

    def test_completed_fixture_is_retained_only_with_exact_joined_receipt(self):
        parent = self.root.resolve() / "appsurface-evidence-fixture"
        generation = "f" * 32
        child = parent / generation
        parent.mkdir(mode=0o700)
        child.mkdir(mode=0o700)
        fixture = child / "fixture-result.json"
        good = {"schema": "issue779-native-n01-n02-n03-fixture-v1", "generation": generation,
                "n01_exit": 0, "owned_process_groups_joined": True}
        original_lstat = Path.lstat

        def root_lstat(path):
            info = original_lstat(path)
            fields = list(info)
            fields[4:6] = [0, 0]
            return os.stat_result(fields, {"st_mtime_ns": info.st_mtime_ns, "st_ctime_ns": info.st_ctime_ns})

        # Keep the real file-reader identity checks optional here. They are
        # exercised in binding tests, while this case tests retention policy.
        with (patch.object(coverage, "FIXTURE_PARENT", parent), patch.object(os, "geteuid", return_value=0),
              patch.object(Path, "lstat", root_lstat), patch.object(binding, "read", side_effect=lambda path, *a, **kw: path.read_bytes())):
            for data in ({**good, "owned_process_groups_joined": False}, {**good, "n01_exit": 1}):
                fixture.write_bytes(binding.canonical(data))
                fixture.chmod(0o600)
                with self.assertRaisesRegex(ValueError, "does not match"):
                    coverage.retain_completed_fixture(binding.digest(fixture.read_bytes()))
            fixture.write_bytes(binding.canonical(good))
            with self.assertRaisesRegex(ValueError, "does not match"):
                coverage.retain_completed_fixture("d" * 64)
            coverage.retain_completed_fixture(binding.digest(fixture.read_bytes()))
        self.assertFalse(parent.exists())
        retained = self.root / ("appsurface-evidence-coverage-retained-" + generation) / generation / fixture.name
        self.assertEqual(good, binding.decode(retained.read_bytes()))

    def test_replay_rejects_changed_payload_outside_supervision_before_dispatch(self):
        image = {"directories": {"added": "0755"}, "files": self.build["tool"]["files"]}
        with (patch.object(binding, "inventory", return_value=image),
              patch.object(subprocess, "run") as command):
            with self.assertRaisesRegex(ValueError, "changed the published tool inventory"):
                coverage.replay("supervisor")
        command.assert_not_called()

    def test_no_worker_counters_in_final_report_prevents_publishing(self):
        def drop_worker(args, **kwargs):
            self.fake_coverlet(args, **kwargs)
            report = self.replay / "worker" / "coverage.cobertura.xml"
            if report.exists():
                report.write_bytes(NONE_COMPOSED_REPORT.replace(b"EvidenceWorkerExecution", b"OtherClass"))

        with (patch.object(binding, "verify_build"),
              patch.object(binding, "validate_result"),
              patch.object(subprocess, "run", side_effect=drop_worker)):
            with self.assertRaisesRegex(ValueError, "positive hits"):
                coverage.capture()
        self.assertFalse(self.artifact.exists())

    def test_role_hits_cannot_substitute_for_required_none_type_hits(self):
        for name in (*ROOT_TYPES_REQUIRED_IN_NONE_REPORT, "EvidenceLinuxWorkerSupervisor"):
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, f"positive hits for .*{name}"):
                coverage.verify_report(NONE_COMPOSED_REPORT.replace(name.encode(), (name + "Lookalike").encode()), "None")


class WorkerHitCustodyTests(unittest.TestCase):
    leaf = coverage.MODULE + "_00000000-1111-2222-3333-444444444444"
    raw = struct.pack("<iiii", 3, 0, 1, 1)
    unit = "appsurface-evidence-worker-" + "a" * 32 + ".service"

    def test_pinned_worker_path_must_be_a_single_coverlet_user_string(self):
        expected = ("/tmp/" + self.leaf).encode("utf-16le")
        self.assertEqual(worker_hits.hit_leaf(b"PE" + expected + b"\x01"), self.leaf)
        for image in (b"PE" + expected * 2, b"PE", expected.replace(b"4\x00", b"-\x00", 1)):
            with self.subTest(image=image), self.assertRaises(ValueError):
                worker_hits.hit_leaf(image)

    def test_supervisor_tracker_must_name_the_exact_replay_directory(self):
        directory = Path("/run/runner/coverage-replay/hits")
        path = str(directory / self.leaf).encode("utf-16le")
        self.assertEqual(self.leaf, worker_hits.hit_leaf(b"PE" + path, directory))
        with self.assertRaises(ValueError):
            worker_hits.hit_leaf(path, directory.parent)

    def test_root_handoff_only_allows_a_missing_tracker_when_explicitly_expected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.assertFalse(coverage.release_root_hit(root, self.leaf, os.getuid(), os.getgid(), True))
            with self.assertRaises(FileNotFoundError):
                coverage.release_root_hit(root, self.leaf, os.getuid(), os.getgid(), False)
            (root / self.leaf).symlink_to(root / "missing-target")
            with self.assertRaises(OSError):
                coverage.release_root_hit(root, self.leaf, os.getuid(), os.getgid(), True)

    def test_nonpositive_malformed_or_multi_hit_counters_are_rejected(self):
        worker_hits.validate_hits(self.raw)
        for data in (b"", self.raw[:-1], struct.pack("<ii", 2, 1), struct.pack("<ii", 1, -1),
                     struct.pack("<ii", 1, 0), struct.pack("<ii", 1, 2)):
            with self.subTest(data=data), self.assertRaises(ValueError):
                worker_hits.validate_hits(data)

    def test_descriptor_survives_unlink_but_requires_the_exact_joined_worker(self):
        live = {"pid": 42, "cgroup": "0::/system.slice/" + self.unit, "start_time_ticks": "1234",
                "post_exec_image_pinned": True, "exact_worker_arguments": True}
        fixture = {"worker_unit": self.unit, "owned_process_groups_joined": True, "n01_exit": 0}
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / self.leaf
            path.write_bytes(self.raw)
            with path.open("rb") as stream:
                path.unlink()
                actual = os.fstat(stream.fileno())
                info = SimpleNamespace(st_uid=123, st_gid=456, **{name: getattr(actual, name) for name in (
                    "st_mode", "st_nlink", "st_size", "st_dev", "st_ino", "st_mtime_ns")})
                live.update(uid4="123:123:123:123", gid4="456:456:456:456")
                with patch.object(os, "fstat", return_value=info):
                    self.assertEqual(worker_hits.read_joined_hits(42, stream.fileno(), live, fixture), self.raw)
                    with self.assertRaisesRegex(ValueError, "joined N01 worker"):
                        worker_hits.read_joined_hits(43, stream.fileno(), live, fixture)
                    with self.assertRaisesRegex(ValueError, "joined N01 worker"):
                        worker_hits.read_joined_hits(42, stream.fileno(), live,
                                                     {**fixture, "owned_process_groups_joined": False})
                    with self.assertRaisesRegex(ValueError, "Invalid custody"):
                        worker_hits.read_joined_hits(42, stream.fileno(), {**live, "uid4": "876:876:876:876"}, fixture)

    def test_close_events_retain_one_descriptor_and_close_every_original(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / self.leaf
            path.write_bytes(self.raw)
            original = os.open(path, os.O_RDONLY)
            duplicate = os.dup(original)
            retained = []
            event = worker_hits.EVENT
            def packet(fd):
                return event.pack(event.size, 3, 0, event.size, worker_hits.FAN_CLOSE_WRITE, fd, 42)
            try:
                with (patch.object(os, "read", return_value=packet(original) + packet(duplicate)),
                      patch.object(os, "readlink", return_value=str(path))):
                    with self.assertRaisesRegex(ValueError, "Multiple processes or flushes"):
                        worker_hits.retain_events(100, self.leaf, retained)
                self.assertEqual([42], [pid for pid, _ in retained])
                for fd in original, duplicate:
                    with self.assertRaises(OSError):
                        os.fstat(fd)
                self.assertEqual(self.raw, os.read(retained[0][1], len(self.raw)))
            finally:
                for _, fd in retained:
                    os.close(fd)
