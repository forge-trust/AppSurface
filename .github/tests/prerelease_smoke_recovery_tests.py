"""Run the read-only release recovery with local Git history and simulated Actions artifacts."""

import hashlib
import json
import os
import subprocess
import tempfile
import unittest
import zipfile
from pathlib import Path

from workflow_test_support import workflow_step_script


ROOT = Path(__file__).resolve().parents[2]
HELPER = ROOT / ".github/scripts/recover-prerelease-smoke.sh"
REPO = "forge-trust/AppSurface"
TAG = "v0.2.0-preview.16"


class PrereleaseRecoveryTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.env = dict(os.environ, GITHUB_WORKFLOW_REF=f"{REPO}/.github/workflows/release-publish.yml@refs/heads/main",
                        GITHUB_REF="refs/heads/main", GITHUB_REPOSITORY_ID="123", GITHUB_EVENT_NAME="workflow_dispatch",
                        RUNNER_TEMP=str(self.root), RUNNER_OS="Linux", GITHUB_STEP_SUMMARY=str(self.root / "summary"),
                        GH_TOKEN="fixture", PATH=f"{self.root}{os.pathsep}{os.environ['PATH']}")
        self.checkout = self.root / "checkout"
        self.checkout.mkdir()

        def git(*args):
            return subprocess.check_output(["git", "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                                            *args], cwd=self.checkout, text=True).strip()

        git("init", "-q")
        git("commit", "-qm", "tagged revision", "--allow-empty")
        self.sha = git("rev-parse", "HEAD")
        git("commit", "-qm", "fixed verifier", "--allow-empty")
        self.env["SOURCE"] = self.sha
        self.run_info = dict(repository=dict(full_name=REPO), head_repository=dict(full_name=REPO),
                             path=".github/workflows/nuget-prerelease-publish.yml", event="push", head_branch=TAG,
                             head_sha=self.sha, run_attempt=1, status="completed", conclusion="failure")
        self.jobs = [dict(name="publish-nuget", conclusion="success",
                          steps=[dict(name="Publish packages to NuGet", conclusion="success")]),
                     dict(name="smoke-install", conclusion="failure",
                          steps=[dict(name="Smoke install published packages", conclusion="failure")])]
        self.start = dict(schema="appsurface-tailwind-publication-start-v2", repositoryId="123", producerRunId="42",
                          producerAttempt="1", sourceCommit=self.sha, packageVersion=TAG[1:], producerArtifactId="3",
                          artifactManifestSha256=hashlib.sha256(b"approved").hexdigest())
        self.tool("gh", """
[[ "$1" == api ]]
case "$*" in
  */runs/42/attempts/1) cat "$RUNNER_TEMP/attempt" ;;
  */runs/42/attempts/1/jobs*) cat "$RUNNER_TEMP/jobs" ;;
  *--paginate*/runs/42/artifacts*) cat "$RUNNER_TEMP/list" ;;
  */artifacts/[123]/zip) cat "$RUNNER_TEMP/$(basename "$(dirname "$2")").zip" ;;
  *) exit 99 ;;
esac
""")
        self.tool("dotnet", """
[[ -z "${GH_TOKEN:-}" ]]
case "$1" in
  restore|build) exit 0 ;;
  run) ;;
  *) exit 93 ;;
esac
source_root="$RUNNER_TEMP/prerelease-recovery/source"
[[ "$(git -C "$source_root" rev-parse HEAD)" == "$SOURCE" && "$*" == *"--repo-root $source_root"* ]]
case "$*" in
  *"verify-preflight-artifact --mode promote"*"--source-commit $SOURCE --run-id 42 --artifact-id 3"*)
    echo promoted > "$RUNNER_TEMP/calls" ;;
  *"smoke-install "*"--preflight-source-commit $SOURCE --preflight-run-id 42 --preflight-artifact-id 3"*)
    echo smoke >> "$RUNNER_TEMP/calls"
    [[ -z "${FAIL_SMOKE:-}" ]] || exit 91
    smoke="$RUNNER_TEMP/prerelease-recovery/smoke"
    mkdir "$smoke"
    for file in durable-template-public-replay.json preflight-published.receipt.json preflight-published.receipt.json.carrier.json; do
      echo proof > "$smoke/$file"
    done ;;
  *) exit 92 ;;
esac
""")

    def tool(self, name, script):
        path = self.root / name
        path.write_text("#!/bin/bash\nset -euo pipefail\n" + script)
        path.chmod(0o700)

    def verify(self, *, corrupt=False):
        (self.root / "attempt").write_text(json.dumps(self.run_info))
        (self.root / "jobs").write_text(json.dumps(dict(total_count=len(self.jobs), jobs=self.jobs)))
        rows = []
        for index, (name, file, content) in enumerate([
            ("publication-start-42", "publication-start-receipt.json", json.dumps(self.start)),
            ("appsurface-prerelease-preflight-proof-42-1", "package-artifact-manifest.json", "approved"),
            ("appsurface-prerelease-packages-42", "package-artifact-manifest.unapproved.json", "producer"),
        ], 1):
            path = self.root / f"{index}.zip"
            with zipfile.ZipFile(path, "w") as archive:
                archive.writestr(file, content)
            rows.append(dict(name=name, id=index, expired=False, workflow_run=dict(id=42, head_sha=self.sha),
                             digest="sha256:" + hashlib.sha256(path.read_bytes()).hexdigest()))
        if corrupt:
            (self.root / "3.zip").write_bytes(b"modified")
        (self.root / "list").write_text("\n".join(map(json.dumps, rows)))
        return subprocess.run(["bash", str(HELPER), "42", TAG, self.sha], env=self.env, cwd=self.checkout,
                              text=True, capture_output=True, check=False)

    def test_replay_uses_original_artifacts_and_tag_checkout_without_publishing(self):
        result = self.verify()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual((self.root / "calls").read_text().splitlines(), ["promoted", "smoke"])
        self.assertIn(self.sha, (self.root / "summary").read_text())

    def test_wrong_source(self):
        self.run_info["head_sha"] = "b" * 40
        self.assertNotEqual(self.verify().returncode, 0)

    def test_other_job_failure(self):
        self.jobs[0]["conclusion"] = "failure"
        self.assertNotEqual(self.verify().returncode, 0)

    def test_mismatched_producer(self):
        self.start["producerArtifactId"] = "4"
        self.assertNotEqual(self.verify().returncode, 0)
        self.assertFalse((self.root / "calls").exists())

    def test_invalid_download(self):
        self.assertNotEqual(self.verify(corrupt=True).returncode, 0)
        self.assertFalse((self.root / "calls").exists())

    def test_failed_smoke_blocks_publication(self):
        self.env["FAIL_SMOKE"] = "1"
        result = self.verify()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("public-feed smoke", result.stderr)
        self.assertFalse((self.root / "summary").exists())

    def test_release_inputs_are_optional_and_restricted_to_main(self):
        source = (ROOT / ".github/workflows/release-publish.yml").read_text()
        script = workflow_step_script(source, "Validate tag-bound release evidence")
        self.assertIn('"${recovery[@]}"', script)
        self.assertIn('recovery=(--recover-prerelease-run "$RECOVER_RUN")', script)
        self.assertIn('"$GITHUB_REF" == refs/heads/main && "$BASE_REF" == main', script)
        self.assertNotIn("id-token: write", source.split("  publish-docs-archive:")[0])


if __name__ == "__main__":
    unittest.main()
