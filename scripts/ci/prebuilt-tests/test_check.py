"""Focused checks for the fixture's private marker and output observations."""

import pathlib
import tempfile
import unittest
from unittest.mock import patch

import check


class FixtureCheckTests(unittest.TestCase):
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
