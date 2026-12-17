"""Git source checks remain effective when run with Python optimization."""
from pathlib import Path
import json
import os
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
            source.chmod(0o644)
            executable = repository / "executable"
            executable.write_bytes(b"tracked executable")
            executable.chmod(0o755)
            hooks = root / "empty-hooks"
            hooks.mkdir()
            environment = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
            environment.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull)

            def git(*args):
                return subprocess.check_output(["git", "-c", "core.hooksPath=" + str(hooks), *args],
                    cwd=repository, env=environment, timeout=10).decode().strip()

            git("init", "-q", "--object-format=sha1")
            git("add", "sample", "executable")
            git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                "commit", "--no-gpg-sign", "-qm", "fixture")
            head = git("rev-parse", "HEAD")

            def capture(revision, *args):
                return subprocess.run([sys.executable, "-B", "-O", Path(__file__).with_name("capture-source.py").resolve(),
                                       revision, receipt, *args], cwd=repository, env=environment,
                                      timeout=15, capture_output=True)

            def rejected(result, category):
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(category, result.stderr)

            capture(head).check_returncode()
            capture(head, "--verify").check_returncode()
            valid = receipt.read_bytes()
            receipt.write_text(json.dumps(json.loads(valid), indent=2))
            capture(head, "--verify").check_returncode()
            rejected(capture("0" * 40, "--verify"), b"source-revision")
            receipt.write_bytes(b'{"schema":"wrong",' + valid[1:])
            rejected(capture(head, "--verify"), b"duplicate-json-member")
            receipt.write_bytes(b"{}")
            rejected(capture(head, "--verify"), b"source-receipt")
            receipt.write_bytes(valid)
            source.chmod(0o600)
            rejected(capture(head, "--verify"), b"source-mode")
            source.chmod(0o644)
            executable.chmod(0o700)
            rejected(capture(head, "--verify"), b"source-mode")
            executable.chmod(0o755)
            source.write_bytes(b"dirty")
            rejected(capture(head, "--verify"), b"source-not-clean")
