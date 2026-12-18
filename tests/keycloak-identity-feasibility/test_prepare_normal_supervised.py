"""Check the isolated replay inputs, worker payload and preparation guards."""

from contextlib import contextmanager
import hashlib
import importlib.util
import json
import os
from pathlib import Path
from subprocess import CompletedProcess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch
from xml.etree import ElementTree
from zipfile import ZipFile

import worker_consumer_proof
from replay_environment import (NORMAL_REPLAY_APPHOST_ASSEMBLY, NORMAL_REPLAY_APPHOST_DLL, SDK_VERSION,
                                prepare_offline_nuget, prepared_file_manifest, sdk_pin_version)
from worker_payload import (PURE_LIBRARY, WORKER_DLL, WORKER_ENTRYPOINT_FILES, WORKER_OUTPUT_DIRECTORY,
                            WORKER_PREFIX, WORKER_RUNTIME_CONFIG, read_worker_payload_entries,
                            verify_staged_worker_payload, worker_payload_manifest, write_worker_payload)


SDK_PIN_PATH = Path(__file__).resolve().parents[2] / "global.json"
REPLAY_SDK_PIN = json.dumps({"sdk": {"version": SDK_VERSION, "rollForward": "disable"}}).encode()


@contextmanager
def mock_qualified_replay_sdk(test_case):
    read_bytes = Path.read_bytes

    def read_replay_pin(path):
        return REPLAY_SDK_PIN if path == SDK_PIN_PATH else read_bytes(path)

    def verify(_dotnet, directory, expected_version):
        test_case.assertEqual(REPLAY_SDK_PIN, (directory / "global.json").read_bytes())
        test_case.assertEqual(SDK_VERSION, expected_version)

    with patch.object(Path, "read_bytes", read_replay_pin), \
            patch("replay_environment.verify_sdk_version", side_effect=verify):
        yield


class NormalPreparationStagingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        path = Path(__file__).with_name("prepare-normal-supervised.py")
        spec = importlib.util.spec_from_file_location("prepare_normal_supervised", path)
        cls.preparer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.preparer)

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.composition = self.root / "composition"
        self.code = self.composition / "code"
        self.browser = self.composition / "browser"
        self.code.mkdir(parents=True)
        self.browser.mkdir()
        self.dll = self.code / "ForgeTrust.AppSurface.Auth.Keycloak.dll"
        self.dll.write_bytes(b"composition candidate library")
        self.nested_file = self.code / "runtimes" / "worker.json"
        self.nested_file.parent.mkdir()
        self.nested_file.write_bytes(b"nested regular composition file")
        self.browser_script = self.browser / "supervised-browser.mjs"
        self.browser_script.write_bytes(b"browser driver")
        self.engine = self.browser / "engine/chrome-headless-shell"
        self.engine.parent.mkdir()
        self.engine.write_bytes(b"original chromium fixture")
        self.receipt = {
            "schema": 1,
            "passed": True,
            "root": str(self.composition),
            "codeManifest": prepared_file_manifest(self.code),
            "browserManifest": prepared_file_manifest(self.browser),
            "browserScriptSha256": hashlib.sha256(self.browser_script.read_bytes()).hexdigest(),
        }
        self.fresh = self.root / "fresh"
        self.fresh.mkdir()

    def test_matching_composition_artifacts_are_staged_exactly(self):
        self.assertTrue(self.preparer.stage_verified_composition(self.receipt, self.fresh))
        payload = self.fresh / "payload"
        browser = self.fresh / "browser"
        self.assertEqual({self.dll.name, "runtimes/worker.json"}, set(self.receipt["codeManifest"]))
        self.assertEqual(self.receipt["codeManifest"], prepared_file_manifest(payload))
        self.assertEqual(self.dll.read_bytes(), (payload / self.dll.name).read_bytes())
        self.assertEqual(self.nested_file.read_bytes(), (payload / "runtimes" / "worker.json").read_bytes())
        self.assertEqual(self.receipt["browserScriptSha256"],
                         hashlib.sha256((browser / self.browser_script.name).read_bytes()).hexdigest())
        self.assertEqual(self.receipt["browserManifest"], prepared_file_manifest(browser))

    def prepare_bootstrap(self, *restored_versions, assembly_name=NORMAL_REPLAY_APPHOST_ASSEMBLY):
        bootstrap = self.root / "bootstrap"
        packages = self.root / "packages"
        assets = bootstrap / "obj" / "project.assets.json"
        assets.parent.mkdir(parents=True)
        (bootstrap / "AcceptanceAppHost.csproj").write_text(
            '<Project><Sdk Name="Aspire.AppHost.Sdk" Version="13.7.1" />'
            f'<PropertyGroup><AssemblyName>{assembly_name}</AssemblyName></PropertyGroup></Project>'
        )
        build_output = bootstrap / "bin/Release/net10.0"
        build_output.mkdir(parents=True)
        (build_output / f"{assembly_name}.dll").write_bytes(b"bootstrap fixture")
        assets.write_text(json.dumps({
            "targets": {"net10.0": {f"Aspire.Hosting.AppHost/{version}": {} for version in restored_versions}}
        }))
        for package, filename in (
            ("aspire.hosting.orchestration.osx-arm64", "dcp"),
            ("aspire.dashboard.sdk.osx-arm64", "Aspire.Dashboard.dll"),
        ):
            for version in ("13.6.5", "13.7.1"):
                tool = packages / package / version / "tools" / filename
                tool.parent.mkdir(parents=True)
                tool.write_text(version)
        return bootstrap, packages

    def test_stages_native_tools_for_matching_bootstrap_sdk_and_restore(self):
        bootstrap, packages = self.prepare_bootstrap("13.7.1")

        version = self.preparer.stage_acceptance_bootstrap(bootstrap, packages, self.fresh)

        self.assertEqual("13.7.1", version)
        self.assertEqual(b"bootstrap fixture", (self.fresh / "host" / NORMAL_REPLAY_APPHOST_DLL).read_bytes())
        self.assertEqual("13.7.1", (self.fresh / "dcp" / "dcp").read_text())
        self.assertEqual("13.7.1", (self.fresh / "dashboard" / "Aspire.Dashboard.dll").read_text())

    def test_rejects_stale_bootstrap_restore_even_with_both_tool_versions_available(self):
        bootstrap, packages = self.prepare_bootstrap("13.6.5")

        with self.assertRaisesRegex(ValueError, r"SDK pin 13\.7\.1.*restored Aspire\.Hosting\.AppHost.*13\.6\.5"):
            self.preparer.stage_acceptance_bootstrap(bootstrap, packages, self.fresh)

        self.assertEqual([], list(self.fresh.iterdir()))

    def test_rejects_bootstrap_restore_without_apphost_package(self):
        bootstrap, packages = self.prepare_bootstrap()

        with self.assertRaisesRegex(ValueError, "restored Aspire.Hosting.AppHost versions"):
            self.preparer.stage_acceptance_bootstrap(bootstrap, packages, self.fresh)

        self.assertEqual([], list(self.fresh.iterdir()))

    def test_rejects_mismatched_bootstrap_assembly_before_copying_host_or_tools(self):
        bootstrap, packages = self.prepare_bootstrap("13.7.1", assembly_name="WrongAppHost")

        with self.assertRaisesRegex(ValueError, "acceptance bootstrap AssemblyName must be"):
            self.preparer.stage_acceptance_bootstrap(bootstrap, packages, self.fresh)

        self.assertEqual([], list(self.fresh.iterdir()))

    def test_changed_composition_dll_fails_before_candidate_overlay(self):
        self.dll.write_bytes(b"changed composition library")
        with self.assertRaisesRegex(ValueError, "prepared closure changed"):
            self.preparer.stage_verified_composition(self.receipt, self.fresh)

    def test_changed_browser_script_fails_on_copied_driver_hash(self):
        self.browser_script.write_bytes(b"changed browser driver")
        with self.assertRaisesRegex(ValueError, "prepared browser driver changed"):
            self.preparer.stage_verified_composition(self.receipt, self.fresh)

    def test_changed_chromium_engine_fails_with_original_driver(self):
        self.engine.write_bytes(b"changed chromium fixture")
        with self.assertRaisesRegex(ValueError, "prepared closure changed"):
            self.preparer.stage_verified_composition(self.receipt, self.fresh)

    def test_added_playwright_file_fails_with_original_driver(self):
        extra = self.browser / "node_modules/playwright/extra.cjs"
        extra.parent.mkdir(parents=True)
        extra.write_bytes(b"extra file")
        with self.assertRaisesRegex(ValueError, "prepared closure changed"):
            self.preparer.stage_verified_composition(self.receipt, self.fresh)

    def test_legacy_composition_reports_script_only_verification(self):
        del self.receipt["browserManifest"]
        self.assertFalse(self.preparer.stage_verified_composition(self.receipt, self.fresh))
        self.assertEqual(self.browser_script.read_bytes(),
                         (self.fresh / "browser" / self.browser_script.name).read_bytes())

    def test_present_invalid_manifest_cannot_fall_back_to_script_verification(self):
        self.receipt["browserManifest"] = None
        with self.assertRaisesRegex(ValueError, "prepared closure changed"):
            self.preparer.stage_verified_composition(self.receipt, self.fresh)

    def test_candidate_digests_and_host_bytes_follow_the_open_archive(self):
        pure_archive = self.root / "pure.nupkg"
        adapter_archive = self.root / "adapter.nupkg"
        replacement = self.root / "replacement.nupkg"
        adapter_name = "ForgeTrust.AppSurface.Auth.Aspire.Keycloak.dll"
        pure = b"candidate library"
        with ZipFile(pure_archive, "w") as package:
            package.writestr("lib/net10.0/" + PURE_LIBRARY, pure)
        for path, version in ((adapter_archive, b"first"), (replacement, b"replacement")):
            with ZipFile(path, "w") as package:
                package.writestr("lib/net10.0/" + adapter_name, version + b" adapter")
                package.writestr(WORKER_PREFIX + PURE_LIBRARY, pure)
                package.writestr(WORKER_PREFIX + "runtimes/Worker.dll", version + b" worker")
                for name in WORKER_ENTRYPOINT_FILES:
                    package.writestr(WORKER_PREFIX + name, version + b" entry point")
        expected = tuple(hashlib.sha256(path.read_bytes()).hexdigest() for path in (pure_archive, adapter_archive))
        replacement_sha256 = hashlib.sha256(replacement.read_bytes()).hexdigest()

        def replace_during_staging(package):
            replacement.replace(adapter_archive)
            return read_worker_payload_entries(package)

        with patch("worker_payload.read_worker_payload_entries", side_effect=replace_during_staging):
            actual = self.preparer.stage_candidate_packages(pure_archive, adapter_archive, self.fresh)

        self.assertEqual(replacement_sha256, hashlib.sha256(adapter_archive.read_bytes()).hexdigest())
        self.assertEqual(expected, actual)
        self.assertEqual(pure, (self.fresh / PURE_LIBRARY).read_bytes())
        self.assertEqual(b"first adapter", (self.fresh / adapter_name).read_bytes())
        self.assertEqual(b"first worker",
                         (self.fresh / "appsurface-keycloak-realm-ready/runtimes/Worker.dll").read_bytes())

    def test_candidate_pair_requires_the_same_pure_library_in_the_worker_closure(self):
        pure_archive = self.root / "pure.nupkg"
        adapter_archive = self.root / "adapter.nupkg"
        with ZipFile(pure_archive, "w") as package:
            package.writestr("lib/net10.0/" + PURE_LIBRARY, b"candidate library")

        for bundled_pure in (None, b"different candidate library"):
            with self.subTest(bundled_pure=bundled_pure):
                with ZipFile(adapter_archive, "w") as package:
                    package.writestr("lib/net10.0/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.dll", b"adapter")
                    package.writestr(WORKER_PREFIX + "runtimes/Worker.dll", b"worker")
                    if bundled_pure is not None:
                        package.writestr(WORKER_PREFIX + PURE_LIBRARY, bundled_pure)

                with self.assertRaisesRegex(ValueError, "candidate pure and recursive worker closure differ"):
                    self.preparer.stage_candidate_packages(pure_archive, adapter_archive, self.fresh)
                self.assertEqual([], list(self.fresh.iterdir()))

    def test_candidate_pair_requires_each_worker_entrypoint_file(self):
        pure_archive = self.root / "pure.nupkg"
        adapter_archive = self.root / "adapter.nupkg"
        pure = b"candidate library"
        with ZipFile(pure_archive, "w") as package:
            package.writestr("lib/net10.0/" + PURE_LIBRARY, pure)
        for missing in WORKER_ENTRYPOINT_FILES:
            with self.subTest(missing=missing):
                with ZipFile(adapter_archive, "w") as package:
                    package.writestr("lib/net10.0/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.dll", b"adapter")
                    package.writestr(WORKER_PREFIX + PURE_LIBRARY, pure)
                    for name in WORKER_ENTRYPOINT_FILES:
                        if name != missing:
                            package.writestr(WORKER_PREFIX + name, b"entry point")
                with self.assertRaisesRegex(ValueError, "packed worker is missing entry-point files") as error:
                    self.preparer.stage_candidate_packages(pure_archive, adapter_archive, self.fresh)
                self.assertIn(missing, str(error.exception))
                self.assertEqual([], list(self.fresh.iterdir()))

    def test_lifecycle_probe_refuses_existing_destinations_before_build(self):
        cases = (("dll", False), ("deps.json", False), ("runtimeconfig.json", False), ("runtimeconfig.json", True))
        for index, (suffix, is_link) in enumerate(cases):
            with self.subTest(suffix=suffix, is_link=is_link):
                root = self.root / f"lifecycle-{index}"
                payload = root / "payload"
                payload.mkdir(parents=True)
                existing = payload / f"LifecycleProbe.{suffix}"
                if is_link:
                    existing.symlink_to(payload / "absent")
                else:
                    existing.write_bytes(b"verified composition input")

                with patch.object(self.preparer, "run_offline_build") as build:
                    with self.assertRaisesRegex(ValueError, "payload already contains") as error:
                        self.preparer.stage_lifecycle_probe(root / "dotnet", root, root)

                self.assertIn(existing.name, str(error.exception))
                build.assert_not_called()
                self.assertEqual([existing], list(payload.iterdir()))
                if is_link:
                    self.assertEqual(payload / "absent", existing.readlink())
                else:
                    self.assertEqual(b"verified composition input", existing.read_bytes())

    def test_lifecycle_probe_refuses_a_destination_created_during_build(self):
        payload = self.root / "payload"
        payload.mkdir()
        destination = payload / "LifecycleProbe.dll"

        def compile_probe(_dotnet, project, **_kwargs):
            output = project.parent / "bin/Release/net10.0"
            output.mkdir(parents=True)
            (output / destination.name).write_bytes(b"compiled lifecycle probe")
            destination.write_bytes(b"created during build")
            return SimpleNamespace(failed_stage=None)

        with patch.object(self.preparer, "run_offline_build", side_effect=compile_probe):
            with self.assertRaises(FileExistsError) as error:
                self.preparer.stage_lifecycle_probe(self.root / "dotnet", self.root, self.root)

        self.assertEqual(destination, Path(error.exception.filename))
        self.assertEqual(b"created during build", destination.read_bytes())
        self.assertEqual([destination], list(payload.iterdir()))

    def test_invalid_composition_receipt_stops_before_preparation(self):
        receipt_path = self.root / "composition.json"
        for index, invalid in enumerate(({"passed": False}, {"passed": 1}, {"schema": 2}, {"schema": True})):
            with self.subTest(invalid=invalid):
                receipt_path.write_text(json.dumps({**self.receipt, **invalid}))
                argv = ["prepare", "--composition-preparation", str(receipt_path),
                        "--pure", str(self.root / "pure.nupkg"), "--adapter", str(self.root / "adapter.nupkg"),
                        "--aspire-packages", str(self.root), "--evidence", str(self.root / f"evidence-{index}")]
                with patch.object(sys, "argv", argv), patch.object(self.preparer.os, "umask"), \
                        patch.object(self.preparer, "dotnet_host") as sdk, \
                        patch.object(self.preparer.tempfile, "mkdtemp") as stage:
                    with self.assertRaisesRegex(ValueError, "composition preparation receipt"):
                        self.preparer.main()
                sdk.assert_not_called()
                stage.assert_not_called()

    def test_driver_receipt_hashes_compiled_sources_and_consumed_composition_receipt(self):
        script = self.root / "repo/tests/keycloak-identity-feasibility/prepare-normal-supervised.py"
        script.parent.mkdir(parents=True)
        (script.parents[2] / "global.json").write_bytes(REPLAY_SDK_PIN)
        (script.parent / "normal-supervised-apphost").mkdir()
        (script.parent / "lifecycle-probe").mkdir()
        apphost_input = script.parent / "normal-supervised-apphost/Program.cs"
        probe_input = script.parent / "lifecycle-probe/Program.cs"
        fixture_contract_input = script.parent / "SeedReceipt.cs"
        apphost_input.write_bytes(b"original AppHost source")
        probe_input.write_bytes(b"original lifecycle probe source")
        fixture_contract_bytes = b"original shared SeedReceipt.cs snapshot"
        fixture_contract_input.write_bytes(fixture_contract_bytes)

        scratch = self.root / "driver"
        scratch.mkdir()
        prepared = scratch / "prepared & qualified"
        prepared.mkdir()
        evidence = scratch / "evidence"
        composition = scratch / "composition.json"
        original_composition = {
            "schema": 1, "passed": True, "root": str(scratch / "composed"),
            "sourceHashes": {"SeedReceipt.cs": hashlib.sha256(fixture_contract_bytes).hexdigest()},
        }
        composition_bytes = json.dumps(original_composition, indent=2).encode() + b"\n"
        composition.write_bytes(composition_bytes)
        replacement = scratch / "replacement-composition.json"
        replacement_bytes = b'{"root":"/replacement"}\n'
        replacement.write_bytes(replacement_bytes)
        aspire_packages = scratch / "aspire-packages"
        aspire_packages.mkdir()
        dotnet = scratch / "sdk/dotnet"
        compiled_sources = {}
        compiled_fixture_contract = {}

        def stage_bootstrap(_bootstrap, _packages, root):
            replacement.replace(composition)
            (root / "dcp").mkdir()
            (root / "dashboard").mkdir()
            return "13.7.1"

        def stage_packages(_pure, _adapter, host):
            (host / PURE_LIBRARY).write_bytes(b"candidate library")
            return "pure package digest", "adapter package digest"

        def stage_composition(receipt, root):
            self.assertEqual(original_composition, receipt)
            (root / "payload").mkdir()
            (root / "browser").mkdir()
            return True

        def compile_fixture(_dotnet, project, **_kwargs):
            source = project.parent / "Program.cs"
            source_name = "apphost" if project.parent.name == "source" else "lifecycle probe"
            compiled_sources[source_name] = source.read_bytes()
            source.write_bytes(("mutated " + source_name + " source").encode())
            (project.parent / "NuGet.Config").write_text("<configuration />")

            output = project.parent / "bin/Release/net10.0"
            output.mkdir(parents=True)
            if source_name == "apphost":
                reference = ElementTree.parse(project).find("./ItemGroup/Reference")
                self.assertEqual(str(prepared / "host" / PURE_LIBRARY), reference.findtext("HintPath"))
                self.assertEqual("false", reference.findtext("Private"))
                compiled_fixture_contract["SeedReceipt.cs"] = (project.parent / "SeedReceipt.cs").read_bytes()
                (project.parent / "SeedReceipt.cs").write_bytes(b"mutated shared SeedReceipt.cs source")
                (output / NORMAL_REPLAY_APPHOST_DLL).write_bytes(b"compiled AppHost")
            else:
                (output / "LifecycleProbe.dll").write_bytes(b"compiled lifecycle probe")
                (output / "LifecycleProbe.deps.json").write_text("{}")
                (output / "LifecycleProbe.runtimeconfig.json").write_text("{}")
            return SimpleNamespace(
                failed_stage=None,
                commands=(SimpleNamespace(stage="build", exit_code=0),),
            )

        argv = [
            "prepare",
            "--pure", str(scratch / "pure.nupkg"),
            "--adapter", str(scratch / "adapter.nupkg"),
            "--composition-preparation", str(composition),
            "--evidence", str(evidence),
            "--sdk", str(scratch / "sdk"),
            "--aspire-packages", str(aspire_packages),
        ]
        with patch.object(sys, "argv", argv), patch.object(self.preparer, "__file__", str(script)), \
                patch.object(self.preparer.tempfile, "mkdtemp", return_value=str(prepared)), \
                patch.object(self.preparer, "dotnet_host", return_value=dotnet) as resolve_sdk, \
                mock_qualified_replay_sdk(self), patch.object(self.preparer.os, "umask"), \
                patch.object(self.preparer, "stage_acceptance_bootstrap", side_effect=stage_bootstrap), \
                patch.object(self.preparer, "stage_candidate_packages", side_effect=stage_packages), \
                patch.object(self.preparer, "stage_verified_composition", side_effect=stage_composition), \
                patch.object(self.preparer, "run_offline_build", side_effect=compile_fixture):
            self.preparer.main()

        resolve_sdk.assert_called_once_with(scratch / "sdk", None)
        receipt = json.loads((evidence / "receipt.json").read_text())
        self.assertEqual(replacement_bytes, composition.read_bytes())
        self.assertEqual(hashlib.sha256(composition_bytes).hexdigest(), receipt["compositionPreparationSha256"])
        self.assertEqual(fixture_contract_bytes, compiled_fixture_contract["SeedReceipt.cs"])
        self.assertEqual(hashlib.sha256(fixture_contract_bytes).hexdigest(), receipt["fixtureContractSha256"])
        self.assertNotEqual(receipt["fixtureContractSha256"],
                            hashlib.sha256((prepared / "source/SeedReceipt.cs").read_bytes()).hexdigest())
        self.assertEqual({"apphost", "lifecycle probe"}, set(compiled_sources))
        self.assertEqual(
            hashlib.sha256(compiled_sources["apphost"]).hexdigest(), receipt["sourceSha256"]
        )
        self.assertEqual(
            hashlib.sha256(compiled_sources["lifecycle probe"]).hexdigest(),
            receipt["lifecycleProbe"]["sourceSha256"],
        )
        self.assertEqual(receipt["lifecycleProbe"],
                         json.loads((evidence / "lifecycle-probe-manifest.json").read_text()))
        self.assertNotEqual(
            receipt["sourceSha256"], hashlib.sha256((prepared / "source/Program.cs").read_bytes()).hexdigest()
        )
        self.assertNotEqual(
            receipt["lifecycleProbe"]["sourceSha256"],
            hashlib.sha256((prepared / "probe-source/Program.cs").read_bytes()).hexdigest(),
        )

    def test_missing_or_mismatched_shared_contract_hash_stops_before_sdk_or_preparation(self):
        script = self.root / "repo/tests/keycloak-identity-feasibility/prepare-normal-supervised.py"
        script.parent.mkdir(parents=True)
        (script.parent / "SeedReceipt.cs").write_bytes(b"current shared SeedReceipt.cs")
        cases = (
            ("missing", {}, "missing sourceHashes"),
            ("mismatched", {"SeedReceipt.cs": "0" * 64}, "does not match composition preparation"),
        )
        for name, source_hashes, error_text in cases:
            with self.subTest(name=name):
                receipt = self.root / f"{name}-composition.json"
                receipt.write_text(json.dumps({"schema": 1, "passed": True, "sourceHashes": source_hashes}))
                evidence = self.root / f"{name}-evidence"
                argv = [
                    "prepare", "--composition-preparation", str(receipt),
                    "--pure", str(self.root / "pure.nupkg"), "--adapter", str(self.root / "adapter.nupkg"),
                    "--aspire-packages", str(self.root), "--evidence", str(evidence),
                ]
                with patch.object(sys, "argv", argv), patch.object(self.preparer, "__file__", str(script)), \
                        patch.object(self.preparer.os, "umask"), \
                        patch.object(self.preparer, "dotnet_host") as sdk, \
                        patch.object(self.preparer.tempfile, "mkdtemp") as stage, \
                        patch.object(self.preparer, "stage_acceptance_bootstrap") as bootstrap, \
                        patch.object(self.preparer, "run_offline_build") as build:
                    with self.assertRaisesRegex(ValueError, error_text):
                        self.preparer.main()

                sdk.assert_not_called()
                stage.assert_not_called()
                bootstrap.assert_not_called()
                build.assert_not_called()
                self.assertFalse(evidence.exists())


