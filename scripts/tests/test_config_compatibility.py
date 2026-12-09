"""Replay the Config compatibility verifier with an exact candidate package feed."""

import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


REPOSITORY = Path(__file__).resolve().parents[2]
VERIFIER = Path("scripts/verify-config-compatibility.sh")
FIXTURES = Path("tests/config-key-compatibility")


class ConfigCompatibilityTests(unittest.TestCase):
    @unittest.skipUnless(
        os.environ.get("APPSURFACE_CONFIG_COMPATIBILITY_CANDIDATE_FEED"),
        "Provide a packed Config candidate family to run the standalone replay.",
    )
    def test_reordered_inventory_and_explicit_dotnet_host(self):
        feed = Path(os.environ["APPSURFACE_CONFIG_COMPATIBILITY_CANDIDATE_FEED"]).resolve(strict=True)
        selected_dotnet = shutil.which(os.environ.get("DOTNET_HOST_PATH") or "dotnet")
        self.assertIsNotNone(selected_dotnet)
        selected_dotnet = str(Path(selected_dotnet).resolve(strict=True))

        with tempfile.TemporaryDirectory(prefix="appsurface-config-regression-") as temporary:
            run_root = Path(temporary).resolve()
            runner = run_root / "runner"
            (runner / VERIFIER.parent).mkdir(parents=True)
            shutil.copyfile(REPOSITORY / VERIFIER, runner / VERIFIER)
            shutil.copytree(REPOSITORY / FIXTURES, runner / FIXTURES, ignore=shutil.ignore_patterns("bin", "obj"))
            for name in ("global.json", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"):
                shutil.copyfile(REPOSITORY / name, runner / name)

            inventory = runner / FIXTURES / "package-family.tsv"
            rows = inventory.read_text(encoding="utf-8").splitlines()
            config_row = next(row for row in rows if row.startswith("ForgeTrust.AppSurface.Config\t"))
            rows.remove(config_row)
            inventory.write_text("\n".join([config_row, *rows]) + "\n", encoding="utf-8")

            fallback = run_root / "path-bin" / "dotnet"
            fallback.parent.mkdir()
            fallback.write_text("#!/bin/sh\necho 'Unexpected dotnet fallback through PATH' >&2\nexit 90\n", encoding="utf-8")
            fallback.chmod(0o755)
            env = {
                **os.environ,
                "DOTNET_HOST_PATH": selected_dotnet,
                "PATH": str(fallback.parent) + os.pathsep + os.environ["PATH"],
            }
            command = ["bash", str(runner / VERIFIER)]
            baseline = subprocess.check_output([*command, "--print-baseline-commit"], cwd=runner, text=True).strip()
            archive = run_root / "archive"
            subprocess.run(["git", "init", "--quiet", str(archive)], check=True)
            subprocess.run(
                ["git", "-C", str(archive), "fetch", "--quiet", "--no-tags", "--depth=1", str(REPOSITORY), baseline],
                check=True,
            )
            result = subprocess.run(
                [
                    *command,
                    "--archive", str(archive),
                    "--packages", str(run_root / "previous-packages"),
                    "--fixtures", str(run_root / "builds"),
                    "--candidate-packages", str(feed),
                ],
                cwd=runner,
                env=env,
                stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,
                text=True,
                timeout=300,
                check=False,
            )

        self.assertEqual(result.returncode, 0, result.stdout)
        self.assertIn("BASELINE PASS:", result.stdout)
        self.assertIn("MIXED FAMILY PASS:", result.stdout)
