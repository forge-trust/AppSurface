#!/usr/bin/env python3
"""Exercise the release docs installer from a checkout of an older tag."""

import os
import subprocess
import tempfile
import unittest
from pathlib import Path

from workflow_test_support import workflow_step_script


ROOT = Path(__file__).resolve().parents[2]
INSTALLER = Path(".github/scripts/setup-pinned-aspire-bundle.sh")
WORKFLOW = ROOT / ".github/workflows/release-publish.yml"


class ReleaseWorkflowTransportTests(unittest.TestCase):
    def test_tagged_checkout_uses_the_pinned_workflow_installer(self) -> None:
        script = workflow_step_script(WORKFLOW.read_text(encoding="utf-8"), "Prepare pinned Aspire CLI bundle")

        with tempfile.TemporaryDirectory(prefix="release-workflow-") as temporary:
            root = Path(temporary).resolve()
            env = dict(
                os.environ,
                GIT_CONFIG_GLOBAL=os.devnull,
                GIT_CONFIG_NOSYSTEM="1",
                GIT_TERMINAL_PROMPT="0",
                GIT_AUTHOR_NAME="Release Test",
                GIT_AUTHOR_EMAIL="release@example.invalid",
                GIT_COMMITTER_NAME="Release Test",
                GIT_COMMITTER_EMAIL="release@example.invalid",
            )

            def git(cwd: Path, *args: str, check: bool = True) -> subprocess.CompletedProcess[str]:
                return subprocess.run(
                    ["git", *args], cwd=cwd, env=env, check=check, capture_output=True, text=True, timeout=30,
                )

            upstream = root / "upstream"
            upstream.mkdir()
            git(upstream, "init", "-q")
            git(upstream, "commit", "-qm", "Tagged source", "--allow-empty")
            git(upstream, "tag", "v0.0.0")
            tagged_commit = git(upstream, "rev-parse", "HEAD").stdout.strip()

            installer = upstream / INSTALLER
            installer.parent.mkdir(parents=True)
            installer.write_text(
                'export FIXTURE_INSTALLER_SOURCE=workflow-commit\n' + (ROOT / INSTALLER).read_text(encoding="utf-8"),
                encoding="utf-8",
            )
            git(upstream, "add", INSTALLER.as_posix())
            git(upstream, "commit", "-qm", "Workflow revision with the installer")
            workflow_commit = git(upstream, "rev-parse", "HEAD").stdout.strip()
            installer.write_text("exit 91\n", encoding="utf-8")
            git(upstream, "commit", "-qam", "Later workflow revision")

            checkout = root / "checkout"
            git(root, "clone", "-q", "--depth=1", "--branch", "v0.0.0", upstream.as_uri(), str(checkout))
            self.assertFalse((checkout / INSTALLER).exists())
            self.assertNotEqual(git(checkout, "cat-file", "-e", f"{workflow_commit}^{{commit}}", check=False).returncode, 0)

            dnx_called = root / "dnx-called"
            dnx = root / "dnx"
            dnx.write_text(
                '#!/bin/bash\n'
                'printf "%s\\n" "$FIXTURE_INSTALLER_SOURCE" > "$FIXTURE_DNX_CALLED"\n'
                'exit "$FIXTURE_DNX_EXIT"\n',
                encoding="utf-8",
            )
            dnx.chmod(0o700)
            env.update(
                GITHUB_WORKFLOW_SHA=workflow_commit,
                PATH=f"{root}{os.pathsep}{env['PATH']}",
                FIXTURE_DNX_CALLED=str(dnx_called),
                FIXTURE_INSTALLER_SOURCE="",
            )

            for expected_exit in (0, 23):
                with self.subTest(installer_exit=expected_exit):
                    result = subprocess.run(
                        ["bash", "-c", script], cwd=checkout, capture_output=True, text=True, timeout=30,
                        env=dict(env, FIXTURE_DNX_EXIT=str(expected_exit)),
                    )
                    self.assertEqual(result.returncode, expected_exit, result.stderr)
                    self.assertTrue(dnx_called.is_file())
                    installer_source = dnx_called.read_text(encoding="utf-8")
                    dnx_called.unlink()
                    self.assertEqual(
                        installer_source, "workflow-commit\n",
                        "The release step did not execute the installer from the workflow commit.",
                    )
                    self.assertEqual(git(checkout, "rev-parse", "HEAD").stdout.strip(), tagged_commit)
                    self.assertEqual(git(checkout, "status", "--porcelain").stdout, "")


if __name__ == "__main__":
    unittest.main(verbosity=2)
