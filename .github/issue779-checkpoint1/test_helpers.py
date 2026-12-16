"""Helper build selection and custody fixtures; commands are mocked, never .NET."""

import hashlib
import importlib.util
import os
from pathlib import Path
import tempfile
import time
import unittest
from unittest.mock import patch

import binding


PEER_PROJECT = ".github/issue779-checkpoint1/procedures/helpers/peer/NativePeerBroker.csproj"
PEER_ENTRY = "NativePeerBroker.dll"


spec = importlib.util.spec_from_file_location("c1_publish_helpers", Path(__file__).with_name("publish-helpers.py"))
helpers = importlib.util.module_from_spec(spec)
spec.loader.exec_module(helpers)

slot_helpers_spec = importlib.util.spec_from_file_location(
    "c1_slot_helpers", Path(__file__).parent / "procedures/slot/helpers.py")
slot_helpers = importlib.util.module_from_spec(slot_helpers_spec)
slot_helpers_spec.loader.exec_module(slot_helpers)


class CurrentModuleLoading(unittest.TestCase):
    def test_executes_the_verified_buffer_with_its_source_origin(self):
        with tempfile.TemporaryDirectory(prefix="c1-current-module-") as temporary:
            source_root = Path(temporary).resolve()
            path = source_root / "procedures" / "staging.py"
            raw = b'VALUE = "verified fixture"\n'
            relative = path.relative_to(source_root).as_posix()
            capture = {"files": {relative: {"sha256": hashlib.sha256(raw).hexdigest()}}}
            deadline = time.monotonic() + 30

            with patch.object(binding, "read", return_value=raw) as read:
                module = slot_helpers.load_current(
                    path, capture, source_root, binding, deadline=deadline)

            read.assert_called_once_with(path, deadline=deadline)
            self.assertEqual(module.VALUE, "verified fixture")
            self.assertEqual(module.__file__, str(path))
            self.assertEqual(module.__spec__.origin, str(path))


