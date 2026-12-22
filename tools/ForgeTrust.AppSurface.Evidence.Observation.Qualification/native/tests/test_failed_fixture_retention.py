"""Exercise the fixture runner's failure handling with stub commands and real private files."""
import math
import os
from pathlib import Path
import tempfile
import types
import unittest
from unittest.mock import patch

from procedures.slot import bridge


class FailedFixtureRetentionTests(unittest.TestCase):
    def test_passing_fixture_still_collects_when_runner_returns_after_fixture_cap(self):
        clock = types.SimpleNamespace(now=334.0)
        native = types.SimpleNamespace(ROOT_PREFIX=[], root_deadline=repr)
        calls = []

        def run(argv, deadline, **kwargs):
            calls.append(deadline)
            if len(calls) == 1:
                clock.now = 966.0
                return 0, b""
            return 0, b"NATIVE_RETENTION_COMPLETED:DATA_ONLY:FILES=1\n"

        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary).resolve()
            (root / "dispatch.sh").write_bytes(b"dispatch")
            (root / "retain-native.sh").write_bytes(b"retainer")
            (root / "native.tar").write_bytes(b"archive")
            with patch.object(bridge, "time", types.SimpleNamespace(monotonic=lambda: clock.now)):
                result = bridge._run_fixture({"selector": "None", "generation": "a" * 32}, native,
                    types.SimpleNamespace(run=run), ["a", "b", "c"], root, root, root, deadline=1000)
        self.assertEqual(b"archive", result)
        self.assertEqual([964.0, 995.0], calls)

    def exercise(self, *, save_failure=None, nonzero=False, now=1024.0, deadline=None, expect_dispatch=True):
        if deadline is None:
            deadline = now + 700
        with tempfile.TemporaryDirectory(prefix="c1-failed-retention-") as temporary:
            root = Path(temporary).resolve()
            output, control, reviewed = (root / name for name in ("output", "control", "reviewed"))
            for directory in (output, control, reviewed):
                directory.mkdir(mode=0o700)
                directory.chmod(0o700)
            raw = b"ordinary retained bytes\x00\xff\n"
            (control / "native.tar").write_bytes(raw)
            (reviewed / "dispatch.sh").write_bytes(b"detached command data")
            (reviewed / "retain-native.sh").write_bytes(b"detached retainer data")
            target = output / "native-private.tar"
            sentinel = b"existing evidence sentinel"
            if save_failure == "occupied":
                target.write_bytes(sentinel)
            original = RuntimeError("original fixture failure")
            calls, saves, write_fds = [], [], []
            primary = []

            def run(argv, end, **kwargs):
                calls.append((argv, end, kwargs))
                if len(calls) == 1:
                    if nonzero:
                        return 1, b""
                    raise original
                return 0, b"NATIVE_RETENTION_COMPLETED:DATA_ONLY:FILES=1\n"

            need, save_archive = bridge.need, bridge.save_archive

            def checked_need(ok, category):
                try:
                    return need(ok, category)
                except ValueError as error:
                    if category == "actual-fixture-exit":
                        primary.append(error)
                    raise

            def failed_write(fd, data):
                write_fds.append(fd)
                raise OSError("ordinary file write failure")

            def save(destination, data, *, deadline):
                saves.append((destination, data, deadline))
                if save_failure == "expired":
                    with patch.object(bridge.time, "monotonic", return_value=deadline):
                        return save_archive(destination, data, deadline=deadline)
                if save_failure == "io":
                    with patch.object(bridge.os, "write", side_effect=failed_write):
                        return save_archive(destination, data, deadline=deadline)
                return save_archive(destination, data, deadline=deadline)

            runner = types.SimpleNamespace(run=run)
            native = types.SimpleNamespace(ROOT_PREFIX=[], root_deadline=repr)
            def invoke():
                with patch.object(bridge, "save_archive", side_effect=save), \
                        patch.object(bridge, "need", side_effect=checked_need), \
                        patch.object(bridge.time, "monotonic", return_value=now):
                    bridge._run_fixture({"generation": "a" * 32, "selector": "None"}, native, runner,
                                        ["--execute", "--reviewed-script-sha256", "b" * 64],
                                        reviewed, control, output, deadline=deadline)

            if not expect_dispatch:
                with self.assertRaisesRegex(ValueError, "original-fixture-retention-reserve"):
                    invoke()
                self.assertEqual([], calls)
                self.assertEqual([], saves)
                return
            with self.assertRaises(ValueError if nonzero else RuntimeError) as caught:
                invoke()
            self.assertIs(caught.exception, primary[0] if nonzero else original)
            self.assertEqual(2, len(calls))
            self.assertEqual(1, len(saves))
            self.assertEqual((target, raw, now + 30), saves[0])
            self.assertEqual(saves[0][2], calls[1][1])
            self.assertEqual([target.name] if target.exists() else [],
                             sorted(node.name for node in output.iterdir()))
            if save_failure is None:
                self.assertEqual(raw, target.read_bytes())
                self.assertEqual(0o600, target.stat().st_mode & 0o777)
            elif save_failure == "occupied":
                self.assertEqual(sentinel, target.read_bytes())
            elif save_failure == "expired":
                self.assertFalse(target.exists())
            else:
                self.assertFalse(target.exists())
                self.assertEqual(1, len(write_fds))
                with self.assertRaises(OSError):
                    os.fstat(write_fds[0])

    def test_insufficient_reserve_never_dispatches_or_collects(self):
        # At 359.11, subtracting the start from the cutoff rounds up past 665.
        for start in (1024.0, 359.11):
            cutoff = start + 665
            for deadline in (math.nextafter(cutoff, -math.inf), cutoff):
                with self.subTest(start=start, deadline=deadline):
                    self.exercise(now=start, deadline=deadline, expect_dispatch=False)

    def test_first_deadline_above_reserve_dispatches_and_retains(self):
        for start in (1024.0, 359.11):
            with self.subTest(start=start):
                self.exercise(now=start, deadline=math.nextafter(start + 665, math.inf))

    def test_original_exception_is_rethrown_after_unchanged_bytes_are_saved(self):
        self.exercise()

    def test_nonzero_fixture_exit_stays_failed_after_archive_retention(self):
        self.exercise(nonzero=True)

    def test_expired_save_preserves_original_exception_and_creates_no_archive(self):
        self.exercise(save_failure="expired")

    def test_occupied_archive_preserves_original_exception_and_sentinel(self):
        self.exercise(save_failure="occupied")

    def test_write_failure_preserves_original_exception_and_closes_the_opened_fd(self):
        self.exercise(save_failure="io")


if __name__ == "__main__":
    unittest.main()
