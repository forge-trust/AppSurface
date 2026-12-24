# Release contract maintainer notes

This file lives under `.github/` on purpose so AppSurface Docs does not publish it as public documentation.

## `no-unreleased-entry` label

Use `no-unreleased-entry` only when a pull request does not belong in the public release story, such as:

- repository administration
- workflow-only cleanup
- maintainer ergonomics that do not affect adopters

Do not use it for package behavior, CLI behavior, examples, docs-facing behavior, or release policy changes.

## Deferred automation

The current workflow establishes the contracts that future release automation will consume:

- Conventional Commits PR titles
- one public unreleased proof artifact
- tagged release notes plus a compact changelog
- verified `.nupkg` artifacts from the manifest-backed package artifact workflow
- publishable .NET tool artifacts such as `ForgeTrust.AppSurface.Cli`

CLI docs that show `dnx`, `dotnet tool execute`, or `dotnet tool install` assume
either a NuGet-published package or an explicit local package source.
`ForgeTrust.AppSurface.Cli` is the public `appsurface` tool; RazorWire-specific
export workflows remain deferred to the separate `razorwire` tool.

Tracked follow-up: #161, "Automate coordinated monorepo releases from the public release contract".

## Release evidence bundle

Release preparation produces `releases/v{version}.evidence.json`, the release evidence bundle. This is repository release-artifact consistency evidence: it ties the release note, sidecar, release JSON, package release-note paths, optional docs archive catalog fields, and commit identity together for release-prep review and publish-time tag validation.

The release evidence bundle is not a GitHub artifact attestation. Keep `id-token: write` and `attestations: write` out of default release workflows unless an explicit future attestation mode is implemented and reviewed.

## Release-prep review boundary

Release preparation pull requests must include the four generated artifacts for
the prepared version: release note, sidecar, release manifest, and release
evidence bundle. They may also update an older generated release sidecar only
when carrying `redirect_aliases` forward to the new canonical release-candidate
note. Do not use that sidecar allowance for content edits, trust-bar edits, or
manifest/evidence rewrites from older releases.

## Release-prep bot authentication

The trusted `workflow_dispatch` job in
[`release-prep.yml`](./workflows/release-prep.yml) runs only when dispatched
from the protected `main` branch. Always select `main` as the dispatch ref,
even when preparing a maintained release branch. The `base-ref` input accepts
only `main` or a maintained `release/<major>.<minor>.<patch>` branch. Protect
those branches before enabling Release Prep: they are the trusted source of
the release tooling the workflow executes. The first job uses a read-only
`GITHUB_TOKEN` only to check out and fetch that base, without persisting
credentials. It prepares the release commit, bundle, and report, then uploads
those files as the `release-prep` artifact. Before it runs base-ref-controlled
release tooling, it verifies that the checkout is the current tip of the
selected base. That job never receives the organization-owned
`appsurface-release-bot` GitHub App credentials.

