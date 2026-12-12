# Tailwind artifact provenance (#798)

This is the operator and private-tool reference for the approved [#798 design](designs/issue-798-tailwind-artifact-provenance.md) and [implementation plan](plans/issue-798-tailwind-artifact-provenance.md). The flags, records and workflow behavior below describe the release provenance implementation. There is no consumer-facing package API change.

For the separate internal verifier and local PackageIndex replay, see [offline release artifact binding](../tools/ForgeTrust.AppSurface.ReleaseContracts/README.md#offline-release-artifact-binding).

## Exact GitHub Actions artifact transport (#910)

The internal `artifact-transport` mode is a maintainer-only, nonpublishing transport gate in the protected manual Tailwind rehearsal on `main`. Opt-in branch rehearsals retain the existing exact-ID download action and producer/content checks; they do not invoke this v1 transport gate. The rehearsal selects its producer directory from the triggering ref, so a failed `main` verification cannot fall back to the branch download. It verifies one artifact by exact ID and current run attempt before passing the extracted bundle to the existing producer-binding validator. It adds no public package API or dependency. This feature and its internal contract are documented in the [PackageIndex maintainer guide](../tools/ForgeTrust.AppSurface.PackageIndex/README.md#exact-artifact-transport-910) and wired only by the protected [Package Artifacts workflow](https://github.com/forge-trust/AppSurface/blob/3d1a69e1db4dfea8eacf4927e34e6440f9dde6f1/.github/workflows/package-artifacts.yml).

### Receipt and authority

The protected `package-artifacts` job emits exactly this v1 JSON object after successful upload and the existing `validate-producer-binding` step. The eleven properties are required, strings, duplicate-free and exact; IDs are canonical positive decimal strings, source is a full lowercase 40-character SHA, and `archiveSha256` is `sha256:` plus 64 lowercase hex characters.

```json
{
  "schema": "appsurface-github-actions-producer-receipt-v1",
  "repository": "owner/repository",
  "repositoryId": "123456",
  "workflowPath": ".github/workflows/package-artifacts.yml",
  "event": "workflow_dispatch",
  "producerJob": "package-artifacts",
  "runId": "123456789",
  "runAttempt": "1",
  "sourceCommit": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
  "artifactId": "987654321",
  "archiveSha256": "sha256:0000000000000000000000000000000000000000000000000000000000000000"
}
```

The named successful producer's protected job output is the receipt authority; independent repository, run, current attempt, source and exact artifact ID come from the consumer's guarded workflow context/output. The upload action supplies the artifact ID and archive digest. Missing or malformed upload outputs prevent receipt creation. The receipt is unsigned: its agreement with API metadata and a recomputed downloaded-byte digest is consistency within the trusted producer/workflow boundary, not an independent signature, attestation, or producer authentication. GitHub's artifact metadata does not contain a producing attempt; the exact-attempt run endpoint corroborates run context but does not independently bind the artifact to that attempt. A compromised authorized producer remains inside the trust boundary.

### Command and internal boundary

The protected caller supplies all twelve options explicitly; normal tool defaults cannot manufacture identity or paths for this mode:

```text
verify-tailwind-evidence --mode artifact-transport
  --repo-root <source checkout>
  --repository <owner/repository>
  --repository-id <expected numeric repository ID>
  --producer-run-id <current run ID>
  --producer-attempt <current attempt>
  --source-commit <expected source SHA>
  --producer-artifact-id <exact artifact ID>
  --producer-receipt <trusted receipt JSON file>
  --expected-subject-sha256 <protected subject SHA-256>
  --work-directory <fresh scratch directory>
  --artifacts-output <new verified bundle directory>
  --report-directory <fresh report directory>
```

`GH_TOKEN` is read once by the CLI boundary, must contain no whitespace or control characters, and is sent only on validated GitHub API requests. The internal `ArtifactExpectedContext` carries repository, repository ID, run ID, run attempt, source commit and artifact ID. `ProducerArtifactReceipt` carries the exact eleven fields above. `GitHubActionsArtifactVerifier.VerifyAsync(expected, receiptPath, token, scratchDirectory, cancellationToken)` validates the receipt before HTTP, calls only the direct artifact, exact-attempt and ZIP endpoints, and returns an owned `VerifiedArtifactArchive` only after streaming and hashing the bytes. The adapter takes ownership on success, checks the ZIP envelope and portable entry names/types, extracts within the entry/expanded-byte limits, and calls the existing `TailwindEvidenceWorkflow.ValidateProducerBindingAsync` for the actual subject, manifest and package checks. The validated subject attempt must independently equal the current attempt. The internal `ArtifactTransportException` exposes a stable code/operation and allowlisted context; its message is fixed and never copies caught exception text. Test seams are the injected `HttpMessageHandler`, `TimeProvider`, source-identity delegate and narrow filesystem operations. The internal budget-test constructor also accepts `Func<string, Stream>? archiveOutputFactory = null` for deterministic archive write/flush failures: it must create the supplied fresh owned ZIP path, write supplied bytes verbatim, and return a writable stream whose disposal belongs to the verifier. The default remains an exclusive asynchronous `FileStream` opened with `FileMode.CreateNew`; successful verification transfers the completed file path to the caller. Production defaults still use the real source stamp, validators, HTTP handler and filesystem; injected seams do not establish OS or hosted behavior.

The internal producer-content boundary is `TailwindProducerBindingRequest(RepositoryRoot, ArtifactsInputPath, ArtifactManifestPath, ProducerSubjectPath, ProducerArtifactId, ExpectedSubjectSha256, RepositoryId, ProducerRunId, SourceCommit)`. The CLI maps its parsed values once through `TailwindCommandOptions.CreateProducerBindingRequest`; the transport adapter constructs this request directly, without turning typed identity into command-line text. The typed `ValidateProducerBindingAsync(input, cancellationToken, sourceIdentity)` overload performs the source check before path normalization or content reads, then uses the same subject, manifest and package validator. It does not read credentials or infer producer authority. A null subject selects `tailwind-proof-subject.json` within the bundle. Optional `ReportDirectory`, `AggregateInput`, `AggregateArtifactId`, `ExpectedAggregateSha256`, `PublicationDirectory`, `PublicationStartReceipt` and `PublicationStartArtifactId` retain the legacy continuation mapping: absent locations use bundle/report-relative placeholders, the absent aggregate ID/digest remain `1`/all-zero SHA-256, and the absent start ID remains empty. These placeholders grant no publication authority; the publication boundary still validates the complete original evidence. Explicit publication/start paths remain unchanged, while bundle, manifest, aggregate and report paths retain their existing normalization. Attempt equality remains an independent adapter check on the validated subject, rather than a default synthesized by this request.

`TailwindSourceIdentity` owns one immutable eleven-path release-input policy, used for both the clean-checkout Git pathspecs and `IsRelevantInputPath(relativePath)` output confinement. The output predicate normalizes native directory separators and uses ordinal case-insensitive comparison on every filesystem, so a case alias cannot write into watched source inputs. It matches an exact input or its slash-delimited descendants, never a sibling sharing only the prefix. The clean-checkout Git pathspecs retain their original spelling and behavior. Pass a repository-relative path after resolving it against the checkout; this predicate does not replace path containment or link checks. Add a release input in this one policy so source validation and output exclusion continue to agree.

The adapter request shape is `TailwindArtifactTransportRequest(RepositoryRoot, Expected, ReceiptPath, ExpectedSubjectSha256, WorkDirectory, ArtifactsOutput, ReportDirectory, Token)`. Its result is `ArtifactTransportResult(Succeeded, Status, Code, NextAction, ReportWritten)`; it writes no console output, leaving the CLI to emit the fixed safe line. Success writes `verified-artifact.json` with schema `appsurface-github-actions-verified-artifact-v1`, all eleven receipt identity fields, verified `archiveSha256`, numeric `archiveBytes`, `status: succeeded` and `releaseEligible: false`. The core checks the artifact metadata digest against the receipt, then hashes the streamed raw archive and requires equality with both before handing off the ZIP. API calls are pinned to `X-GitHub-Api-Version: 2026-03-10`. The internal `GitHubActionsArtifactVerifier.ApiVersion` constant supplies both request headers and the API-version context in success/refusal summaries, so changing the pin cannot leave reports describing an older version. The pin is fixed by the verifier, never supplied by a receipt or per-run option. Metadata responses tolerate additive properties but require every contract field. A 403 with any `Retry-After` header, zero remaining quota, or a recognized bounded primary/secondary-limit response is rate-limited before generic permission classification. Storage redirects are manual, HTTPS-only, bounded, and receive no authorization, cookies or ambient credentials. The core defaults to a five-minute deadline and 30-second header/body-inactivity bounds; the adapter's outer five-minute deadline also covers extraction, source/content validation and installation, and distinguishes caller cancellation from elapsed budget. Core timeout scopes use the runtime's `CancellationTokenSource(timeout, TimeProvider)` and a separately disposed parent-token link; callbacks queued before disposal remain safe after a request or the overall operation completes.

### Limits, output eligibility and recovery

The mode uses a 16 MiB JSON limit and depth 64, a 1 GiB archive limit, at most 100,000 ZIP entries and 4 GiB expanded bytes, one five-minute overall deadline, 30-second response-header and stream-inactivity limits, six total HTTP sends and at most three HTTPS storage redirects. No list/search, retry, fallback candidate, receipt-provided URL or credential-bearing storage redirect is allowed. Archive digest verification precedes ZIP extraction. Preflight conservatively refuses any EOCD signature after the selected record, including one embedded in its comment, before `ZipArchive` can materialize entries from a different directory. Earlier signatures inside stored package data cannot win the backward search and remain allowed. Ordinary comments and unambiguous single-volume ZIP and ZIP64 remain supported. ZIP paths must be NFC portable relative names, at most 4,096 characters and 128 segments; traversal, rooted/backslash/colon paths, links, collisions, unsupported entries and corrupt archives are refused. Work, report and bundle paths must be fresh, disjoint, outside watched source inputs and free of link/reparse ancestors. The final bundle install uses same-volume `Directory.Move`, with no copy fallback. Configure work and output on the same volume before invocation; a cross-volume move fails as `artifact-output-failed`.

Reports use the existing `diagnostics.json` and `summary.md` shape with `stage: artifact-transport`, `releaseEligible: false`, a stable code, safe context, next action and this reference's code anchor. The adapter removes the invocation-owned scratch (including the ZIP) before atomically writing `verified-artifact.json` last. Eligibility requires both process exit 0 and a valid final marker; a leftover directory or report after a crash is not success. Cleanup is limited to paths created by this invocation, and a later cleanup/report error cannot replace the first typed failure. A failed-jobs-only rerun can retain the previous producer receipt, whose attempt then differs from the independent current attempt: stop and, only when separately authorized, **re-run all jobs so the producer emits a receipt for the current attempt**. Never substitute a candidate or silently retry. The first protected hosted rehearsal remains necessary to establish real `GITHUB_TOKEN` REST access, service/storage behavior, resource fit and downstream consumption. The retained historical evidence/card and local fixtures do not establish those facts; one successful rehearsal is a minimum evidence requirement, not a diagnosis of the earlier incident.

The credential-free acceptance card is a focused fixture test from a prepared .NET 10 checkout. It must report exactly three passing test cases: matching same-attempt evidence succeeds with a marker; an attempt-1 receipt under simulated current attempt 2 exits 1 with zero HTTP; and one changed archive byte exits 1 before extraction. These fixtures exercise the real adapter and binding validator through approved internal seams, but do not prove protected producer authority or hosted token capability.

```bash
dotnet restore tools/ForgeTrust.AppSurface.PackageIndex.Tests/ForgeTrust.AppSurface.PackageIndex.Tests.csproj --locked-mode
dotnet test tools/ForgeTrust.AppSurface.PackageIndex.Tests/ForgeTrust.AppSurface.PackageIndex.Tests.csproj -c Release --no-restore --filter 'FullyQualifiedName~TailwindArtifactTransportTests.AcceptanceCard'
```

### Refusal codes and recovery anchors

Every emitted code links to its corresponding section below. Correct only the named input or environment condition; preserve reports and original producer identity. Never copy raw exception text, response bodies, headers, signed URLs or query strings into reports or console output.

#### `artifact-input-invalid`
Correct the explicitly named option or provide missing authority; verify fresh, disjoint, unlinked paths before retry.

#### `artifact-receipt-invalid`
Obtain the exact receipt from the successful protected producer output; do not reconstruct or edit it.

#### `artifact-receipt-binding-mismatch`
Stop and reconcile the named receipt field against independent current workflow context; do not choose a different artifact.

#### `artifact-attempt-mismatch`
The receipt, API attempt or validated subject belongs to another attempt. For an authorized retry, re-run all jobs so the producer emits a receipt for the current attempt.

#### `artifact-repository-mismatch`
Stop if artifact/run repository or head repository differs from the guarded repository.

#### `artifact-run-mismatch`
Stop if returned run identity differs; retain the exact producer and investigate workflow output provenance.

#### `artifact-workflow-mismatch`
Stop if workflow path or event differs from the fixed protected rehearsal policy.

#### `artifact-source-mismatch`
Restore a clean source-stamped checkout matching the independently supplied commit; do not rewrite the receipt.

#### `artifact-not-found-or-inaccessible`
404 is intentionally ambiguous between missing and inaccessible. Check exact ID and retention/permissions without trying a name or substitute.

#### `artifact-expired`
The artifact is expired or API reports 410; same-identity recovery is unavailable. Follow separately reviewed fix-forward policy.

#### `artifact-permission-denied`
Check the protected workflow's read-only token permissions and exact repository scope; do not broaden credentials as an automatic retry.

#### `artifact-rate-limited`
Stop and follow the authorized run policy after rate-limit recovery; do not add verifier retries. Any `Retry-After` on 403 is rate-limit evidence.

#### `artifact-api-unavailable`
Preserve safe reports and investigate service/network availability before a separately authorized fresh full run.

#### `artifact-api-response-invalid`
Treat missing, malformed or unsupported required metadata as a refusal; preserve the response only through sanitized diagnostics.

#### `artifact-metadata-digest-mismatch`
API digest conflicts with the trusted upload output. Stop; do not repack or accept either value by preference.

#### `artifact-bytes-digest-mismatch`
Downloaded bytes differ from the expected archive digest. No extraction is eligible; preserve the receipt and report.

#### `artifact-download-failed`
Transfer was incomplete or failed. Do not resume or splice bytes; any retry requires a separately authorized full workflow attempt.

#### `artifact-redirect-invalid`
The redirect/status/destination or hop bound violates policy. Do not expose or manually reuse its URL.

#### `artifact-budget-exceeded`
A documented time, request, JSON, archive, entry or expansion limit was reached. Do not raise a production limit ad hoc.

#### `artifact-archive-unsafe`
Archive envelope, portable path, entry type, collision or decompression checks failed. Do not extract manually into the candidate output.

#### `artifact-producer-binding-invalid`
The existing subject/manifest/package validator refused the bundle. Follow its safe underlying code and preserve the original producer.

#### `artifact-output-failed`
Check fresh output ownership, disk space and same-volume configuration. Reconcile partial owned output before an authorized new invocation; never delete pre-existing paths.

#### `artifact-cancelled`
Respect caller cancellation, reconcile owned output eligibility and request maintainer authorization before a new full rehearsal; there is no automatic restart.

## Trust chain and authorities

The validated tag checkout, repository identity, full source commit and coordinated package plan are the source authority. The producer runs `pack-and-verify` once, performs the existing local Linux consumer proof, and emits a package inventory (`package-artifact-manifest.unapproved.json` v1 for release publishing, `package-artifact-manifest.json` for manual rehearsal) plus `tailwind-proof-subject.json` (`appsurface-tailwind-proof-subject-v1`). The subject freezes package version, producer run and attempt, source/repository, exact manifest SHA-256, Tailwind package ID/file/raw SHA-512, exact internal Tailwind release-manifest SHA-256, `net10.0` consumer framework, payload projection version 1, and sorted first-party closure (at the reviewed base, Core and Tailwind), each with ID/version/file/raw SHA-512.

The producer uploads that bundle once. The immutable upload artifact ID and SHA-256 of the exact serialized subject are separate protected producer outputs: the artifact ID cannot be embedded in the subject because upload assigns it afterward. The binding is expected repository/run + producer artifact ID + expected subject digest; that subject then binds manifest and package bytes. `download-artifact` receives the exact ID, and its `download-path` is the verifier's `--artifacts-input`. Do not select by latest name, merge host directories, or take expected IDs/hashes from receipt contents. The action's download path is transport context; the typed verifier recomputes subject, manifest, archive and payload digests. The download action does not return an artifact ID or digest output.

The main Tailwind package's `build/tailwind.release.json` must byte-match the [checked-in manifest](https://github.com/forge-trust/AppSurface/blob/main/Web/ForgeTrust.AppSurface.Web.Tailwind/tailwind.release.json). The repository [Git attributes](https://github.com/forge-trust/AppSurface/blob/main/.gitattributes) pin that source file to LF, including on Windows checkout where automatic CRLF conversion would otherwise reject the frozen Linux producer. Preserve the byte-identity check; changing its comparison to normalized JSON would weaken the source binding.

The package validator reads that entry and `build/tailwind.version` with a 1 MiB limit per entry. The decoded bytes must also match the size and CRC-32 checksum the archive declares. .NET runtimes disagree on an entry that understates its size: before 10.0.16 the stream returns the extra bytes, and from 10.0.16 it stops at the declared size and returns truncated content. Keep the limit, the size check, and the checksum check: the size check catches the extra bytes, and the checksum catches the truncation. Do not replace them with a limit on compressed size, because valid Deflate data can be much larger than its content when the writer flushes often. The checksum detects inconsistent metadata, not deliberate tampering; the byte-identity check above is what binds the manifest content.

The source/plan defines what may be packed. Producer subject and manifest bind the candidate's bytes. The actual resolved `project.assets.json` package graph defines what the consumer selected, constrained to the producer's frozen first-party inventory and locked third-party graph. The restored `.nupkg` archives are opened from the fresh private NuGet cache resolved by assets metadata and hashed directly; `.nupkg.sha512`, `contentHash`, or source metadata are supporting diagnostics, never archive-hash substitutes. Extracted protected files are compared separately with archive entries before and after build. The aggregate is authoritative only for one invocation with exactly five successful receipts and all bound host artifacts. A publication-start receipt becomes authority only after its immutable upload succeeds and returns an ID. On retry, its original producer and aggregate IDs win.

This is evidence inside the protected repository/workflow/producer/native-runner trust boundary; it does not authenticate a compromised authorized runner. It proves the raw archives supplied to the push boundary, not raw equality to NuGet.org's repository-signed downloads. It does not create portable attestations.

## Wire records and validation

The existing package manifest remains v1. Producer subject schema is `appsurface-tailwind-proof-subject-v1`; native receipt schema is `appsurface-tailwind-native-host-proof-v2`; publication-start schema is `appsurface-tailwind-publication-start-v1`. Native receipt v1 is historical diagnostic data and cannot satisfy the new gate. IDs are decimal strings, not JSON numbers. SHA-512 values are lowercase 128-character hexadecimal; SHA-256 values are lowercase 64-character hexadecimal. Validate strict JSON schemas, types, required fields, duplicate JSON fields and identities, unique package identities, safe basename artifact filenames, and confined relative paths. Never infer omitted data as success.

The v2 native receipt binds repository, source, producer run/attempt and artifact ID, subject and manifest SHA-256, version, `nativeInvocationId`, native run/attempt, expected and observed RID, OS/process architecture and runner label. It records every frozen first-party package's identity, producer SHA-512, recomputed restored archive SHA-512 and payload result; both internal/restored Tailwind release-manifest hashes; selected CLI binary and recomputed SHA-256; and generated CSS, no companion dependency, no native consumer output. It also indexes relative paths and hashes for lock/assets data, consumed archives, relevant extracted payload, CSS and bounded structured command/failure reports. Cache absolute paths are diagnostics only and never aggregator path authority.

Projection version 1 protects every regular-file entry beneath all ten roots: `build/`, `buildTransitive/`, `buildMultiTargeting/`, `lib/`, `ref/`, `analyzers/`, `tools/`, `tasks/`, `runtimes/`, and `contentFiles/`. It also includes file-valued assets selected by the fixed consumer's `project.assets.json` graph even when their archive-relative path is outside those roots. The finite recognized file groups are `compile`, `runtime`, `native`, `resource`, `build`, `buildMultiTargeting`, `contentFiles`, and `runtimeTargets`; `_._` is a placeholder rather than an executable asset, but if it appears under a protected root it remains part of the byte comparison. Metadata-only dependency/framework groups must be explicitly allowlisted by the parser. An unrecognized first-party asset group fails as `unsupported-asset-group`; do not silently ignore it or dynamically trace arbitrary MSBuild imports. Both producer and native consumers enforce the same projection version.

Projection rejects unsafe/rooted/traversing/backslash paths, ambiguous and case-colliding entries, symlinks/reparse points, cache escapes, unknown projection versions and unexpected first-party graph nodes. It compares decompressed file bytes, not ZIP compression metadata. NuGet-generated package metadata and ZIP packaging metadata are outside the extracted payload comparison; the raw archive is still separately hashed. File membership and matching use ordinal-ignore-case consistently across hosts, so case-only collisions fail even on Unix.

The fixed output contract is `tailwind-native-host-proof.json` for release consumer, `tailwind-local-proof.json` for local mode (`releaseEligible: false`), `tailwind-native-aggregate.json` for aggregate, and `publication-start-receipt.json` as the preflight draft. Each mode also writes `diagnostics.json` and `summary.md`; consumer output includes `commands/` and `evidence/`, while aggregate includes `hosts/<rid>/` with the exact bound files. Publisher keeps its existing ledger path and adds diagnostics/summary in its explicit report directory. Success JSON is atomically installed only after all required checks pass; failure/cancellation must not leave stale success. `diagnostics.json` uses `appsurface-tailwind-diagnostic-v1`, status `succeeded|failed|cancelled`, stage, release eligibility, and ordered errors with code/message/expected/observed/nextAction/docs URL and optional confined relative evidence path. Unknown values are null. At most 100 errors are serialized; `errorsTruncated` marks omitted errors. Machine callers read JSON, never scrape Markdown or stdout. The receipt's containing document is excluded from its own file inventory; aggregate binds each receipt, while its own expected digest is supplied separately by the protected workflow output.

Approved initial resource limits are 16 MiB per JSON document, 1 GiB per archive, 100,000 archive entries, 4 GiB protected expanded bytes per archive, and 4 MiB captured stdout and stderr per stream (with truncation marker, while continuing to drain). Count actual streamed bytes, not only declared ZIP sizes. Native jobs have a 30-minute ceiling and aggregation 10 minutes; leave time for failure report and artifact upload. Workflow history resolution requests 100 jobs per page, follows every page, and has a five-minute total deadline and 500-request ceiling across attempts; either limit or incomplete pagination yields `history-unknown`, never partial authority. These are implementation limits from the approved plan, not operator override flags.

The native matrix must observe the exact five hosts `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`, and `win-x64`, using #790's actual-host mapping (Windows Arm64 runs the x64 asset under emulation, not a sixth host). An input RID alone does not prove host execution. Each invocation is identified by producer artifact ID, workflow run ID, current `github.run_attempt`, and fixed native workflow job key. Producer attempt identifies packaging; native attempt identifies proof execution; do not compare them for equality. Exactly one `status: succeeded` record per RID is required. Failed/cancelled diagnostics remain available but cannot fill a success slot or be mixed with another invocation.

## Commands and API shape

The publisher's internal `TailwindPublicationRequest` carries the checkout, producer bundle/manifest/subject, numeric repository and run identity, exact aggregate ID/hash, prepared archive directory, uploaded start receipt ID/path, and a fresh report directory. It has no default authority values. Relative aggregate, publication, start-receipt, and report paths passed to the publication commands resolve against `--repo-root`; the producer subject remains relative to the downloaded bundle. `PackagePublishRequest.TailwindEvidence` is optional only for package plans without Tailwind; the resolved plan makes it mandatory otherwise. `ITailwindPublicationEvidenceValidator` returns confined prepared package paths after the shared validator checks the original records. `IReleaseCredentialProvider` reads the named NuGet key only after those checks; direct tool callers cannot bypass the order by omitting a CLI flag. The publish ledger records the original producer, subject, aggregate and start artifact IDs/hashes, including after a partial push. A `duplicate-reported` entry remains an observed NuGet response, not proof of remote byte identity.

Proof command execution uses `ExternalCapturePolicy` with a four MiB cap for stdout and independently for stderr. `CliWrapCommandRunner` drains bytes beyond each cap and appends an explicit truncation marker; `ExternalCommandResult.StandardOutputTruncated` and `.StandardErrorTruncated` report that condition. An omitted policy preserves ordinary buffered command behavior for existing non-proof callers. Truncated diagnostics may accompany a successful process exit, but structured proof files must still be complete and validated; command text, credentials and unrelated environment values are not serialized into proof evidence.

`ForgeTrust.AppSurface.PackageIndex` remains a non-packable maintainer executable. Its proof commands are `verify-tailwind-consumer` and `verify-tailwind-evidence`; command help describes their modes and flags. The release verifier is built from the exact validated source checkout, then invoked by DLL with `dotnet`. It asserts the repository HEAD matches `--source-commit` and relevant tracked inputs are clean. Existing `--repo-root` defaults to the current checkout. Workflow expressions are projected through environment variables and passed as quoted arguments, never evaluated as assembled shell text.

### Shared bundle and producer identity

Consumer release mode, evidence aggregate/preflight, and Tailwind publisher commands require all of:

```text
--artifacts-input <exact-producer-download-path>
--artifact-manifest <path-inside-bundle>/<selected-inventory-basename>
--producer-subject <path-inside-bundle>/tailwind-proof-subject.json
--producer-artifact-id <protected-producer-output>
--expected-subject-sha256 <protected-producer-output>
--repository-id <validated-repository-id>
--producer-run-id <frozen-producer-run-id>
--source-commit <validated-full-commit>
```

The manifest and subject must reside in the exact bundle directory returned by the ID-based download. Native release consumers and aggregation select the frozen release inventory `package-artifact-manifest.unapproved.json`. Protected publish commands use `package-artifact-manifest.json` only after [candidate receipt validation and promotion](../tools/ForgeTrust.AppSurface.PackageIndex/README.md#durable-preflight-artifact-proof-845) copies the byte-identical approved inventory beside the downloaded bundle. Identity arguments are trusted workflow outputs/context, not values copied out of the evidence. Producer attempt is read from the subject only after the expected subject hash has been verified.

The reusable [native workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/tailwind-native-host-evidence.yml) accepts optional string input `artifact_manifest_file`, defaulting to `package-artifact-manifest.json` for manual rehearsal. Release callers explicitly pass `package-artifact-manifest.unapproved.json`; preflight accepts only these two basenames. The native consumer, mutation probe and aggregate share that selection. There is no filename discovery, fallback or rename: a missing selected file fails the proof, and its exact bytes must match the producer subject. This inventory check proves candidate identity; publication still requires the separate PostgreSQL approval.

### Consumer: local and release modes

`verify-tailwind-consumer` requires an explicit `--mode local` or `--mode release`. Local mode is for the existing pack-time proof and compatibility adapter; it produces an explicitly local-only report and cannot emit a native release receipt. It is not a five-host claim. The Bash adapter preserves its existing flags and exit meanings: 0 success, 1 proof failure, 2 usage error; release identity flags are rejected by the adapter.

Release mode requires the shared flags plus:

```text
--native-invocation-id <producer/run/current-attempt/job-key identity>
--expected-rid <one-required-rid>
--work-directory <new-proof-owned-directory>
--report-directory <directory-under-proof-workspace>
```

There are no defaults for invocation ID or these directories. A native workflow must explicitly request release mode; missing release inputs fail rather than falling back to local. Each host uses isolated package/HTTP caches, CLI home and consumer workspace; clears inherited package sources and fallback folders; restores locked dependencies; checks resolved graph and actual archive bytes; verifies extracted payload; builds with `--no-restore`; then rechecks archives/payload and existing CSS/cache/no-companion/no-native-output behavior.

The release consumer seeds `packages.lock.json` from the [reviewed native consumer lock](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.PackageIndex/tailwind-native-consumer.lock.json) **before its first restore**. That tracked `net10.0` NuGet graph fixes every third-party package's version, content hash, and dependency edges. The verifier changes only the Core and Tailwind entries to the producer subject's package version and raw archive SHA-512 (encoded as NuGet's Base64 `contentHash`), plus their first-party dependency references. Both restores use `--locked-mode`; a changed or missing lock after either restore fails before build. The lock is copied into host evidence. A new first-party dependency, third-party version, or graph edge requires a reviewed template update; a routine release version does not. The producer subject and raw restored archive checks remain the authority for first-party bytes, while NuGet's lock constrains third-party resolution.

To update the template intentionally, restore the fixed `net10.0` consumer project against a validated local package bundle in a disposable directory, with the same [source mapping and isolated cache policy](../tools/ForgeTrust.AppSurface.PackageIndex/TailwindNativeConsumerWorkflow.cs). Review the complete generated NuGet lock diff, including package hashes and transitive edges, then commit the new template with the package changes. Do not run `--force-evaluate` in the release verifier: it would accept a newly resolved graph before the checked-in contract can constrain it. The repository's [NuGet lock guidance](https://learn.microsoft.com/en-us/nuget/consume-packages/package-references-in-project-files#locking-dependencies) explains why application entrypoints commit their lock and use locked mode. A failed locked restore is a prompt to inspect the candidate package dependencies and update the reviewed graph if warranted, not to regenerate the lock inside CI.

### Aggregate mode

`verify-tailwind-evidence --mode aggregate` accepts the shared flags and:

```text
--evidence-input <available-host-records-directory>
--host-artifacts-map <trusted-RID-to-artifact-ID-map>
--native-invocation-id <expected-invocation>
--report-directory <fresh-aggregate-report-directory>
```

The workflow resolves available host evidence by exact artifact IDs for this repository/run/invocation and passes an explicit map. The aggregator validates every record and referenced relative file, captures missing/failed/cancelled hosts in its diagnostic summary, and writes a successful aggregate only if the exact five-host set passes. It does not follow absolute cache paths. The uploaded aggregate gets its own immutable artifact ID and SHA-256 of aggregate JSON; the latter is not the artifact transport archive digest.

### Publish preflight and publisher

`verify-tailwind-evidence --mode publish-preflight` accepts shared flags plus:

```text
--aggregate-input <exact-aggregate-download-path>
--aggregate-artifact-id <protected-aggregate-output>
--expected-aggregate-sha256 <protected-aggregate-output>
--publication-directory <fresh-push-input-directory>
--report-directory <fresh-preflight-report-directory>
```

It validates the original producer bundle and aggregate, then prepares and rechecks the package files in an isolated directory before any credential is requested. Inputs and outputs must be disjoint; report directories are fresh and separate for aggregate, preflight and publish.

After the publication-start receipt has been uploaded or recovered by immutable ID, the workflow downloads that ID and invokes `verify-tailwind-evidence --mode validate-publication-start` before `NuGet/login`. Supply the shared bundle flags, aggregate flags above, the prepared `--publication-directory`, the downloaded `--publication-start-receipt`, `--publication-start-artifact-id`, and a separate `--report-directory`. This mode revalidates the original aggregate, the stored receipt, and every prepared archive without restaging or rewriting the receipt. Missing or changed original evidence stops credential acquisition; the publisher repeats the same validation immediately before pushing.

When the selected publish plan contains Tailwind, `publish-prerelease` and `publish-stable` require the shared flags, aggregate inputs, prepared `--publication-directory`, and:

```text
--publication-start-receipt <authoritative-uploaded-or-recovered-receipt>
--publication-start-artifact-id <successful-upload-or-recovered-ID>
```

They revalidate the same evidence inside the publishing workflow before the first push and rehash each selected file immediately before pushing. The plan determines whether Tailwind evidence is mandatory; no caller bypass flag exists. Non-Tailwind plans keep existing manifest/plan checks without acquiring an unintended Tailwind gate. The API key/environment is read only after validation and start-receipt authority. `duplicate-reported` does not prove remote byte equality.

All commands fail nonzero on missing/invalid input before the relevant restore/build/push. The .NET convention is 0 success and 1 failure. Successful commands write structured JSON and Markdown summaries. The diagnostic envelope records `stage`; each error uses stable `code`, `message`, `expected`, `observed`, `nextAction`, `docsUrl`, and optional confined relative `evidencePath`. Output is bounded and redacted; do not capture secrets, full environments, whole CLI homes, or unrelated caches. Missing, duplicate, stale, foreign-run, wrong-source, v1, malformed or mismatched evidence is a failure.

## Operator recipes

In the workflow examples below, `PACKAGE_INDEX_DLL` is built from `SOURCE_COMMIT`; `SOURCE_CHECKOUT` is that checkout; `PRODUCER_DIRECTORY` and `AGGREGATE_DIRECTORY` are action-returned download paths; producer and aggregate IDs/digests come from protected outputs; repository/run/source values come from validated workflow context. Evidence does not supply its own expected values. Every report directory is fresh, caller-selected and disjoint from inputs. Pass these values via environment variables and quoted shell arguments.

Release consumer invocation:

```bash
dotnet "$PACKAGE_INDEX_DLL" verify-tailwind-consumer \
  --repo-root "$SOURCE_CHECKOUT" --mode release \
  --artifacts-input "$PRODUCER_DIRECTORY" \
  --artifact-manifest "$PRODUCER_DIRECTORY/package-artifact-manifest.unapproved.json" \
  --producer-subject "$PRODUCER_DIRECTORY/tailwind-proof-subject.json" \
  --producer-artifact-id "$PRODUCER_ARTIFACT_ID" \
  --expected-subject-sha256 "$EXPECTED_SUBJECT_SHA256" \
  --repository-id "$EXPECTED_REPOSITORY_ID" \
  --producer-run-id "$PRODUCER_RUN_ID" --source-commit "$SOURCE_COMMIT" \
  --native-invocation-id "$NATIVE_INVOCATION_ID" --expected-rid "$EXPECTED_RID" \
  --work-directory "$FRESH_WORK_DIRECTORY" \
  --report-directory "$FRESH_WORK_DIRECTORY/reports"
```

The protected native workflow uses this contract; local developers use the compatibility script:

```bash
bash scripts/verify-tailwind-package-consumer.sh \
  --artifacts "$PACKAGE_ARTIFACTS" --package-version "$PACKAGE_VERSION" \
  --work-directory "$FRESH_WORK_DIRECTORY" \
  --report-path "$FRESH_WORK_DIRECTORY/tailwind-package-consumer-proof.md"
```

That report is `local-only`; it cannot authorize publication. This is a rule-demonstration path, not a substitute for actual native release acceptance.

For shell workflow steps, create a common argument array explicitly. Set `ARTIFACT_MANIFEST_FILE` to `package-artifact-manifest.unapproved.json` for release aggregation, or `package-artifact-manifest.json` for protected publication after candidate promotion (and for manual rehearsal):

```bash
bundle_args=(
  --repo-root "$SOURCE_CHECKOUT"
  --artifacts-input "$PRODUCER_DIRECTORY"
  --artifact-manifest "$PRODUCER_DIRECTORY/$ARTIFACT_MANIFEST_FILE"
  --producer-subject "$PRODUCER_DIRECTORY/tailwind-proof-subject.json"
  --producer-artifact-id "$PRODUCER_ARTIFACT_ID"
  --expected-subject-sha256 "$EXPECTED_SUBJECT_SHA256"
  --repository-id "$EXPECTED_REPOSITORY_ID"
  --producer-run-id "$PRODUCER_RUN_ID" --source-commit "$SOURCE_COMMIT"
)
```

Aggregate invocation (host artifact map and IDs come from the trusted workflow resolver):

```bash
dotnet "$PACKAGE_INDEX_DLL" verify-tailwind-evidence "${bundle_args[@]}" \
  --mode aggregate --evidence-input "$HOST_EVIDENCE_DIRECTORY" \
  --host-artifacts-map "$HOST_ARTIFACTS_MAP" \
  --native-invocation-id "$NATIVE_INVOCATION_ID" \
  --report-directory "$AGGREGATE_REPORT_DIRECTORY"
```

Preflight uses a downloaded successful aggregate and its own fresh report directory:

```bash
aggregate_args=(
  --aggregate-input "$AGGREGATE_DIRECTORY"
  --aggregate-artifact-id "$AGGREGATE_ARTIFACT_ID"
  --expected-aggregate-sha256 "$EXPECTED_AGGREGATE_SHA256"
)
dotnet "$PACKAGE_INDEX_DLL" verify-tailwind-evidence "${bundle_args[@]}" \
  "${aggregate_args[@]}" --mode publish-preflight \
  --publication-directory "$PUBLICATION_DIRECTORY" \
  --report-directory "$PREFLIGHT_REPORT_DIRECTORY"
```

After a successful publication-start receipt upload or exact recovery, the prerelease publisher receives the same producer and aggregate bindings:

```bash
dotnet "$PACKAGE_INDEX_DLL" publish-prerelease "${bundle_args[@]}" \
  "${aggregate_args[@]}" --publication-directory "$PUBLICATION_DIRECTORY" \
  --publication-start-receipt "$START_RECEIPT_PATH" \
  --publication-start-artifact-id "$START_ARTIFACT_ID" \
  --publish-log "$PUBLISH_LEDGER_PATH" --report-directory "$PUBLISH_REPORT_DIRECTORY" \
  --api-key-env NUGET_API_KEY
```

Stable publication uses the same evidence arguments and substitutes `publish-stable`, retaining its stable source/version checks. These are protected-workflow recipes, not credentialed local quick starts.

## Failure and recovery

| Diagnostic code | Meaning and next action |
|---|---|
| `input-invalid` | Required flag/schema/path is invalid; correct the named input. |
| `artifact-hash-mismatch` | Bundle or restored archive differs from its producer hash; recover the exact original producer ID, never repack. |
| `payload-mismatch` | Restored/extracted protected payload differs; preserve evidence and investigate package/restore integrity. |
| `host-mismatch` | Observed host differs from expected RID mapping; fix runner configuration and rerun the complete native invocation. |
| `native-set-incomplete` | One or more current-invocation hosts failed, cancelled or are missing; rerun all five native jobs/all release jobs with the frozen producer. Do not use a failed-jobs-only rerun to assemble mixed attempts. |
| `history-unknown` | Workflow history is incomplete or unavailable; stop because absence is not proof that upload/publication did not happen. |
| `command-failed` / `cancelled` | Preserve stage report and command context; repair transient environment/runner issue, then use the permitted full rerun. |
| `limit-exceeded` | Bounded input/capture limit reached; inspect named evidence and address the source rather than raising limits ad hoc. |
| `recovery-authority-unavailable` | Original receipt or one of its bound artifacts is missing/expired/unreadable; same-run repack or replacement is forbidden. Stop and follow fix-forward/abandonment policy. |

Before a publication-start receipt exists, a new full five-host invocation may use the frozen producer if its authority remains valid. A new producer upload always requires fresh native proofs. A publish-only retry may reuse the original successful aggregate. Once the start receipt exists, it freezes producer, aggregate, invocation and prepared package hash inventory; recover and validate those exact IDs first, even if newer valid native evidence exists. If a push may have occurred before its ledger was written, its result is unknown until observed on retry. `--skip-duplicate` may make retry possible but does not establish remote byte identity. Content defects after any coordinated package is accepted require fix-forward to a new version, not retagging or replacement under the old receipt.

Upload every candidate, host-evidence, aggregate, start-receipt and ledger artifact with configured `github.retention_days`, validated as a positive decimal within the permitted limit; never silently choose another lifetime. Report the effective retry deadline: the earliest expiry among artifacts required by the authoritative start receipt and the original run's rerun deadline. GitHub reruns are available for 30 days and capped at 50 reruns, so the operative deadline is earlier of required-artifact expiry and 30 days, with remaining reruns reported. Longer artifact retention does not extend rerun eligibility. Before a start receipt, the producer must still be recoverable; available newer host artifacts cannot extend an expired producer.

The first native failure requires a complete all-five-host rerun in one invocation, reusing the original producer. A successful publish-only retry reuses the same original candidate/aggregate/start receipt. Missing original history or evidence blocks same-run recovery and must not cause silent repacking. See the [release operations guide](https://github.com/forge-trust/AppSurface/blob/main/.github/release-ops.md#tailwind-artifact-provenance-issue-798) for the protected operator path and [CI critical path](../eng/ci-critical-path.md#tailwind-provenance-release-path-issue-798) for runner and latency implications.

## Decision and pitfalls

Use this verifier for release provenance and the existing wrapper for local compatibility. Local success only exercises the current machine; it cannot be promoted to a release receipt. Native hosts restore from the same producer bundle and use a fresh isolated cache; a cache hit, source label, version match, NuGet `.nupkg.sha512`, or assets `contentHash` is not raw archive proof. The graph determines resolved package locations and membership observations, while the producer subject/manifest determine trusted identities and hashes. Do not let the graph rewrite the expected closure.

Keep original artifact uploads immutable and non-overwriting. New producer identity means new native proofs. Native proof retry means all five hosts in one invocation. Publish-only retry may reuse complete prior evidence only under original IDs. After start-receipt upload, that receipt governs even if a newer aggregate exists. Failed uploads, absent receipts, incomplete API history or missing artifacts do not establish that publication never started. V1 records cannot be upgraded by changing a schema label or filling fields from a different candidate. The guarantee ends at the push input; NuGet.org applies repository signing after upload.

Related references: the [PackageIndex maintainer guide](../tools/ForgeTrust.AppSurface.PackageIndex/README.md#tailwind-artifact-provenance-798), [Tailwind package guide](../Web/ForgeTrust.AppSurface.Web.Tailwind/README.md), [release operations](https://github.com/forge-trust/AppSurface/blob/main/.github/release-ops.md#tailwind-artifact-provenance-issue-798), and [CI critical path](../eng/ci-critical-path.md#tailwind-provenance-release-path-issue-798).