class HelperPublicationControls(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="c1-helper-publish-")
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name).resolve()
        self.source = self.root / "source"
        self.source.mkdir(mode=0o700)
        self.sdk = self.root / "sdk"
        self.sdk.mkdir(mode=0o700)
        self.dotnet = self.sdk / "dotnet"
        self.dotnet.write_bytes(b"not executed")
        self.dotnet.chmod(0o755)
        project = self.source / PEER_PROJECT
        project.parent.mkdir(mode=0o755, parents=True)
        project.write_text("fixture project")
        project.chmod(0o644)
        self.capture_raw = self._capture()
        self.output = self.root / "helper-output"
        self.calls = []
        self.publisher_module = __import__("publish")

    def _capture(self):
        files = {}
        for path in sorted(self.source.rglob("*.csproj")):
            relative = path.relative_to(self.source).as_posix()
            raw = path.read_bytes()
            files[relative] = {
                "sha256": hashlib.sha256(raw).hexdigest(),
                "mode": "0644",
                "git_blob": "a" * 40,
            }
        value = {"schema": "issue779-checkpoint2-source-v1", "source": "b" * 40,
                 "tree": "c" * 40, "count": len(files), "files": files}
        return binding.canonical(value)

    def fake_command(self, argv, phase, log, source_root, environment, deadline):
        self.calls.append((argv, phase, Path(log), source_root, environment, deadline))
        log = Path(log)
        log.write_bytes((phase + "\n").encode())
        log.chmod(0o600)
        if argv[1] == "publish":
            target = Path(argv[argv.index("-o") + 1])
            target.mkdir(mode=0o755)
            (target / PEER_ENTRY).write_bytes(b"managed image")
            (target / "NativePeerBroker.deps.json").write_text("{}")
            (target / "NativePeerBroker.runtimeconfig.json").write_text("{}")
            for path in target.iterdir():
                path.chmod(0o644)
        return {"phase": phase, "argv": argv, "exit": 0, "timed_out": False,
                "joined": True, "log_path": str(log),
                "log_sha256": hashlib.sha256(log.read_bytes()).hexdigest(),
                "log_bytes": log.stat().st_size}

    def invoke(self, selector):
        with patch.object(helpers.binding, "verify_source") as verify, \
             patch.object(self.publisher_module, "command", side_effect=self.fake_command):
            value = helpers.publish_helpers(source_root=self.source,
                capture_raw=self.capture_raw, selector=selector, sdk_root=self.sdk,
                output=self.output, deadline=time.monotonic() + 30)
        return value, verify

    def test_fixed_helper_map_and_actual_command_rows_are_returned(self):
        value, verify = self.invoke("None")
        self.assertEqual(set(value), {"peer"})
        self.assertEqual(len(self.calls), 2)
        self.assertEqual([call[1] for call in self.calls], [
            "helper-peer-locked-restore", "helper-peer-publish"])
        self.assertEqual(verify.call_count, 2)
        project = str(self.source / PEER_PROJECT)
        bundle = self.output / "peer"
        self.assertEqual(self.calls[0][0], [str(self.dotnet), "restore", project, "--locked-mode",
                         "--disable-parallel", "-p:Configuration=Release", "-warnaserror",
                         "-p:UseSharedCompilation=false", "--nologo"])
        self.assertEqual(self.calls[1][0], [str(self.dotnet), "publish", project, "--no-restore",
                         "-c", "Release", "--self-contained", "false", "-warnaserror",
                         "-p:UseSharedCompilation=false", "--nologo", "-o", str(bundle)])
        for helper_id, row in value.items():
            self.assertEqual(len(row["commands"]), 2)
            self.assertIn("-p:Configuration=Release", row["commands"][0]["argv"])
            self.assertNotIn("-c", row["commands"][0]["argv"])
            self.assertEqual(row["image"]["entry"], PEER_ENTRY)
            self.assertEqual(Path(row["image"]["root"]), bundle)
            expected_files = {PEER_ENTRY: b"managed image", "NativePeerBroker.deps.json": b"{}",
                              "NativePeerBroker.runtimeconfig.json": b"{}"}
            self.assertEqual(set(row["image"]["files"]), set(expected_files))
            for name, raw in expected_files.items():
                self.assertEqual((bundle / name).read_bytes(), raw)
                self.assertEqual(row["image"]["files"][name],
                                 {"bytes": len(raw), "sha256": hashlib.sha256(raw).hexdigest(), "mode": "0644"})
            for command in row["commands"]:
                raw = (command["phase"] + "\n").encode()
                self.assertEqual(Path(command["log_path"]).read_bytes(), raw)
                self.assertEqual(command["log_bytes"], len(raw))
                self.assertEqual(command["log_sha256"], hashlib.sha256(raw).hexdigest())
            binding.validate_helper_commands(
                helper_id, row["commands"], self.source, Path(row["image"]["root"]), set())

    def test_restore_rejects_unsupported_configuration_switch_and_missing_property(self):
        value, _ = self.invoke("None")
        row = value["peer"]
        original = row["commands"][0]["argv"][:]
        for replacement in ([], ["-c", "Release"]):
            with self.subTest(replacement=replacement):
                argv = original[:]
                index = argv.index("-p:Configuration=Release")
                argv[index:index + 1] = replacement
                row["commands"][0]["argv"] = argv
                with self.assertRaises(binding.Rejected):
                    binding.validate_helper_commands("peer", row["commands"], self.source,
                                                     Path(row["image"]["root"]), set())

    def test_fixed_peer_contract_and_unknown_selector(self):
        self.assertEqual(binding.SELECTORS, ("None",))
        self.assertEqual(binding.required_helpers("None"), {"peer"})
        self.assertEqual(binding.HELPER_PROJECTS, {"peer": (PEER_PROJECT, PEER_ENTRY)})
        with self.assertRaisesRegex(binding.Rejected, "^helper-selector$"):
            self.invoke("Other")
        self.assertFalse(self.output.exists())
        self.assertEqual(self.calls, [])

    def test_changed_log_or_image_bytes_reject(self):
        value, _ = self.invoke("None")
        row = value["peer"]
        command = row["commands"][0]
        Path(command["log_path"]).write_bytes(b"altered log")
        with self.assertRaisesRegex(binding.Rejected, "^helper-command-log$"):
            helpers._verify_command(command, command["phase"], command["argv"], time.monotonic() + 5)
        image = row["image"]
        (Path(image["root"]) / PEER_ENTRY).write_bytes(b"altered image")
        with self.assertRaises(binding.Rejected):
            binding.verify_image(image, deadline=time.monotonic() + 5)

    def test_failed_restore_is_terminal_and_no_helper_image_is_invented(self):
        def failed(argv, phase, log, source_root, environment, deadline):
            log = Path(log)
            log.write_bytes(b"restore failed\n")
            log.chmod(0o600)
            return {"phase": phase, "argv": argv, "exit": 9, "timed_out": False,
                    "joined": True, "log_path": str(log),
                    "log_sha256": hashlib.sha256(log.read_bytes()).hexdigest(),
                    "log_bytes": log.stat().st_size}

        with patch.object(helpers.binding, "verify_source"), \
             patch.object(self.publisher_module, "command", side_effect=failed):
            with self.assertRaisesRegex(binding.Rejected, "^helper-command-terminal$"):
                helpers.publish_helpers(source_root=self.source,
                    capture_raw=self.capture_raw, selector="None", sdk_root=self.sdk,
                    output=self.output, deadline=time.monotonic() + 30)
        self.assertFalse((self.output / "peer").exists())

    def test_existing_output_is_preserved_and_never_dispatched(self):
        self.output.mkdir(mode=0o700)
        sentinel = self.output / "sentinel"
        sentinel.write_bytes(b"owned")
        with patch.object(helpers.binding, "verify_source"):
            with self.assertRaisesRegex(binding.Rejected, "^helper-output-fresh$"):
                helpers.publish_helpers(source_root=self.source,
                    capture_raw=self.capture_raw, selector="None", sdk_root=self.sdk,
                    output=self.output, deadline=time.monotonic() + 30)
        self.assertEqual(sentinel.read_bytes(), b"owned")
        self.assertEqual(self.calls, [])


if __name__ == "__main__":
    unittest.main()