class WorkerConsumerSdkTests(unittest.TestCase):
    def test_standalone_upgrade_packs_without_resolving_build_outputs(self):
        proof = worker_consumer_proof
        dotnet = Path(sys.executable).resolve()
        build_names = (f"{proof.PACKAGE}.props", f"{proof.PACKAGE}.targets", "RealmReadyWorkerPayload.targets")

        def pack_only(command, **_kwargs):
            self.assertEqual("pack", command[1])
            feed = command[command.index("-o") + 1]
            feed.mkdir()
            with ZipFile(feed / f"{proof.PACKAGE}.test.nupkg", "w") as archive:
                for name in build_names:
                    archive.writestr(f"buildTransitive/{name}", b"packed build file")
            return CompletedProcess(command, 0)

        with patch.object(sys, "argv", ["verify-worker-consumer", "--dotnet", str(dotnet)]), \
                patch.object(proof, "stage_and_verify_sdk_pin"), \
                patch.object(proof, "resolve_adapter_outputs") as resolve, \
                patch.object(proof.subprocess, "run", side_effect=pack_only) as run, \
                patch.object(proof, "verify_upgrade") as upgrade:
            proof.main()

        run.assert_called_once()
        resolve.assert_not_called()
        upgrade.assert_called_once_with(dotnet, dict.fromkeys(build_names, b"packed build file"),
                                        sdk_pin=(SDK_PIN_PATH).read_bytes())

    def test_upgrade_stages_the_sdk_pin_before_sdk_selection(self):
        path = Path(__file__).with_name("verify-worker-consumer.py")
        spec = importlib.util.spec_from_file_location("verify_worker_consumer", path)
        upgrade = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(upgrade)
        dotnet = Path(sys.executable).resolve()
        sdk_pin = (path.resolve().parents[2] / "global.json").read_bytes()

        def select_newer_sdk(command, *, cwd, **_kwargs):
            self.assertEqual([dotnet, "--version"], command)
            self.assertEqual(sdk_pin, (cwd / "global.json").read_bytes())
            self.assertFalse((cwd.parent / "packages").exists())
            return CompletedProcess(command, 0, stdout="99.0.100\n")

        with patch.object(sys, "argv", [str(path), "--dotnet", str(dotnet)]), \
                patch("replay_environment.subprocess.run", side_effect=select_newer_sdk) as run:
            with self.assertRaisesRegex(ValueError, "replay SDK must be " + sdk_pin_version(sdk_pin)):
                upgrade.main()
            self.assertEqual(1, run.call_count)


class PackedWorkerSmokeStagingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        path = Path(__file__).with_name("verify-packed-worker-single-file.py")
        spec = importlib.util.spec_from_file_location("verify_packed_worker_single_file", path)
        cls.smoke = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.smoke)

    def test_the_publish_tree_and_both_layouts_share_archive_and_probe_snapshots(self):
        smoke = self.smoke
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch).resolve()
            candidate = root / "adapter.nupkg"
            replacement = root / "replacement.nupkg"
            worker_member = WORKER_PREFIX + PURE_LIBRARY
            adapter_member = f"lib/net10.0/{smoke.ADAPTER}.dll"
            build_names = (f"{smoke.ADAPTER}.props", f"{smoke.ADAPTER}.targets", "RealmReadyWorkerPayload.targets")
            worker_publish = root / "worker-publish"
            worker_publish.mkdir()
            names = (PURE_LIBRARY, *WORKER_ENTRYPOINT_FILES)
            expected_payload = dict.fromkeys(names, b"original worker")
            write_worker_payload(worker_publish, expected_payload)
            for archive, marker in ((candidate, b"original"), (replacement, b"replacement")):
                with ZipFile(archive, "w") as package:
                    for name in names:
                        package.writestr(WORKER_PREFIX + name, marker + b" worker")
                    package.writestr(adapter_member, marker + b" adapter")
                    for name in build_names:
                        package.writestr(f"buildTransitive/{name}", marker + b" build file")
            core = root / f"{smoke.CORE}.dll"
            core.write_bytes(b"fixture core")
            fixture = root / "probe"
            fixture.mkdir()
            template = fixture / "Probe.csproj.template"
            program = fixture / "Program.cs"
            template.write_bytes(b"original project")
            program.write_bytes(b"original program")
            read = ZipFile.read
            build_reads = []
            staged_layouts = []
            sdk_pin_bytes = b"fixture SDK pin"

            def replace_after_worker_read(package, member):
                data = read(package, member)
                name = getattr(member, "filename", member)
                if name == worker_member:
                    replacement.replace(candidate)
                if name.startswith("buildTransitive/"):
                    build_reads.append(name)
                return data

            def stage_layout(_dotnet, _rid, payload, common_files, layout_root, *, sdk_pin, self_extract):
                self.assertEqual(sdk_pin_bytes, sdk_pin)
                consumer = layout_root / "consumer"
                manifest = smoke.stage_consumer(payload, common_files, consumer)
                staged_layouts.append((self_extract, consumer, manifest))
                if not self_extract:
                    for original in (core, template, program):
                        original.write_bytes(b"replacement input")

            with patch.object(smoke, "FIXTURE", fixture), patch.object(ZipFile, "read", new=replace_after_worker_read), \
                    patch.object(smoke, "prove_publish", side_effect=stage_layout):
                upgrade_build_files = smoke.prove_archive_layouts(
                    root / "dotnet", "osx-arm64", candidate, core, worker_publish, root, sdk_pin=sdk_pin_bytes
                )

            self.assertFalse(replacement.exists())
            self.assertCountEqual([f"buildTransitive/{name}" for name in build_names], build_reads)
            self.assertEqual(dict.fromkeys(build_names, b"original build file"), upgrade_build_files)
            self.assertEqual([False, True], [layout[0] for layout in staged_layouts])
            for self_extract, consumer, manifest in staged_layouts:
                with self.subTest(self_extract=self_extract):
                    self.assertEqual(b"original adapter", (consumer / "references" / f"{smoke.ADAPTER}.dll").read_bytes())
                    self.assertEqual(b"original worker", (consumer / "references" / PURE_LIBRARY).read_bytes())
                    self.assertEqual(b"fixture core", (consumer / "references" / core.name).read_bytes())
                    self.assertEqual(b"original project", (consumer / "Probe.csproj").read_bytes())
                    self.assertEqual(b"original program", (consumer / "Program.cs").read_bytes())
                    for name in build_names:
                        self.assertEqual(b"original build file", (consumer / "adapter" / "buildTransitive" / name).read_bytes())
                    verify_staged_worker_payload(consumer / "adapter" / WORKER_PREFIX, expected_payload)
                    self.assertEqual(prepared_file_manifest(worker_publish), manifest)

    def test_combined_proof_passes_the_initial_sdk_pin_to_the_upgrade(self):
        smoke = self.smoke
        dotnet = Path(sys.executable).resolve()
        with tempfile.TemporaryDirectory() as scratch:
            repo = Path(scratch)
            fixture = repo / "tests" / "keycloak-identity-feasibility" / "packed-worker-single-file"
            sdk_pin_path = repo / "global.json"
            sdk_pin_path.write_bytes(REPLAY_SDK_PIN)
            build_files = {f"{smoke.ADAPTER}.targets": b"packed targets"}

            def pack(_dotnet, _repo, root):
                sdk_pin_path.write_text('{"sdk":{"version":"99.0.100"}}')
                return root / "adapter.nupkg"

            with patch.object(sys, "argv", ["smoke", "--dotnet", str(dotnet)]), \
                    patch.object(smoke, "FIXTURE", fixture), \
                    patch.object(smoke.platform, "system", return_value="Darwin"), \
                    patch.object(smoke.platform, "machine", return_value="arm64"), \
                    patch.object(smoke, "verify_sdk_version") as verify_sdk, \
                    patch.object(smoke, "pack_adapter", side_effect=pack) as pack_adapter, \
                    patch.object(smoke, "resolve_adapter_outputs", return_value=(Path("Core.dll"), Path("worker"))) as resolve, \
                    patch.object(smoke, "prove_archive_layouts", return_value=build_files) as layouts, \
                    patch.object(smoke, "verify_upgrade") as upgrade:
                smoke.main()

            verify_sdk.assert_called_once_with(dotnet, repo, sdk_pin_version(REPLAY_SDK_PIN))
            self.assertEqual(1, pack_adapter.call_count)
            resolve.assert_called_once_with(dotnet, repo, pack_adapter.call_args.args[2])
            self.assertEqual(REPLAY_SDK_PIN, layouts.call_args.kwargs["sdk_pin"])
            upgrade.assert_called_once_with(dotnet, build_files, sdk_pin=REPLAY_SDK_PIN)

    def test_probe_environment_uses_pinned_runtime_and_private_paths_despite_host_overrides(self):
        smoke = self.smoke
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch).resolve()
            consumer = root / "consumer"
            consumer.mkdir()
            dotnet = root / "sdk" / "dotnet"
            overrides = dict.fromkeys((
                "DOTNET_ROOT_ARM64", "DOTNET_ROOT_X64", "DOTNET_ROOT(x86)", "DOTNET_ADDITIONAL_DEPS",
                "DOTNET_SHARED_STORE", "DOTNET_STARTUP_HOOKS", "DOTNET_RUNTIME_ID", "DOTNET_ROLL_FORWARD",
                "DOTNET_ROLL_FORWARD_TO_PRERELEASE", "DOTNET_BUNDLE_EXTRACT_BASE_DIR",
            ), str(root / "ambient"))
            with patch.dict(os.environ, {**overrides, "DOTNET_ROOT": str(root / "ambient"), "LANG": "C"}, clear=True):
                nuget = prepare_offline_nuget(dotnet, consumer, root / "packages")

            for extraction_root in (None, root / "extracted"):
                with self.subTest(extraction_root=extraction_root):
                    environment = smoke.probe_environment(nuget, extraction_root=extraction_root)
                    self.assertEqual(str(dotnet.parent), environment["DOTNET_ROOT"])
                    for key in ("NUGET_PACKAGES", "NUGET_HTTP_CACHE_PATH", "NUGET_SCRATCH", "LANG"):
                        self.assertEqual(nuget.environment[key], environment[key])
                    for key in overrides.keys() - {"DOTNET_BUNDLE_EXTRACT_BASE_DIR"}:
                        self.assertNotIn(key, environment)
                    if extraction_root is None:
                        self.assertNotIn("DOTNET_BUNDLE_EXTRACT_BASE_DIR", environment)
                    else:
                        self.assertEqual(str(extraction_root), environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"])

    def test_sdk_mismatch_in_either_private_consumer_stops_before_restore(self):
        smoke = self.smoke
        sdk_pin = (Path(__file__).resolve().parents[2] / "global.json").read_bytes()
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch).resolve()
            dotnet = root / "dotnet"

            def stage_fixture(_payload, _common_files, consumer):
                consumer.mkdir(parents=True)
                return {}

            for layout, self_extract in (("bundled", False), ("self-extract", True)):
                with self.subTest(layout=layout):
                    layout_root = root / layout

                    def select_newer_sdk(command, *, cwd, **_kwargs):
                        self.assertEqual([dotnet, "--version"], command)
                        self.assertEqual(layout_root / "consumer", cwd)
                        self.assertEqual(sdk_pin, (cwd / "global.json").read_bytes())
                        return CompletedProcess(command, 0, stdout="99.0.100\n")

                    with patch.object(smoke, "stage_consumer", side_effect=stage_fixture), \
                            patch.object(smoke.subprocess, "run", side_effect=select_newer_sdk) as run:
                        with self.assertRaisesRegex(ValueError, "replay SDK must be " + sdk_pin_version(sdk_pin)):
                            smoke.prove_publish(dotnet, "osx-arm64", {}, {}, layout_root,
                                                sdk_pin=sdk_pin, self_extract=self_extract)
                    self.assertEqual(1, run.call_count)

    def test_cache_change_during_publish_stops_both_layouts_before_launch(self):
        smoke = self.smoke
        alternate_version = "10.0.999"
        sdk_pin = json.dumps({"sdk": {"version": alternate_version, "rollForward": "disable"}}).encode()
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch).resolve()
            dotnet = root / "dotnet"

            def stage_fixture(_payload, _common_files, consumer):
                consumer.mkdir(parents=True)
                return {}

            def run(command, *, cwd, env=None, **_kwargs):
                self.assertEqual(dotnet, command[0])
                if command[1] == "--version":
                    self.assertEqual(sdk_pin, (cwd / "global.json").read_bytes())
                    return CompletedProcess(command, 0, stdout=f"{alternate_version}\n")
                if command[1] == "restore":
                    obj = cwd / "obj"
                    obj.mkdir()
                    (obj / "project.assets.json").write_text(json.dumps({
                        "libraries": {}, "packageFolders": {env["NUGET_PACKAGES"]: {}}, "project": {"restore": {}},
                    }))
                elif command[1] == "publish":
                    (Path(env["NUGET_PACKAGES"]) / "unexpected-package").mkdir()
                    publish = command[command.index("-o") + 1]
                    (publish / WORKER_OUTPUT_DIRECTORY).mkdir(parents=True)
                else:
                    self.fail(f"Unexpected command {command}")
                return CompletedProcess(command, 0)

            for layout, self_extract in (("bundled", False), ("self-extract", True)):
                with self.subTest(layout=layout):
                    with patch.object(smoke, "stage_consumer", side_effect=stage_fixture), \
                            patch.object(smoke.subprocess, "run", side_effect=run) as invocations:
                        with self.assertRaisesRegex(ValueError, "private NuGet cache is not empty"):
                            smoke.prove_publish(dotnet, "osx-arm64", {}, {}, root / layout,
                                                sdk_pin=sdk_pin, self_extract=self_extract)
                        self.assertEqual(["--version", "restore", "publish"],
                                         [call.args[0][1] for call in invocations.call_args_list])

    def test_unverified_assets_stop_single_file_build_or_publish_before_sdk_launch(self):
        smoke = self.smoke
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch).resolve()
            dotnet = root / "dotnet"
            consumer = root / "consumer"
            consumer.mkdir()
            nuget = prepare_offline_nuget(dotnet, consumer, root / "packages")
            assets = consumer / "obj/project.assets.json"
            assets.parent.mkdir()
            assets.write_text(json.dumps({
                "libraries": {}, "packageFolders": {str(nuget.packages): {}},
                "project": {"restore": {"sources": {str(root / "unexpected-feed"): {}}}},
            }))

            for stage in ("build", "publish"):
                with self.subTest(stage=stage), patch.object(smoke.subprocess, "run") as invocations:
                    with self.assertRaisesRegex(ValueError, "unexpected package sources"):
                        smoke.run_verified_sdk_step(dotnet, [stage, "--no-restore"], consumer, nuget)
                    invocations.assert_not_called()

    def test_assets_change_during_muxer_build_stops_before_muxer_install(self):
        smoke = self.smoke
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch).resolve()
            dotnet = root / "dotnet"
            consumer = root / "consumer"
            consumer.mkdir()
            nuget = prepare_offline_nuget(dotnet, consumer, root / "packages")
            obj = consumer / "obj"
            obj.mkdir()

            (obj / "project.assets.json").write_text(json.dumps({
                "libraries": {}, "packageFolders": {str(nuget.packages): {}}, "project": {"restore": {}},
            }))

            def run(command, *, cwd, **_kwargs):
                self.assertEqual([dotnet, "build"], command[:2])
                self.assertEqual(consumer, cwd)
                (obj / "project.assets.json").write_text(json.dumps({
                    "libraries": {}, "packageFolders": {str(nuget.packages): {}},
                    "project": {"restore": {"sources": {str(root / "unexpected-feed"): {}}}},
                }))
                return CompletedProcess(command, 0)

            with patch.object(smoke.subprocess, "run", side_effect=run) as invocations:
                with self.assertRaisesRegex(ValueError, "unexpected package sources"):
                    smoke.prove_muxer_rejects_worker(dotnet, nuget, consumer, root, "osx-arm64")
                self.assertEqual(1, invocations.call_count)
            self.assertFalse((root / "muxer-control" / "install").exists())


class CompositionPreparationReceiptTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        path = Path(__file__).with_name("prepare-supervised-composition.py")
        spec = importlib.util.spec_from_file_location("prepare_supervised_composition", path)
        cls.preparer = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.preparer)
        path = path.with_name("verify-supervised-web-reference.py")
        spec = importlib.util.spec_from_file_location("verify_supervised_web_reference", path)
        cls.web_verifier = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.web_verifier)

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve() / "composition"
        self.code = self.root / "code"
        self.code.mkdir(parents=True)
        self.nested_file = self.code / "runtimes" / "worker.json"
        self.nested_file.parent.mkdir()
        self.nested_file.write_bytes(b"nested composition file")

        for folder in ("supervised-web", "supervised-seed"):
            source = self.root / "source" / folder
            source.mkdir(parents=True)
            (source / "Program.cs").write_bytes((folder + " source").encode())

        browser = self.root / "browser"
        browser.mkdir()
        (browser / "supervised-browser.mjs").write_bytes(b"browser driver")
        self.browser_module = browser / "node_modules/playwright/index.cjs"
        self.browser_module.parent.mkdir(parents=True)
        self.browser_module.write_bytes(b"playwright fixture")

        self.evidence = self.root.parent / "evidence"
        self.evidence.mkdir()
        self.dotnet = self.root.parent / "sdk" / "dotnet"
        self.packages = {"fixture.nupkg": "package digest"}
        self.payload = {
            "Fixture.dll": {
                "package": "fixture.nupkg",
                "member": "lib/net10.0/Fixture.dll",
                "sha256": "assembly digest",
            },
        }
        self.closure = {"runtimes/worker.dll": b"worker payload"}
        self.outcomes = [{"command": ["dotnet", "restore"], "exitCode": 0}]

    def write_receipt(self):
        source_hashes = {
            folder: hashlib.sha256((self.root / "source" / folder / "Program.cs").read_bytes()).hexdigest()
            for folder in ("supervised-web", "supervised-seed")
        }
        self.preparer.write_success_receipt(
            self.evidence, self.root, self.dotnet, packages=self.packages, payload=self.payload,
            worker_manifest=worker_payload_manifest(self.closure), outcomes=self.outcomes, source_hashes=source_hashes,
        )
        return json.loads((self.evidence / "receipt.json").read_text())

    def test_success_receipt_records_code_and_browser_manifests_and_existing_proof_fields(self):
        receipt = self.write_receipt()
        expected_digest = hashlib.sha256(self.nested_file.read_bytes()).hexdigest()

        self.assertEqual({"runtimes/worker.json": expected_digest}, receipt["codeManifest"])
        self.assertEqual(1, receipt["schema"])
        self.assertTrue(receipt["passed"])
        self.assertEqual(str(self.root), receipt["root"])
        self.assertEqual(str(self.dotnet.parent), receipt["sdk"])
        self.assertEqual(self.packages, receipt["packages"])
        self.assertEqual(self.payload, receipt["extractedAssemblies"])
        self.assertEqual(
            {name: hashlib.sha256(data).hexdigest() for name, data in self.closure.items()},
            receipt["workerClosure"],
        )
        self.assertEqual(self.outcomes, receipt["commands"])
        self.assertTrue(receipt["emptyPackageCache"])
        self.assertTrue(receipt["noPackageFeeds"])
        self.assertEqual([], receipt["projectReferences"])
        self.assertEqual(
            {
                folder: hashlib.sha256((self.root / "source" / folder / "Program.cs").read_bytes()).hexdigest()
                for folder in ("supervised-web", "supervised-seed")
            },
            receipt["sourceHashes"],
        )
        self.assertEqual(
            hashlib.sha256((self.root / "browser" / "supervised-browser.mjs").read_bytes()).hexdigest(),
            receipt["browserScriptSha256"],
        )
        self.assertEqual({
            "supervised-browser.mjs": receipt["browserScriptSha256"],
            "node_modules/playwright/index.cjs": hashlib.sha256(self.browser_module.read_bytes()).hexdigest(),
        }, receipt["browserManifest"])

    def test_symlink_prevents_success_receipt_creation(self):
        (self.code / "linked-worker.json").symlink_to(self.nested_file)

        with self.assertRaisesRegex(ValueError, "symbolic link"):
            self.write_receipt()

        self.assertFalse((self.evidence / "receipt.json").exists())

    def test_web_verifier_stages_only_recorded_library_bytes(self):
        self.closure.update({"WorkerSupport.dll": b"support", WORKER_DLL: b"worker entry point"})
        package_bytes = b"extracted library"
        self.payload["Fixture.dll"]["sha256"] = hashlib.sha256(package_bytes).hexdigest()
        for name, data in {**self.closure, "Fixture.dll": package_bytes,
                           "SupervisedWeb.dll": b"web output", "SupervisedSeed.dll": b"seed output"}.items():
            path = self.code / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)
        receipt = self.write_receipt()

        staged = self.web_verifier.stage_composition_references(receipt, self.root / "references")

        self.assertEqual({"Fixture.dll": package_bytes, "WorkerSupport.dll": b"support"},
                         {path.name: path.read_bytes() for path in staged})
        (self.code / "Fixture.dll").write_bytes(b"changed")
        with self.assertRaisesRegex(ValueError, "prepared composition reference changed: Fixture.dll"):
            self.web_verifier.stage_composition_references(receipt, self.root / "retry-references")

    @staticmethod
    def write_package(path, entries):
        with ZipFile(path, "w") as archive:
            for member, contents in entries.items():
                archive.writestr(member, contents)

    def write_candidate_libraries(self, feed):
        for name in ("Core", "Auth", "Auth.AspNetCore", "Auth.AspNetCore.Oidc", "Auth.Keycloak"):
            name = "ForgeTrust.AppSurface." + name
            self.write_package(feed / (name + ".1.nupkg"), {"lib/net10.0/" + name + ".dll": b"original candidate"})
        return feed / "ForgeTrust.AppSurface.Auth.Keycloak.1.nupkg"

    def test_restored_package_archive_uses_first_installed_directory(self):
        first, second = self.root.parent / "first", self.root.parent / "second"
        first.mkdir()
        second.mkdir()
        library = "Fixture.Runtime/1.0.0"
        libraries = {library: {"path": "fixture.runtime/1.0.0"}}
        folders = self.preparer.restore_package_folders({"packageFolders": {str(first): {}, str(second): {}}})
        relative = Path("fixture.runtime/1.0.0")
        archive_name = "fixture.runtime.1.0.0.nupkg"
        later = second / relative / archive_name
        later.parent.mkdir(parents=True)
        later.write_bytes(b"later archive")
        self.assertEqual(later, self.preparer.restored_package_archive(library, libraries, folders))

        earlier = first / relative / archive_name
        earlier.parent.mkdir(parents=True)
        with self.assertRaisesRegex(ValueError, "archive is missing or invalid") as error:
            self.preparer.restored_package_archive(library, libraries, folders)
        self.assertIn(str(earlier), str(error.exception))
        earlier.write_bytes(b"first archive")
        self.assertEqual(earlier, self.preparer.restored_package_archive(library, libraries, folders))

    def test_restored_package_locations_must_be_valid(self):
        for folders in (None, {}, {"relative": {}}):
            with self.subTest(folders=folders), self.assertRaisesRegex(ValueError, "packageFolders|package folder"):
                self.preparer.restore_package_folders({"packageFolders": folders})
        missing = self.root / "missing"
        self.assertEqual([missing], self.preparer.restore_package_folders({"packageFolders": {str(missing): {}}}))
        library = "Fixture.Runtime/1.0.0"
        for relative in (None, "../1.0.0", "/fixture.runtime/1.0.0", "fixture.runtime/..", "fixture.runtime\\1.0.0"):
            with self.subTest(relative=relative), self.assertRaisesRegex(ValueError, "invalid package path"):
                self.preparer.restored_package_archive(library, {library: {"path": relative}}, [self.root])
        with self.assertRaisesRegex(ValueError, "package directory is missing"):
            self.preparer.restored_package_archive(library, {library: {"path": "fixture.runtime/1.0.0"}}, [missing])

    def test_composition_rejects_an_incomplete_or_mismatched_worker_pair_before_build(self):
        for case, pure_worker_bytes in (("missing", None), ("mismatched", b"different candidate")):
            with self.subTest(case=case):
                scratch = self.root.parent / case
                feed, prepared, evidence = (scratch / name for name in ("feed", "prepared", "evidence"))
                feed.mkdir(parents=True)
                prepared.mkdir()
                self.write_candidate_libraries(feed)
                entries = {WORKER_PREFIX + name: b"entry point" for name in WORKER_ENTRYPOINT_FILES}
                if pure_worker_bytes is not None:
                    entries[WORKER_PREFIX + PURE_LIBRARY] = pure_worker_bytes
                self.write_package(feed / "ForgeTrust.AppSurface.Auth.Aspire.Keycloak.1.nupkg", entries)
                argv = ["prepare", "--packages", str(feed), "--version", "1", "--evidence", str(evidence),
                        "--sdk", str(self.dotnet.parent), "--playwright-modules", str(scratch / "modules"),
                        "--chromium-engine", str(scratch / "engine")]
                with patch.object(sys, "argv", argv), \
                        patch.object(self.preparer.tempfile, "mkdtemp", return_value=str(prepared)), \
                        patch.object(self.preparer, "dotnet_host", return_value=self.dotnet), \
                        mock_qualified_replay_sdk(self), patch.object(self.preparer.os, "umask"), \
                        patch.object(self.preparer, "run_offline_build") as build:
                    with self.assertRaisesRegex(ValueError, "candidate pure and recursive worker closure differ"):
                        self.preparer.main()
                    build.assert_not_called()

                self.assertFalse((evidence / "receipt.json").exists())

    def test_composition_requires_net10_and_binds_archives_and_staged_sources(self):
        scratch = self.root.parent
        feed, prepared, modules, engine = (scratch / name for name in ("feed", "prepared & qualified", "modules", "engine"))
        for folder in (feed, prepared, modules / "playwright", modules / "playwright-core", engine):
            folder.mkdir(parents=True)

        pure = self.write_candidate_libraries(feed)
        replacement_pure = scratch / "replacement-pure.nupkg"
        self.write_package(replacement_pure, {"lib/net10.0/" + PURE_LIBRARY: b"replacement candidate"})
        adapter = feed / "ForgeTrust.AppSurface.Auth.Aspire.Keycloak.1.nupkg"
        replacement_adapter = scratch / "replacement-adapter.nupkg"
        worker = WORKER_PREFIX + "runtimes/Worker.dll"
        entrypoint = dict.fromkeys(WORKER_ENTRYPOINT_FILES, b"original entry point")
        self.write_package(adapter, {worker: b"original worker", WORKER_PREFIX + PURE_LIBRARY: b"original candidate",
                                     WORKER_PREFIX + "WorkerSupport.dll": b"worker support",
                                     **{WORKER_PREFIX + name: data for name, data in entrypoint.items()}})
        self.write_package(replacement_adapter, {worker: b"replacement worker"})

        cache = scratch / "cache"
        first_cache = scratch / "first-cache"
        first_cache.mkdir()
        environment_cache = scratch / "unrelated-environment-cache"
        environment_cache.mkdir()
        dependency = cache / "fixture.runtime/1.0.0/fixture.runtime.1.0.0.nupkg"
        dependency.parent.mkdir(parents=True)
        replacement_dependency = scratch / "replacement-dependency.nupkg"
        members = {"lib/net10.0/First.dll": b"first dependency", "lib/net10.0/Second.dll": b"second dependency"}
        self.write_package(dependency, members)
        self.write_package(replacement_dependency, dict.fromkeys(members, b"replacement dependency"))
        original_hashes = {path.name: hashlib.sha256(path.read_bytes()).hexdigest() for path in (pure, adapter, dependency)}
        replacements = {
            prepared / "code" / PURE_LIBRARY: (replacement_pure, pure),
            prepared / "code/runtimes/Worker.dll": (replacement_adapter, adapter),
            prepared / "code/First.dll": (replacement_dependency, dependency),
        }

        original_write = Path.write_bytes

        def replace_after_staging(path, data):
            length = original_write(path, data)
            replacement = replacements.pop(path, None)
            if replacement is not None:
                source, destination = replacement
                source.replace(destination)
            return length

        assets_path = Path(__file__).resolve().parents[2] / "Auth/ForgeTrust.AppSurface.Auth.AspNetCore.Oidc/obj/project.assets.json"
        library = "Fixture.Runtime/1.0.0"
        rid_library = "Fixture.Runtime.Rid/1.0.0"
        rid_target = {
            rid_library: {
                "type": "package",
                "runtime": {"lib/net10.0/RidOnly.dll": {}},
            },
        }
        original_read = Path.read_text

        def read_assets(path, *args, **kwargs):
            if path == assets_path:
                return json.dumps(assets)
            return original_read(path, *args, **kwargs)

        assets = {
            "targets": {"net10.0/osx-arm64": rid_target},
            "packageFolders": {str(first_cache): {}, str(cache): {}},
            "libraries": {
                rid_library: {"path": "fixture.runtime.rid/1.0.0"},
                library: {"path": "fixture.runtime/1.0.0"},
            },
        }
        missing_prepared = scratch / "missing-target-prepared"
        missing_prepared.mkdir()
        missing_evidence = scratch / "missing-target-evidence"
        missing_argv = ["prepare", "--packages", str(feed), "--version", "1", "--evidence", str(missing_evidence),
                        "--sdk", str(self.dotnet.parent), "--playwright-modules", str(modules),
                        "--chromium-engine", str(engine)]
        with patch.object(sys, "argv", missing_argv), patch.dict(os.environ, {"NUGET_PACKAGES": str(environment_cache)}), \
                patch.object(Path, "read_text", read_assets), \
                patch.object(self.preparer.tempfile, "mkdtemp", return_value=str(missing_prepared)), \
                patch.object(self.preparer, "dotnet_host", return_value=self.dotnet), \
                mock_qualified_replay_sdk(self), patch.object(self.preparer.os, "umask"), \
                patch.object(self.preparer, "run_offline_build") as build:
            with self.assertRaisesRegex(ValueError, "missing the required 'net10.0' target"):
                self.preparer.main()
            build.assert_not_called()
        self.assertFalse((missing_evidence / "receipt.json").exists())

        assets["targets"]["net10.0"] = {
            library: {"type": "package", "runtime": dict.fromkeys(members, {})},
        }
        staged_source_hashes = {}
        shared_sources = {
            "SeedReceipt.cs": b"shared receipt source snapshot",
            "SupervisedFixtureTransport.cs": b"shared transport source snapshot",
        }
        shared_reads = dict.fromkeys(shared_sources, 0)
        fixtures = Path(self.preparer.__file__).parent
        original_read_bytes = Path.read_bytes

        def read_source(path):
            if path.parent == fixtures and path.name in shared_sources:
                shared_reads[path.name] += 1
                if shared_reads[path.name] == 1:
                    return shared_sources[path.name]
                return b"shared source changed after the first read"
            return original_read_bytes(path)

        def publish_fixture(dotnet, project, *, publish_to, **kwargs):
            source = project.parent / "Program.cs"
            project_xml = ElementTree.parse(project).getroot()
            role = project.parent.name
            is_web = role == "supervised-web"
            self.assertEqual("Fixture.csproj", project.name)
            self.assertEqual("net10.0", project_xml.findtext("./PropertyGroup/TargetFramework"))
            self.assertEqual(
                "SupervisedWeb" if is_web else "SupervisedSeed",
                project_xml.findtext("./PropertyGroup/AssemblyName"),
            )
            self.assertEqual("Microsoft.NET.Sdk.Web" if is_web else "Microsoft.NET.Sdk", project_xml.attrib["Sdk"])
            self.assertEqual([], project_xml.findall(".//ProjectReference"))
            self.assertEqual([], project_xml.findall(".//PackageReference"))
            references = {
                node.attrib["Include"]: node
                for node in project_xml.findall("./ItemGroup/Reference")
            }
            code_directory = project.parent.parent.parent / "code"
            expected_references = {
                "ForgeTrust.AppSurface.Core", "ForgeTrust.AppSurface.Auth", "ForgeTrust.AppSurface.Auth.AspNetCore",
                "ForgeTrust.AppSurface.Auth.AspNetCore.Oidc", Path(PURE_LIBRARY).stem,
                "First", "Second", "WorkerSupport",
            }
            if is_web:
                self.assertEqual(expected_references, set(references))
                for include, reference_node in references.items():
                    self.assertEqual(str(code_directory / (include + ".dll")), reference_node.findtext("HintPath"))
                    self.assertIsNone(reference_node.findtext("Private"))
                reference = references[Path(PURE_LIBRARY).stem]
                self.assertEqual(str(prepared / "code" / PURE_LIBRARY), reference.findtext("HintPath"))
            else:
                self.assertEqual({}, references)
                self.assertTrue((code_directory / "SupervisedWeb.dll").is_file())
            staged_source_hashes[project.parent.name] = hashlib.sha256(source.read_bytes()).hexdigest()
            for name, contents in shared_sources.items():
                self.assertEqual(contents, source.with_name(name).read_bytes())
            source.write_bytes(b"mutated after source snapshot")
            publish_to.mkdir()
            (publish_to / PURE_LIBRARY).write_bytes(b"original candidate")
            (publish_to / ("SupervisedWeb.dll" if is_web else "SupervisedSeed.dll")).write_bytes(b"fixture output")
            return SimpleNamespace(failed_stage=None, commands=())

        evidence = scratch / "preparation-evidence"
        argv = ["prepare", "--packages", str(feed), "--version", "1", "--evidence", str(evidence),
                "--sdk", str(self.dotnet.parent), "--playwright-modules", str(modules), "--chromium-engine", str(engine)]
        with patch.object(sys, "argv", argv), patch.dict(os.environ, {"NUGET_PACKAGES": str(environment_cache)}), \
                patch.object(Path, "read_text", read_assets), patch.object(Path, "write_bytes", replace_after_staging), \
                patch.object(Path, "read_bytes", read_source), \
                patch.object(self.preparer.tempfile, "mkdtemp", return_value=str(prepared)), \
                patch.object(self.preparer, "dotnet_host", return_value=self.dotnet), \
                mock_qualified_replay_sdk(self), patch.object(self.preparer.os, "umask"), \
                patch.object(self.preparer, "run_offline_build", side_effect=publish_fixture):
            self.preparer.main()

        receipt = json.loads((evidence / "receipt.json").read_text())
        self.assertTrue(receipt["passed"])
        self.assertEqual({}, replacements)
        self.assertEqual(dict.fromkeys(shared_sources, 1), shared_reads)
        self.assertEqual({"supervised-web", "supervised-seed"}, set(staged_source_hashes))
        shared_hashes = {name: hashlib.sha256(contents).hexdigest() for name, contents in shared_sources.items()}
        self.assertEqual({**staged_source_hashes, **shared_hashes}, receipt["sourceHashes"])
        for path in (pure, adapter, dependency):
            self.assertNotEqual(original_hashes[path.name], hashlib.sha256(path.read_bytes()).hexdigest())
            self.assertEqual(original_hashes[path.name], receipt["packages"][path.name])
        for member, contents in members.items():
            name = Path(member).name
            self.assertEqual(contents, (prepared / "code" / name).read_bytes())
            self.assertEqual(hashlib.sha256(contents).hexdigest(), receipt["extractedAssemblies"][name]["sha256"])
        self.assertEqual(b"original worker", (prepared / "code/runtimes/Worker.dll").read_bytes())
        self.assertEqual(hashlib.sha256(b"original worker").hexdigest(), receipt["workerClosure"]["runtimes/Worker.dll"])
        for name, contents in entrypoint.items():
            self.assertEqual(contents, (prepared / "code" / name).read_bytes())
            self.assertEqual(hashlib.sha256(contents).hexdigest(), receipt["workerClosure"][name])
        pure_sha256 = hashlib.sha256(b"original candidate").hexdigest()
        self.assertEqual(pure_sha256, receipt["codeManifest"][PURE_LIBRARY])
        self.assertEqual(pure_sha256, receipt["workerClosure"][PURE_LIBRARY])
        self.assertEqual({"package": pure.name, "member": "lib/net10.0/" + PURE_LIBRARY, "sha256": pure_sha256},
                         receipt["extractedAssemblies"][PURE_LIBRARY])


