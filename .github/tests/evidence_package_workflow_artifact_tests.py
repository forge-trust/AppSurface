"""Verify the visible LikeC4 package proof uploads across package workflows."""

from fnmatch import fnmatchcase
from pathlib import Path
import unittest


WORKFLOWS = Path(__file__).resolve().parents[1] / "workflows"
REPORTS = ("docs-package-consumer-proof.likec4.md", "docs-package-consumer-proof.likec4.browser.trx")


def is_uploaded(path, patterns):
    included = False
    for pattern in patterns:
        if pattern.startswith("!"):
            if fnmatchcase(path, pattern[1:]):
                included = False
        elif fnmatchcase(path, pattern):
            included = True
    return included


class PackageWorkflowArtifactTests(unittest.TestCase):
    def test_diagnostics_upload_both_visible_likec4_proofs(self):
        for workflow in (
            "package-gate.yml",
            "package-artifacts.yml",
            "nuget-prerelease-publish.yml",
            "nuget-stable-publish.yml",
            "evidence-profile-replay.yml",
        ):
            with self.subTest(workflow=workflow):
                source = (WORKFLOWS / workflow).read_text()
                block = source.split("      - name: Upload package validation diagnostics\n", 1)[1]
                block = block.split("\n      - name:", 1)[0]
                prefix = (
                    "${{ runner.temp }}/package-evidence-*/package-checks/artifacts/"
                    if workflow in ("package-gate.yml", "evidence-profile-replay.yml")
                    else "${{ runner.temp }}/package-artifacts/"
                )
                path_block = block.split("          path: |\n", 1)[1]
                path_block = path_block.split("\n          if-no-files-found:", 1)[0]
                patterns = [line.strip() for line in path_block.splitlines()]
                self.assertIn(prefix + "docs-package-consumer-proof.likec4.*", patterns)
                for report in REPORTS:
                    self.assertTrue(is_uploaded(prefix + report, patterns), report)
                self.assertIn("        if: ${{ always() }}", block.splitlines())
                self.assertIn("          if-no-files-found: warn", block.splitlines())

    def test_report_matching_detects_either_missing_output(self):
        prefix = "artifacts/"
        for excluded in REPORTS:
            with self.subTest(excluded=excluded):
                patterns = [prefix + "docs-package-consumer-proof.likec4.*", "!" + prefix + excluded]
                self.assertFalse(is_uploaded(prefix + excluded, patterns))
                other = next(report for report in REPORTS if report != excluded)
                self.assertTrue(is_uploaded(prefix + other, patterns))


if __name__ == "__main__":
    unittest.main()
