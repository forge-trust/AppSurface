"""Git source checks remain effective when run with Python optimization."""
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


class CaptureSourceTests(unittest.TestCase):
    def test_optimized_verifier_rejects_wrong_revision_tampering_and_dirty_tree(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            repository = root / "repo"
            repository.mkdir()
            receipt = root / "source.json"
            source = repository / "sample"
            source.write_bytes(b"tracked")

            def git(*args):
                return subprocess.check_output(["git", *args], cwd=repository, timeout=10).decode().strip()

            git("init", "-q")
            git("add", "sample")
            git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                "commit", "--no-gpg-sign", "-qm", "fixture")
            head = git("rev-parse", "HEAD")

            def capture(revision, *args):
                return subprocess.run([sys.executable, "-B", "-O", Path(__file__).with_name("capture-source.py").resolve(),
                                       revision, receipt, *args], cwd=repository, timeout=15, capture_output=True)

            capture(head).check_returncode()
            capture(head, "--verify").check_returncode()
            self.assertEqual(b"source-revision\n", capture("0" * 40, "--verify").stderr)
            receipt.write_bytes(b"{}")
            self.assertEqual(b"source-receipt\n", capture(head, "--verify").stderr)
            source.write_bytes(b"dirty")
            self.assertEqual(b"source-not-clean\n", capture(head, "--verify").stderr)
