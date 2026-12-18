"""Portable checks for coverage transport. Fixtures grant no native coverage."""

import base64
from contextlib import ExitStack
import importlib.util
import os
from pathlib import Path
import struct
import subprocess
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, call, patch

import binding
import observation_worker_hits as worker_hits


spec = importlib.util.spec_from_file_location(
    "observation_coverage", Path(__file__).with_name("observation-coverage.py"))
coverage = importlib.util.module_from_spec(spec)
spec.loader.exec_module(coverage)
NONE_COMPOSED_REPORT = b"""<coverage><packages>
<package name="ForgeTrust.AppSurface.Evidence.Supervision"><classes>
  <class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxWorkerProcess"><lines><line hits="1"/></lines></class>
  <class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxEmptyObservationExecution/&lt;RunCoreAsync&gt;d__0"><lines><line hits="1"/></lines></class>
  <class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxControlConnection"><lines><line hits="1"/></lines></class>
  <class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxProtectedDeployment"><lines><line hits="1"/></lines></class>
  <class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxProtectedNode"><lines><line hits="1"/></lines></class>
  <class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxRunAccountNss"><lines><line hits="1"/></lines></class>
  <class name="ForgeTrust.AppSurface.Evidence.Contracts.EvidenceWorkerExecution"><lines><line hits="1"/></lines></class>
  <class name="ForgeTrust.AppSurface.Evidence.Contracts.EvidenceLinuxWorkerSupervisor"><lines><line hits="1"/></lines></class>
</classes></package>
<package name="ForgeTrust.AppSurface.Evidence.Observation.Qualification"><classes>
  <class name="ForgeTrust.AppSurface.Evidence.Observation.Qualification.EvidenceObservationWorkerExecution/&lt;RunAuthenticatedAsync&gt;d__3"><lines><line hits="1"/></lines></class>
</classes></package></packages></coverage>"""
SUPERVISOR_REPLAY_TYPES = (
    "EvidenceEmptyObservationPlan",
    "EvidenceProtectedLaunchInput", "LinuxAccountUtility", "LinuxCgroupProbe",
    "LinuxControlListener", "LinuxEmptyObservationControlServer", "LinuxOutputPipes",
    "LinuxOwnerActivation", "LinuxOwnerGuard", "LinuxProcessIdentity", "LinuxRunAccounts",
    "LinuxRunWorkspace", "LinuxSystemdBackend", "LinuxWorkerProcess", "SupervisionControlSequence",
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
        self.branch_diagnostics = self.root / "observation-branch-diagnostics"
        self.commit = "a" * 40
        self.tree = "b" * 40
        self.build = {"sdk_version": "10.0.402", "tool": {
            "directories": {}, "files": {
                coverage.MODULE + ".dll": {"sha256": "original"},
                worker_hits.QUALIFICATION_MODULE + ".dll": {"sha256": "original-qualification"},
            }}}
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
            coverage.MEASURE_END: str(coverage.time.monotonic() + 1200),
        })
        environment.start()
        self.addCleanup(environment.stop)

    def fake_coverlet(self, args, **kwargs):
        if args[-2] == "retain-completed-fixture":
            self.assertEqual(binding.digest(b"joined pristine fixture"), args[-1])
            return
        selector = os.environ["C1_SELECTOR"]
        destination = args[args.index("--output") + 1]
        formats = [args[index + 1] for index, arg in enumerate(args) if arg == "--format"]
        artifact = Path(destination)
        worker = destination.endswith("/")
        role = "worker" if worker else "supervisor"
        self.assertEqual([str(self.inputs / "coverage-tool" / "coverlet"), str(self.inputs / "tool" / coverage.ENTRY),
                          "--target", "/usr/bin/python3", "--targetargs", f"-B {coverage.SCRIPT} replay {role}"],
                         args[:6])
        if worker:
            self.assertEqual(["cobertura", "json"], formats)
            self.assertEqual(self.replay / "worker", artifact)
            (artifact / "coverage.json").write_bytes(binding.canonical({"raw-branch-report": "combined"}))
            artifact /= "coverage.cobertura.xml"
        else:
            self.assertEqual(["json"], formats)
            self.assertEqual(self.replay / "supervisor.json", artifact)
            self.assertNotIn("--merge-with", args)
        self.assertEqual("/tmp" if worker else str(self.replay / "hits"), kwargs["env"]["TMPDIR"])
        includes = [args[index + 1] for index, arg in enumerate(args) if arg == "--include"]
        excludes = [args[index + 1] for index, arg in enumerate(args) if arg == "--exclude-by-file"]
        prefix = "[ForgeTrust.AppSurface.Evidence.Supervision]ForgeTrust.AppSurface.Evidence."
        if worker:
            namespace, types = "Contracts", WORKER_REPLAY_TYPES
        else:
            namespace = "Supervision"
            types = SUPERVISOR_REPLAY_TYPES + ROOT_TYPES_REQUIRED_IN_NONE_REPORT
        expected_includes = [f"{prefix}{namespace}.{name}*" for name in types]
        if worker:
            expected_includes.append(coverage.QUALIFICATION_WORKER_INCLUDE)
        self.assertEqual(expected_includes, includes,
                         "Replay instrumentation filters")
        self.assertEqual(worker, "--include-test-assembly" in args)
        self.assertEqual(worker, "--single-hit" in args)
        expected_excludes = ["**/obj/**/LibraryImports.g.cs", "**/LinuxEmptyObservationExecution.Entry.cs",
                             "**/LinuxProtectedDeployment.Platform.cs",
                             "**/Worker/EvidenceLinuxWorkerSupervisor.cs"]
        if worker:
            expected_excludes.append("**/EvidenceObservationWorkerExecution.Entry.cs")
        self.assertEqual(expected_excludes, excludes)
        if worker:
            self.assertEqual(str(self.replay / "supervisor.json"), args[args.index("--merge-with") + 1])
            report = NONE_COMPOSED_REPORT
        else:
            report = b"{}"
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

    def test_branch_diagnostics_reject_malformed_receipt_before_staging(self):
        self.artifact.mkdir()
        (self.artifact / "receipt.json").write_bytes(b"{")
        with self.assertRaisesRegex(binding.Rejected, "^json-encoding$"):
            coverage.preserve_branch_diagnostics()
        self.assertFalse(self.branch_diagnostics.exists())

    def test_branch_diagnostics_bind_raw_reports_to_the_existing_coverage_receipt(self):
        with (patch.object(binding, "verify_build"),
              patch.object(binding, "validate_result"),
              patch.object(subprocess, "run", side_effect=self.fake_coverlet)):
            coverage.capture()
        coverage.preserve_branch_diagnostics()

        files = {"supervisor.json": self.replay / "supervisor.json",
                 "combined.json": self.replay / "worker" / "coverage.json"}
        self.assertNotEqual(files["supervisor.json"].read_bytes(), files["combined.json"].read_bytes())
        for name, path in files.items():
            self.assertEqual(path.read_bytes(), (self.branch_diagnostics / name).read_bytes())
        manifest = binding.decode((self.branch_diagnostics / "manifest.json").read_bytes())
        build_receipt = self.branch_diagnostics / "build-receipt.json"
        self.assertEqual((self.evidence / "build.json").read_bytes(), build_receipt.read_bytes())
        self.assertEqual({
            "coverageReceiptSha256": binding.digest((self.artifact / "receipt.json").read_bytes()),
            "preInstrumentationBuildReceiptSha256": binding.digest(build_receipt.read_bytes()),
            "reports": {name: binding.digest(path.read_bytes()) for name, path in files.items()},
        }, manifest)
        self.assertEqual({"receipt.json", "result.json", "coverage.cobertura.xml"},
                         {path.name for path in self.artifact.iterdir()})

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

    def test_failed_supervisor_replay_does_not_publish_any_coverage(self):
        self.assert_failed_replay_is_unpublished("supervisor")
        self.assertFalse((self.replay / "worker").exists())

    def test_timeout_waits_for_bound_join_but_never_publishes(self):
        def late_result(command, **kwargs):
            if "--targetargs" not in command:
                return self.fake_coverlet(command, **kwargs)
            self.fake_coverlet(command, **kwargs)
            (self.replay / "result.json").rename(self.replay / "pending")
            raise subprocess.TimeoutExpired(command, kwargs["timeout"])

        def publish_after_wrapper_exit(_):
            (self.replay / "pending").rename(self.replay / "result.json")

        with (patch.object(binding, "verify_build"), patch.object(binding, "validate_result") as validate,
              patch.object(subprocess, "run", side_effect=late_result),
              patch.object(coverage.time, "sleep", side_effect=publish_after_wrapper_exit) as wait):
            with self.assertRaises(subprocess.TimeoutExpired):
                coverage.capture()
        wait.assert_called_once()
        self.assertEqual(2, validate.call_count)  # pristine and joined supervisor
        self.assertFalse(self.artifact.exists())
        self.assertFalse((self.replay / "worker").exists())

    def test_worker_timeout_without_join_preserves_quarantine_and_does_not_publish(self):
        now = [100.0]
        verification_seconds, supervisor_seconds = 80, 1180

        def verify_build(*args, deadline):
            now[0] += verification_seconds
            self.assertLess(now[0], deadline)

        def timeout_worker(command, **kwargs):
            if "--merge-with" in command:
                elapsed = 2 * verification_seconds + supervisor_seconds
                self.assertEqual(coverage.CAPTURE_SECONDS - elapsed - coverage.SETTLEMENT_SECONDS, kwargs["timeout"])
                now[0] += kwargs["timeout"]
                raise subprocess.TimeoutExpired(command, kwargs["timeout"])
            self.fake_coverlet(command, **kwargs)
            if "--targetargs" in command:
                self.assertLess(supervisor_seconds, kwargs["timeout"])
                now[0] += supervisor_seconds

        with (patch.object(binding, "verify_build", side_effect=verify_build), patch.object(binding, "validate_result"),
              patch.object(subprocess, "run", side_effect=timeout_worker),
              patch.object(coverage.time, "monotonic", side_effect=lambda: now[0]),
              patch.object(coverage.time, "sleep", side_effect=lambda _: now.__setitem__(0, now[0] + 30))):
            with self.assertRaisesRegex(binding.Rejected, "coverage-replay-settlement-unconfirmed"):
                coverage.capture()
        self.assertTrue((self.replay / "worker").is_dir())
        self.assertFalse(self.artifact.exists())

    def test_failed_worker_replay_does_not_publish_any_coverage(self):
        self.assert_failed_replay_is_unpublished("worker")
        worker = self.replay / "worker"
        self.assertEqual(NONE_COMPOSED_REPORT, (worker / "coverage.cobertura.xml").read_bytes())
        self.assertTrue((worker / "coverage.json").is_file())

    def assert_failed_replay_is_unpublished(self, role):
        def fail_after_report(args, **kwargs):
            self.fake_coverlet(args, **kwargs)
            if "--targetargs" in args and args[args.index("--targetargs") + 1].endswith(f" replay {role}"):
                self.assertTrue(kwargs["check"])
                raise subprocess.CalledProcessError(1, args)

        with (patch.object(binding, "verify_build"),
              patch.object(binding, "validate_result"),
              patch.object(subprocess, "run", side_effect=fail_after_report)):
            with self.assertRaises(subprocess.CalledProcessError) as failed:
                coverage.capture()
        command = failed.exception.cmd
        self.assertEqual("coverlet", Path(command[0]).name)
        self.assertEqual(role == "worker", "--merge-with" in command)
        self.assertTrue((self.replay / "supervisor.json").is_file())
        self.assertFalse(self.artifact.exists())

    def test_completed_fixture_is_retained_only_with_exact_joined_receipt(self):
        parent = self.root.resolve() / "appsurface-evidence-fixture"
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
            successful_exit = {"n01_exit": 0, "owned_process_groups_joined": True}
            failed_exit = ({"owned_process_groups_joined": False}, {"n01_exit": 1})
            parent.mkdir(mode=0o700)
            generation = "f" * 32
            child = parent / generation
            child.mkdir(mode=0o700)
            fixture = child / "fixture-result.json"
            good = {"schema": "issue779-native-n01-n02-n03-fixture-v1",
                    "generation": generation, **successful_exit}
            for changes in (*failed_exit, {"schema": "other-fixture"}):
                fixture.write_bytes(binding.canonical({**good, **changes}))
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

    def test_supervisor_replay_transfers_the_one_supervision_tracker(self):
        files = dict(self.build["tool"]["files"])
        files[coverage.MODULE + ".dll"] = {"sha256": "instrumented-supervision"}
        instrumented = {"directories": {}, "files": files}
        hits = self.replay / "hits"
        hits.mkdir(parents=True)
        nonce = "00000000-1111-2222-3333-444444444444"
        leaf = coverage.MODULE + "_" + nonce
        (hits / leaf).touch()
        (hits / (worker_hits.QUALIFICATION_MODULE + "_" + nonce)).touch()

        with (patch.object(binding, "inventory", return_value=instrumented),
              patch.object(subprocess, "run") as command):
            coverage.replay("supervisor")

        self.assertEqual(3, command.call_count)
        native = command.call_args_list[1].args[0]
        self.assertEqual(905, command.call_args_list[1].kwargs["timeout"])
        self.assertEqual([*coverage.ROOT_COMMAND, "/usr/bin/timeout", "--signal=KILL", "900",
                          "/usr/bin/python3", "-B"], native[:native.index(coverage.DRIVER)])
        self.assertEqual(["return-hits", str(hits), leaf, str(os.getuid()), str(os.getgid())],
                         command.call_args.args[0][-5:])
        self.assertEqual(10, command.call_args.kwargs["timeout"])

    def test_replay_cannot_start_native_work_without_full_reserve(self):
        files = dict(self.build["tool"]["files"])
        files[coverage.MODULE + ".dll"] = {"sha256": "instrumented"}
        self.replay.mkdir()
        # Enough for the native run and hit transfer, but not to finish Coverlet.
        with (patch.dict(os.environ, {coverage.MEASURE_END: str(coverage.time.monotonic() + 920)}),
              patch.object(binding, "inventory", return_value={"directories": {}, "files": files}),
              patch.object(subprocess, "run") as command):
            with self.assertRaisesRegex(binding.Rejected, "coverage-replay-reserve"):
                coverage.replay("supervisor")
        command.assert_called_once()
        self.assertIn("prepare", command.call_args.args[0])

    def test_replay_reserve_rejects_equality_and_allows_time_above_each_boundary(self):
        files = dict(self.build["tool"]["files"])
        files[coverage.MODULE + ".dll"] = {"sha256": "instrumented-supervision"}
        files[worker_hits.QUALIFICATION_MODULE + ".dll"] = {"sha256": "instrumented-qualification"}
        hits = self.replay / "hits"
        hits.mkdir(parents=True)
        (hits / (coverage.MODULE + "_00000000-1111-2222-3333-444444444444")).touch()

        for role, boundary, hard_stop in (("supervisor", 945, "900"), ("worker", 970, "915")):
            instrumented_files = dict(files)
            if role == "supervisor":
                name = worker_hits.QUALIFICATION_MODULE + ".dll"
                instrumented_files[name] = self.build["tool"]["files"][name]
            for offset in (-1, 0, 1):
                with (self.subTest(role=role, offset=offset),
                      patch.object(coverage.time, "monotonic", return_value=1000),
                      patch.dict(os.environ, {coverage.MEASURE_END: str(1000 + boundary + offset)}),
                      patch.object(binding, "inventory", return_value={"directories": {}, "files": instrumented_files}),
                      patch.object(coverage, "save"),
                      patch.object(subprocess, "run") as command,
                      patch.object(coverage, "replay_worker") as worker):
                    if offset <= 0:
                        with self.assertRaisesRegex(binding.Rejected, "coverage-replay-reserve"):
                            coverage.replay(role)
                        command.assert_called_once()
                        worker.assert_not_called()
                    else:
                        coverage.replay(role)
                        if role == "worker":
                            native = worker.call_args.args[0]
                            self.assertEqual([*coverage.ROOT_COMMAND, "/usr/bin/timeout", "--signal=KILL", hard_stop,
                                              "/usr/bin/python3", "-B"], native)
                            command.assert_called_once()
                        else:
                            native = command.call_args_list[1].args[0]
                            self.assertEqual(hard_stop, native[len(coverage.ROOT_COMMAND) + 2])
                            self.assertEqual(905, command.call_args_list[1].kwargs["timeout"])
                            worker.assert_not_called()

    def test_worker_replay_requires_both_expected_instrumented_assemblies(self):
        original = self.build["tool"]
        instrumented = {"directories": {}, "files": {
            coverage.MODULE + ".dll": {"sha256": "instrumented-supervision"},
            worker_hits.QUALIFICATION_MODULE + ".dll":
                original["files"][worker_hits.QUALIFICATION_MODULE + ".dll"],
        }}
        (self.replay / "worker").mkdir(parents=True)
        with (patch.object(binding, "inventory", return_value=instrumented),
              patch.object(subprocess, "run") as command):
            with self.assertRaisesRegex(ValueError, "changed an unexpected published file"):
                coverage.replay("worker")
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

    def test_each_role_requires_an_exact_type_or_its_nested_class(self):
        for name in (b"LinuxWorkerProcess", b"EvidenceWorkerExecution"):
            with self.subTest(name=name):
                nested = NONE_COMPOSED_REPORT.replace(name, name + b"/Nested")
                coverage.verify_report(nested, "None")
                with self.assertRaisesRegex(ValueError, "each measured replay role"):
                    coverage.verify_report(NONE_COMPOSED_REPORT.replace(name, name + b"Lookalike"), "None")

    def test_role_hits_cannot_substitute_for_required_none_type_hits(self):
        for name in (*ROOT_TYPES_REQUIRED_IN_NONE_REPORT, "EvidenceLinuxWorkerSupervisor"):
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, f"positive hits for .*{name}"):
                coverage.verify_report(NONE_COMPOSED_REPORT.replace(name.encode(), (name + "Lookalike").encode()), "None")

    def test_none_report_requires_the_qualification_module_and_post_auth_body(self):
        without_qualification = NONE_COMPOSED_REPORT.replace(
            b'<package name="ForgeTrust.AppSurface.Evidence.Observation.Qualification"><classes>\n'
            b'  <class name="ForgeTrust.AppSurface.Evidence.Observation.Qualification.EvidenceObservationWorkerExecution/&lt;RunAuthenticatedAsync&gt;d__3"><lines><line hits="1"/></lines></class>\n'
            b'</classes></package>', b"")
        with self.assertRaisesRegex(ValueError, "exact replay module package inventory"):
            coverage.verify_report(without_qualification, "None")
        without_auth_body = NONE_COMPOSED_REPORT.replace(b"RunAuthenticatedAsync", b"OtherAsync")
        with self.assertRaisesRegex(ValueError, "post-authentication worker execution"):
            coverage.verify_report(without_auth_body, "None")

    def test_none_report_rejects_classes_from_a_different_module(self):
        report = NONE_COMPOSED_REPORT.replace(
            b"class name=\"ForgeTrust.AppSurface.Evidence.Observation.Qualification.EvidenceObservationWorkerExecution/",
            b"class name=\"ForgeTrust.AppSurface.Evidence.Supervision.LinuxWorkerProcess/",
        )
        with self.assertRaisesRegex(ValueError, "outside its exact replay module"):
            coverage.verify_report(report, "None")

