"""Focused checks for the fixture's private marker and output observations."""

import pathlib
import sys
import tempfile
import unittest
from unittest.mock import patch

import check
import handoff


class FixtureCheckTests(unittest.TestCase):
    def test_single_substitution_requires_one_changed_file_with_the_expected_name(self):
        with tempfile.TemporaryDirectory() as directory:
            pristine, clone = (pathlib.Path(directory) / name for name in ("original", "copy"))
            for tree in (pristine, clone):
                tree.mkdir()
                (tree / "libpilot_native.so").write_bytes(b"native")
            with self.assertRaises(ValueError):
                check.substitution(clone, pristine, "libpilot_native.so")
            (clone / "libpilot_native.so").write_bytes(b"changed")
            check.substitution(clone, pristine, "libpilot_native.so")
            (clone / "other").touch()
            with self.assertRaises(ValueError):
                check.substitution(clone, pristine, "libpilot_native.so")
            (pristine / "other").write_bytes(b"another change")
            with self.assertRaises(ValueError):
                check.substitution(clone, pristine, "libpilot_native.so")

    def test_handoff_signals_only_the_owner_after_competitor_rejection(self):
        with tempfile.TemporaryDirectory() as directory:
            state = pathlib.Path(directory)
            (state / "commands").write_text("restore\nbuild\ndiscover\nrun\n")
            (state / "result.pin").touch()
            # Exercise the observer protocol without requiring a Docker daemon in the unit suite.
            script = """
import os, pathlib, signal, sys
import check
state = pathlib.Path(sys.argv[1])
if os.environ.get("APPSURFACE_FIXTURE_INTERRUPT") != "1":
    print("ASEVD223: Protected test build rejected (worker state)", file=sys.stderr)
    sys.exit(1)
def cancel(*args):
    (state / "cancelled").touch()
    sys.exit(1)
signal.signal(signal.SIGINT, cancel)
(state / "result.pin").unlink()
with (state / "commands").open("a") as stream:
    stream.write("discover\\n")
check.handoff(state)
sys.exit(0)
"""
            module = pathlib.Path(check.__file__).resolve().parent
            with patch.dict(check.os.environ, {"PYTHONPATH": str(module)}):
                handoff.interrupt(state, [sys.executable, "-c", script, str(state)])
            self.assertTrue((state / "cancelled").exists())
            self.assertFalse((state / "barrier-expired").exists())

    def test_barrier_fails_closed_on_timeout(self):
        with tempfile.TemporaryDirectory() as directory:
            state = pathlib.Path(directory)
            (state / "commands").write_text("discover\n")
            with patch.object(check.time, "monotonic", side_effect=[0, 21]):
                with self.assertRaises(TimeoutError):
                    check.handoff(state)
            self.assertTrue((state / "barrier-expired").exists())

    def test_native_rejection_requires_build_without_discovery_or_markers(self):
        with tempfile.TemporaryDirectory() as directory:
            state = pathlib.Path(directory)
            commands = state / "commands"
            for phases in ("", "restore\n", "restore\nbuild\ndiscover\n"):
                commands.write_text(phases)
                with self.assertRaises(ValueError):
                    check.native_rejection(state)
            commands.write_text("restore\nbuild\n")
            check.native_rejection(state)
            (state / "markers").write_text("pass-one\n")
            with self.assertRaises(ValueError):
                check.native_rejection(state)

    def test_phase_counts_real_commands_and_rejects_rebuild(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            for arguments in (["restore"], ["build", "--no-restore"],
                              ["test", "--no-restore", "--no-build", "--list-tests"],
                              ["test", "--no-restore", "--no-build"]):
                check.phase(root, ["create", "--", "dotnet", *arguments])
            self.assertEqual(["restore", "build", "discover", "run"], (root / "commands").read_text().splitlines())
            for verb in ("test", "build"):
                with self.assertRaises(ValueError):
                    check.phase(root, ["create", "--", "dotnet", verb])

    def test_marker_collection_is_bounded_exclusive_and_rejects_duplicates(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            phase = root / "phase-one"
            phase.mkdir()
            with patch.object(pathlib.Path, "cwd", return_value=phase):
                check.collect(root)
                file = phase / "appsurface-markers"
                for value in ("pass-one\n" * 4, "x" * 1025):
                    file.write_text(value)
                    with self.assertRaises(ValueError):
                        check.collect(root)
                file.write_text("pass-one\nhidden\nrow-2\nrow-1\n")
                check.collect(root)
                self.assertEqual(4, len(check.markers(root)))
                with self.assertRaises(FileExistsError):
                    check.collect(root)

    def test_markers_from_file_and_directory(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            self.assertEqual([], check.markers(root))
            marker = root / "markers"
            marker.write_text("pass-one\nrow-1\n")
            self.assertEqual(["pass-one", "row-1"], check.markers(root))
            marker.unlink()
            marker.mkdir()
            (marker / "case").write_text("hidden\nrow-2\n")
            self.assertEqual(["hidden", "row-2"], check.markers(root))

    def test_inventory_detects_changes_and_rejects_links_and_missing_outputs(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            project = root / "tests" / "Pilot.Tests"
            (project / "bin").mkdir(parents=True)
            with self.assertRaisesRegex(ValueError, "Missing obj"):
                check.inventory(root)
            (project / "obj").mkdir()
            output = project / "bin" / "control"
            output.write_bytes(b"original")
            original = check.inventory(root)
            output.write_bytes(b"changed")
            self.assertNotEqual(original, check.inventory(root))
            (project / "obj" / "link").symlink_to(output)
            with self.assertRaisesRegex(ValueError, "linked output"):
                check.inventory(root)


if __name__ == "__main__":
    unittest.main()
