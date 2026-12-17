"""Closed failure projection over actual audit guards; no native work or authority."""

import contextlib
import io
import importlib.util
import json
import os
from pathlib import Path
import stat
import subprocess
import time
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import call, patch

import binding


ROOT = Path(__file__).resolve().parent


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


driver = load("c1_driver_diagnostic", ROOT / "run-native.py")
audit = load("c1_audit_diagnostic", ROOT / "procedures/os_audit.py")
staging = load("c1_staging_diagnostic", ROOT / "procedures/staging.py")


class DriverDiagnosticTests(unittest.TestCase):
    def test_success_receipt_is_not_published_after_sync_or_commit_overruns(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary).resolve()
            destination = root / "result.json"
            for operation in ("sync", "link"):
                with self.subTest(operation=operation):
                    expired = False
                    original_sync, original_link = os.fsync, os.link
                    remaining = driver.binding._remaining

                    def check(deadline):
                        if expired:
                            raise driver.binding.Rejected("verification-deadline")
                        remaining(deadline)

                    def sync(fd):
                        nonlocal expired
                        original_sync(fd)
                        if operation == "sync":
                            expired = True

                    def link(source, target, **kwargs):
                        nonlocal expired
                        original_link(source, target, **kwargs)
                        if operation == "link":
                            expired = True

                    with patch.object(driver.binding, "_remaining", side_effect=check), \
                            patch.object(driver.os, "fsync", side_effect=sync), \
                            patch.object(driver.os, "link", side_effect=link):
                        with self.assertRaisesRegex(driver.binding.Rejected, "^verification-deadline$"):
                            driver.save(destination, b"success", deadline=time.monotonic() + 5)
                    self.assertEqual([], list(root.iterdir()))
            driver.save(destination, b"success", deadline=time.monotonic() + 5)
            self.assertEqual(b"success", destination.read_bytes())
            with self.assertRaises(FileExistsError):
                driver.save(destination, b"replacement", deadline=time.monotonic() + 5)
            self.assertEqual(b"success", destination.read_bytes())

    def observe(self, operation):
        try:
            operation()
        except Exception as error:
            return driver.failure_diagnostic(error)
        raise self.failureException("The negative control did not reject")

    def assert_closed(self, value):
        self.assertEqual(set(value), {"schema", "category", "stage", "error_kind", "errno",
                                     "exit", "native_acceptance", "coverage_credit"})
        self.assertEqual(value["exit"], 1)
        self.assertFalse(value["native_acceptance"])
        self.assertFalse(value["coverage_credit"])
        self.assertNotIn("private-canary", json.dumps(value))
        self.assertLess(len(json.dumps(value).encode()), 1024)

    def test_actual_missing_audit_tool_retains_closed_category_and_stage(self):
        owner = audit.Audit(time.monotonic() + 5)
        with patch.object(audit.os.path, "lexists", return_value=False), patch.object(owner, "pin_os") as pin:
            value = self.observe(owner.initialize_tools)
        pin.assert_not_called()
        self.assertEqual((value["category"], value["stage"], value["error_kind"], value["errno"]),
                         ("audit-required-os-tool-missing", "audit-initialize", "audit", None))
        self.assert_closed(value)

    def test_actual_audit_file_failure_projects_errno_without_private_path(self):
        owner = audit.Audit(time.monotonic() + 5)
        with patch.object(audit.os.path, "lexists", return_value=True), patch.object(
                owner, "pin_os", side_effect=FileNotFoundError(2, "private-canary", "/private-canary/tool")):
            value = self.observe(owner.initialize_tools)
        self.assertEqual((value["category"], value["stage"], value["error_kind"], value["errno"]),
                         ("native-os-error", "audit-initialize", "os", 2))
        self.assert_closed(value)

    def test_actual_sealed_root_guard_remains_a_failure(self):
        owner = audit.Audit(time.monotonic() + 5)
        info = SimpleNamespace(st_mode=stat.S_IFDIR | 0o700)
        with patch.object(owner, "no_link_chain", return_value=info):
            value = self.observe(lambda: owner.inventory("/private-canary/owned-tree"))
        self.assertEqual((value["category"], value["stage"]), ("audit-sealed-root", "audit-inventory"))
        self.assert_closed(value)

    def test_retained_command_group_projects_fixed_diagnostic_without_command_text(self):
        owner = audit.Audit(time.monotonic() + 5)

        class Stream:
            def fileno(self):
                return 100

            def close(self):
                pass

        class Selector:
            def register(self, stream, events, name):
                pass

            def get_map(self):
                return {}

            def close(self):
                pass

        process = SimpleNamespace(pid=1234, stdout=Stream(), stderr=Stream(), returncode=0,
                                  wait=lambda timeout: 0)
        with patch.object(audit.subprocess, "Popen", return_value=process), \
                patch.object(audit.selectors, "DefaultSelector", return_value=Selector()), \
                patch.object(audit.os, "set_blocking"), patch.object(audit.os, "killpg"):
            value = self.observe(lambda: owner.run(["/private-canary/command"]))

        self.assertEqual((value["category"], value["error_kind"]),
                         ("audit-command-group-retained", "audit"))
        self.assert_closed(value)

    def test_staging_closes_source_when_target_open_fails(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary).resolve()
            source = root / "input"
            source.touch(mode=0o600)
            row = {"mode": "0600", "bytes": 0, "sha256": binding.digest(b"")}
            denied = PermissionError("target denied")
            with (patch.object(os, "open", side_effect=[73, denied]),
                  patch.object(os, "fstat", return_value=source.stat()),
                  patch.object(os, "close") as close):
                with self.assertRaises(PermissionError) as caught:
                    staging._copy_file(source, root / "copy", row, binding=binding, deadline=time.monotonic() + 5)
            self.assertIs(denied, caught.exception)
            close.assert_called_once_with(73)

    def test_staging_preserves_source_modes_and_seals_other_inputs(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary).resolve()
            source = root / "input"
            raw = b"captured input"
            source.write_bytes(raw)
            for original, sealed_mode in ((0o640, 0o444), (0o750, 0o555)):
                source.chmod(original)
                row = {"mode": format(original, "04o"), "bytes": len(raw), "sha256": binding.digest(raw)}
                for seal in (False, True):
                    target = root / (row["mode"] + ("-sealed" if seal else "-source"))
                    with (self.subTest(mode=row["mode"], seal=seal), patch.object(os, "fchown")):
                        staging._copy_file(source, target, row, binding=binding,
                                           deadline=time.monotonic() + 5, seal=seal)
                        self.assertEqual(raw, target.read_bytes())
                        self.assertEqual(sealed_mode if seal else original, stat.S_IMODE(target.stat().st_mode))

    def test_staging_rejects_unreadable_unlisted_source_directory(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary).resolve()
            source = root / "source"
            source.mkdir()
            target = root / "target"
            extra = target / "unlisted"
            original_scandir = os.scandir
            original_lstat = Path.lstat

            def scan(path):
                if Path(path) == target:
                    extra.mkdir()
                if Path(path) == extra:
                    raise PermissionError(13, "private-canary", str(extra))
                return original_scandir(path)

            def lstat(path):
                metadata = original_lstat(path)
                if path == target:
                    return SimpleNamespace(st_mode=metadata.st_mode, st_uid=0, st_gid=0)
                return metadata

            workspace = SimpleNamespace(boottime_ms=lambda: 0)
            with patch.object(os, "scandir", side_effect=scan), patch.object(Path, "lstat", lstat):
                try:
                    staging.copy_tree(source, target, {}, set(), workspace, binding=binding,
                                      deadline=time.monotonic() + 5, seal=False)
                except PermissionError as error:
                    value = driver.failure_diagnostic(error)
                else:
                    self.fail("An unreadable unlisted directory must reject the staged source")
            self.assertEqual((value["category"], value["stage"], value["errno"]),
                             ("native-os-error", "input-staging", 13))
            self.assert_closed(value)

    def test_staging_attempts_both_closes_without_replacing_a_copy_failure(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary).resolve()
            source = root / "input"
            source.touch(mode=0o600)
            row = {"mode": "0600", "bytes": 0, "sha256": binding.digest(b"")}
            for read_error in (None, OSError(5, "private-canary")):
                close_error = OSError(9, "private-canary")
                with (self.subTest(read_failed=bool(read_error)),
                      patch.object(os, "open", side_effect=[73, 74]),
                      patch.object(os, "fstat", return_value=source.stat()),
                      patch.object(os, "read", side_effect=read_error, return_value=b""),
                      patch.object(os, "fchown"), patch.object(os, "fchmod"), patch.object(os, "fsync"),
                      patch.object(os, "close", side_effect=[close_error, OSError("source close")]) as close):
                    try:
                        staging._copy_file(source, root / "copy", row, binding=binding, deadline=time.monotonic() + 5)
                    except OSError as error:
                        self.assertIs(error, read_error or close_error)
                        value = driver.failure_diagnostic(error)
                    else:
                        self.fail("A failed close must reject the copy")
                    self.assertEqual([call(74), call(73)], close.call_args_list)
                    self.assertEqual((value["stage"], value["errno"]), ("input-staging", 5 if read_error else 9))
                    self.assert_closed(value)

    def test_staging_copy_failure_keeps_the_input_staging_stage(self):
        with tempfile.TemporaryDirectory(prefix="c1-staging-diagnostic-") as temporary:
            root = Path(temporary)
            source = root / "source"
            source.mkdir()
            target = root / "target"
            target.mkdir()
            try:
                staging.copy_tree(source, target, {}, set(), None, binding=binding,
                                  deadline=time.monotonic() + 5)
            except OSError as error:
                value = driver.failure_diagnostic(error)
            else:
                self.fail("The occupied staging target did not reject")
        self.assertEqual((value["category"], value["stage"]),
                         ("native-os-error", "input-staging"))
        self.assert_closed(value)

    def test_unknown_messages_and_malformed_rejected_payloads_are_not_echoed(self):
        for error in (ValueError("private-canary"), binding.Rejected("private-canary"),
                      binding.Rejected({"private-canary": "value"}), audit.AuditError("os-metadata")):
            with self.subTest(kind=type(error).__name__):
                value = driver.failure_diagnostic(error)
                self.assertEqual(value["category"], "input-or-verification-failure")
                self.assert_closed(value)
        value = driver.failure_diagnostic(binding.Rejected("source-git"))
        self.assertEqual(value["category"], "source-git")
        self.assert_closed(value)

    def test_errno_timeout_and_process_diagnostics_are_closed(self):
        for number in (None, True, -1, 0, 1, 13, 4095, 4096):
            with self.subTest(number=number):
                value = driver.failure_diagnostic(OSError(number, "private-canary", "/private-canary"))
                self.assertEqual(value["errno"], number if type(number) is int and 1 <= number <= 4095 else None)
                self.assert_closed(value)
        for error, kind in ((TimeoutError("private-canary"), "timeout"),
                            (subprocess.TimeoutExpired(["private-canary"], 1), "timeout"),
                            (subprocess.CalledProcessError(7, ["private-canary"]), "process")):
            with self.subTest(kind=kind):
                value = driver.failure_diagnostic(error)
                self.assertEqual(value["error_kind"], kind)
                self.assert_closed(value)

    def test_main_preserves_nonzero_exit_and_emits_only_one_closed_record(self):
        owner = audit.Audit(time.monotonic() + 5)
        arguments = SimpleNamespace(action=lambda _: owner.initialize_tools())
        parser = SimpleNamespace(parse_args=lambda _: arguments)
        stdout, stderr = io.StringIO(), io.StringIO()
        with patch.object(driver, "parser", return_value=parser), patch.object(
                audit.os.path, "lexists", return_value=False), contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
            code = driver.main([])
        self.assertEqual(code, 1)
        self.assertEqual(stdout.getvalue(), "")
        self.assertEqual(len(stderr.getvalue().splitlines()), 1)
        value = json.loads(stderr.getvalue())
        self.assertEqual(value["category"], "audit-required-os-tool-missing")
        self.assert_closed(value)


if __name__ == "__main__":
    unittest.main()