class WorkerHitCustodyTests(unittest.TestCase):
    leaf = coverage.MODULE + "_00000000-1111-2222-3333-444444444444"
    qualification_leaf = worker_hits.QUALIFICATION_MODULE + "_00000000-1111-2222-3333-444444444445"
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

    def test_qualification_tracker_uses_its_exact_module_and_ignores_backup_suffixes(self):
        path = ("/tmp/" + self.qualification_leaf).encode("utf-16le")
        self.assertEqual(self.qualification_leaf, worker_hits.hit_leaf(
            b"PE" + path, module=worker_hits.QUALIFICATION_MODULE))
        with self.assertRaises(ValueError):
            worker_hits.hit_leaf(path, module="Foreign.Assembly")

    def test_nonpositive_malformed_or_multi_hit_counters_are_rejected(self):
        worker_hits.validate_hits(self.raw)
        for data in (b"", self.raw[:-1], struct.pack("<ii", 2, 1), struct.pack("<ii", 1, -1),
                     struct.pack("<ii", 1, 0), struct.pack("<ii", 1, 2)):
            with self.subTest(data=data), self.assertRaises(ValueError):
                worker_hits.validate_hits(data)

    def test_descriptor_survives_unlink_but_requires_the_exact_joined_worker(self):
        live = {"pid": 42, "cgroup": "0::/system.slice/" + self.unit, "start_time_ticks": "1234",
                "post_exec_image_pinned": True, "exact_worker_arguments": True}
        fixture = {"worker_unit": self.unit, "owned_process_groups_joined": True, "n01_exit": 0,
                   "schema": "issue779-native-n01-n02-n03-fixture-v1"}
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
                    with self.assertRaisesRegex(ValueError, "joined worker"):
                        worker_hits.read_joined_hits(43, stream.fileno(), live, fixture)
                    with self.assertRaisesRegex(ValueError, "joined worker"):
                        worker_hits.read_joined_hits(42, stream.fileno(), live,
                                                     {**fixture, "owned_process_groups_joined": False})
                    with self.assertRaisesRegex(ValueError, "Invalid custody"):
                        worker_hits.read_joined_hits(42, stream.fileno(), {**live, "uid4": "876:876:876:876"},
                                                     fixture)

    def test_observer_rejects_wrong_tracker_counts_before_opening(self):
        with (patch.object(worker_hits.sys, "platform", "linux"), patch.object(os, "geteuid", return_value=0),
              patch.object(worker_hits, "open_observer") as opened):
            for leaves in ((self.leaf,), (self.leaf, self.qualification_leaf, self.leaf)):
                with self.subTest(count=len(leaves)), self.assertRaisesRegex(ValueError, "one tracker per module"):
                    worker_hits.observe("None", "plan", "native", "workflow", *leaves)
            opened.assert_not_called()

    def test_mark_failure_remains_primary_when_observer_close_also_fails(self):
        libc = MagicMock()
        libc.fanotify_init.return_value = 90
        libc.fanotify_mark.return_value = -1
        with (patch.object(worker_hits.ctypes, "CDLL", return_value=libc),
              patch.object(worker_hits.ctypes, "get_errno", return_value=1),
              patch.object(os, "close", side_effect=OSError(9, "observer close")) as close):
            with self.assertRaises(OSError) as caught:
                worker_hits.open_observer()
        self.assertEqual(1, caught.exception.errno)
        self.assertEqual(9, caught.exception.__cause__.errno)
        close.assert_called_once_with(90)

    def test_event_close_failure_still_closes_the_batch_and_preserves_event_errors(self):
        events = b"".join(worker_hits.EVENT.pack(
            worker_hits.EVENT.size, 3, 0, worker_hits.EVENT.size,
            worker_hits.FAN_CLOSE_WRITE, fd, 42) for fd in (81, 82, 83))
        for name in ("/tmp/unrelated", "/tmp/" + self.leaf):
            with (self.subTest(name=name), patch.object(os, "read", return_value=events),
                  patch.object(os, "readlink", return_value=name),
                  patch.object(os, "close", side_effect=[OSError("event close"), None, None]) as close):
                expected = "unexpected nonce" if name.endswith(self.leaf) else "event close"
                with self.assertRaisesRegex((OSError, ValueError), expected):
                    worker_hits.retain_events(100, {}, {})
                self.assertEqual([call(81), call(82), call(83)], close.call_args_list)

    def test_observer_attempts_every_close_before_emitting_hits(self):
        def receive(_observer, leaves, retained):
            retained.update({module: (42, fd) for module, fd in zip(leaves, (91, 92))})

        process = MagicMock(returncode=0)
        process.__enter__.return_value = process
        process.poll.return_value = 0
        for validation_error, close_error in ((None, None), (None, OSError("tracker close")),
                                              (ValueError("worker mismatch"), OSError("tracker close"))):
            with (self.subTest(invalid=bool(validation_error), failed_close=bool(close_error)),
                  patch.object(worker_hits.sys, "platform", "linux"), patch.object(os, "geteuid", return_value=0),
                  patch.object(worker_hits, "open_observer", return_value=90),
                  patch.object(worker_hits.subprocess, "Popen", return_value=process),
                  patch.object(worker_hits.select, "select", side_effect=[([90], [], []), ([], [], [])]),
                  patch.object(worker_hits, "retain_events", side_effect=receive),
                  patch.object(binding, "read", side_effect=[b'{"selector":"None"}', b'{}', b'{}']),
                  patch.object(worker_hits, "read_joined_hits", side_effect=validation_error, return_value=self.raw),
                  patch.object(worker_hits.sys, "stdout") as output,
                  patch.object(os, "close", side_effect=[close_error, None, None]) as close):
                if close_error:
                    with self.assertRaises((OSError, ValueError)) as caught:
                        worker_hits.observe("None", "plan", "native", "workflow", self.leaf, self.qualification_leaf)
                    self.assertIs(validation_error or close_error, caught.exception)
                    output.buffer.write.assert_not_called()
                else:
                    worker_hits.observe("None", "plan", "native", "workflow", self.leaf, self.qualification_leaf)
                    output.buffer.write.assert_called_once()
                    payload = binding.decode(output.buffer.write.call_args.args[0])
                    self.assertEqual({module: binding.digest(self.raw) for module in worker_hits.MODULES},
                                     payload["hitsSha256"])
                self.assertEqual([call(91), call(92), call(90)], close.call_args_list)

    def test_close_events_retain_both_exact_trackers_from_one_worker_and_ignore_backups(self):
        leaves = {coverage.MODULE: self.leaf,
                  worker_hits.QUALIFICATION_MODULE: self.qualification_leaf}
        retained = self.observe_events(
            (self.leaf, self.qualification_leaf, self.leaf + ".backup"), leaves)
        try:
            worker_hits.validate_tracker_set(leaves, retained, "None")
            self.assertEqual(set(worker_hits.MODULES), set(retained))
            self.assertEqual({42}, {pid for pid, _ in retained.values()})
            for _, fd in retained.values():
                self.assertEqual(self.raw, os.read(fd, len(self.raw)))
        finally:
            for _, fd in retained.values():
                os.close(fd)

    def test_foreign_exact_nonce_and_duplicate_module_flush_fail_closed(self):
        foreign = coverage.MODULE + "_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"
        leaves = {coverage.MODULE: self.leaf,
                  worker_hits.QUALIFICATION_MODULE: self.qualification_leaf}
        cases = (((foreign,), "unexpected nonce"),
                 ((self.leaf, self.leaf), "Multiple processes or flushes"))
        for names, error in cases:
            with self.subTest(names=names):
                retained = self.observe_events(names, leaves, expected_error=error)
                for _, fd in retained.values():
                    os.close(fd)

    def test_two_exact_trackers_cannot_be_split_across_worker_pids(self):
        leaves = {coverage.MODULE: self.leaf,
                  worker_hits.QUALIFICATION_MODULE: self.qualification_leaf}
        retained = self.observe_events((self.leaf, self.qualification_leaf), leaves,
                                       pids=(42, 43), expected_error="different processes")
        for _, fd in retained.values():
            os.close(fd)

    def observe_events(self, names, leaves, *, pids=None, expected_error=None):
        """Deliver synthetic native close events while retaining real test FDs."""
        with tempfile.TemporaryDirectory() as directory:
            paths = [Path(directory) / name for name in names]
            for path in set(paths):
                path.write_bytes(self.raw)
            originals = []
            pending_originals = set()
            retained = {}
            try:
                for path in paths:
                    fd = os.open(path, os.O_RDONLY)
                    originals.append(fd)
                    pending_originals.add(fd)
                fd_names = {fd: str(path) for fd, path in zip(originals, paths)}
                pids = pids or (42,) * len(originals)
                events = b"".join(worker_hits.EVENT.pack(
                    worker_hits.EVENT.size, 3, 0, worker_hits.EVENT.size,
                    worker_hits.FAN_CLOSE_WRITE, fd, pid) for fd, pid in zip(originals, pids))

                real_close = os.close

                def close_original(fd):
                    real_close(fd)
                    pending_originals.discard(fd)

                with (patch.object(os, "read", return_value=events),
                      patch.object(os, "readlink", side_effect=lambda ref: fd_names[int(ref.rsplit("/", 1)[1])]),
                      patch.object(os, "close", side_effect=close_original)):
                    if expected_error:
                        with self.assertRaisesRegex(ValueError, expected_error):
                            worker_hits.retain_events(100, leaves, retained)
                    else:
                        worker_hits.retain_events(100, leaves, retained)
                for fd in originals:
                    with self.assertRaises(OSError):
                        os.fstat(fd)
                return retained
            except BaseException:
                for _, fd in retained.values():
                    try:
                        os.close(fd)
                    except OSError:
                        # Preserve the original test failure if a retained descriptor already closed.
                        pass
                raise
            finally:
                for fd in pending_originals:
                    try:
                        os.close(fd)
                    except OSError:
                        # A failed close can leave an already closed descriptor in the pending set.
                        pass


