"""Exercise the actual CI mirror preflight on ordinary files; no APT/native credit."""

import os
from pathlib import Path
import subprocess
import sys
import tempfile
import textwrap
import unittest

from . import REPOSITORY


WORKFLOW_ROOT = REPOSITORY / ".github/workflows"
WORKFLOWS = ("observation-worker.yml",)
AZURE = "http://azure.archive.ubuntu.com/ubuntu"
EC2 = "http://us-east-2.ec2.archive.ubuntu.com/ubuntu/"
EC2_MIRRORS = (EC2, "http://us-east-1.ec2.archive.ubuntu.com/ubuntu/",
               "http://us-west-2.ec2.archive.ubuntu.com/ubuntu/")
CANONICAL = "https://archive.ubuntu.com/ubuntu/"
SECURITY = "https://security.ubuntu.com/ubuntu/\tpriority:3\n"
BEGIN = "# BEGIN runtime mirror preflight"
END = "# END runtime mirror preflight"


def extract_mirror_preflight(source):
    lines = source.splitlines(keepends=True)
    starts = [index for index, line in enumerate(lines) if line.strip() == BEGIN]
    ends = [index for index, line in enumerate(lines) if line.strip() == END]
    if len(starts) != 1 or len(ends) != 1 or ends[0] <= starts[0]:
        raise ValueError("Expected one ordered runtime mirror preflight marker pair.")
    return textwrap.dedent("".join(lines[starts[0] + 1:ends[0]]))


def mirror_preflight(workflow):
    return extract_mirror_preflight((WORKFLOW_ROOT / workflow).read_text())


class MirrorExtractionControls(unittest.TestCase):
    def test_extraction_preserves_nested_shell_indentation(self):
        source = ("    " + BEGIN + "\n"
                  "      if true; then\n"
                  "        printf 'ok\\n'\n"
                  "      fi\n"
                  "    " + END + "\n")
        self.assertEqual("if true; then\n  printf 'ok\\n'\nfi\n", extract_mirror_preflight(source))

    def test_extraction_rejects_missing_duplicate_or_reversed_markers(self):
        for source in (BEGIN, END, BEGIN + "\n" + BEGIN + "\n" + END, END + "\n" + BEGIN):
            with self.subTest(source=source), self.assertRaises(ValueError):
                extract_mirror_preflight(source)


