import hashlib
import importlib.util
import json
from pathlib import Path
from subprocess import CompletedProcess
import tempfile
import unittest
from unittest.mock import patch
from xml.etree import ElementTree

from replay_environment import (SDK_VERSION, docker_endpoint, dotnet_host, parse_single_inspect,
                                prepare_offline_nuget, read_json_receipt, render_msbuild_references,
                                require_fixture_rejection, run_consumer_sdk_step, run_offline_build,
                                sdk_pin_version, stage_and_verify_sdk_pin, supervised_lease_directory,
                                verify_offline_restore_assets, verify_prepared_closure)

SDK_PIN_PATH = Path(__file__).resolve().parents[2] / "global.json"


class ReplayEnvironmentTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()

    def test_fixture_verifiers_stage_the_sdk_pin_and_reject_an_unexpected_version_before_restore(self):
        dotnet = self.root / "dotnet"
        sdk_pin = SDK_PIN_PATH.read_bytes()
        cases = (
            ("seed-receipt", "verify_worker_receipt", ()),
            ("web-reference", "verify_reference_boundary", ({
                "schema": 1, "passed": True, "root": str(self.root),
                "extractedAssemblies": {}, "workerClosure": {},
            },)),
        )
        for role, verify_name, arguments in cases:
            with self.subTest(role=role):
                script = Path(__file__).with_name(f"verify-supervised-{role}.py")
                spec = importlib.util.spec_from_file_location(script.stem, script)
                verifier = importlib.util.module_from_spec(spec)
                spec.loader.exec_module(verifier)
                build_root = self.root / role
                build_root.mkdir()

                def select_unexpected_sdk(command, *, cwd, **_kwargs):
                    self.assertEqual([dotnet, "--version"], command)
                    self.assertEqual(build_root, cwd)
                    self.assertEqual(sdk_pin, (cwd / "global.json").read_bytes())
                    self.assertFalse((cwd / "cache").exists())
                    return CompletedProcess(command, 0, stdout="99.0.100\n")

                with patch("replay_environment.subprocess.run", side_effect=select_unexpected_sdk) as run, \
                        patch("replay_environment.run_offline_build") as build:
                    with self.assertRaisesRegex(ValueError, "replay SDK must be " + sdk_pin_version(sdk_pin)):
                        getattr(verifier, verify_name)(dotnet, *arguments, build_root)
                    run.assert_called_once()
                    build.assert_not_called()

    def test_fixture_rejection_requires_the_expected_exit_and_exact_diagnostic(self):
        diagnostic = {
            "status": "failed", "stage": "required-worker-readiness", "errorType": "InvalidDataException",
        }
        expected = {"exit_code": 32, "stage": "required-worker-readiness", "error_type": "InvalidDataException"}
        canonical = json.dumps(diagnostic)
        require_fixture_rejection("worker receipt", CompletedProcess([], 32, "", canonical), **expected)

        for name, exit_code, stdout, stderr in (
            ("wrong exit", 0, "", canonical),
            ("nonempty stdout", 32, "unexpected output", canonical),
            ("malformed stderr", 32, "", "not JSON"),
            ("wrong shape", 32, "", "[]"),
            ("wrong status", 32, "", json.dumps({**diagnostic, "status": "cancelled"})),
            ("wrong stage", 32, "", json.dumps({**diagnostic, "stage": "configuration"})),
            ("wrong exception", 32, "", json.dumps({**diagnostic, "errorType": "IOException"})),
            ("additional field", 32, "", json.dumps({**diagnostic, "message": "unexpected detail"})),
        ):
            with self.subTest(name=name), self.assertRaisesRegex(RuntimeError, f"^{name}:"):
                require_fixture_rejection(name, CompletedProcess([], exit_code, stdout, stderr), **expected)

    def test_msbuild_reference_serializer_round_trips_ampersands_and_copy_local_metadata(self):
        reference_path = self.root / "assemblies & tools" / "Identity & Access.dll"

        for copy_local in (True, False):
            with self.subTest(copy_local=copy_local):
                xml = "<Project>" + render_msbuild_references([reference_path], copy_local=copy_local) + "</Project>"
                reference = ElementTree.fromstring(xml).find("Reference")

                self.assertEqual(reference_path.stem, reference.attrib["Include"])
                self.assertEqual(str(reference_path), reference.findtext("HintPath"))
                self.assertEqual("false" if not copy_local else None, reference.findtext("Private"))

    def test_docker_inspect_requires_exactly_one_object(self):
        self.assertEqual({"Id": "fixture"}, parse_single_inspect('[{"Id":"fixture"}]'))
        for response in ("not-json", "{}", "[]", "[null]", "[{},{}]"):
            with self.subTest(response=response), self.assertRaises(ValueError):
                parse_single_inspect(response)

    def test_sdk_is_portable_and_receipt_binding_is_checked(self):
        sdk = self.root / "alternate tools"
        (sdk / "sdk" / SDK_VERSION).mkdir(parents=True)
        dotnet = sdk / "dotnet"
        dotnet.touch(mode=0o700)
        self.assertEqual(dotnet, dotnet_host(sdk))
        self.assertEqual(dotnet, dotnet_host(None, str(sdk)))
        with self.assertRaisesRegex(ValueError, "differs"):
            dotnet_host(self.root, str(sdk))

    def test_replay_host_sdk_matches_the_checkout_pin(self):
        self.assertEqual(SDK_VERSION, sdk_pin_version(SDK_PIN_PATH.read_bytes()))

    def test_qualified_replay_rejects_a_different_checkout_pin_before_sdk_selection(self):
        pin = json.dumps({"sdk": {"version": "10.0.999", "rollForward": "disable"}}).encode()
        with patch("replay_environment.subprocess.run") as run:
            with self.assertRaisesRegex(ValueError, f"replay SDK must be {SDK_VERSION}"):
                stage_and_verify_sdk_pin(self.root / "dotnet", self.root, pin, required_version=SDK_VERSION)
        run.assert_not_called()
        self.assertFalse((self.root / "global.json").exists())

    def test_cleanup_keeps_the_recorded_socket(self):
        system_socket = "unix:///var/run/docker.sock"
        self.assertEqual(system_socket, docker_endpoint(recorded=system_socket))
        with self.assertRaisesRegex(ValueError, "differs"):
            docker_endpoint(docker_endpoint(), system_socket)

    def test_supervised_lease_path_matches_adapter_key(self):
        lease_root = self.root / "leases"
        expected = lease_root / "2099a0aa6e223c2d86d4afe856c3355487051289362f5623f8773822b823584b"
        self.assertEqual(expected, supervised_lease_directory(lease_root, "fixture-daemon", "fixture-volume"))

    def test_json_receipt_snapshot_keeps_digest_of_bytes_read_before_replacement(self):
        receipt_path = self.root / "receipt.json"
        original = b'{"root":"/original"}\n'
        replacement = b'{"root":"/replacement"}\n'
        receipt_path.write_bytes(original)
        read_calls = []
        original_read_bytes = Path.read_bytes

        def read_then_replace(path):
            raw = original_read_bytes(path)
            if path == receipt_path:
                read_calls.append(path)
                path.write_bytes(replacement)
            return raw

        with patch.object(Path, "read_bytes", read_then_replace):
            snapshot = read_json_receipt(receipt_path)

        self.assertEqual(1, len(read_calls))
        self.assertEqual({"root": "/original"}, snapshot.value)
        self.assertEqual(hashlib.sha256(original).hexdigest(), snapshot.sha256)
        self.assertEqual(replacement, receipt_path.read_bytes())

    def test_offline_restore_checks_inputs_and_the_cache(self):
        packages = self.root / "packages"
        nuget = prepare_offline_nuget(self.root / "dotnet", self.root, packages)
        assets = self.root / "project.assets.json"
        restored = {"libraries": {}, "packageFolders": {str(packages): {}}, "project": {"restore": {}}}
        assets.write_text(json.dumps(restored))
        nuget.verify_assets(assets)
        (packages / "unexpected").touch()
        with self.assertRaisesRegex(ValueError, "cache is not empty"):
            nuget.verify_assets(assets)
        restored["libraries"]["unexpected/1.0"] = {}
        assets.write_text(json.dumps(restored))
        with self.assertRaisesRegex(ValueError, "resolved package libraries"):
            nuget.verify_assets(assets)

    def test_offline_nuget_config_isolates_the_feed_and_cache_folders(self):
        packages = self.root / "cache/nuget"
        feed = self.root / "local & offline feed"
        feed.mkdir()
        overrides = {
            "rEsToReSoUrCeS": str(self.root / "unexpected"),
            "RestoreAdditionalProjectSources": str(self.root / "extra"),
            "RestoreFallbackFolders": str(self.root / "fallback"),
            "RestoreAdditionalProjectFallbackFolders": str(self.root / "extra-fallback"),
            "RestoreConfigFile": str(self.root / "other.config"),
            "RestorePackagesPath": str(self.root / "other-packages"),
        }
        with patch.dict("os.environ", overrides):
            nuget = prepare_offline_nuget(self.root / "dotnet", self.root, packages, feed=feed)

        config = ElementTree.parse(nuget.config_path)
        sources = config.find("packageSources")
        self.assertEqual(["clear", "add"], [source.tag for source in sources])
        self.assertEqual(str(feed), sources.find("add").get("value"))
        self.assertIsNotNone(config.find("fallbackPackageFolders/clear"))
        self.assertTrue(overrides.keys().isdisjoint(nuget.environment))
        for key, path in (("NUGET_PACKAGES", packages), ("NUGET_HTTP_CACHE_PATH", packages.parent / "http-cache"),
                          ("NUGET_SCRATCH", packages.parent / "scratch")):
            self.assertEqual(str(path), nuget.environment[key])
            self.assertEqual([], list(path.iterdir()))

    def test_offline_restore_requires_effective_source_metadata(self):
        nuget = prepare_offline_nuget(self.root / "dotnet", self.root, self.root / "packages")
        assets = self.root / "project.assets.json"
        assets.write_text('{"libraries":{}}')
        with self.assertRaisesRegex(ValueError, "metadata is missing"):
            nuget.verify_assets(assets)
        assets.write_text(json.dumps({"libraries": {}, "project": {"restore": {"sources": {str(self.root / "extra"): {}}}}}))
        with self.assertRaisesRegex(ValueError, "unexpected package sources"):
            nuget.verify_assets(assets)

    def test_offline_restore_allows_only_its_declared_local_feed(self):
        packages = self.root / "packages"
        feed = self.root / "feed"
        feed.mkdir()
        nuget = prepare_offline_nuget(self.root / "dotnet", self.root, packages, feed=feed)
        (packages / "fixture").mkdir()
        assets = self.root / "project.assets.json"
        sources = {str(feed): {}}
        restored = {"libraries": {"fixture/1.0.0": {}}, "packageFolders": {str(packages): {}},
                    "project": {"restore": {"sources": sources}}}
        assets.write_text(json.dumps(restored))
        nuget.verify_assets(assets)
        extra_source = str(self.root / "extra")
        sources[extra_source] = {}
        assets.write_text(json.dumps(restored))
        with self.assertRaisesRegex(ValueError, "unexpected package sources"):
            nuget.verify_assets(assets)

        del sources[extra_source]
        assets.write_text(json.dumps(restored))
        moved_feed = feed.rename(self.root / "moved-feed")
        feed.symlink_to(moved_feed, target_is_directory=True)
        with self.assertRaisesRegex(ValueError, "feed path changed"):
            nuget.verify_assets(assets)

    def test_offline_restore_requires_the_exact_private_package_folder(self):
        packages = self.root / "packages"
        nuget = prepare_offline_nuget(self.root / "dotnet", self.root, packages)
        assets = self.root / "project.assets.json"
        data = {"libraries": {}, "packageFolders": {str(packages): {}}, "project": {"restore": {}}}
        assets.write_text(json.dumps(data))
        nuget.verify_assets(assets)
        other = str(self.root / "other")
        for label, folders in (("missing", None), ("empty", {}), ("wrong", {other: {}}),
                               ("extra", {str(packages): {}, other: {}})):
            with self.subTest(package_folders=label):
                data.pop("packageFolders", None)
                if folders is not None:
                    data["packageFolders"] = folders
                assets.write_text(json.dumps(data))
                with self.assertRaisesRegex(ValueError, "unexpected package folders"):
                    nuget.verify_assets(assets)

    def test_consumer_sdk_step_rejects_unknown_command_before_launch(self):
        dotnet = self.root / "dotnet"
        nuget = prepare_offline_nuget(dotnet, self.root, self.root / "packages")
        with patch("replay_environment.subprocess.run") as sdk:
            with self.assertRaisesRegex(ValueError, "unsupported replay SDK command: test"):
                run_consumer_sdk_step(dotnet, ["test"], self.root, nuget)
        sdk.assert_not_called()

    def test_consumer_sdk_step_preserves_failed_build_and_clean_results_without_assets(self):
        dotnet = self.root / "dotnet"
        nuget = prepare_offline_nuget(dotnet, self.root, self.root / "packages")
        assets = self.root / "obj/project.assets.json"
        assets.parent.mkdir()
        assets.write_text(json.dumps({
            "libraries": {}, "packageFolders": {str(nuget.packages): {}}, "project": {"restore": {}},
        }))
        build_failure = CompletedProcess([dotnet, "build"], 1, stdout="error ASKEYC022")
        clean_success = CompletedProcess([dotnet, "clean"], 0)

        def complete_build(*_args, **_kwargs):
            assets.unlink()
            return build_failure

        with patch("replay_environment.subprocess.run", side_effect=complete_build) as build:
            self.assertIs(build_failure, run_consumer_sdk_step(
                dotnet, ["build", "--no-restore"], self.root, nuget, capture_output=True,
            ))
        build.assert_called_once()
        with patch("replay_environment.subprocess.run", return_value=clean_success) as clean:
            self.assertIs(clean_success, run_consumer_sdk_step(dotnet, ["clean"], self.root, nuget))
        clean.assert_called_once()

    def test_offline_build_requires_both_log_paths_before_restore(self):
        cache = self.root / "offline"
        project = self.root / "Fixture.csproj"
        restore_log = self.root / "restore.log"
        output_log = self.root / "build.log"

        invalid_log_arguments = (
            ({"output_log": output_log}, TypeError, "restore_log"),
            ({"restore_log": restore_log}, TypeError, "output_log"),
            ({"restore_log": None, "output_log": output_log}, ValueError, "provide both the restore log path"),
            ({"restore_log": restore_log, "output_log": None}, ValueError, "provide both the restore log path"),
        )
        for log_arguments, error, message in invalid_log_arguments:
            with self.subTest(log_arguments=log_arguments):
                with patch("replay_environment.subprocess.run") as run:
                    with self.assertRaisesRegex(error, message):
                        run_offline_build(self.root / "dotnet", project, cache_root=cache, **log_arguments)
                run.assert_not_called()
                self.assertFalse(cache.exists())
                self.assertFalse(project.with_name("NuGet.Config").exists())
                self.assertFalse(restore_log.exists())
                self.assertFalse(output_log.exists())

    def test_offline_build_stops_after_a_failed_restore(self):
        cache = self.root / "offline"
        project = self.root / "Fixture.csproj"
        restore_log = self.root / "0.log"
        publish_log = self.root / "1.log"
        with patch("replay_environment.subprocess.run", return_value=CompletedProcess([], 1)) as run:
            result = run_offline_build(self.root / "dotnet", project, cache_root=cache,
                                       restore_log=restore_log, output_log=publish_log, publish_to=self.root / "publish")
        run.assert_called_once()
        self.assertEqual([("restore", 1)], [(step.stage, step.exit_code) for step in result.commands])
        self.assertEqual("restore", result.failed_stage)
        self.assertIsNone(result.verification_failure)
        self.assertEqual(str(cache / "nuget"), run.call_args.kwargs["env"]["NUGET_PACKAGES"])
        self.assertEqual(120, run.call_args.kwargs["timeout"])
        self.assertTrue(restore_log.is_file())
        self.assertFalse(publish_log.exists())

    def test_offline_build_rejects_unverified_assets_before_build_or_publish(self):
        for stage in ("build", "publish"):
            with self.subTest(stage=stage):
                directory = self.root / stage
                assets = directory / "obj/project.assets.json"
                assets.parent.mkdir(parents=True)
                assets.write_text(json.dumps({
                    "libraries": {},
                    "packageFolders": {str(directory / "cache/nuget"): {}},
                    "project": {"restore": {"sources": {str(directory / "unexpected-feed"): {}}}},
                }))
                restore_log, output_log = directory / "restore.log", directory / f"{stage}.log"
                with patch("replay_environment.subprocess.run", return_value=CompletedProcess([], 0)) as run:
                    result = run_offline_build(
                        self.root / "dotnet", directory / "Fixture.csproj", cache_root=directory / "cache",
                        restore_log=restore_log, output_log=output_log,
                        publish_to=directory / "published" if stage == "publish" else None,
                    )

                run.assert_called_once()
                self.assertEqual("restore", run.call_args.args[0][1])
                self.assertEqual([("restore", 0)], [(step.stage, step.exit_code) for step in result.commands])
                self.assertEqual("verify-restore", result.verification_failure)
                self.assertEqual("verify-restore", result.failed_stage)
                self.assertIn("unexpected package sources", restore_log.read_text())
                self.assertFalse(output_log.exists())

    def test_offline_build_rejects_an_extra_package_folder_before_build_or_publish(self):
        for stage in ("build", "publish"):
            with self.subTest(stage=stage):
                directory = self.root / stage
                assets = directory / "obj/project.assets.json"
                assets.parent.mkdir(parents=True)
                cache = directory / "offline"
                assets.write_text(json.dumps({
                    "libraries": {}, "project": {"restore": {}},
                    "packageFolders": {str(cache / "nuget"): {}, str(directory / "extra-cache"): {}},
                }))
                restore_log, output_log = directory / "restore.log", directory / f"{stage}.log"
                with patch("replay_environment.subprocess.run", return_value=CompletedProcess([], 0)) as run:
                    result = run_offline_build(
                        self.root / "dotnet", directory / "Fixture.csproj", cache_root=cache,
                        restore_log=restore_log, output_log=output_log,
                        publish_to=directory / "published" if stage == "publish" else None,
                    )
                run.assert_called_once()
                self.assertEqual([("restore", 0)], [(step.stage, step.exit_code) for step in result.commands])
                self.assertEqual("verify-restore", result.verification_failure)
                self.assertIn("unexpected package folders", restore_log.read_text())
                self.assertFalse(output_log.exists())

    def test_offline_build_rejects_assets_changed_after_restore_verification(self):
        assets = self.root / "obj/project.assets.json"
        assets.parent.mkdir()
        cache = self.root / "offline"
        restored = {
            "libraries": {}, "packageFolders": {str(cache / "nuget"): {}},
            "project": {"restore": {}},
        }
        assets.write_text(json.dumps(restored))
        restore_log, publish_log = self.root / "restore.log", self.root / "publish.log"

        def verify_then_change(path, **policy):
            verify_offline_restore_assets(path, **policy)
            restored["packageFolders"][str(self.root / "other-cache")] = {}
            path.write_text(json.dumps(restored))

        with patch("replay_environment.verify_offline_restore_assets", side_effect=verify_then_change), \
                patch("replay_environment.subprocess.run", return_value=CompletedProcess([], 0)) as sdk:
            result = run_offline_build(
                self.root / "dotnet", self.root / "Fixture.csproj", cache_root=cache,
                restore_log=restore_log, output_log=publish_log, publish_to=self.root / "published",
            )

        sdk.assert_called_once()
        self.assertEqual("restore", sdk.call_args.args[0][1])
        self.assertEqual([("restore", 0)], [(step.stage, step.exit_code) for step in result.commands])
        self.assertEqual("verify-publish", result.verification_failure)
        self.assertIn("unexpected package folders", publish_log.read_text())

    def test_offline_build_rechecks_the_empty_cache_after_a_successful_publish(self):
        assets = self.root / "obj/project.assets.json"
        assets.parent.mkdir()
        cache = self.root / "offline"
        assets.write_text(json.dumps({
            "libraries": {}, "packageFolders": {str(cache / "nuget"): {}}, "project": {"restore": {}},
        }))
        restore_log, publish_log = self.root / "restore.log", self.root / "publish.log"

        def run(command, **kwargs):
            if command[1] == "publish":
                (cache / "nuget" / "unexpected-package").mkdir()
            return CompletedProcess(command, 0)

        with patch("replay_environment.subprocess.run", side_effect=run):
            result = run_offline_build(
                self.root / "dotnet", self.root / "Fixture.csproj", cache_root=cache,
                restore_log=restore_log, output_log=publish_log, publish_to=self.root / "published",
            )
        self.assertEqual([("restore", 0), ("publish", 0)], [(step.stage, step.exit_code) for step in result.commands])
        self.assertEqual("verify-publish", result.verification_failure)
        self.assertEqual("verify-publish", result.failed_stage)
        self.assertIn("private NuGet cache is not empty", publish_log.read_text())

    def test_prepared_closure_checks_the_recorded_bytes(self):
        member = self.root / "worker.dll"
        member.write_bytes(b"worker")
        manifest = {member.name: hashlib.sha256(b"worker").hexdigest()}
        verify_prepared_closure(self.root, manifest)
        member.write_bytes(b"changed")
        with self.assertRaisesRegex(ValueError, "prepared closure changed"):
            verify_prepared_closure(self.root, manifest)

    def test_prepared_closure_rejects_an_extra_file(self):
        member = self.root / "worker.dll"
        member.write_bytes(b"worker")
        manifest = {member.name: hashlib.sha256(b"worker").hexdigest()}
        (self.root / "extra.txt").touch()
        with self.assertRaisesRegex(ValueError, "prepared closure changed"):
            verify_prepared_closure(self.root, manifest)
