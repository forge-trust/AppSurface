# Trusted EvidenceHost release check

The [reference consumer](https://github.com/forge-trust/AppSurface/blob/main/examples/evidencehost-trusted/TrustedEvidenceHost.cs) checks one release asset against a SHA-256 digest from a protected release inventory.
It accepts a candidate plan as data. The protected workflow chooses the code, policy, producer, verifier and asset to open.
A candidate can have consistent hashes and still request a different policy. The consumer independently resolves the expected
plan before it lets the [prepared host](../../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/README.md#execution-envelopes-and-observations) open the asset.

## Run the example

The [integration tests](https://github.com/forge-trust/AppSurface/blob/main/Aspire/ForgeTrust.AppSurface.Aspire.Tests/EvidenceHostTrustedReleaseTests.cs) compile this source directly.
From the repository root, run the following command with the SDK in [global.json](https://github.com/forge-trust/AppSurface/blob/main/global.json).

```sh
dotnet test Aspire/ForgeTrust.AppSurface.Aspire.Tests -c Release --filter 'FullyQualifiedName~EvidenceHostTrusted'
```

The local tests use synthetic CI metadata and both in-memory and temporary on-disk assets. They exercise the real
planner, resource factory, digest producer, manifest verification and cleanup without credentials or a running service.

## Protected rehearsal

The [fixture workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/trusted-evidencehost.yml)
checks a [fixed copy of the preview.16 release notes](https://github.com/forge-trust/AppSurface/blob/04a6480234a823bb39095c8fad6c57f05b4fabe1/releases/v0.2.0-preview.16.md).
It exercises the example's release profile without publishing anything or authorizing a product release.
Pull requests run an **untrusted smoke test**. Only a manual run on protected `main` in `forge-trust/AppSurface`
retains the fixture receipt.

After the reviewed changes reach protected `main`, start a fresh attempt with no inputs.

```sh
gh workflow run trusted-evidencehost.yml --repo forge-trust/AppSurface --ref main
```

The job builds the consumer from the event revision before checking out the subject. It reads only the pinned
file from the historical checkout. The job makes both input trees read-only during execution and gives the
test process a fresh home, an explicit environment without secrets and a separate writable artifact directory.
These are workflow controls on a hosted runner. They provide no independent sandbox attestation.

The [fixture test](https://github.com/forge-trust/AppSurface/blob/main/Aspire/ForgeTrust.AppSurface.Aspire.Tests/EvidenceHostTrustedFixtureTests.cs)
compares the event and reviewed inventory with the runner's workflow and attempt identifiers, both Git checkout
revisions, the measured file digest and the runtime identifier. It reads the receipt back and verifies the manifests
against a fresh plan from the event and inventory. A missing receipt fails the job even if the test filter matched nothing.

For an acceptance record, use the successful **Protected main rehearsal** attempt. Record its run URL, attempt,
reviewed commit and artifact digest. The artifact `trusted-fixture-<run-id>-<attempt>` retains only
`fixture-receipt.json` for seven days. Check `Run` against the workflow, both revisions and the pinned digest.
`ChangedAttemptError` and `ChangedPlanError` must both be `reuse.envelope_invalid`. `ReplacedAsset` must have no claim.
Only `PinnedAsset` may report `ReleaseComplete` with `ValidatedNotAttested`, and the same manifest must fail
`VerifyForGate` against another attempt. A PR result or a copied receipt cannot establish protected execution.

## What the protected workflow owns

1. Build this consumer from a read-only protected checkout. Keep the subject checkout and artifact output separate.
   Supply `ReleaseRun` from the protected event and inventory. Pin the repository, workflow, positive run ID and attempt,
   both 40-character Git revisions, three distinct CI root identities and the 64-character asset digest. Use lowercase hex.
   Root identities are provider labels. CI must enforce the corresponding filesystem boundaries.
2. Obtain the current `ExecutionEnvelope` independently from CI. Never copy the expected values into this observation
   or accept it from the subject. The example allows the `linux-x64` runner, `asset-release/1` verifier and
   `asset-digest/1` producer. Access must be exactly `ReadTool | ReadSubject | WriteArtifacts`. Project only a count
   of secret bindings. An absent count or any nonzero count fails verification. Never supply secret names or values.
3. Call `TrustedEvidenceHost.RunAsync` with the protected host options, current facts, candidate plan and a protected factory
   for the complete, seekable asset at position zero. Keep the asset immutable and honor cancellation. The factory transfers
   the stream to the host for cleanup. The subject supplies bytes and cannot register code. The host verifies even when the
   submitted profile changes scope or the caller asks for an informational result.
4. For a release gate, resolve `TrustedEvidenceHost.ExpectedPlan(expected)` independently, require
   `EvidenceManifestBuilder.VerifyForGate(expectedPlan, manifest)` and require `ReleaseComplete`.
   The policy version binds a digest of the expected run and capabilities, so a retry needs a fresh plan.
   Keep the evidence with its original run and attempt. Follow the [release recipe](../../guides/evidencehost-cookbook.md#release-evidence)
   for consumers with retained artifact slots.

A failed comparison stops preparation before the factory runs. If policy replay fails first, the sample keeps the
planner code and replaces the diagnostic and recovery text so they cannot quote a submitted identifier.
Regenerate the plan from the protected checkout for the current attempt. During execution, cancellation,
an unreadable stream, a digest mismatch or a failure to close the stream withholds the release claim.

The provider is responsible for checkout ownership, permissions, secret isolation and protected input collection.
The sample validates those declared facts and records `ValidatedNotAttested`. It cannot establish how an asset was built,
attest the runner or provide container isolation. A Docker runtime remains outside [#779](https://github.com/forge-trust/AppSurface/issues/779).

## Acceptance matrix

| Requirement | Expected behavior | Evidence |
| --- | --- | --- |
| Policy and registration ownership | Reject a separately valid replacement policy, changed scope, producer ID or version, and changed resource ID before opening the asset. | [Consumer tests](https://github.com/forge-trust/AppSurface/blob/main/Aspire/ForgeTrust.AppSurface.Aspire.Tests/EvidenceHostTrustedReleaseTests.cs), [registration checks](https://github.com/forge-trust/AppSurface/blob/main/Aspire/ForgeTrust.AppSurface.Aspire.Tests/EvidencePreparedRegistrationCoverageTests.cs) |
| Execution identity and capabilities | Reject a different checkout, run, attempt, root, verifier, runner, producer or access set. Missing facts never authorize a release. | [Verifier and composition](https://github.com/forge-trust/AppSurface/blob/main/examples/evidencehost-trusted/TrustedEvidenceHost.cs), [identity and capability cases](https://github.com/forge-trust/AppSurface/blob/main/Aspire/ForgeTrust.AppSurface.Aspire.Tests/EvidenceHostTrustedReleaseTests.cs) |
| Trusted workflow ownership | Build the verifier from the protected event revision. Reject a different attempt, plan or file. Verify the pinned fixture against an independently resolved plan. | [Protected rehearsal and receipt checks](#protected-rehearsal). Record the exact protected run after merge. |
| Sensitive data and output | Reject secret bindings. Keep asset bytes and raw exception messages out of the manifest and diagnostics. CI owns raw logs and media retention. | [Failure and redaction tests](https://github.com/forge-trust/AppSurface/blob/main/Aspire/ForgeTrust.AppSurface.Aspire.Tests/EvidenceHostTrustedReleaseTests.cs), [retention rules](../../tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/README.md) |
| Paths, schema and integrity | Reject traversal, changed bytes, incompatible plan versions and altered claims even when the digest is recomputed. | [File validation](https://github.com/forge-trust/AppSurface/blob/main/Cli/ForgeTrust.AppSurface.Cli.Tests/EvidenceArtifactFileValidationTests.cs), [plan checks](https://github.com/forge-trust/AppSurface/blob/main/Aspire/ForgeTrust.AppSurface.Aspire.Tests/EvidencePreparedFailureCoverageTests.cs), [claim checks](https://github.com/forge-trust/AppSurface/blob/main/Cli/ForgeTrust.AppSurface.Cli.Tests/EvidenceContractEdgeCoverageTests.cs) |
| Cancellation and cleanup | Close the asset on cancellation during a read. A passing digest cannot override a failed close. | [Asset lifecycle](https://github.com/forge-trust/AppSurface/blob/main/Aspire/ForgeTrust.AppSurface.Aspire.Tests/EvidenceHostTrustedReleaseTests.cs), [host cleanup](https://github.com/forge-trust/AppSurface/blob/main/Aspire/ForgeTrust.AppSurface.Aspire.Tests/EvidencePreparedRegistrationCoverageTests.cs), [N08–N16](../../tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/README.md) |
| Ordinary host with `observationOnly` | Run declared checks after verification. Limit the claim to `ObservationOnly` with informational eligibility. Gate verification must fail. | [Direct and prepared hosts](https://github.com/forge-trust/AppSurface/blob/main/Aspire/ForgeTrust.AppSurface.Aspire.Tests/EvidencePreparedRegistrationCoverageTests.cs) |
| Protected empty Observation worker | Run under a fixed nonroot identity with a cleared environment and no ambient capabilities. Reject resource, producer and solution selection. Verify informational output after cleanup. | [Unit recipe](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Supervision.Tests/LinuxWorkerUnitTests.cs), [admission](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceEmptyObservationPlanTests.cs), [retained files](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceEmptyObservationFilesTests.cs) |

The [worker matrix](../../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/README.md#worker-acceptance-matrix) maps N01–N16
to the protected Linux jobs. [Build for #1101, attempt 1](https://github.com/forge-trust/AppSurface/actions/runs/52991943948)
recorded all 16 cases across 14 selector archives on `7e3d663cb978c094f526a29c7faff78a3ccc100d`.
Those receipts cover the empty worker with trusted execution disabled. The [protected rehearsal](#protected-rehearsal)
checks the trusted consumer separately.
