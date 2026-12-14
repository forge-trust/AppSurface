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
import warnings
from xml.etree import ElementTree
from zipfile import ZipFile

from replay_environment import (NORMAL_REPLAY_APPHOST_ASSEMBLY, NORMAL_REPLAY_APPHOST_DLL, SDK_VERSION,
                                docker_endpoint, dotnet_host, parse_single_inspect, prepare_offline_nuget,
                                prepared_file_manifest, read_json_receipt, render_msbuild_references,
                                require_fixture_rejection, run_offline_build,
                                sdk_pin_version, stage_and_verify_sdk_pin, supervised_lease_directory,
                                verify_prepared_closure)
from worker_payload import (PURE_LIBRARY, WORKER_DLL, WORKER_ENTRYPOINT_FILES, WORKER_OUTPUT_DIRECTORY,
                            WORKER_PREFIX, WORKER_RUNTIME_CONFIG, read_worker_payload_entries,
                            verify_staged_worker_payload, worker_payload_manifest, worker_payload_target, write_worker_payload)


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
                patch.object(upgrade.subprocess, "run", side_effect=select_newer_sdk) as run:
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
            build_names = (f"{smoke.ADAPTER}.props", f"{smoke.ADAPTER}.targets")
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
            staged_layouts = []
            sdk_pin_bytes = b"fixture SDK pin"

            def replace_after_worker_read(package, member):
                data = read(package, member)
                if getattr(member, "filename", member) == worker_member:
                    replacement.replace(candidate)
                return data

            def stage_layout(_dotnet, _rid, package, payload, common_files, layout_root, *, sdk_pin, self_extract):
                self.assertEqual(sdk_pin_bytes, sdk_pin)
                consumer = layout_root / "consumer"
                manifest = smoke.stage_consumer(package, payload, common_files, consumer)
                staged_layouts.append((self_extract, consumer, manifest))
                if not self_extract:
                    for original in (core, template, program):
                        original.write_bytes(b"replacement input")

            with patch.object(smoke, "FIXTURE", fixture), patch.object(ZipFile, "read", new=replace_after_worker_read), \
                    patch.object(smoke, "prove_publish", side_effect=stage_layout):
                smoke.prove_archive_layouts(
                    root / "dotnet", "osx-arm64", candidate, core, worker_publish, root, sdk_pin=sdk_pin_bytes
                )

            self.assertFalse(replacement.exists())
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

            def stage_fixture(_package, _payload, _common_files, consumer):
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
                            smoke.prove_publish(dotnet, "osx-arm64", None, {}, {}, layout_root,
                                                sdk_pin=sdk_pin, self_extract=self_extract)
                    self.assertEqual(1, run.call_count)

    def test_cache_change_during_publish_stops_both_layouts_before_launch(self):
        smoke = self.smoke
        alternate_version = "10.0.999"
        sdk_pin = json.dumps({"sdk": {"version": alternate_version, "rollForward": "disable"}}).encode()
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch).resolve()
            dotnet = root / "dotnet"

            def stage_fixture(_package, _payload, _common_files, consumer):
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
                            smoke.prove_publish(dotnet, "osx-arm64", None, {}, {}, root / layout,
                                                sdk_pin=sdk_pin, self_extract=self_extract)
                        self.assertEqual(["--version", "restore", "publish"],
                                         [call.args[0][1] for call in invocations.call_args_list])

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
        with patch.object(sys, "argv", missing_argv), patch.dict(os.environ, {"NUGET_PACKAGES": str(cache)}), \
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
        with patch.object(sys, "argv", argv), patch.dict(os.environ, {"NUGET_PACKAGES": str(cache)}), \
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


class ReplayCaseExpectationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        path = Path(__file__).with_name("run-normal-supervised.py")
        spec = importlib.util.spec_from_file_location("run_normal_supervised", path)
        cls.driver = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(cls.driver)

    def test_every_selected_case_has_one_expectation(self):
        driver = self.driver
        selected = set(driver.DEFAULT_CASES) | set(driver.POST_SEED_CASES)
        for name, profile in driver.ACCEPTANCE_PROFILES.items():
            with self.subTest(profile=name):
                self.assertEqual(len(profile.scenarios), len(set(profile.scenarios)))
            selected.update(profile.scenarios)
        self.assertEqual(selected, set(driver.CASE_EXPECTATIONS))
        self.assertIn("success", driver.DEFAULT_CASES)
        self.assertEqual(driver.MANAGED_READBACK_CASES, selected.difference(driver.DEFAULT_CASES))

    def test_acceptance_profiles_preserve_fixture_modes_and_case_order(self):
        legacy_scenarios = ("legacy-missing", "legacy-repeat", "legacy-moved", "legacy-explicit")
        self.assertEqual({
            "neutral": (("neutral-fresh", "neutral-repeat"), "neutral", None, False),
            "skoolit": (
                ("skoolit-fresh", "skoolit-repeat", "skoolit-google", "skoolit-google-removed",
                 "skoolit-seed-failure", "skoolit-google-id-only", "skoolit-google-secret-only",
                 "skoolit-unapproved-issuer"),
                "skoolit", None, False,
            ),
            "cold": (("neutral-fresh",), "neutral", None, True),
            "legacy": (legacy_scenarios, "neutral", "generated", False),
            "legacy-uid1000": (legacy_scenarios, "neutral", "uid1000", False),
            "tunnel": (("skoolit-tunnel", "skoolit-unapproved-issuer"), "skoolit", None, False),
        }, {
            name: (profile.scenarios, profile.fixture, profile.legacy_volume, profile.measure_cold_login)
            for name, profile in self.driver.ACCEPTANCE_PROFILES.items()
        })

    def test_startup_evidence_and_host_exit_are_independent(self):
        driver = self.driver
        expected = {
            "neutral-fresh": (driver.StartupOutcome.WEB_READY, 0, None, False),
            "uncertain-stop": (driver.StartupOutcome.WEB_READY, 1, None, True),
            "public-secret": (driver.StartupOutcome.PUBLIC_INPUT_REJECTED, 1, "ASKEYC028", False),
            "skoolit-seed-failure": (driver.StartupOutcome.SEED_FAILED, 1, None, False),
            "skoolit-google-id-only": (driver.StartupOutcome.PREFLIGHT_REJECTED, 44, "ASKEYC027", False),
            "skoolit-google-secret-only": (driver.StartupOutcome.PREFLIGHT_REJECTED, 44, "ASKEYC027", False),
            "skoolit-unapproved-issuer": (driver.StartupOutcome.PREFLIGHT_REJECTED, 44, "ASKEYC001", False),
            "legacy-missing": (driver.StartupOutcome.MISSING_VOLUME, 1, "ASKEYC028", False),
            "legacy-moved": (driver.StartupOutcome.MISSING_VOLUME, 1, "ASKEYC028", False),
            "drift-client": (driver.StartupOutcome.DRIFT_REJECTED, 1, "ASKEYC031", False),
            "drift-mapper": (driver.StartupOutcome.DRIFT_REJECTED, 1, "ASKEYC031", False),
            "drift-broker": (driver.StartupOutcome.DRIFT_REJECTED, 1, "ASKEYC031", False),
        }
        for name, (startup, exit_code, diagnostic, retains_owner) in expected.items():
            with self.subTest(name=name):
                self.assertEqual(
                    driver.CaseExpectation(startup, exit_code, diagnostic, retains_owner),
                    driver.CASE_EXPECTATIONS[name],
                )

    def test_public_input_rejection_requires_host_code_and_same_run_observation(self):
        driver = self.driver
        diagnostic = driver.CASE_EXPECTATIONS["public-secret"].diagnostic
        verify = driver.public_input_rejected_before_publication
        host_result = {"Code": "ASKEYC028"}
        with tempfile.TemporaryDirectory() as temporary:
            case = Path(temporary)
            run_directory = case / "owned-run"
            public_config = run_directory / "public" / "config.json"
            observation = case / "lifecycle-public-input-rejected.json"
            self.assertFalse(verify(case, host_result, diagnostic))
            (case / "registration.json").write_text(json.dumps({"RunDirectory": str(run_directory)}))
            self.assertFalse(verify(case, host_result, diagnostic))
            public_config.parent.mkdir(parents=True)
            self.assertFalse(verify(case, host_result, diagnostic))
            observation.write_text(str(case / "another-run"))
            self.assertFalse(verify(case, host_result, diagnostic))
            observation.write_text(str(run_directory))
            self.assertFalse(verify(case, None, diagnostic))
            self.assertFalse(verify(case, {"Code": "ASKEYC027"}, diagnostic))
            self.assertTrue(verify(case, host_result, diagnostic))
            public_config.write_text("{}")
            self.assertFalse(verify(case, host_result, diagnostic))


class WorkerPayloadTargetTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.payload = self.root / "payload"
        self.payload.mkdir()

    def test_accepts_a_nested_payload_file(self):
        target = worker_payload_target(self.payload, "runtimes/worker.dll")
        self.assertEqual(self.payload / "runtimes" / "worker.dll", target)

    def test_writes_nested_payload_files(self):
        write_worker_payload(self.payload, {"runtimes/linux-x64/worker.dll": b"worker"})

        self.assertEqual(b"worker", (self.payload / "runtimes/linux-x64/worker.dll").read_bytes())

    def test_composition_payload_rejects_conflicting_existing_bytes(self):
        candidate = self.payload / PURE_LIBRARY
        candidate.write_bytes(b"composition candidate")

        with self.assertRaisesRegex(ValueError, "worker/pure candidate mismatch"):
            write_worker_payload(
                self.payload,
                {PURE_LIBRARY: b"different worker payload"},
                reject_existing_mismatch=True,
            )

        self.assertEqual(b"composition candidate", candidate.read_bytes())

    def test_rejects_invalid_payload_paths(self):
        for name in ("", str(self.root / "worker.dll"), "../worker.dll"):
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, "unsafe package entry"):
                worker_payload_target(self.payload, name)

    def test_rejects_a_destination_outside_the_payload(self):
        link = self.payload / "linked"
        link.symlink_to(self.root, target_is_directory=True)
        with self.assertRaisesRegex(ValueError, "unsafe package entry"):
            worker_payload_target(self.payload, "linked/worker.dll")

    def test_reads_only_nested_worker_files(self):
        archive = self.root / "adapter.nupkg"
        with ZipFile(archive, "w") as package:
            package.writestr("lib/net10.0/unrelated.dll", b"unrelated")
            package.writestr(WORKER_PREFIX + "runtimes/", b"")
            package.writestr(WORKER_PREFIX + "runtimes/worker.dll", b"worker")
        with ZipFile(archive) as package:
            self.assertEqual({"runtimes/worker.dll": b"worker"}, read_worker_payload_entries(package))

    def test_staged_worker_payload_must_match_archive_names_and_bytes(self):
        payload = {"Data.bin": b"same", "data.bin": b"same"}
        staged = self.root / "staged"
        staged.mkdir()
        (staged / "Data.bin").write_bytes(b"same")
        with self.assertRaisesRegex(ValueError, "differs from archive"):
            verify_staged_worker_payload(staged, payload)
        (staged / "data.bin").write_bytes(b"same")
        if (staged / "Data.bin").samefile(staged / "data.bin"):
            with self.assertRaisesRegex(ValueError, "differs from archive"):
                verify_staged_worker_payload(staged, payload)
        else:
            verify_staged_worker_payload(staged, payload)

    def test_staged_worker_payload_requires_a_regular_file_tree(self):
        with self.assertRaisesRegex(ValueError, "must be a directory"):
            verify_staged_worker_payload(self.root / "missing", {})

        staged = self.root / "staged"
        staged.mkdir()
        (staged / "worker.dll").write_bytes(b"wrong")
        with self.assertRaisesRegex(ValueError, "differs from archive"):
            verify_staged_worker_payload(staged, {"worker.dll": b"right"})

    def test_duplicate_archive_entries_fail(self):
        archive = self.root / "adapter.nupkg"
        member = WORKER_PREFIX + "worker.dll"
        with ZipFile(archive, "w") as package, warnings.catch_warnings():
            warnings.simplefilter("ignore", UserWarning)
            package.writestr(member, b"first")
            package.writestr(member, b"second")
        with ZipFile(archive) as package, self.assertRaisesRegex(ValueError, "duplicate worker payload entry"):
            read_worker_payload_entries(package)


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
