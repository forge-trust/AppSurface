"""Verify Issue 780 timing markers retain their operation identity."""

from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest


STUDY_DIRECTORY = Path(__file__).resolve().parents[1] / "studies" / "issue-780"
sys.path.insert(0, str(STUDY_DIRECTORY))

from timing import EXPECTED_MARKER_IDS, read_phase_totals


def write_markers(path, marker_ids, durations=None):
    durations = durations or {}
    path.write_text(
        "\n".join(f"ASEVD_STUDY {marker_id} {durations.get(marker_id, 1.25)}" for marker_id in marker_ids) + "\n",
        encoding="utf-8",
    )


class EvidenceProfileStudyTimingTests(unittest.TestCase):
    def test_distinct_markers_return_phase_totals(self):
        with tempfile.TemporaryDirectory(prefix="issue-780-timing-") as temporary_directory:
            phases = Path(temporary_directory) / "phases"
            write_markers(phases, sorted(EXPECTED_MARKER_IDS))

            self.assertEqual({"planner": 8.75, "manifest": 2.5}, read_phase_totals(phases))

    def test_finite_markers_with_overflowing_totals_are_rejected(self):
        with tempfile.TemporaryDirectory(prefix="issue-780-timing-") as temporary_directory:
            phases = Path(temporary_directory) / "phases"
            for large_markers in (
                ("planner.plan.resolve", "planner.plan.write"),
                ("manifest.run.build", "manifest.run.write"),
                ("planner.plan.resolve", "manifest.run.build"),
            ):
                with self.subTest(large_markers=large_markers):
                    write_markers(phases, sorted(EXPECTED_MARKER_IDS), dict.fromkeys(large_markers, 1.7e308))
                    with self.assertRaisesRegex(ValueError, "non-finite study timing total"):
                        read_phase_totals(phases)

    def test_balanced_missing_and_duplicate_marker_is_rejected(self):
        with tempfile.TemporaryDirectory(prefix="issue-780-timing-") as temporary_directory:
            phases = Path(temporary_directory) / "phases"
            marker_ids = sorted(EXPECTED_MARKER_IDS)
            marker_ids.remove("planner.plan.resolve")
            marker_ids.append("planner.plan.write")
            write_markers(phases, marker_ids)

            with self.assertRaisesRegex(ValueError, "duplicate study timing marker"):
                read_phase_totals(phases)

    def test_missing_marker_is_rejected(self):
        with tempfile.TemporaryDirectory(prefix="issue-780-timing-") as temporary_directory:
            phases = Path(temporary_directory) / "phases"
            marker_ids = sorted(EXPECTED_MARKER_IDS)
            marker_ids.remove("planner.plan.resolve")
            write_markers(phases, marker_ids)

            with self.assertRaisesRegex(ValueError, "missing study timing markers"):
                read_phase_totals(phases)

    def test_unknown_marker_is_rejected(self):
        with tempfile.TemporaryDirectory(prefix="issue-780-timing-") as temporary_directory:
            phases = Path(temporary_directory) / "phases"
            write_markers(phases, [*sorted(EXPECTED_MARKER_IDS), "planner.run.unknown"])

            with self.assertRaisesRegex(ValueError, "unknown study timing marker"):
                read_phase_totals(phases)



    def test_seed_smoke_checks_the_captured_arm_log(self):
        with tempfile.TemporaryDirectory(prefix="issue-780-smoke-test-") as directory:
            root = Path(directory)
            fixture = root / "fixture"
            subprocess.run(["git", "init", "--quiet", str(fixture)], check=True, timeout=10)
            subprocess.run(
                ["git", "-C", str(fixture), "-c", "user.name=Fixture", "-c", "user.email=fixture@example.test",
                 "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", "commit", "--quiet", "--allow-empty",
                 "-m", "Timing smoke test fixture"],
                check=True, timeout=10,
            )
            study = root / "control" / ".github" / "studies" / "issue-780"
            study.mkdir(parents=True)
            for file_name in ("verify-timing.sh", "timing.py"):
                shutil.copyfile(STUDY_DIRECTORY / file_name, study / file_name)
            (study / "arm.sh").write_text(
                """set -euo pipefail
test "$1" = timing-smoke
test "$ARM" = candidate
test "$PAIR" = 0
git -C "$GITHUB_WORKSPACE/subject" rev-parse --verify HEAD
cd "$(dirname "$0")"
cat stdout
mkdir "$RUNNER_TEMP/study"
cp captured "$RUNNER_TEMP/study/phases"
""",
                encoding="utf-8",
            )
            marker_ids = sorted(EXPECTED_MARKER_IDS)
            write_markers(study / "stdout", marker_ids)
            command = ["bash", str(study / "verify-timing.sh"), str(fixture)]
            write_markers(study / "captured", marker_ids)
            passed = subprocess.run(command, capture_output=True, text=True, timeout=10)
            self.assertEqual(0, passed.returncode, passed.stderr)
            self.assertIn("'planner': 8.75", passed.stdout)

            write_markers(study / "captured", [marker for marker in marker_ids if not marker.startswith("planner.verify.")])
            failed = subprocess.run(command, capture_output=True, text=True, timeout=10)
            self.assertNotEqual(0, failed.returncode)
            self.assertIn("ASEVD_STUDY planner.verify.resolve", failed.stdout)
            self.assertIn("missing study timing markers: planner.verify.replan, planner.verify.resolve", failed.stderr)


if __name__ == "__main__":
    unittest.main(verbosity=2)
