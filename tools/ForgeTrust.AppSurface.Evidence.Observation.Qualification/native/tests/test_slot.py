"""Actual private archive-file controls; no fake native record or owner is issued."""

import importlib.util
import copy
from pathlib import Path
import tempfile
import time
from types import SimpleNamespace
import unittest
from unittest.mock import call, patch

from .fixture_test_support import COMMAND_RECEIPTS, command_receipt_capture

from . import ROOT


spec = importlib.util.spec_from_file_location("c1_slot_bytes", ROOT / "procedures/slot/bridge.py")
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


class SlotSelectorControls(unittest.TestCase):
    def test_fixed_case_order_and_unsupported_selector_reject_before_readback(self):
        self.assertEqual(("N01", "N02", "N03"), bridge.CASES)
        context = {"selector": "Other", "output": "/unavailable/output"}

        with patch.object(bridge, "read", wraps=bridge.read) as reader:
            with self.assertRaisesRegex(ValueError, "slot-case-selector$"):
                bridge.verify_packet(context, deadline=time.monotonic() + 5)

        reader.assert_not_called()


class SlotPacketControls(unittest.TestCase):
    """Exercise the retained case copies without issuing a native result."""

    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix="c1-slot-packet-")
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.context = {"selector": "None", "output": str(self.root), "capture_path": self.root / "source.json"}
        self.paths = [self.root / (case + "-evidence.json") for case in bridge.CASES]
        self.packet = {"sample": 1}
        self.raw = bridge.canonical(self.packet)

    def write_packets(self):
        for path in self.paths:
            path.write_bytes(self.raw)

    def test_changed_inputs_reject_before_loading_any_validator(self):
        self.context.update(capture_sha256=bridge.sha(b"capture"), build_receipt_sha256=bridge.sha(b"build"),
                            build_receipt_path=self.root / "build.json")
        for capture, build in ((b"changed", b"build"), (b"capture", b"changed")):
            with self.subTest(capture=capture, build=build), \
                    patch.object(bridge, "read_case_packet", return_value={}), \
                    patch.object(bridge, "read", side_effect=[capture, build]), \
                    patch.object(bridge, "load_records") as load:
                with self.assertRaisesRegex(ValueError, "^c1-slot-peer-packet-inputs$"):
                    bridge.verify_packet(self.context, deadline=time.monotonic() + 5)
                load.assert_not_called()

    def test_matching_inputs_use_the_checked_snapshots_for_validation(self):
        capture = bridge.canonical({"source": "fixture"})
        build = bridge.canonical({"source_root": "/source"})
        archive = b"archive bytes"
        packet = {"files": {}, "commands": []}
        self.context.update(capture_sha256=bridge.sha(capture), build_receipt_sha256=bridge.sha(build),
                            build_receipt_path=self.root / "build.json")
        with patch.object(bridge, "read_case_packet", return_value=packet), \
                patch.object(bridge, "read", side_effect=[capture, build, archive]) as read, \
                patch.object(bridge, "load_records", return_value=SimpleNamespace(ARCHIVE_NAMES=set())) as load, \
                patch.object(bridge, "verify_command_logs"), \
                patch.object(bridge, "validate_packet", return_value="validated") as validate:
            deadline = time.monotonic() + 5
            self.assertEqual("validated", bridge.verify_packet(self.context, deadline=deadline))
        self.assertEqual(3, read.call_count)
        load.assert_called_once_with("None", bridge.decode(capture), Path("/source"), deadline=deadline)
        validate.assert_called_once_with(self.context, packet, capture, build, {}, archive_raw=archive, deadline=deadline)

    def test_matching_packets_use_the_original_deadline_and_size_limit(self):
        self.write_packets()
        deadline = time.monotonic() + 5
        with patch.object(bridge, "read", wraps=bridge.read) as reader:
            self.assertEqual(self.packet, bridge.read_case_packet(self.root, deadline=deadline))
        self.assertEqual([call(path, bridge.MAX_JSON, deadline=deadline) for path in self.paths], reader.call_args_list)

    def test_missing_secondary_packet_rejects_at_readback(self):
        for path in self.paths[1:]:
            with self.subTest(case=path.name):
                self.write_packets()
                path.unlink()
                with self.assertRaises(FileNotFoundError) as error:
                    bridge.verify_packet(self.context, deadline=time.monotonic() + 5)
                self.assertEqual(str(path), error.exception.filename)

    def test_equivalent_json_with_different_bytes_rejects_at_readback(self):
        for path in self.paths[1:]:
            with self.subTest(case=path.name):
                self.write_packets()
                path.write_bytes(self.raw.rstrip(b"\n"))
                with self.assertRaisesRegex(ValueError, "packet-copy$"):
                    bridge.verify_packet(self.context, deadline=time.monotonic() + 5)

    def test_identical_noncanonical_packets_reject_at_readback(self):
        for raw in (self.raw.rstrip(b"\n"), b" " + self.raw):
            with self.subTest(raw=raw):
                for path in self.paths:
                    path.write_bytes(raw)
                with self.assertRaisesRegex(ValueError, "packet-canonical$"):
                    bridge.read_case_packet(self.root, deadline=time.monotonic() + 5)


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
