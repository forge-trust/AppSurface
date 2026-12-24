#!/usr/bin/env bash
# Internal runner for ReleasePublishing. Validate the original push and repeat only
# public-feed verification. No publisher, write permission or NuGet credentials.
set -euo pipefail
phase="workflow identity"
trap 'echo "Prerelease recovery failed during $phase." >&2' ERR
run=$1
tag=$2
commit=$3
repo=forge-trust/AppSurface
[[ "$GITHUB_WORKFLOW_REF" == "$repo/.github/workflows/release-publish.yml@refs/heads/main" ]]
[[ "$GITHUB_EVENT_NAME" == workflow_dispatch && "$GITHUB_REF" == refs/heads/main && "$RUNNER_OS" == Linux ]]
[[ "$run" =~ ^[1-9][0-9]*$ && "$commit" =~ ^[0-9a-f]{40}$ && "$tag" =~ ^v[0-9]+\.[0-9]+\.[0-9]+-(preview|alpha|beta|rc)\.[1-9][0-9]*$ ]]
root="${RUNNER_TEMP:?}/prerelease-recovery"
mkdir "$root"
api="repos/$repo/actions"
original="$api/runs/$run"

phase="protected publish attempt"
gh api "$original/attempts/1" | jq -e --arg repo "$repo" --arg tag "$tag" --arg sha "$commit" '
  .repository.full_name == $repo and .head_repository.full_name == $repo and
  .path == ".github/workflows/nuget-prerelease-publish.yml" and .event == "push" and
  .head_branch == $tag and .head_sha == $sha and .run_attempt == 1 and
  .status == "completed" and .conclusion == "failure"' >/dev/null
gh api "$original/attempts/1/jobs?per_page=100" | jq -e '
  .total_count == (.jobs | length) and
  ([.jobs[] | select(.conclusion != "success") | .name] == ["smoke-install"]) and
  any(.jobs[]; .name == "publish-nuget" and .conclusion == "success" and
    any(.steps[]; .name == "Publish packages to NuGet" and .conclusion == "success")) and
  any(.jobs[]; .name == "smoke-install" and .conclusion == "failure" and
    any(.steps[]; .name == "Smoke install published packages" and .conclusion == "failure"))' >/dev/null

phase="retained artifacts"
gh api --paginate "$original/artifacts?per_page=100" --jq '.artifacts[]' > "$root/artifacts.jsonl"
download_artifact() {
  local name=$1 dest=$2 id digest
  id=$(jq -ser --arg name "$name" --arg run "$run" --arg sha "$commit" '
    map(select(.name == $name)) | select(length == 1) | .[0] |
    select(.expired == false and (.workflow_run.id | tostring) == $run and .workflow_run.head_sha == $sha) | .id' "$root/artifacts.jsonl")
  digest=$(jq -r --argjson id "$id" 'select(.id == $id) | .digest' "$root/artifacts.jsonl")
  [[ "$id" =~ ^[1-9][0-9]*$ && "$digest" =~ ^sha256:[0-9a-f]{64}$ ]]
  gh api "$api/artifacts/$id/zip" > "$dest.zip"
  [[ "$(sha256sum "$dest.zip" | cut -d ' ' -f1)" == "${digest#sha256:}" ]]
  mkdir "$dest"
  unzip -q "$dest.zip" -d "$dest"
  echo "$id" > "$dest.id"
}

download_artifact "publication-start-$run" "$root/start"
download_artifact "appsurface-prerelease-preflight-proof-$run-1" "$root/proof"
download_artifact "appsurface-prerelease-packages-$run" "$root/packages"
unset GH_TOKEN GITHUB_TOKEN
phase="publication receipt"
producer=$(cat "$root/packages.id")
manifest="$root/proof/package-artifact-manifest.json"
receipt="$root/proof/durable-preflight-candidate.receipt.json"
jq -e --arg run "$run" --arg sha "$commit" --arg version "${tag#v}" --arg id "$producer" \
  --arg repo "$GITHUB_REPOSITORY_ID" --arg digest "$(sha256sum "$manifest" | cut -d ' ' -f1)" '
  .schema == "appsurface-tailwind-publication-start-v2" and .repositoryId == $repo and
  .producerRunId == $run and .producerAttempt == "1" and .sourceCommit == $sha and
  .packageVersion == $version and .producerArtifactId == $id and .artifactManifestSha256 == $digest' \
  "$root/start/publication-start-receipt.json" >/dev/null

# Only the verifier comes from main. Keep the package plan, authored template,
# consumer fixtures and preflight scripts at the original, validated tag commit.
phase="candidate preflight"
git clone --quiet --shared --no-checkout . "$root/source"
git -C "$root/source" checkout --quiet --detach "$commit"
project=tools/ForgeTrust.AppSurface.PackageIndex/ForgeTrust.AppSurface.PackageIndex.csproj
dotnet restore "$project" --locked-mode
dotnet build "$project" --no-restore -c Release
verifier=(dotnet run --project "$project" -c Release --no-build --no-restore --)
"${verifier[@]}" verify-preflight-artifact --mode promote --repo-root "$root/source" \
  --artifact-dir "$root/packages" --artifact-manifest "$root/packages/package-artifact-manifest.unapproved.json" \
  --approved-manifest "$manifest" --receipt "$receipt" --source-commit "$commit" --run-id "$run" --artifact-id "$producer"

phase="public-feed smoke"
"${verifier[@]}" smoke-install --repo-root "$root/source" --artifacts-input "$root/packages" \
  --artifact-manifest "$root/packages/package-artifact-manifest.json" --smoke-work-dir "$root/smoke" \
  --smoke-report "$root/smoke/package-smoke-report.md" --preflight-source-commit "$commit" \
  --preflight-run-id "$run" --preflight-artifact-id "$producer" --preflight-candidate-receipt "$receipt"
for proof in durable-template-public-replay.json preflight-published.receipt.json preflight-published.receipt.json.carrier.json; do
  test -s "$root/smoke/$proof"
done
echo "Verified $tag at $commit from [protected run $run](https://github.com/$repo/actions/runs/$run), producer $producer, without a package push." >> "$GITHUB_STEP_SUMMARY"