class WorkerHitTransferTests(unittest.TestCase):
    supervision_leaf = coverage.MODULE + "_00000000-1111-2222-3333-444444444444"
    qualification_leaf = worker_hits.QUALIFICATION_MODULE + "_00000000-1111-2222-3333-444444444445"
    supervision_raw = struct.pack("<ii", 1, 1)
    qualification_raw = struct.pack("<iii", 2, 0, 1)

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.worker = self.root / "worker"
        self.worker.mkdir()
        self.temp = self.root / "private-tmp"
        self.temp.mkdir()
        self.leaves = (self.supervision_leaf, self.qualification_leaf)
        self.images = {
            coverage.MODULE + ".dll": ("/tmp/" + self.supervision_leaf).encode("utf-16le"),
            worker_hits.QUALIFICATION_MODULE + ".dll":
                ("/tmp/" + self.qualification_leaf).encode("utf-16le"),
        }
        self.payload = {
            "result": {"selector": "None", "joined": True},
            "hits": {
                coverage.MODULE: base64.b64encode(self.supervision_raw).decode("ascii"),
                worker_hits.QUALIFICATION_MODULE:
                    base64.b64encode(self.qualification_raw).decode("ascii"),
            },
            "hitsSha256": {
                coverage.MODULE: binding.digest(self.supervision_raw),
                worker_hits.QUALIFICATION_MODULE: binding.digest(self.qualification_raw),
            },
        }
        self.commands = []
        self.timeouts = []
        self.original_read = binding.read
        patches = ExitStack()
        self.addCleanup(patches.close)
        patches.enter_context(patch.object(coverage, "Path", side_effect=self.mapped_path))
        patches.enter_context(patch.object(coverage.binding, "read", side_effect=self.read))
        patches.enter_context(patch.object(coverage.subprocess, "run", side_effect=self.observer))

    def mapped_path(self, value):
        return self.temp if value == "/tmp" else Path(value)

    def read(self, path, *args, **kwargs):
        name = Path(path).name
        if name in self.images:
            return self.images[name]
        return self.original_read(path, *args, **kwargs)

    def observer(self, command, **kwargs):
        self.commands.append(command)
        self.timeouts.append(kwargs["timeout"])
        kwargs["stdout"].write(binding.canonical(self.payload))

    def replay(self, selector="None"):
        coverage.replay_worker(["sudo", "-n"], self.worker, self.root / "tool",
                               "plan", "native", "workflow", selector)

    def test_replay_restores_both_hash_bound_counter_files_exclusively(self):
        self.replay()
        self.assertEqual([coverage.WORKER_OBSERVER, "None", "plan", "native", "workflow", *self.leaves],
                         self.commands[0][2:])
        self.assertEqual([920], self.timeouts)
        self.assertEqual(self.supervision_raw, (self.temp / self.leaves[0]).read_bytes())
        self.assertEqual(self.qualification_raw, (self.temp / self.leaves[1]).read_bytes())
        self.assertEqual(self.payload["result"], binding.decode((self.worker / "result.json").read_bytes()))

    def test_existing_tracker_blocks_transfer_without_publishing_the_result(self):
        for leaf in self.leaves:
            with self.subTest(leaf=leaf):
                existing = self.temp / leaf
                existing.write_bytes(b"unexpected existing file")
                with self.assertRaises(FileExistsError):
                    self.replay()
                self.assertEqual(b"unexpected existing file", existing.read_bytes())
                self.assertEqual([existing], list(self.temp.iterdir()))
                self.assertFalse((self.worker / "result.json").exists())
                existing.unlink()
                (self.worker / "worker-hit-transfer.json").unlink()

    def test_failure_to_publish_rolls_back_only_owned_trackers(self):
        existing = self.worker / "result.json"
        existing.write_bytes(b"original result")
        with self.assertRaises(FileExistsError):
            self.replay()
        self.assertEqual(b"original result", existing.read_bytes())
        self.assertEqual([], list(self.temp.iterdir()))

    def test_rollback_preserves_a_substituted_tracker(self):
        def substitute(*args):
            path = self.temp / self.leaves[0]
            path.unlink()
            path.write_bytes(b"replacement")
            raise OSError("publication failed")

        with patch.object(coverage, "save", side_effect=substitute):
            with self.assertRaisesRegex(OSError, "publication failed"):
                self.replay()
        self.assertEqual(b"replacement", (self.temp / self.leaves[0]).read_bytes())
        self.assertFalse((self.temp / self.leaves[1]).exists())
        self.assertFalse((self.worker / "result.json").exists())

    def test_replay_rejects_malformed_transfer_without_restoring_either_file(self):
        self.payload["hitsSha256"][worker_hits.QUALIFICATION_MODULE] = "0" * 64
        with self.assertRaisesRegex(binding.Rejected, "coverage-worker-hit-digest"):
            self.replay()
        self.assertFalse((self.temp / self.leaves[0]).exists())
        self.assertFalse((self.temp / self.leaves[1]).exists())
        self.assertFalse((self.worker / "result.json").exists())
