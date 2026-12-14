"""Actual private archive-file controls; no fake native record or owner is issued."""

import importlib.util
import copy
from pathlib import Path
import tempfile
import time
import unittest
from unittest.mock import patch

from fixture_test_support import COMMAND_RECEIPTS, command_receipt_capture


spec = importlib.util.spec_from_file_location("c1_slot_bytes", Path(__file__).parent / "procedures/slot/bridge.py")
bridge = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bridge)


class SlotArchiveOutputControls(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="c1-slot-archive-")
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name).resolve()
        self.root.chmod(0o700)
        self.output = self.root / "native-private.tar"

    def test_raw_archive_larger_than_generic_leaf_cap_is_copied_exactly(self):
        raw = b"actual byte payload\x00" + bytes(8 * 1024**2)
        bridge.save_archive(self.output, raw, deadline=time.monotonic() + 10)
        self.assertEqual(self.output.read_bytes(), raw)
        self.assertEqual(self.output.stat().st_mode & 0o777, 0o600)
        self.assertEqual(self.output.stat().st_nlink, 1)

    def test_archive_bound_and_expiry_reject_before_creating_destination(self):
        with patch.object(bridge, "MAX_ARCHIVE", 4):
            with self.assertRaisesRegex(ValueError, "archive-output-bound$"):
                bridge.save_archive(self.output, b"12345", deadline=time.monotonic() + 5)
        self.assertFalse(self.output.exists())
        with self.assertRaisesRegex(ValueError, "original-deadline$"):
            bridge.save_archive(self.output, b"1234", deadline=time.monotonic() - 1)
        self.assertFalse(self.output.exists())

    def test_partial_write_never_publishes_and_a_retry_remains_possible(self):
        write = bridge.os.write

        def partial(fd, data):
            if len(data) == 4:
                return write(fd, data[:2])
            raise OSError("interrupted")

        with patch.object(bridge.os, "write", side_effect=partial):
            with self.assertRaisesRegex(OSError, "interrupted"):
                bridge.save_archive(self.output, b"abcd", deadline=time.monotonic() + 5)
        self.assertEqual([], list(self.root.iterdir()))
        bridge.save_archive(self.output, b"abcd", deadline=time.monotonic() + 5)
        self.assertEqual(b"abcd", self.output.read_bytes())

    def test_occupied_or_symlink_output_keeps_original_and_outside_bytes(self):
        outside = self.root / "outside"
        outside.write_bytes(b"outside sentinel")
        for kind in ("regular", "symlink"):
            with self.subTest(kind=kind):
                if kind == "regular":
                    self.output.write_bytes(b"original sentinel")
                else:
                    self.output.symlink_to(outside)
                try:
                    with self.assertRaises(OSError):
                        bridge.save_archive(self.output, b"new bytes", deadline=time.monotonic() + 5)
                    self.assertEqual(outside.read_bytes(), b"outside sentinel")
                    if kind == "regular":
                        self.assertEqual(self.output.read_bytes(), b"original sentinel")
                finally:
                    self.output.unlink()


class SlotCommandLogControls(unittest.TestCase):
    """Actual files and closed command data; no process or native outcome."""

    def setUp(self):
        self.capture = command_receipt_capture()
        temporary = tempfile.TemporaryDirectory(prefix="c1-slot-commands-")
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        (self.root / "commands").mkdir(mode=0o700)
        self.rows = []
        for ordinal in range(2):
            logs = []
            for stream, raw in (("stdout", b""), ("stderr", b"retained data\n")):
                name = f"{ordinal:02d}-{stream}.log"
                (self.root / "commands" / name).write_bytes(raw)
                logs.append({"name": name, "bytes": len(raw), "sha256": bridge.sha(raw)})
            row = {"ordinal": ordinal, "exit": 0, "waited": True, "group_absent": True,
                   "forced_cleanup": False, "timed_out": False, "failure": None,
                   "root_utility_cgroup_empty": True, "logs": logs}
            self.rows.append(row)
            (self.root / "commands" / f"command-{ordinal:02d}.json").write_bytes(bridge.canonical(row))

    def test_complete_records_reread_both_streams_including_empty_files(self):
        with patch.object(bridge, "read", wraps=bridge.read) as reader:
            bridge.verify_command_logs(self.root, self.rows, self.capture, deadline=time.monotonic() + 5)
        names = [call.args[0].name for call in reader.call_args_list]
        self.assertEqual(names, [Path(COMMAND_RECEIPTS).name, "command-00.json", "00-stdout.log", "00-stderr.log",
                                 "command-01.json", "01-stdout.log", "01-stderr.log"])

    def test_missing_duplicate_or_malformed_streams_reject_before_retained_file_reads(self):
        original = self.rows[0]["logs"]
        variants = [[], original[:1], [original[0], original[0]], None,
                    [dict(original[0], name="01-stdout.log"), original[1]],
                    [dict(original[0], bytes=True), original[1]],
                    [dict(original[0], bytes=bridge.MAX_JSON + 1), original[1]],
                    [dict(original[0], sha256="not-a-digest"), original[1]]]
        for logs in variants:
            with self.subTest(logs=logs):
                rows = copy.deepcopy(self.rows)
                rows[0]["logs"] = logs
                with patch.object(bridge, "read", wraps=bridge.read) as reader:
                    with self.assertRaises(ValueError):
                        bridge.verify_command_logs(self.root, rows, self.capture, deadline=time.monotonic() + 5)
                    self.assertEqual([bridge.C1 / COMMAND_RECEIPTS], [call.args[0] for call in reader.call_args_list])

    def test_terminal_receipt_requires_an_explicit_null_failure(self):
        del self.rows[0]["failure"]
        with self.assertRaisesRegex(ValueError, "packet-command-terminal$"):
            bridge.validate_commands(self.rows, self.capture, deadline=time.monotonic() + 5)

    def test_receipt_validator_requires_its_capture_hash_before_readback(self):
        pin, = self.capture["files"].values()
        pin["sha256"] = "0" * 64
        with patch.object(bridge, "read", wraps=bridge.read) as reader:
            with self.assertRaisesRegex(ValueError, "source-module$"):
                bridge.verify_command_logs(self.root, self.rows, self.capture, deadline=time.monotonic() + 5)
        self.assertEqual([bridge.C1 / COMMAND_RECEIPTS], [call.args[0] for call in reader.call_args_list])

    def test_missing_empty_file_or_changed_stream_cannot_pass(self):
        empty = self.root / "commands/00-stdout.log"
        empty.unlink()
        with self.assertRaises(FileNotFoundError):
            bridge.verify_command_logs(self.root, self.rows, self.capture, deadline=time.monotonic() + 5)
        empty.write_bytes(b"")
        (self.root / "commands/01-stderr.log").write_bytes(b"changed stream\n")
        with self.assertRaisesRegex(ValueError, "aggregate-command-log$"):
            bridge.verify_command_logs(self.root, self.rows, self.capture, deadline=time.monotonic() + 5)


if __name__ == "__main__":
    unittest.main()
