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
from unittest.mock import patch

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
NEGATIVE_SUPERVISOR_REPORT = b"""<coverage><packages><package name="ForgeTrust.AppSurface.Evidence.Supervision"><classes>
  <class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxWorkerProcess"><lines><line hits="1"/></lines></class>
</classes></package></packages></coverage>"""
N12_COMPOSED_REPORT = NEGATIVE_SUPERVISOR_REPORT.replace(
    b"</classes>",
    b'<class name="ForgeTrust.AppSurface.Evidence.Supervision.LinuxN12WorkerLaunch/&lt;StartCoreAsync&gt;d__1">'
    b'<lines><line hits="1"/></lines></class></classes>')

SUPERVISOR_REPLAY_TYPES = (
    "EvidenceEmptyObservationPlan",
    "EvidenceProtectedLaunchInput", "LinuxAccountUtility", "LinuxCgroupProbe",
    "LinuxControlListener", "LinuxEmptyObservationControlServer", "LinuxOutputPipes",
    "LinuxOwnerActivation", "LinuxOwnerGuard", "LinuxProcessIdentity", "LinuxRunAccounts",
    "LinuxRunWorkspace", "LinuxSystemdBackend", "LinuxWorkerProcess", "SupervisionControlSequence",
)
NEGATIVE_SUPERVISOR_REPLAY_TYPES = SUPERVISOR_REPLAY_TYPES + (
    "EvidenceAcceptedBlockedWorkControlRequest", "LinuxN04CheckpointOwner", "LinuxN07CheckpointOwner", "LinuxN10PendingStartCheckpoint",
    "LinuxN12LeaderExitObservation", "LinuxOriginalCancellationSignal",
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
        })
        environment.start()
        self.addCleanup(environment.stop)

    def fake_coverlet(self, args, **kwargs):
        if args[-2] == "retain-completed-fixture":
            self.assertEqual(binding.digest(b"joined pristine fixture"), args[-1])
            return
        destination = args[args.index("--output") + 1]
        selector = os.environ["C1_SELECTOR"]
        formats = [args[index + 1] for index, arg in enumerate(args) if arg == "--format"]
        artifact = Path(destination)
        if destination.endswith("/"):
            self.assertEqual(["cobertura", "json"], formats)
            role = "combined" if artifact.name == "worker" else "supervisor"
            (artifact / "coverage.json").write_bytes(binding.canonical({"raw-branch-report": role}))
            artifact /= "coverage.cobertura.xml"
        else:
            self.assertEqual(["json"], formats)
            self.assertEqual("supervisor.json", artifact.name)
        worker = artifact.parent.name == "worker"
        self.assertEqual("/tmp" if worker else str(self.replay / "hits"), kwargs["env"]["TMPDIR"])
        includes = [args[index + 1] for index, arg in enumerate(args) if arg == "--include"]
        excludes = [args[index + 1] for index, arg in enumerate(args) if arg == "--exclude-by-file"]
        prefix = "[ForgeTrust.AppSurface.Evidence.Supervision]ForgeTrust.AppSurface.Evidence."
        if worker:
            namespace, types = (("Contracts", WORKER_REPLAY_TYPES) if selector in {"None", "N09"}
                                else ("Supervision", ("LinuxN12WorkerLaunch",)))
        else:
            namespace = "Supervision"
            selected = SUPERVISOR_REPLAY_TYPES if selector == "None" else NEGATIVE_SUPERVISOR_REPLAY_TYPES
            types = selected + ROOT_TYPES_REQUIRED_IN_NONE_REPORT
        expected_includes = [f"{prefix}{namespace}.{name}*" for name in types]
        qualification_worker = worker and selector in {"None", "N09"}
        if qualification_worker:
            expected_includes.append(coverage.QUALIFICATION_WORKER_INCLUDE)
        self.assertEqual(expected_includes, includes,
                         "Replay instrumentation filters")
        self.assertEqual(qualification_worker, "--include-test-assembly" in args)
        self.assertEqual(worker, "--single-hit" in args)
        expected_excludes = ["**/obj/**/LibraryImports.g.cs", "**/LinuxEmptyObservationExecution.Entry.cs",
                             "**/LinuxProtectedDeployment.Platform.cs",
                             "**/Worker/EvidenceLinuxWorkerSupervisor.cs"]
        if qualification_worker:
            expected_excludes.append("**/EvidenceObservationWorkerExecution.Entry.cs")
        self.assertEqual(expected_excludes, excludes)
        if worker:
            self.assertEqual(str(self.replay / "supervisor.json"), args[args.index("--merge-with") + 1])
            report = N12_COMPOSED_REPORT if selector == "N12" else NONE_COMPOSED_REPORT
        elif selector in {"N09", "N12"}:
            (self.replay / "supervisor-flush").write_bytes(b"1")
            report = b"{}"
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
        coverage.preserve_branch_diagnostics()
        self.assertEqual({"supervisor.json", "manifest.json", "build-receipt.json"},
                         {path.name for path in self.branch_diagnostics.iterdir()})
        self.assertEqual((self.replay / "coverage.json").read_bytes(),
                         (self.branch_diagnostics / "supervisor.json").read_bytes())

    def test_n12_binds_the_joined_worker_launch_to_the_existing_supervision_report(self):
        with (patch.dict(os.environ, {"C1_SELECTOR": "N12"}),
              patch.object(binding, "verify_build"),
              patch.object(binding, "validate_result"),
              patch.object(subprocess, "run", side_effect=self.fake_coverlet) as command):
            coverage.capture()

        self.assertEqual(2, command.call_count)
        report = (self.artifact / "coverage.cobertura.xml").read_bytes()
        receipt = binding.decode((self.artifact / "receipt.json").read_bytes())
        self.assertEqual(N12_COMPOSED_REPORT, report)
        self.assertEqual("N12", receipt["selector"])
        self.assertEqual(binding.digest(report), receipt["reportSha256"])
        self.assertEqual(binding.digest((self.replay / "worker" / "result.json").read_bytes()),
                         receipt["replayResultSha256"])

    def test_n12_rejects_a_report_without_positive_launch_body_hits(self):
        wrapper_only = N12_COMPOSED_REPORT.replace(b"StartCoreAsync", b"StartAfterWorkerAsync")
        for report in (NEGATIVE_SUPERVISOR_REPORT, wrapper_only):
            with self.subTest(report=report), self.assertRaisesRegex(ValueError, "positive joined worker launch"):
                coverage.verify_report(report, "N12")

    def test_n09_binds_the_joined_cancelled_worker_report(self):
        with (patch.dict(os.environ, {"C1_SELECTOR": "N09"}),
              patch.object(binding, "verify_build"),
              patch.object(binding, "validate_result"),
              patch.object(subprocess, "run", side_effect=self.fake_coverlet) as command):
            coverage.capture()

        self.assertEqual(2, command.call_count)
        receipt = binding.decode((self.artifact / "receipt.json").read_bytes())
        report = (self.artifact / "coverage.cobertura.xml").read_bytes()
        self.assertEqual(NONE_COMPOSED_REPORT, report)
        self.assertEqual("N09", receipt["selector"])
        self.assertEqual(binding.digest(report), receipt["reportSha256"])
        self.assertEqual(binding.digest((self.replay / "worker" / "result.json").read_bytes()),
                         receipt["replayResultSha256"])

    def test_n09_requires_both_modules_and_the_authenticated_worker_body(self):
        for report, error in ((NEGATIVE_SUPERVISOR_REPORT, "exact replay module package inventory"),
                              (NONE_COMPOSED_REPORT.replace(b"RunAuthenticatedAsync", b"RunAsync"),
                               "positive post-authentication worker execution")):
            with self.subTest(error=error), self.assertRaisesRegex(ValueError, error):
                coverage.verify_report(report, "N09")

    def test_owner_death_without_a_flush_records_no_coverage_report(self):
        self.capture_negative_selector("N13", b"0")
        receipt = binding.decode((self.artifact / "receipt.json").read_bytes())
        self.assertIsNone(receipt["reportSha256"])
        self.assertEqual({"receipt.json", "result.json"}, {path.name for path in self.artifact.iterdir()})
        coverage.preserve_branch_diagnostics()
        self.assertFalse(self.branch_diagnostics.exists())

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
            cancelled_exit = {"case": "N09", "root_launch_exit": 1, "fixture_processes_joined": True,
                              "fresh_generated_groups_empty": True, "account_disposition": "closed-and-nss-absent",
                              "native_acceptance": False, "trusted": False, "publication": False}
            failed_exit = ({"owned_process_groups_joined": False}, {"n01_exit": 1})
            failed_cancellation = ({"fixture_processes_joined": False}, {"root_launch_exit": 0},
                                   {"fresh_generated_groups_empty": False})
            fixtures = (("None", "issue779-native-n01-n02-n03-fixture-v1", "f" * 32, successful_exit, failed_exit),
                        ("N12", "issue779-native-n12-fixture-v1", "e" * 32, successful_exit, failed_exit),
                        ("N09", "issue779-n09-retained-slot-fixture-v1", "a" * 32, cancelled_exit, failed_cancellation))
            for selector, schema, generation, terminal, failure_changes in fixtures:
                with self.subTest(selector=selector):
                    parent.mkdir(mode=0o700)
                    child = parent / generation
                    child.mkdir(mode=0o700)
                    fixture = child / "fixture-result.json"
                    good = {"schema": schema, "generation": generation, **terminal}
                    for changes in (*failure_changes, {"schema": "other-fixture"}):
                        fixture.write_bytes(binding.canonical({**good, **changes}))
                        fixture.chmod(0o600)
                        with self.assertRaisesRegex(ValueError, "does not match"):
                            coverage.retain_completed_fixture(binding.digest(fixture.read_bytes()), selector)
                    fixture.write_bytes(binding.canonical(good))
                    with self.assertRaisesRegex(ValueError, "does not match"):
                        coverage.retain_completed_fixture("d" * 64, selector)
                    coverage.retain_completed_fixture(binding.digest(fixture.read_bytes()), selector)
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

    def test_worker_replay_requires_both_expected_instrumented_assemblies(self):
        original = self.build["tool"]
        instrumented = {"directories": {}, "files": {
            coverage.MODULE + ".dll": {"sha256": "instrumented-supervision"},
            worker_hits.QUALIFICATION_MODULE + ".dll":
                original["files"][worker_hits.QUALIFICATION_MODULE + ".dll"],
        }}
        (self.replay / "worker").mkdir(parents=True)
        for selector in ("None", "N09"):
            with (self.subTest(selector=selector), patch.dict(os.environ, {"C1_SELECTOR": selector}),
                  patch.object(binding, "inventory", return_value=instrumented),
                  patch.object(subprocess, "run") as command):
                with self.assertRaisesRegex(ValueError, "changed an unexpected published file"):
                    coverage.replay("worker")
                command.assert_not_called()

    def test_n12_worker_replay_rejects_qualification_instrumentation(self):
        instrumented = {"directories": {}, "files": {
            name: {"sha256": "instrumented"} for name in self.build["tool"]["files"]
        }}
        (self.replay / "worker").mkdir(parents=True)
        with (patch.dict(os.environ, {"C1_SELECTOR": "N12"}),
              patch.object(binding, "inventory", return_value=instrumented),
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

    def test_negative_report_rejects_a_qualification_module(self):
        report = NEGATIVE_SUPERVISOR_REPORT.replace(
            b"</packages>",
            b'<package name="ForgeTrust.AppSurface.Evidence.Observation.Qualification"><classes>'
            b'<class name="ForgeTrust.AppSurface.Evidence.Observation.Qualification.UnexpectedType">'
            b'<lines><line hits="0"/></lines></class></classes></package></packages>')
        with self.assertRaisesRegex(ValueError, "exact replay module package inventory"):
            coverage.verify_report(report, "N04")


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
                    self.assertEqual(worker_hits.read_joined_hits(42, stream.fileno(), live, fixture, "None"), self.raw)
                    with self.assertRaisesRegex(ValueError, "joined worker"):
                        worker_hits.read_joined_hits(43, stream.fileno(), live, fixture, "None")
                    with self.assertRaisesRegex(ValueError, "joined worker"):
                        worker_hits.read_joined_hits(42, stream.fileno(), live,
                                                     {**fixture, "owned_process_groups_joined": False}, "None")
                    with self.assertRaisesRegex(ValueError, "selected joined worker"):
                        worker_hits.read_joined_hits(42, stream.fileno(), live, fixture, "N12")
                    with self.assertRaisesRegex(ValueError, "Invalid custody"):
                        worker_hits.read_joined_hits(42, stream.fileno(), {**live, "uid4": "876:876:876:876"},
                                                     fixture, "None")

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

    def test_n12_requires_only_the_one_supervision_tracker(self):
        leaves = {coverage.MODULE: self.leaf}
        retained = self.observe_events((self.leaf,), leaves)
        try:
            worker_hits.validate_tracker_set(leaves, retained, "N12")
            with self.assertRaisesRegex(ValueError, "one exact tracker name per instrumented module"):
                worker_hits.validate_tracker_set(leaves, retained, "None")
        finally:
            for _, fd in retained.values():
                os.close(fd)
        unexpected = self.observe_events((self.qualification_leaf,), leaves,
                                         expected_error="outside the selected modules")
        self.assertEqual({}, unexpected)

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
            originals = [os.open(path, os.O_RDONLY) for path in paths]
            fd_names = {fd: str(path) for fd, path in zip(originals, paths)}
            pids = pids or (42,) * len(originals)
            events = b"".join(worker_hits.EVENT.pack(
                worker_hits.EVENT.size, 3, 0, worker_hits.EVENT.size,
                worker_hits.FAN_CLOSE_WRITE, fd, pid) for fd, pid in zip(originals, pids))
            retained = {}
            try:
                with (patch.object(os, "read", return_value=events),
                      patch.object(os, "readlink", side_effect=lambda ref: fd_names[int(ref.rsplit("/", 1)[1])])):
                    if expected_error:
                        with self.assertRaisesRegex(ValueError, expected_error):
                            worker_hits.retain_events(100, leaves, retained)
                    else:
                        worker_hits.retain_events(100, leaves, retained)
                for fd in originals:
                    with self.assertRaises(OSError):
                        os.fstat(fd)
                return retained
            except Exception:
                for _, fd in retained.values():
                    os.close(fd)
                for fd in originals:
                    try:
                        os.close(fd)
                    except OSError:
                        pass
                raise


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
        kwargs["stdout"].write(binding.canonical(self.payload))

    def replay(self, selector="None"):
        coverage.replay_worker(["sudo", "-n"], self.worker, self.root / "tool",
                               "plan", "native", "workflow", selector)

    def test_replay_restores_both_hash_bound_counter_files_exclusively(self):
        self.replay()
        self.assertEqual([coverage.WORKER_OBSERVER, "None", "plan", "native", "workflow", *self.leaves],
                         self.commands[0][2:])
        self.assertEqual(self.supervision_raw, (self.temp / self.leaves[0]).read_bytes())
        self.assertEqual(self.qualification_raw, (self.temp / self.leaves[1]).read_bytes())
        self.assertEqual(self.payload["result"], binding.decode((self.worker / "result.json").read_bytes()))

    def test_n12_rejects_an_extra_module_in_the_worker_transfer(self):
        with self.assertRaisesRegex(binding.Rejected, "coverage-worker-hit-modules"):
            self.replay("N12")
        self.assertFalse((self.temp / self.leaves[0]).exists())
        self.assertFalse((self.temp / self.leaves[1]).exists())
        self.assertFalse((self.worker / "result.json").exists())

    def test_n12_restores_only_the_hash_bound_supervision_counters(self):
        del self.payload["hits"][worker_hits.QUALIFICATION_MODULE]
        del self.payload["hitsSha256"][worker_hits.QUALIFICATION_MODULE]
        self.payload["result"]["selector"] = "N12"
        self.replay("N12")

        self.assertEqual([coverage.WORKER_OBSERVER, "N12", "plan", "native", "workflow", self.leaves[0]],
                         self.commands[0][2:])
        self.assertEqual(self.supervision_raw, (self.temp / self.leaves[0]).read_bytes())
        self.assertFalse((self.temp / self.leaves[1]).exists())
        self.assertEqual(self.payload["result"], binding.decode((self.worker / "result.json").read_bytes()))

    def test_existing_tracker_blocks_transfer_without_publishing_the_result(self):
        existing = self.temp / self.leaves[1]
        existing.write_bytes(b"unexpected existing file")
        with self.assertRaises(FileExistsError):
            self.replay()
        self.assertEqual(b"unexpected existing file", existing.read_bytes())
        self.assertFalse((self.worker / "result.json").exists())

    def test_replay_rejects_malformed_transfer_without_restoring_either_file(self):
        self.payload["hitsSha256"][worker_hits.QUALIFICATION_MODULE] = "0" * 64
        with self.assertRaisesRegex(binding.Rejected, "coverage-worker-hit-digest"):
            self.replay()
        self.assertFalse((self.temp / self.leaves[0]).exists())
        self.assertFalse((self.temp / self.leaves[1]).exists())
        self.assertFalse((self.worker / "result.json").exists())