@unittest.skipUnless(sys.platform in ("linux", "darwin"), "Mirror fixtures require Bash and sed")
class RuntimeMirrorControls(unittest.TestCase):
    def run_preflight(self, workflow, mirrors, *, omit_rewrite=False):
        temporary = tempfile.TemporaryDirectory(prefix="c1-runtime-mirrors-")
        self.addCleanup(temporary.cleanup)
        root = Path(temporary.name)
        target = root / "apt-mirrors.txt"
        target.write_text(mirrors)
        evidence = root / "evidence"
        evidence.mkdir()
        # Only replace the fixed system path; execute the workflow's original
        # cp/grep/sed commands. The sudo function avoids needing root in this test.
        script = mirror_preflight(workflow).replace(
            "/etc/apt/apt-mirrors.txt", '"$RUNTIME_MIRROR_FIXTURE"')
        if omit_rewrite:
            sudo = 'sudo() { test "$1" = --non-interactive; return 0; }\n'
        elif sys.platform == "darwin":
            # BSD sed spells GNU's in-place and extended-regexp options differently.
            # Run the same expression and file through the host's real sed.
            sudo = '''sudo() {
  test "$1" = --non-interactive || return 1; shift
  test "$1" = sed || return 1; shift
  test "$1" = --in-place || return 1; shift
  test "$1" = --regexp-extended || return 1; shift
  command sed -E -i '' "$@"
}
'''
        else:
            sudo = 'sudo() { test "$1" = --non-interactive || return 1; shift; "$@"; }\n'
        result = subprocess.run(
            ["/bin/bash", "--noprofile", "--norc", "-c",
             'set -euo pipefail\n' + sudo
             + script + '\nprintf done > "$C1_EVIDENCE/preflight-completed"\n'],
            env=dict(os.environ, RUNTIME_MIRROR_FIXTURE=str(target), C1_EVIDENCE=str(evidence)),
            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=10)
        return result, target, evidence

    def test_observed_ec2_list_reaches_canonical_https_and_retains_both_snapshots(self):
        expected = CANONICAL + "\tpriority:1\n" + CANONICAL + "\tpriority:2\n" + SECURITY
        for workflow in WORKFLOWS:
            for mirror in EC2_MIRRORS:
                with self.subTest(workflow=workflow, mirror=mirror):
                    mirrors = mirror + "\tpriority:1\n" + CANONICAL + "\tpriority:2\n" + SECURITY
                    result, target, evidence = self.run_preflight(workflow, mirrors)
                    self.assertEqual(0, result.returncode, result.stderr.decode())
                    self.assertEqual(mirrors, (evidence / "runtime-mirrors-before.txt").read_text())
                    self.assertEqual(expected, target.read_text())
                    self.assertEqual(expected, (evidence / "runtime-mirrors-after.txt").read_text())
                    self.assertEqual("done", (evidence / "preflight-completed").read_text())

    def test_azure_input_preserves_prior_supported_behavior_and_https_fallbacks(self):
        mirrors = AZURE + "\tpriority:1\n" + CANONICAL + "\tpriority:2\n" + SECURITY
        for workflow in WORKFLOWS:
            with self.subTest(workflow=workflow):
                result, target, evidence = self.run_preflight(workflow, mirrors)
                self.assertEqual(0, result.returncode, result.stderr.decode())
                self.assertNotIn("http://", target.read_text())
                self.assertIn(SECURITY, target.read_text())
                self.assertEqual(target.read_bytes(), (evidence / "runtime-mirrors-after.txt").read_bytes())

    def test_both_known_mirrors_are_rewritten_without_changing_priorities(self):
        mirrors = AZURE + "\tpriority:1\n" + EC2 + "\tpriority:2\n" + SECURITY
        expected = CANONICAL.rstrip("/") + "\tpriority:1\n" + CANONICAL + "\tpriority:2\n" + SECURITY
        for workflow in WORKFLOWS:
            with self.subTest(workflow=workflow):
                result, target, _ = self.run_preflight(workflow, mirrors)
                self.assertEqual(0, result.returncode, result.stderr.decode())
                self.assertEqual(expected, target.read_text())

    def test_optional_slash_at_end_of_entry_is_preserved(self):
        for workflow in WORKFLOWS:
            for mirror, expected in ((AZURE, CANONICAL.rstrip("/")), (EC2, CANONICAL)):
                with self.subTest(workflow=workflow, mirror=mirror):
                    result, target, _ = self.run_preflight(workflow, mirror + "\n")
                    self.assertEqual(0, result.returncode, result.stderr.decode())
                    self.assertEqual(expected + "\n", target.read_text())

    def test_mixed_known_and_malformed_entries_are_not_partially_rewritten(self):
        invalid_entries = (
            AZURE + "/extra", AZURE + "-mirror",
            EC2.rstrip("/") + "/extra", EC2.rstrip("/") + "-mirror",
            "http://azureXarchive.ubuntu.com/ubuntu",
            "http://azure.archive.ubuntuXcom/ubuntu",
            "http://us-east-2Xec2.archive.ubuntu.com/ubuntu/",
            "http://us-east-3.ec2.archive.ubuntu.com/ubuntu/",
            "http://us-west-2.ec2.archive.ubuntu.com.evil/ubuntu/",
        )
        for workflow in WORKFLOWS:
            for invalid in invalid_entries:
                with self.subTest(workflow=workflow, invalid=invalid):
                    mirrors = EC2 + "\tpriority:1\n" + invalid + "\tpriority:2\n" + SECURITY
                    result, target, evidence = self.run_preflight(workflow, mirrors)
                    expected = CANONICAL + "\tpriority:1\n" + invalid + "\tpriority:2\n" + SECURITY
                    self.assertNotEqual(0, result.returncode)
                    self.assertIn(b"runtime-mirror-selection-rejected", result.stderr)
                    self.assertEqual(mirrors, (evidence / "runtime-mirrors-before.txt").read_text())
                    self.assertEqual(expected, target.read_text())
                    self.assertEqual(expected, (evidence / "runtime-mirrors-after.txt").read_text())
                    self.assertFalse((evidence / "preflight-completed").exists())

    def test_unexpected_http_schemes_are_never_rewritten(self):
        for workflow in WORKFLOWS:
            for scheme in ("HTTP", "hTtP"):
                invalid = AZURE.replace("http", scheme, 1)
                with self.subTest(workflow=workflow, scheme=scheme):
                    mirrors = EC2 + "\tpriority:1\n" + invalid + "\tpriority:2\n" + SECURITY
                    result, target, evidence = self.run_preflight(workflow, mirrors)
                    expected = CANONICAL + "\tpriority:1\n" + invalid + "\tpriority:2\n" + SECURITY
                    self.assertNotEqual(0, result.returncode)
                    self.assertIn(b"runtime-mirror-selection-rejected", result.stderr)
                    self.assertEqual(expected, target.read_text())
                    self.assertEqual(expected, (evidence / "runtime-mirrors-after.txt").read_text())
                    self.assertFalse((evidence / "preflight-completed").exists())

    def test_canonical_https_pair_needs_no_rewrite(self):
        mirrors = CANONICAL + "\tpriority:2\n" + SECURITY
        for workflow in WORKFLOWS:
            result, target, evidence = self.run_preflight(workflow, mirrors)
            self.assertEqual(0, result.returncode, result.stderr.decode())
            self.assertEqual(mirrors, target.read_text())
            for phase in ("before", "after"):
                self.assertEqual(mirrors, (evidence / f"runtime-mirrors-{phase}.txt").read_text())

    def test_unknown_or_missing_expected_source_rejects_before_rewrite(self):
        for workflow in WORKFLOWS:
            for mirrors in ("", CANONICAL + "\n", "http://unknown.invalid/ubuntu/\n",
                            CANONICAL + "\n" + SECURITY + "https://unknown.invalid/ubuntu/\n",
                            CANONICAL + "\n" + SECURITY + "http://unknown.invalid/ubuntu/\n",
                            CANONICAL + "extra\n" + SECURITY,
                            EC2.replace("us-east-2", "us-west-1") + "\n",
                            EC2.replace("ubuntu/", "ubuntu/extra") + "\n"):
                with self.subTest(workflow=workflow, mirrors=mirrors):
                    result, target, evidence = self.run_preflight(workflow, mirrors)
                    self.assertNotEqual(0, result.returncode)
                    self.assertEqual(mirrors, target.read_text())
                    self.assertFalse((evidence / "runtime-mirrors-after.txt").exists())
                    self.assertFalse((evidence / "preflight-completed").exists())

    def test_unrelated_http_entry_cannot_survive_the_rewrite(self):
        for workflow in WORKFLOWS:
            for scheme in ("http", "HTTP", "hTtP"):
                unknown = scheme + "://unknown.invalid/ubuntu/"
                mirrors = EC2 + "\tpriority:1\n" + unknown + "\tpriority:2\n" + SECURITY
                with self.subTest(workflow=workflow, scheme=scheme):
                    result, target, evidence = self.run_preflight(workflow, mirrors)
                    self.assertNotEqual(0, result.returncode)
                    self.assertIn(b"runtime-mirror-selection-rejected", result.stderr)
                    self.assertIn(CANONICAL, target.read_text())
                    self.assertIn(unknown, target.read_text())
                    self.assertTrue((evidence / "runtime-mirrors-after.txt").is_file())
                    self.assertFalse((evidence / "preflight-completed").exists())

    def test_commented_known_url_cannot_authorize_an_unrelated_list(self):
        # A same-shape known URL in a comment cannot authorize an unrelated list.
        mirrors = "# " + AZURE + "\n" + SECURITY
        for workflow in WORKFLOWS:
            with self.subTest(workflow=workflow):
                result, target, evidence = self.run_preflight(workflow, mirrors)
                self.assertNotEqual(0, result.returncode)
                self.assertEqual(mirrors, target.read_text())
                self.assertFalse((evidence / "preflight-completed").exists())

    def test_noop_rewrite_cannot_pass_canonical_or_remaining_http_checks(self):
        for workflow in WORKFLOWS:
            for mirrors in (AZURE + "\n", EC2 + "\n" + CANONICAL + "\n"):
                with self.subTest(workflow=workflow, mirrors=mirrors):
                    result, target, evidence = self.run_preflight(workflow, mirrors, omit_rewrite=True)
                    self.assertNotEqual(0, result.returncode)
                    self.assertEqual(mirrors, target.read_text())
                    self.assertTrue((evidence / "runtime-mirrors-after.txt").is_file())
                    self.assertFalse((evidence / "preflight-completed").exists())


if __name__ == "__main__":
    unittest.main()