The `prepare` job explicitly sets
[`cache-mode: none`](https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-syntax#jobsjob_idcache-mode),
so GitHub's scoped cache token denies both restores and saves before any
base-ref-controlled tooling runs. Keep this restriction on the job: a read-only
`GITHUB_TOKEN`, omitted cache actions, or an `ACTIONS_CACHE_MODE` environment
variable does not remove the default cache-write capability of a
[`workflow_dispatch` run](https://docs.github.com/en/actions/reference/workflows-and-actions/dependency-caching#cache-access-for-low-trust-workflow-triggers).
Release preparation does not use a dependency cache; it passes the bundle and
report to the publishing job through the artifact upload and download steps.

The first `prepare` step, **Verify cache access is disabled**, prints the
runner-provided `ACTIONS_CACHE_MODE` and requires its value to be exactly `none`.
A missing, empty, or different value fails the job before checkout or release
tooling runs, so the publishing job cannot proceed. The guard explicitly uses
Bash and runs in the foreground; policy tests reject failure suppression and
environment overrides. Inspect this step in the next manually dispatched
Release Prep run for runtime confirmation. Do not set
`ACTIONS_CACHE_MODE` in workflow or job environment variables to satisfy the
assertion: it verifies the runner's effective mode; `cache-mode: none` remains
the control that restricts the token.

After that job succeeds, a separate fresh runner downloads only the bundle and
report. It does not check out or execute files from `base-ref`; before it reads
the App credentials, it fetches the selected protected base itself using its
read-only workflow token, requires the bundled release commit and manifest to
match that current base, rejects every changed path outside the
release-preparation allowlist, and requires every added or modified artifact to
be an ordinary Git file rather than a symlink or gitlink. Only then does it mint
a short-lived installation token to verify and fetch an existing
`release-bot/v<version>` branch, push the validated branch, and create or update
its release-preparation pull request. Before it updates that branch, it refuses
to overwrite a same-version branch that already backs an open pull request to a
different base. It does not use a personal access token.
This runner boundary prevents base-ref-controlled release tooling from
persisting command or environment state until the write token is present, and
prevents the token-bearing job from publishing arbitrary changes supplied by the
artifact. Using a GitHub App token for the write step also avoids the downstream
workflow behavior of pull requests created with `GITHUB_TOKEN`.

The generated `release-bot/v<version>` branch namespace is intentionally
separate from release source branches. A `release/*` branch-protection rule can
therefore protect maintained `release/<major>.<minor>.<patch>` bases without
matching the bot's pull-request branches. Keep the bot namespace unprotected
unless a later policy explicitly allows `appsurface-release-bot` to create and
update those branches; the pull request still targets a protected base branch.

Create the GitHub Actions environment named `release-prep` before enabling the
workflow. Set its **Deployment branches and tags** policy to **Selected
branches and tags** with the exact branch pattern `main`, and leave tags
disallowed. The separate token-publishing job sets `deployment: false`, so this
boundary protects the secret without adding deployment-history noise. Do not use
**Protected branches only** as a substitute: GitHub permits every branch when no
branch-protection rule exists. The environment rule is also what prevents an
API-dispatched workflow from another branch from reading the private key, even
if that branch changes its workflow file.

Install the App on **only** `forge-trust/AppSurface` with repository
permissions **Contents: read and write** and **Pull requests: read and write**.
Leave webhooks, user authorization, every organization permission, and every
other repository permission disabled. Do not grant a branch-protection bypass
for the bot namespace; the App should propose changes through pull requests,
not push directly to protected release sources.

Configure the App credentials before dispatching Release Prep:

- **Repository secret** `RELEASE_BOT_APP_CLIENT_ID`: the App's Client ID. This
  is an identifier, but it is intentionally stored as a secret so the workflow
  has one credential configuration boundary.
- **`release-prep` environment secret** `RELEASE_BOT_APP_PRIVATE_KEY`: the
  entire downloaded App private-key PEM, including its `BEGIN` and `END`
  lines. Move the key out of any repository or organization secret with this
  name before enabling the workflow; do not leave a duplicate outside the
  protected environment.

An organization secret is acceptable for `RELEASE_BOT_APP_CLIENT_ID` only when
its repository access list explicitly includes `forge-trust/AppSurface`. Do not
store the private key as an organization or repository secret. The workflow
validates both values without printing either, uses the pinned
[`actions/create-github-app-token`](https://github.com/actions/create-github-app-token)
action to mint the installation token, and revokes that token at the end of the
job. Rotate the private key by adding a replacement key, updating the repository
environment secret, proving one successful Release Prep run, and only then
deleting the old key in the GitHub App settings.

## Package artifact dry run

The pack-only release slice uses `packages/package-index.yml` as the single package
contract. Maintain `publish_decision`, `publish_reason`, and
`expected_dependency_package_ids` there instead of creating a second release package
list. Review [`packages/readiness.md`](../packages/readiness.md) before release
review when deciding whether package-index evidence is complete enough for the
package artifact workflow. That dashboard is generated maintainer evidence from
the package index, not live NuGet publish, artifact, or smoke-install status.

Run the package artifact verifier with an exact stable or prerelease version:

```bash
dotnet run --project tools/ForgeTrust.AppSurface.PackageIndex/ForgeTrust.AppSurface.PackageIndex.csproj -- \
  verify-packages \
  --package-version 0.0.0-ci.local \
  --artifacts-output artifacts/packages \
  --artifact-manifest artifacts/packages/package-artifact-manifest.json \
  --report artifacts/package-validation-report.md
```

The verifier restores and builds the solution once, packs manifest-selected packages
with `--no-restore --no-build`, inspects each `.nupkg`, and writes a markdown report.
It checks package metadata, expected same-version dependencies, first-party DLL
informational versions, .NET tool command settings, Tailwind main-package manifest
assets, and direct companion runtime binary payloads. It accepts stable and prerelease SemVer identities, and intentionally
rejects SemVer build metadata because NuGet strips build metadata from package
identity.

`verify-packages` is the primary package-proof path for the Tailwind delivery boundary.
It proves the main package contains its targets, task, notices, and pinned
`build/tailwind.release.json` while containing no native Tailwind runtime payload or
runtime-companion dependency. Retained direct companion packages are validated
separately for their intentional native payloads. Restore and build normally; the
obsolete `TailwindRuntimeBinaryResolutionEnabled` switch is not part of main-package
release validation. The workflow also runs
[`verify-tailwind-package-consumer.sh`](../scripts/verify-tailwind-package-consumer.sh)
against the freshly packed main package, proving default host-cache acquisition,
generated CSS, no companion restore edge, and no copied native executable in consumer
output. Both NuGet publication workflows call the reusable
[`tailwind-native-host-evidence.yml`](./workflows/tailwind-native-host-evidence.yml)
gate, which fails closed unless five actual configured hosts return tag-bound evidence
for the exact package version and Tailwind manifest. Repository administrators must
configure the protected `TAILWIND_NATIVE_HOST_RUNNERS` JSON variable described in the
[CI critical path](../eng/ci-critical-path.md#tailwind-host-scoped-cli-in-ci);
an unavailable host is a release failure, not a skipped proof or a cross-RID substitute.

Stable publishing is intentionally separate from prerelease publishing so the
environment protections, trusted-publishing policy, and smoke-install proof stay
auditable for the public stable line.

### Durable template candidate evidence

Every successful [Package Artifacts producer](./workflows/package-artifacts.yml) intentionally invokes the
[Durable template evidence workflow](./workflows/durable-template-evidence.yml), including pull requests, pushes to
`main`, and manual dispatch. Candidate validation must catch package and generated-consumer regressions before
publication, so it is not restricted to publishing runs. The workflow runs three native OS jobs plus the primed and
cold timing jobs; each timing job has a 100-minute outer bound. The cold job owns five isolated privileged Docker-in-Docker
daemons, one per sample, and removes them during cleanup without purging shared caches.

These jobs consume the producer's exact artifact ID, source commit and package version. Their receipts establish
candidate correctness and timing for that bundle; they do not publish packages or replace the separate public-feed,
human-adopter or release approvals described in the [Durable worker guide](../start-here/durable-worker.md#bounds-for-correctness-and-timing-evidence).

## Tailwind artifact provenance (issue #798)

For a coordinated plan containing Tailwind, the [provenance reference](../docs/tailwind-artifact-provenance.md) defines the required producer-to-push proof. The protected workflows implement that contract; the [PackageIndex maintainer guide](../tools/ForgeTrust.AppSurface.PackageIndex/README.md#tailwind-artifact-provenance-798) documents the typed CLI.

### Exact artifact transport for the manual rehearsal (#910)

The protected `package-artifacts` producer exports an unsigned v1 receipt only after its exact-ID upload and `validate-producer-binding` succeed. The nonpublishing consumer checks that receipt against independent current workflow context, the exact artifact and attempt APIs, and the streamed archive digest before extraction; the existing Tailwind content validator still decides subject, manifest and package binding. Receipt/API/upload digest agreement is consistency within the guarded producer trust boundary, not an independent signature or producer authentication. The first new-mode hosted rehearsal remains required to establish real read-token access, storage behavior, resource fit and consumption of the verified bytes. The retained historical run/card and credential-free fixtures do not establish these outcomes.

For fixture verification, use the single [credential-free AcceptanceCard recipe](../docs/tailwind-artifact-provenance.md#exact-github-actions-artifact-transport-910) from a prepared .NET 10 checkout. It asserts the three outcomes: matching current-attempt evidence, stale attempt rejected before HTTP, and a changed archive byte rejected before extraction. Do not treat these tests as a hosted rehearsal or live-token check.

If a failed-jobs-only rerun carries forward an earlier producer receipt, the independent `github.run_attempt` check must refuse with [`artifact-attempt-mismatch`](../docs/tailwind-artifact-provenance.md#artifact-attempt-mismatch). Recovery instruction: **re-run all jobs so the producer emits a receipt for the current attempt.** This requires separate maintainer authorization; there is no automatic retry or candidate substitution. Before invocation, put work and final bundle output on the same volume: installation uses `Directory.Move` and has no cross-volume copy fallback. Reconcile only paths created by the failed invocation; do not remove pre-existing paths. The complete command, receipt schema, 23 refusal anchors, bounds and ownership rules are in the [canonical reference](../docs/tailwind-artifact-provenance.md#exact-github-actions-artifact-transport-910).

The producer validates the tag checkout, package plan and source; performs its local consumer proof; packs once; and uploads one immutable bundle containing `package-artifact-manifest.unapproved.json` v1 and `tailwind-proof-subject.json`. Both release callers pass `artifact_manifest_file: package-artifact-manifest.unapproved.json` to the [native workflow](./workflows/tailwind-native-host-evidence.yml); its default `package-artifact-manifest.json` preserves the manual Package Artifacts rehearsal layout. Native proof, subject mutation check and aggregate validation all use that explicitly selected basename without creating an alias or changing the frozen bundle. Only those two basenames are accepted. Its protected outputs are producer artifact ID and exact subject SHA-256. Native jobs download by that ID and use the action-returned download path; the same ID is passed into the verifier and written to each receipt. Do not select by latest artifact name, trust IDs/digests read from receipts, or repack after a successful producer upload.

The [PostgreSQL candidate proof](../tools/ForgeTrust.AppSurface.PackageIndex/README.md#durable-preflight-artifact-proof-845) retains a byte-identical approved manifest in a separate artifact. Protected publication validates that receipt and copies the approved manifest beside the downloaded bundle before consuming `package-artifact-manifest.json`. Native verification runs against the original unapproved inventory; it does not require publication approval or substitute the separately retained file. Correcting a workflow on `main` does not repair a pushed tag's workflow definition: GitHub reruns keep the [original SHA and ref](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/re-run-workflows-and-jobs). Preserve the tag and producer and use a separately reviewed recovery path or fix-forward release when the frozen definition itself is faulty.

The published smoke carrier reads library archives from the isolated restore cache and stages tool archives from
each fresh tool installation's SDK `.store` before applying the same candidate payload comparison. A successful tool
install does not populate the library cache; a missing archive there can otherwise be reported as a payload mismatch.
See the [tool archive contract](../tools/ForgeTrust.AppSurface.PackageIndex/README.md#durable-preflight-artifact-proof-845).
For an affected immutable tag, preserve the original producer and candidate receipt. Another rerun still uses the
tagged verifier. A verifier-only recovery requires a separately reviewed path that consumes those exact retained
artifacts and repeats the complete public proof; a local successful check alone does not satisfy the protected release
workflow gate. A published payload defect requires a new coordinated version.

The typed `verify-tailwind-consumer --mode release` proves actual restored archives and extracted payload against the producer bundle on exactly `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`, and `win-x64`. The producer's successful `net10.0` graph plus validated inventory freezes first-party membership (Core and Tailwind); assets metadata locates the selected packages, while direct archive SHA-512 and payload comparison prove bytes. Five successful v2 receipts (`appsurface-tailwind-native-host-proof-v2`) for one invocation are mandatory. Local mode and historical v1 receipts cannot satisfy this gate. If any host fails or only one matrix leg was rerun, rerun all five native jobs (or the full release workflow) so the aggregate contains one complete invocation, provided the frozen producer remains accessible. Do not use failed-jobs-only reruns to mix attempts. A GitHub full rerun can make prior-attempt artifacts inaccessible; verify the original producer artifact ID before retrying and stop if it disappears. A successful prior upload never authorizes repacking after that artifact is lost.

A manual dispatch of the [Package Artifacts workflow](./workflows/package-artifacts.yml) enables the release rehearsal on `main` by default. On a feature branch in the same repository, opt in with `release-rehearsal=true`. Supply an exact prerelease `package-version` in either case. The rehearsal uses the dispatch commit (`github.sha`). Replace the branch and version in this command with the intended candidate.

```bash
gh workflow run package-artifacts.yml \
  --repo forge-trust/AppSurface \
  --ref feature/docs-rehearsal \
  --field package-version=1.2.3-preview.1 \
  --field release-rehearsal=true
```

The [Tailwind native-host workflow](./workflows/tailwind-native-host-evidence.yml) must produce five successful v2 host proofs for `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64` and `win-x64`. The [Docs native-evidence workflow](./workflows/docs-native-evidence.yml) must prove all eight RIDs: `linux-arm`, `linux-arm64`, `linux-x64`, `osx-arm64`, `osx-x64`, `win-arm64`, `win-x64` and `win-x86`. It also proves the exact `linux-x64` to `win-x64` startup transfer. A missing host, invalid receipt, mismatched source or package version, or incorrect artifact digest blocks creation of the publication-start receipt. The separate Docs proof is downloaded by its immutable artifact ID and its SHA-256 is independently bound with that ID in the v2 publication-start receipt.

The [PackageIndex publication preflight](../tools/ForgeTrust.AppSurface.PackageIndex/README.md#docs-native-asset-release-proof) uses one publication-start receipt for the coordinated package set. Recording the Docs proof there lets preview and stable publishing verify the same evidence before requesting credentials and when recovering an interrupted publication. The Tailwind aggregate and its five-host contract retain their existing format.

Inspect the run artifacts produced by those linked workflows: the producer bundle `appsurface-package-artifacts-<run-id>-<attempt>`, Tailwind host proofs `tailwind-native-host-<run-id>-<invocation-id>-<rid>` and aggregate `tailwind-native-aggregate-<run-id>-<invocation-id>`, Docs proof `docs-native-proof-<run-id>-<attempt>`, and replay start receipt `rehearsal-publication-start-<run-id>-<attempt>`. The protected Tailwind subject-mutation check remains restricted to `main`; a feature-branch rehearsal collects native evidence without activating that check.

The [recording-publisher rehearsal test](../tools/ForgeTrust.AppSurface.PackageIndex.Tests/OriginalCandidatePublicationReplayTests.cs) revalidates the downloaded producer, five-host aggregate, Docs proof, uploaded start receipt and prepared package bytes on both attempts. It passes would-be NuGet commands only to a recording runner with a synthetic key. When the candidate is eligible to publish, the first Tailwind push is recorded as interrupted and the replay as a duplicate using the exact Durable template receipts. When a readiness blocker is present, the production publisher must report the recorded blocker before reading credentials or issuing any push commands. The workflow still validates the exact publication-start receipt twice. The test reads no release token and reaches no feed. Ordinary local test runs skip this artifact-dependent case.

Before requesting or reading NuGet credentials, publishing downloads the exact producer and successful aggregate by immutable IDs, runs `publish-preflight`, prepares isolated push inputs, and uploads or recovers the authoritative publication-start receipt. That receipt becomes authority only after upload succeeds and returns its artifact ID. The publisher validates it and the same evidence again before the first push, then rehashes each package file immediately before pushing. If a start receipt exists, recover its exact original producer and aggregate IDs first; a newer aggregate cannot replace them. If a push may have succeeded before its ledger update, treat the outcome as unknown until observed. `duplicate-reported` is not remote byte-equality evidence.

Upload producer, host evidence, aggregate, start receipt and ledger using the validated configured `github.retention_days`; do not invent a shorter override or promise unsupported minimum days. Include the actual earliest expiry among required original artifacts and the remaining workflow rerun eligibility in diagnostics. GitHub permits reruns for 30 days and up to 50 reruns, so the supported same-run deadline is the earlier of required-artifact expiry and the 30-day run window; report remaining reruns too. Retaining artifacts longer does not extend the rerun window. A new producer requires new five-host proofs; an unchanged original producer may be reused for full native rerun, and a successful aggregate may be reused for publish-only retry. Once start receipt exists, its original IDs govern.

If a source-CI gate skips the producer and publisher before either job starts, GitHub records each as a completed `skipped` job with no steps. The artifact resolver accepts that exact history as proof that neither upload ran on a later full rerun. A cancelled, incomplete, or otherwise missing upload-step history remains unknown and blocks repacking.

If the original producer, aggregate or start receipt is expired, missing, unreadable, duplicated, or its run history is unknown, stop same-run recovery. Never create a replacement bundle under the original receipt or infer that no push happened from missing history. Follow the existing fix-forward/abandonment policy; content defects after any coordinated package is accepted require a new version. Preserve all available failed-host diagnostics. See the reference's [failure and recovery table](../docs/tailwind-artifact-provenance.md#failure-and-recovery) before acting.

## Protected NuGet stable publish

The stable publish slice lives in `.github/workflows/nuget-stable-publish.yml`.
It has no `pull_request`, `pull_request_target`, or `workflow_dispatch` entry
point. It runs only when the main repository receives an annotated stable tag
that matches:

```text
v<major>.<minor>.<patch>
```

On main, the stable workflow treats `main` as the source base. It force-fetches
the exact remote tag ref, resolves annotated tags to the tagged commit with
`refs/tags/<tag>^{commit}`, verifies that commit is reachable from
`origin/main`, and then checks that `build.yml` and `package-gate.yml` have
successful completed runs for that exact commit on `main` before any protected
publish job can start. Maintained release branches should backport the workflow
and set `STABLE_BASE_REF` to that release branch, such as `release/0.1.0`.

Before creating the stable tag, create the GitHub environments used by the
workflow. Create `nuget-stable` with required reviewers and prevent self-review
enabled. Create `nuget-stable-smoke` with a 25-minute wait timer and no required
reviewers so NuGet validation and indexing can settle before the smoke-install
runner starts. Add `NUGET_USER` as an environment or repository variable
containing the nuget.org profile name, not an email address. On nuget.org, add a
Trusted Publishing policy for the package owner with these GitHub Actions
details:

- Repository Owner: `forge-trust`
- Repository: `AppSurface`
- Workflow File: `nuget-stable-publish.yml`
- Environment: `nuget-stable`

NuGet's policy UI expects only the workflow file name, not the
`.github/workflows/` path. Keep the policy environment-scoped so a token
exchange is valid only after the GitHub environment approval gate has passed.
The workflow fails closed if `nuget-stable` is missing, has no required-reviewer
protection, or does not prevent self-review. It also fails closed if
`nuget-stable-smoke` is missing, lacks the 25-minute wait timer, or has required
reviewers configured.

Stable package proof uses the same artifact validation and smoke-install
contract as prerelease publishing, but with stable package identity:

```bash
dotnet run --project tools/ForgeTrust.AppSurface.PackageIndex/ForgeTrust.AppSurface.PackageIndex.csproj -- \
  verify-packages \
  --package-version 0.1.0 \
  --artifacts-output artifacts/packages \
  --artifact-manifest artifacts/packages/package-artifact-manifest.json \
  --report artifacts/packages/package-validation-report.md
```

The protected publish job downloads that exact artifact bundle and runs:

```bash
dotnet run --project tools/ForgeTrust.AppSurface.PackageIndex/ForgeTrust.AppSurface.PackageIndex.csproj -- \
  publish-stable \
  --artifacts-input artifacts/packages \
  --artifact-manifest artifacts/packages/package-artifact-manifest.json \
  --publish-log artifacts/packages/package-publish-log.md
```

Stable package versions are immutable once any package has been accepted by
NuGet. For transient NuGet or environment failures, re-run the failed workflow
with the same tag and package version; already published packages should become
`duplicate-reported`. For content or metadata defects after any stable package
is accepted, do not retag `v0.1.0`; fix forward with a new stable patch version.
Only dispatch `release-publish.yml` after `nuget-stable-publish.yml` has
published and smoke-installed successfully. For maintained release-branch
publishing, dispatch GitHub Release creation with the matching release branch as
`base-ref`, such as `release/0.1.0`.

## Protected NuGet prerelease publish

The prerelease publish slice lives in `.github/workflows/nuget-prerelease-publish.yml`.
It has no `pull_request`, `pull_request_target`, or `workflow_dispatch` entry point.
It runs only when the main repository receives an annotated prerelease tag that
matches:

```text
v<major>.<minor>.<patch>-<preview|alpha|beta|rc>.<positive-number>
```

Examples: `v0.4.0-preview.1`, `v0.4.0-rc.2`.

The workflow force-fetches the exact remote tag ref before validation, resolves
annotated tags to the tagged commit with `refs/tags/<tag>^{commit}`, verifies that
commit is reachable from `origin/main`, and then checks that `build.yml` and
`package-gate.yml` have successful completed runs for that exact commit before any
protected publish job can start.

Publishing is gated by the GitHub Environment named `nuget-prerelease` and by a
nuget.org Trusted Publishing policy. The publish job requests a short-lived NuGet
API key through GitHub Actions OIDC immediately before it runs
`publish-prerelease`; do not create or store a long-lived `NUGET_API_KEY` secret
at the repository, organization, or environment level.

Before creating the first prerelease tag, create the GitHub environments used by
the workflow. Create `nuget-prerelease` with required reviewers and prevent
self-review enabled. Create `nuget-prerelease-smoke` with a 25-minute wait timer
and no required reviewers so NuGet validation and indexing can settle before the
smoke-install runner starts. Add `NUGET_USER` as an environment or repository
variable containing the nuget.org profile name, not an email address. On
nuget.org, add a Trusted Publishing policy for the package owner with these
GitHub Actions details:

- Repository Owner: `forge-trust`
- Repository: `AppSurface`
- Workflow File: `nuget-prerelease-publish.yml`
- Environment: `nuget-prerelease`

NuGet's policy UI expects only the workflow file name, not the
`.github/workflows/` path. Keep the policy environment-scoped so a token exchange
is valid only after the GitHub environment approval gate has passed. The workflow
fails closed if `nuget-prerelease` is missing, has no required-reviewer
protection, or does not prevent self-review. It also fails closed if
`nuget-prerelease-smoke` is missing, lacks the 25-minute wait timer, or has
required reviewers configured.

The PackageIndex tool owns the package contract for the workflow:

```bash
dotnet run --project tools/ForgeTrust.AppSurface.PackageIndex/ForgeTrust.AppSurface.PackageIndex.csproj -- \
  verify
```

`verify` confirms both the adopter-facing package chooser and the maintainer
readiness dashboard are current. The readiness dashboard checks package-index
evidence such as release metadata, docs links, packability, tool command shape,
and expected first-party package dependencies before publish artifacts are built.

```bash
dotnet run --project tools/ForgeTrust.AppSurface.PackageIndex/ForgeTrust.AppSurface.PackageIndex.csproj -- \
  verify-packages \
  --package-version 0.4.0-preview.1 \
  --artifacts-output artifacts/packages \
  --artifact-manifest artifacts/packages/package-artifact-manifest.json \
  --report artifacts/packages/package-validation-report.md
```

`verify-packages` writes both the markdown validation report and
`package-artifact-manifest.json`. The JSON manifest records the package version,
manifest order, package id, project path, publish decision, artifact file name, tool
flag, declared tool command name for .NET tools, and SHA-512 hash for every
`publish` and `support_publish` package selected from `packages/package-index.yml`.
The `tool_command_name` value must be one file-name-safe command token, not a
path: no whitespace, path separators, reserved `.`/`..` segments, control
characters, trailing periods, Windows reserved device names or dotted aliases,
or Windows-invalid file-name characters.

The protected publish job downloads that exact artifact bundle and runs:

```bash
dotnet run --project tools/ForgeTrust.AppSurface.PackageIndex/ForgeTrust.AppSurface.PackageIndex.csproj -- \
  publish-prerelease \
  --artifacts-input artifacts/packages \
  --artifact-manifest artifacts/packages/package-artifact-manifest.json \
  --publish-log artifacts/packages/package-publish-log.md
```

`publish-prerelease` re-reads `packages/package-index.yml`, verifies that the JSON
artifact manifest exactly matches the current package plan and SHA-512 hashes, then
runs `dotnet nuget push --skip-duplicate` in manifest order. Captured publish
output is redacted before it is written to the uploaded ledger artifact, and the
ledger is rewritten after every package attempt so partial-publish evidence survives
later command failures. The publish ledger uses these statuses:

- `pushed`: NuGet accepted the package.
- `duplicate-reported`: `--skip-duplicate` reported that the package already exists.
- `failed`: the package push failed.
- `skipped-after-failure`: the package was not attempted because an earlier package
  failed.

Partial publish recovery uses the same tag and the same package version. Re-run the
failed workflow after fixing transient NuGet or environment problems. Already
published packages should become `duplicate-reported`, and the first package that
previously failed should be the first new `pushed` entry. Do not retag or create a
new package version for a transient partial publish.

Content or metadata defects require a new prerelease version. Once any package has
been accepted by NuGet, treat the entire coordinated package version as immutable.
Fix the defect in source, create the next prerelease tag, and let the workflow
publish the next package family.

After publishing, the workflow runs `smoke-install` from a fresh NuGet configuration
that clears inherited sources and points only at nuget.org. It restores all direct
non-tool `publish` packages from `packages/package-index.yml` in one aggregate
smoke project with a shared fresh `NUGET_PACKAGES` directory, isolated
`DOTNET_CLI_HOME`, and retry/backoff for NuGet indexing delay. This keeps the
post-publish check representative of user installs without multiplying restore
timeouts by the number of public library packages. Tool packages install with
`dotnet tool install --tool-path`, then the workflow resolves the declared
`tool_command_name` shim and runs `<command> --help`. The smoke job references
the `nuget-prerelease-smoke` environment, which must keep a 25-minute wait timer
so NuGet can finish validation and indexing before the runner starts. The job
sets a 70-minute timeout so the 25-minute environment wait still leaves up to
45 minutes for active smoke install work. The
smoke step fails if the installed command exits non-zero or if help output does
not identify the command users are expected to type.

### Recover a published prerelease

Check the original [prerelease workflow](./workflows/nuget-prerelease-publish.yml) and its publication
ledger first. After a successful push, **never rerun the publishing job to repair smoke**. Retry only
`smoke-install` for transient failures. Inspect the phase in its log and the
`durable-template-public-replay.json` receipt when the consumer proof started.

If the tagged verifier itself is defective, merge its repair and use the
[release recovery option](../tools/ForgeTrust.AppSurface.Release/README.md#recover-a-prerelease-smoke-failure)
while the original artifacts are retained. In [Release Publish](./workflows/release-publish.yml) select
`main`, specify the original version and annotated tag, leave the base at `main`, disable recommended
promotion and set `recover-prerelease-run` to the original run ID. This dispatch publishes the verified
docs and GitHub prerelease on success. It has no NuGet push step.

Recovery accepts only attempt one of a protected tag push with a successful NuGet publish step and
no other unsuccessful job besides the failed public smoke check. Keep the publication-start receipt,
producer bundle and candidate proof intact. Missing evidence or a failed replay stops publication.
The validation job retains the smoke report and available receipts in
`prerelease-smoke-recovery-<run>-<attempt>`. Confirm the [Pages catalog and exact tree](../guides/version-switching.md)
after deployment. A [main build](../CONTRIBUTING.md#documentation-publishing-and-recovery) exported before
the GitHub release became public may still carry an older catalog.