class WorkerAnchorReceiptTests(unittest.TestCase):
    reader_payload = {
        "ForgeTrust.AppSurface.Auth.Keycloak.Tests.dll": b"fixture probe",
        "ForgeTrust.AppSurface.Auth.Keycloak.Tests.deps.json": b"{}",
        "ForgeTrust.AppSurface.Auth.Keycloak.Tests.runtimeconfig.json": b"{}",
    }

    @classmethod
    def setUpClass(cls):
        cls.script = Path(__file__).with_name("prepare-worker-anchor.py")
        spec = importlib.util.spec_from_file_location("prepare_worker_anchor", cls.script)
        cls.anchor = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.anchor)

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.staged = self.root / "staged"
        self.staged.mkdir()
        self.evidence = self.root / "evidence"
        self.pure = self.root / "pure.nupkg"
        self.adapter = self.root / "adapter.nupkg"
        self.payload = {PURE_LIBRARY: b"fixture assembly", "runtimes/worker.dll": b"nested worker",
                        **dict.fromkeys(WORKER_ENTRYPOINT_FILES, b"fixture entry point")}
        with ZipFile(self.pure, "w") as package:
            package.writestr("lib/net10.0/" + PURE_LIBRARY, self.payload[PURE_LIBRARY])
        with ZipFile(self.adapter, "w") as package:
            for name, data in self.payload.items():
                package.writestr(WORKER_PREFIX + name, data)

    def run_preparer(self, run_sdk):
        argv = [str(self.script), "--package", str(self.pure), "--adapter-package", str(self.adapter),
                "--evidence", str(self.evidence), "--sdk", str(self.root / "sdk")]
        with patch.object(sys, "argv", argv), patch.object(self.anchor.tempfile, "mkdtemp", return_value=str(self.staged)), \
                patch.object(self.anchor, "dotnet_host", return_value=self.root / "sdk/dotnet"), \
                mock_qualified_replay_sdk(self), patch.object(self.anchor.os, "umask"), \
                patch("replay_environment.subprocess.run", side_effect=run_sdk) as sdk:
            return self.anchor.main(), sdk

    @staticmethod
    def write_restore_assets(cwd, package_folders):
        assets = cwd / "obj/project.assets.json"
        assets.parent.mkdir()
        assets.write_text(json.dumps({
            "libraries": {}, "project": {"restore": {}},
            "packageFolders": dict.fromkeys(package_folders, {}),
        }))

    def test_restore_rejection_keeps_the_sdk_exit_and_skips_copying_outputs(self):
        def restore(command, *, cwd, env, **kwargs):
            self.assertEqual("restore", command[1])
            self.write_restore_assets(cwd, (env["NUGET_PACKAGES"], str(self.root / "extra-cache")))
            (self.staged / "fixture-publish/stale-output.dll").write_bytes(b"stale output")
            return CompletedProcess(command, 0)

        status, sdk = self.run_preparer(restore)

        self.assertEqual(1, status)
        sdk.assert_called_once()
        receipt = json.loads((self.evidence / "receipt.json").read_text())
        self.assertFalse(receipt["passed"])
        self.assertEqual("verify-restore", receipt["verificationFailure"])
        self.assertEqual(1, len(receipt["commands"]))
        self.assertEqual(sdk.call_args.args[0], receipt["commands"][0]["command"])
        self.assertEqual(0, receipt["commands"][0]["exitCode"])
        self.assertEqual(set(self.payload), set(receipt["runtimePayload"]))
        self.assertFalse((self.staged / "code/stale-output.dll").exists())
        self.assertIn("unexpected package folders", (self.evidence / "0.log").read_text())
        self.assertFalse((self.evidence / "1.log").exists())

    def publish_fixture(self, command, *, cwd, env, **kwargs):
        if command[1] == "restore":
            self.write_restore_assets(cwd, (env["NUGET_PACKAGES"],))
        else:
            self.assertEqual("publish", command[1])
            for name, data in self.reader_payload.items():
                (self.staged / "fixture-publish" / name).write_bytes(data)
            nested_worker = self.staged / "fixture-publish/runtimes/worker.dll"
            nested_worker.parent.mkdir()
            nested_worker.write_bytes(self.payload["runtimes/worker.dll"])
        return CompletedProcess(command, 0)

    def test_anchor_receipt_binds_staged_packages_and_probe_after_source_paths_change(self):
        package_sha256 = hashlib.sha256(self.pure.read_bytes()).hexdigest()
        adapter_sha256 = hashlib.sha256(self.adapter.read_bytes()).hexdigest()
        script = self.root / "repo/tests/keycloak-identity-feasibility" / self.script.name
        probe = script.parent / "memory-library-probe" / "Program.cs"
        probe.parent.mkdir(parents=True)
        (script.parents[2] / "global.json").write_bytes(REPLAY_SDK_PIN)
        probe.write_bytes(b"original probe source")

        def replace_during_restore(command, **kwargs):
            if command[1] == "restore":
                for archive in (self.pure, self.adapter):
                    with ZipFile(archive, "w") as package:
                        package.writestr("lib/net10.0/Replacement.dll", b"replacement package")
                probe.write_bytes(b"replacement probe source")
            return self.publish_fixture(command, **kwargs)

        with patch.object(self.anchor, "__file__", str(script)):
            status, sdk = self.run_preparer(replace_during_restore)

        self.assertEqual(0, status)
        self.assertEqual(["restore", "publish"], [call.args[0][1] for call in sdk.call_args_list])
        receipt = json.loads((self.evidence / "receipt.json").read_text())
        self.assertTrue(receipt["passed"])
        self.assertNotEqual(package_sha256, hashlib.sha256(self.pure.read_bytes()).hexdigest())
        self.assertNotEqual(adapter_sha256, hashlib.sha256(self.adapter.read_bytes()).hexdigest())
        self.assertEqual(package_sha256, receipt["packageSha256"])
        self.assertEqual(adapter_sha256, receipt["adapterPackageSha256"])
        staged_probe = (self.staged / "source" / "Program.cs").read_bytes()
        self.assertEqual(b"original probe source", staged_probe)
        self.assertNotEqual(staged_probe, probe.read_bytes())
        self.assertEqual(hashlib.sha256(staged_probe).hexdigest(), receipt["probeSourceSha256"])
        self.assertEqual(self.payload[PURE_LIBRARY], (self.staged / "extracted" / PURE_LIBRARY).read_bytes())
        expected = {**self.payload, **self.reader_payload}
        self.assertEqual({name: hashlib.sha256(data).hexdigest() for name, data in expected.items()},
                         receipt["runtimePayload"])

    def test_anchor_rejects_a_runtime_manifest_missing_an_archived_worker_file(self):
        def publish_after_worker_removal(command, **kwargs):
            outcome = self.publish_fixture(command, **kwargs)
            if command[1] == "publish":
                (self.staged / "code" / WORKER_RUNTIME_CONFIG).unlink()
            return outcome

        status, _ = self.run_preparer(publish_after_worker_removal)

        self.assertEqual(1, status)
        receipt = json.loads((self.evidence / "receipt.json").read_text())
        self.assertFalse(receipt["passed"])
        self.assertIn(WORKER_RUNTIME_CONFIG, receipt["workerClosure"])
        self.assertNotIn(WORKER_RUNTIME_CONFIG, receipt["runtimePayload"])

    def test_incomplete_reader_publish_keeps_sdk_exits_and_skips_overlay(self):
        missing_file = "ForgeTrust.AppSurface.Auth.Keycloak.Tests.runtimeconfig.json"

        def publish_without_reader_runtimeconfig(command, **kwargs):
            outcome = self.publish_fixture(command, **kwargs)
            if command[1] == "publish":
                (self.staged / "fixture-publish" / missing_file).unlink()
            return outcome

        status, sdk = self.run_preparer(publish_without_reader_runtimeconfig)

        self.assertEqual(1, status)
        self.assertEqual(["restore", "publish"], [call.args[0][1] for call in sdk.call_args_list])
        receipt = json.loads((self.evidence / "receipt.json").read_text())
        self.assertFalse(receipt["passed"])
        self.assertEqual([0, 0], [command["exitCode"] for command in receipt["commands"]])
        self.assertEqual("verify-reader-publish", receipt["verificationFailure"])
        self.assertEqual(set(self.payload), set(receipt["runtimePayload"]))
        self.assertIn("memory reader is missing entry-point files: " + missing_file,
                      (self.evidence / "1.log").read_text())

    def test_anchor_rejects_conflicting_nested_publish_output(self):
        def publish_conflicting_worker(command, **kwargs):
            outcome = self.publish_fixture(command, **kwargs)
            if command[1] == "publish":
                (self.staged / "fixture-publish/runtimes/worker.dll").write_bytes(b"different worker")
            return outcome

        with self.assertRaisesRegex(ValueError, "fixture output would replace candidate bytes"):
            self.run_preparer(publish_conflicting_worker)

        self.assertEqual(self.payload["runtimes/worker.dll"], (self.staged / "code/runtimes/worker.dll").read_bytes())
        self.assertFalse((self.evidence / "receipt.json").exists())

    def test_anchor_rejects_a_missing_runtimeconfig_before_sdk_or_receipt(self):
        with ZipFile(self.adapter, "w") as package:
            for name, data in self.payload.items():
                if name != WORKER_RUNTIME_CONFIG:
                    package.writestr(WORKER_PREFIX + name, data)

        with self.assertRaisesRegex(ValueError, "packed worker is missing entry-point files"):
            self.run_preparer(lambda *_args, **_kwargs: self.fail("Incomplete worker reached the SDK"))

        self.assertFalse((self.evidence / "receipt.json").exists())

    def test_anchor_receipt_is_not_published_with_a_symbolic_link_in_the_payload(self):
        def publish_with_link(command, **kwargs):
            outcome = self.publish_fixture(command, **kwargs)
            if command[1] == "publish":
                (self.staged / "code/alias.dll").symlink_to(self.staged / "code" / PURE_LIBRARY)
            return outcome

        with self.assertRaisesRegex(ValueError, "symbolic link"):
            self.run_preparer(publish_with_link)

        self.assertFalse((self.evidence / "receipt.json").exists())
