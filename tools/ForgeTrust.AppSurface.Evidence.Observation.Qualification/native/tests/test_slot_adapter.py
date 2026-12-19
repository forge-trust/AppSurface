"""Portable checks for the slot adapter's bounded, source-bound reads."""

import hashlib
import importlib.util
import json
import os
from pathlib import Path
import tempfile
import time
import unittest
from unittest.mock import patch

import binding

from . import ROOT


spec = importlib.util.spec_from_file_location("c1_test_slot_adapter", ROOT / "procedures/slot/adapter.py")
adapter = importlib.util.module_from_spec(spec)
spec.loader.exec_module(adapter)

BRIDGE_KEY = "tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/bridge.py"
BRIDGE_SOURCE = b"""\
def execute_case(context, *, deadline):
    return ("execute", __file__, deadline, "verified")

def verify_packet(context, *, deadline):
    return ("verify", __file__, deadline, "verified")
"""


def digest(raw):
    return hashlib.sha256(raw).hexdigest()


class SlotAdapterReadControls(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix="c1-slot-adapter-")
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.bridge = self.root / "bridge.py"
        self.bridge.write_bytes(BRIDGE_SOURCE)
        self.capture = self.root / "source.json"
        self.capture_raw = json.dumps({"files": {BRIDGE_KEY: {"sha256": digest(BRIDGE_SOURCE)}}}).encode()
        self.capture.write_bytes(self.capture_raw)
        self.context = {"capture_path": str(self.capture), "capture_sha256": digest(self.capture_raw)}
        self.deadline = time.monotonic() + 30
        here = patch.object(adapter, "HERE", self.root)
        here.start()
        self.addCleanup(here.stop)

    def call(self, operation, *, read=binding.read, deadline=None):
        return operation(self.context, read=read, deadline=self.deadline if deadline is None else deadline)

    def test_execute_and_replay_independently_read_both_files_with_original_deadline(self):
        reads = []

        def read(path, maximum, *, deadline):
            reads.append((Path(path), maximum, deadline))
            return binding.read(path, maximum, deadline=deadline)

        self.assertEqual(("execute", str(self.bridge), self.deadline, "verified"), self.call(adapter.execute, read=read))
        self.assertEqual(("verify", str(self.bridge), self.deadline, "verified"),
                         self.call(adapter.verify_retained_evidence, read=read))
        expected = [(self.capture, adapter.MAX_CAPTURE, self.deadline),
                    (self.bridge, adapter.MAX_BRIDGE, self.deadline)]
        self.assertEqual(expected + expected, reads)

    def test_bridge_executes_the_checked_buffer_even_if_path_changes_after_read(self):
        def read(path, maximum, *, deadline):
            raw = binding.read(path, maximum, deadline=deadline)
            if Path(path) == self.bridge:
                self.bridge.write_bytes(b'raise AssertionError("unverified source executed")\n')
            return raw

        self.assertEqual(("execute", str(self.bridge), self.deadline, "verified"), self.call(adapter.execute, read=read))
        with self.assertRaisesRegex(ValueError, "slot-bridge-binding"):
            self.call(adapter.verify_retained_evidence)

    def test_changed_capture_or_bridge_rejects_execution_and_replay(self):
        for path, replacement, expected in (
            (self.capture, b"changed capture", "slot-capture-binding"),
            (self.bridge, b'raise AssertionError("unverified source executed")\n', "slot-bridge-binding"),
        ):
            original = path.read_bytes()
            path.write_bytes(replacement)
            try:
                for operation in (adapter.execute, adapter.verify_retained_evidence):
                    with self.subTest(path=path.name, operation=operation.__name__):
                        with self.assertRaisesRegex(ValueError, expected):
                            self.call(operation)
            finally:
                path.write_bytes(original)

    def test_oversized_capture_and_bridge_reject_before_reading(self):
        for path, cap in ((self.capture, adapter.MAX_CAPTURE), (self.bridge, adapter.MAX_BRIDGE)):
            original = path.read_bytes()
            with path.open("wb") as stream:
                stream.truncate(cap + 1)
            try:
                for operation in (adapter.execute, adapter.verify_retained_evidence):
                    with self.subTest(path=path.name, operation=operation.__name__):
                        with self.assertRaisesRegex(binding.Rejected, "read-node"):
                            self.call(operation)
            finally:
                path.write_bytes(original)

    def test_links_and_nonregular_inputs_reject_without_following_or_blocking(self):
        for path in (self.capture, self.bridge):
            original = path.read_bytes()
            target = self.root / (path.name + ".target")
            target.write_bytes(original)
            for kind in ("symlink", "hardlink", "directory", "fifo"):
                if kind == "fifo" and not hasattr(os, "mkfifo"):
                    continue
                path.unlink()
                if kind == "symlink":
                    path.symlink_to(target)
                elif kind == "hardlink":
                    os.link(target, path)
                elif kind == "directory":
                    path.mkdir()
                else:
                    os.mkfifo(path)
                try:
                    for operation in (adapter.execute, adapter.verify_retained_evidence):
                        with self.subTest(path=path.name, kind=kind, operation=operation.__name__):
                            with self.assertRaisesRegex(binding.Rejected, "read-node"):
                                self.call(operation)
                finally:
                    if kind == "directory":
                        path.rmdir()
                    else:
                        path.unlink()
                    path.write_bytes(original)

    def test_expired_deadline_rejects_capture_and_bridge_reads(self):
        expired = time.monotonic() - 1
        for operation in (adapter.execute, adapter.verify_retained_evidence):
            with self.subTest(operation=operation.__name__):
                with self.assertRaisesRegex(binding.Rejected, "verification-deadline"):
                    self.call(operation, deadline=expired)
        with self.assertRaisesRegex(binding.Rejected, "verification-deadline"):
            adapter.bridge(self.capture_raw, read=binding.read, deadline=expired)


if __name__ == "__main__":
    unittest.main()
