"""Regression tests for bootstrapping the historical Config compatibility archive."""

import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch


VERIFIER = Path(__file__).resolve().parents[2] / "scripts" / "verify-config-compatibility.sh"
PACKAGE_INVENTORY = VERIFIER.parents[1] / "tests" / "config-key-compatibility" / "package-family.tsv"
RESTORE_REACHED = 23


def git(repository, *arguments):
    return subprocess.check_output(
        [
            "git", "-c", "user.name=Fixture Test", "-c", "user.email=test@example.invalid",
            "-c", "commit.gpgsign=false", *arguments,
        ],
        cwd=repository, text=True, stderr=subprocess.PIPE, timeout=30,
    ).strip()


@unittest.skipUnless(os.name == "posix" and shutil.which("bash") and shutil.which("git"),
                     "Requires POSIX Git and Bash")
class CompatibilityArchiveTests(unittest.TestCase):
    def test_fresh_archive_fetches_baseline_missing_from_branch_history(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            upstream = root / "upstream"
            upstream.mkdir()
            git(upstream, "init", "--quiet", "--object-format=sha1")
            tree = git(upstream, "write-tree")
            pin = git(upstream, "commit-tree", tree, "-m", "Historical baseline")
            git(upstream, "commit", "--quiet", "--allow-empty", "--no-gpg-sign", "-m", "Current source")
            self.assertEqual("", git(upstream, "for-each-ref", "--contains", pin))

            tools = root / "tools"
            tools.mkdir()
            dotnet = tools / "dotnet"
            # Stop at the first restore so the test exercises real Git without building packages.
            dotnet.write_text(f"#!/bin/bash\n[[ $1 == restore ]] && exit {RESTORE_REACHED}\nexit 1\n", encoding="utf-8")
            dotnet.chmod(0o700)
            # A caller can already have selected an SDK. This test must always stop at the restore stub.
            with patch.dict(os.environ, {"DOTNET_HOST_PATH": str(root / "ambient-sdk" / "dotnet")}):
                environment = {
                    **os.environ,
                    "PATH": f"{tools}{os.pathsep}{os.environ['PATH']}",
                    "DOTNET_HOST_PATH": str(dotnet),
                    "NUGET_HTTP_CACHE_PATH": str(root / "http-cache"),
                }

            for local_pin in (True, False):
                with self.subTest(local_pin=local_pin):
                    source = root / ("source-with-pin" if local_pin else "source-without-pin")
                    git(root, "clone", "--quiet", "--no-local", str(upstream), str(source))
                    git(source, "remote", "set-url", "origin", "../upstream")
                    if local_pin:
                        git(source, "fetch", "--no-tags", "origin", pin)
                        git(source, "remote", "remove", "origin")

                    scripts = source / "scripts"
                    scripts.mkdir()
                    verifier = scripts / VERIFIER.name
                    shutil.copyfile(VERIFIER, verifier)
                    fixture = source / "tests" / "config-key-compatibility"
                    overlay = fixture / "old-build"
                    overlay.mkdir(parents=True)
                    (fixture / "baseline-commit.txt").write_text(f"{pin}\n", encoding="utf-8")
                    shutil.copyfile(PACKAGE_INVENTORY, fixture / PACKAGE_INVENTORY.name)
                    (overlay / "Directory.Build.targets").write_text("<Project />\n", encoding="utf-8")

                    archive = source / "archive"
                    result = subprocess.run(
                        ["bash", str(verifier), "--archive", "archive", "--packages", "packages", "--fixtures", "fixtures"],
                        cwd=source, env=environment, capture_output=True, text=True, timeout=30,
                    )
                    self.assertEqual(RESTORE_REACHED, result.returncode, result.stdout + result.stderr)
                    self.assertEqual(pin, git(archive, "rev-parse", "HEAD"))
