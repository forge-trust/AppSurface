# Recover an Alpine Keycloak build offline

Use this optional [one-job host](https://github.com/forge-trust/AppSurface/blob/main/examples/auth-keycloak-recovery/Program.cs) when you own a [policy-driven Alpine build](../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/alpine-runtime.md#retention-replay-and-acceptance).
Stock-image users and teams consuming a centrally managed image need no setup.
The [manual retention contract](../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/material-retention.md) still applies.

The host exports a candidate, copies a protected receipt chain through a separate job and verifies or restores on a replacement worker.
It needs no Docker daemon, registry, mirror, server, credential or live journal write access.
It can establish the identity of retained bytes. It cannot repeat a live probe, qualify an image, grant approval or promote it.

## Try a synthetic restore

Use Unix with the [pinned SDK](https://github.com/forge-trust/AppSurface/blob/main/global.json), `jq`, OpenSSL and `shasum`.
The producer needs a NuGet cache populated with the [locked dependencies](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Keycloak/packages.lock.json).
If your shared cache is elsewhere, set `NUGET_PACKAGES` to its absolute path before running these commands from the checkout.

```sh
export NUGET_PACKAGES="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
ROOT="$(mktemp -d)/proof"
ROOT="$(cd "$(dirname "$ROOT")" && pwd -P)/proof"
export ROOT
sh tests/keycloak-identity-feasibility/recovery-consumer/verify.sh
```

The [driver](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/recovery-consumer/verify.sh) packs the local Keycloak project, verifies the locked dependencies and restores the host from that flat feed into an empty private NuGet cache.
The standalone executable has a single exact package reference and the [shared lexical path helper](https://github.com/forge-trust/AppSurface/blob/main/ForgeTrust.AppSurface.Core/PathUtils.Lexical.cs).
It has no friend access. Use an absent absolute `$ROOT` outside the checkout with an existing physical parent and no symlinks or traversal.
The driver checks these restrictions before creating the output, then tests the guard against a disposable checkout under `$ROOT`.

The [fixture generator](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineRecoveryFixture.cs) uses disposable signing keys, inert packages and a scripted inspector. It models accepted slots by copying synthetic resolution bytes.
The [round trip](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineRecoveryTests.cs) removes upstream bindings and moves the original journal and worker inputs aside.
Inspect `$ROOT/fixtures/amd64` and `arm64` for example job files, pins, manifests, restored bytes and JSON reports.
The package-only host exports and verifies a first-use candidate, compares the resulting manifest byte for byte, restores both states with their respective history and rejects a wrong manifest pin.
The synthetic worker creates its contexts under `umask 077`. The driver checks that restore under `022` rejects the changed context without publishing, then succeeds under the original `077`.
[Negative controls](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineRecoveryRejectionTests.cs) also exercise substitution, withdrawal, interruptions and rollback.
These local test records establish no real acquisition, acceptance, native qualification, storage protection or published package result.

## Configure once

Build on a trusted worker. Supply `OUT` (absent absolute path), `FEED` (private flat feed), `VERSION` (exact normalized package version) and `PURE_SHA256` (independent package SHA-256) to [build.sh](https://github.com/forge-trust/AppSurface/blob/main/examples/auth-keycloak-recovery/build.sh).
The feed needs `ForgeTrust.AppSurface.Auth.Keycloak.$VERSION.nupkg` and its [locked dependencies](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Keycloak/packages.lock.json).
Trust the feed and SDK before restore because package builds can execute code.
Preserve the entire resulting `bin/Release/net10.0` directory and a compatible .NET 10 runtime in the recovery toolchain.

### Preserve the original creation mask

Record the numeric output of `umask` on the original worker at materialization time. Keep it with the owner's independent build record, outside both backups.
The pinned context digest covers file and directory modes in `context-manifest.json`. Identical file contents can yield a different digest under another mask.
Use the recorded mask for every `export`, `verify` and `restore`. If the original worker used `022`, replay with `022` inside a private worker tree.
If the record is missing or the context differs, stop and reconcile with the owner. Never change pins or edit the manifest to make replay pass.

Supply the recorded value as `MATERIALIZATION_UMASK` to the launcher. Keep the worker tree and log directory private (`0700`) and use fresh log files for each job.
This example creates the logs with mode `0600` and changes the mask only inside the job's subshell.

```sh
sh examples/auth-keycloak-recovery/build.sh && (
    set -euC
    umask 077
    exec > /private/logs/export-42.json 2> /private/logs/export-42.err
    case "${MATERIALIZATION_UMASK:?supply the original numeric mask}" in
        [0-7][0-7][0-7]|0[0-7][0-7][0-7]) ;;
        *) exit 2 ;;
    esac
    umask "$MATERIALIZATION_UMASK"
    APPSURFACE_RECOVERY_JOB=/private/jobs/export.json dotnet "$OUT/bin/Release/net10.0/RecoveryHost.dll"
)
```

### Configure a job

Use a trusted scheduler to mount one job and the owner inputs read-only. Run on private Unix storage with existing, stable physical parents, no symlinks, aliases, devices, other writers or concurrent permission changes.
Use absolute paths without traversal or trailing slashes. Use different roots for the artifact, protected history, owner records and every output.
Freeze inputs during each run. Only regular files are supported. Never run against a tree other users can change.
Give the process space for a full staged copy, [package scratch and context](../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/api-and-contracts.md#resource-ceilings).
Keep network access disabled during verification.

The job, pins and checkpoint use exact case-sensitive JSON fields. Unknown and duplicate fields fail.
This example shows a pending export with a read-only protected history snapshot.

```json
{
  "Operation": "export",
  "Source": "/private/worker/qualified",
  "Destination": "/private/out/build-42",
  "StateFile": "/private/owner/head.json",
  "History": "/private/protected/scope-42",
  "CurrentTrust": "/private/owner/current-trust.json",
  "PinsFile": "/private/owner/build-42.json",
  "ExpectedStatus": "Pending"
}
```

| Operation | Input and result |
| --- | --- |
| `export` | Read the closed input tree below. Omit `ManifestSha256`. Verify, then publish the complete bundle with `manifest.json`. Have the owner independently record its exact SHA-256 from the successful result. |
| `history` | Use only `Operation`, `StateFile`, `Source` and `Destination`. Copy one frozen journal scope to an absent protected backup. Use the same job on the backup to recover a separate fresh private history root. |
| `verify` | Set `Source` to the downloaded bundle and supply the independent `ManifestSha256`. Rebuild in fresh staging beside the absent destination. Discard staging and emit the report. |
| `restore` | Same inputs as `verify`. Publish `bundle/` and a newly verified `context/` together at the absent destination. The original export is `bundle/image.tar`. |

[RecoveryJob and Pins](https://github.com/forge-trust/AppSurface/blob/main/examples/auth-keycloak-recovery/Recovery.cs) define the contract. For all artifact jobs supply current trust and the latest checkpoint independently.
Require `ExpectedStatus` of `Accepted` only when the resolution equals the protected head, otherwise `Pending`.
A pending capture must still have the exact current predecessor. A previously pending bundle can become accepted without rewriting it.
A resolution chain alone cannot prove which image the owner chose. Supply the independent image pins for that exact build.

### Keep authority separate

The checkpoint lives in a protected, durable owner system outside both backup writers' control. It has exactly these fields.

```json
{"Application":"demo","Profile":"runtime","Platform":"linux/amd64","Status":"Stable","Head":"explicit-first-use"}
```

Use the literal `explicit-first-use` only with a positive owner decision for a new scope, an existing private empty history root and no accepted receipts.
For an existing scope, `Head` is the latest independently saved lowercase resolution SHA-256.
The [history adapter](https://github.com/forge-trust/AppSurface/blob/main/examples/auth-keycloak-recovery/TrustedHistory.cs) copies only the scope named by the package's [v1 slot convention](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Keycloak/RuntimeAcceptance.cs).
It follows `first.json` and each predecessor-digest slot to the exact head. It rejects missing, extra, mis-scoped or altered slots.
Limits are 65,535 receipts, 8 MiB each and 1 GiB total. The public replay also checks package version floors.

Serialize checkpoint changes and backups under the owner's scope lock. Before any **separate** acceptance attempt, durably change `Status` to `Appending` using a conditional write against the prior stable version.
Only the owner can return it to `Stable` after reconciling the independent approval, durable journal slot and saved new head.
A stale writer must reload and stop. An interrupted append, lost response, unresolved checkpoint or mismatch requires owner reconciliation.
The host rechecks the checkpoint and chain before publication. It cannot distinguish a coordinated rollback of both stores and the independent owner system.
Never restore the owner checkpoint from a backup, infer first use from missing history, replace a live journal or silently authorize a historical rollback.
For an intentional downgrade follow the [separate rollback process](../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/alpine-runtime.md#retention-replay-and-acceptance).

### Prepare the artifact inputs

Collect only the following files under `Source` from the original worker. Preserve original byte sequences.
Store sanitized, credential-free inputs only. No job documents, raw scanner output, local paths, bearer links, environment dumps or secrets belong in this tree.

| Name | Required contents |
| --- | --- |
| `capture/` | Complete unmodified public capture with `resolution.json`, `objects/snapshot.json` and one lowercase digest file per distinct material, including fixed inputs. |
| `seed.json`, `update.json`, `trust.json` | Original reviewed [seed, update and host policies](../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/alpine-runtime.md#approval-and-capture-order). The retained trust file is historical. Current owner trust and withdrawals govern replay. |
| `acquisition.json` | Original authenticated [acquisition receipt](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Keycloak/RuntimeConsumer.cs) with the exact index URI, snapshot digest and UTC time. Never recreate the fetch time. |
| `inspection.json` | Exact output of [VerifiedKeycloakImageEvidence.WriteAsync](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Keycloak/Inspection.cs) for this plan and image. |
| `scans.json` | Nonempty array of redacted receipts. Each has `Scanner`, `Version`, `ManifestDigest`, `ConfigDigest` and `ReportSha256`. Preserve full reports in the owner's separate private system. Scan disposition remains an owner decision. |
| `image.tar` | Original single-platform OCI image save from the inspected manifest. The [offline reader](https://github.com/forge-trust/AppSurface/blob/main/examples/auth-keycloak-recovery/ImageExport.cs) verifies the index, manifest and config, compressed gzip layer sizes and hashes, and ordered expanded diff IDs without extracting or executing layers. |

On the original build worker, `docker image save "$id" > image.tar` can produce this archive from the inspected single-platform image ID. No tag is required.
Check the actual export shape before retention. The reader requires OCI layout 1.0.0 with one direct image manifest in `index.json`, its config and only the referenced gzip layers under `blobs/sha256/`.
An optional Docker `manifest.json` must name the same config and layers in order.
Multi-platform or nested provenance indexes, extra blobs, classic Docker `repositories` entries and uncompressed layers are unsupported.
Preserve the exact inspected export. Repacking or removing entries changes the pinned bytes.

Supply `PinsFile` through the build owner's authenticated channel. Never derive it from the backup being checked.
Use the [synthetic generator](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineRecoveryFixture.cs) or the generated `initial-pins.json` for the exact shape.

* `SourceRevision` is a 40-character lowercase Git commit ID. `Tools` contains `PackageVersion`, `PackageSha256`, `Sdk`, `Engine` and `Builder` for the original worker. Version and scanner identifiers allow 1–128 ASCII letters, digits, dot, underscore, plus or dash.
* `Resolution` is the pinned resolution digest and `Context` is the original materialized context digest. `OriginalTrust`, `Acquisition`, `Inspection`, `Scans` and `Export` are SHA-256 of the corresponding exact files. Use 64 lowercase hexadecimal digits for all SHA-256 values except OCI identities.
* `Image` is the complete [KeycloakInspectionImage](https://github.com/forge-trust/AppSurface/blob/main/Auth/ForgeTrust.AppSurface.Auth.Keycloak/DockerInspection.cs) with `ManifestDigest`, `ConfigDigest`, `Platform` and ordered `DiffIds`. OCI digests include the `sha256:` prefix. Use `linux/amd64` or `linux/arm64`.

The version 1 manifest binds the scope, pins, acquisition time, canonical seed and update hashes, effective capture policy, recipe, plan, ordered compressed layers and sorted file names, lengths and hashes.
The [local adapter](https://github.com/forge-trust/AppSurface/blob/main/examples/auth-keycloak-recovery/RetentionStore.cs) streams and reads back each file. Download verification regenerates the exact manifest from pinned inputs. Downloaded names never select local paths.
The host bounds JSON to 8 MiB, OCI metadata to 1 MiB per item, the export and individual objects to 1 GiB, capture objects to 2 GiB and expanded layers to 2 GiB each and 4 GiB total. It supports up to 64 layers.

Exit 0 prints one JSON report with `SchemaVersion`, `Operation`, `Status`, `Receipts`, `Head`, `Next` and nullable `ManifestSha256`, `Resolution`, `Context` and `Image`.
Exit 1 prints `Rejected` with a bounded code. Do not use a failed or interrupted output. Preserve failed worker diagnostics privately and retry in a fresh destination.

### Recover after interruption

A SIGTERM or power loss can leave a private `.recovery-*` staging directory beside the destination, or a moved destination without a success report.
Treat either as incomplete. Stop the job and have the owner confirm that no worker still uses the path.
Under the scope lock, match the exact physical parent, directory, owner and failed job against private worker records.
If attribution is uncertain, leave the directory in place for investigation. Otherwise remove only that job's verified staging directory under the owner's retention policy.
Never sweep by wildcard, resume a partial tree or overwrite a destination. Retry at a fresh path with the current owner checkpoint and pins.

The local directory move makes the completed tree visible. It gives no guarantee of crash durability or vault completion.
Require a durable, sealed version in each vault, then download both versions afresh and recheck the history and bundle against independent current authority as described below.
An interrupted transfer cannot advance the checkpoint or establish acceptance.

## Worked private immutable release storage

For example, configure two private release vaults with create-only versioned directories and retention locks. The owner controls retention and independent pins. The host uses ordinary local filesystem staging, so the vault can be replaced without changing the recovery job.

1. Give the protected backup worker a frozen read-only journal and a separate release identity. Run `{"Operation":"history","Source":"/private/frozen","Destination":"/private/protected/scope-42","StateFile":"/private/owner/head.json"}`. Seal the result in the history vault as an immutable release named by scope and head. Only the recovery worker may read it.
2. Run the export job above on a trusted worker. Give the artifact uploader read access only to `/private/out/build-42`. Transfer that tree as one private release named by its manifest digest. Require create-if-absent, a server-side retention lock and a complete release marker only after all files arrive. Use workload identity held by the vault client. Never pass its credentials through the host.
3. On a replacement worker with empty caches, download both exact release versions into separate fresh private locations. Reject partial releases. Run the history job again from the downloaded protected root to `/private/rehearsal/history`. Supply the latest owner checkpoint even when testing an older backup.
4. Reuse the example job with `Operation` set to `restore`, `Source` set to the downloaded bundle, `History` set to `/private/rehearsal/history`, an absent `Destination`, the owner's `ManifestSha256` and current expected status. Check the report against the independent build record before marking the transfer successful. A mismatch stops promotion.
5. Rehearse on a clean worker after each accepted change, after tool or storage changes and at least quarterly. Retain all supported and rollback builds, complete history, recovery tools and independent records through the entire support and rollback window. Record retention expiry, access list and latest successful retrieval privately. Recheck [release gates](../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/profile-lifecycle.md#required-reevaluation-checklist) before promotion. Keep registry operations, secrets and [database recovery](../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/migration.md#rollback-and-database-state) separate.
