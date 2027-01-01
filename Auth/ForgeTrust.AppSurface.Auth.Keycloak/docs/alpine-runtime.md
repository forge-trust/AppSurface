# Corretto and Alpine runtime packages

Use the public [runtime consumer API](../RuntimeConsumer.cs) to select and capture six Alpine packages for Keycloak 26.8.4. [Issue #991](https://github.com/forge-trust/AppSurface/issues/991) tracks native qualification and publication. Source and synthetic fixtures are available now. Both live target images, [supervised launch](https://github.com/forge-trust/AppSurface/issues/1009), scans and published-package acceptance remain pending.

Existing [schema 1 Ubuntu recipes](profile-lifecycle.md#current-supported-shape) keep their canonical bytes, exact capture overload and validation. To adopt Alpine, review a separate complete seed, policy and new scope. Changing the OS or a Java input in an accepted recipe invalidates the prior approval.

## Upgrading an accepted Alpine scope

Retire the 26.8.2 source after [CVE-2026-127227](https://github.com/advisories/GHSA-rhfc-r2wr-85hh).
For [26.8.4](https://www.keycloak.org/2026/12/keycloak-2684-released), review the source manifest,
theme archive, seed and both policies again on each target. The [branded recipe](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/branded-image/README.md#java-handoff)
keeps the upstream Guava and MariaDB JARs and replaces the three OpenTelemetry modules as a group.
The host must retain the previous [acceptance journal](../RuntimeAcceptance.cs) and call
`RuntimeAcceptance.Resume` with its independently protected head for the same application,
runtime profile and platform. Package floors carry forward. A change in Keycloak version does
not create a new scope. A historical receipt cannot authorize a fresh capture or launch.

## Run the controlled proof

Use the [preview command](../../../examples/auth-keycloak-alpine/README.md) and [isolated package exercise](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/alpine-consumer/README.md). For the library tests on a supported Unix host, run these [focused checks](../../../CONTRIBUTING.md#local-verification).

```sh
dotnet test Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests --filter 'FullyQualifiedName~Alpine|FullyQualifiedName~CanonicalGolden'
```

[Lifecycle tests](../../ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineLifecycleTests.cs) exercise competing approvals, loss and corruption of protected history, withdrawal, signed rollover, offline replay and rollback. The [fixture signer](../../ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineFixture.cs) creates a disposable key and signed [APK v2](https://github.com/alpinelinux/apk-tools/blob/master/doc/apk-v2.5.scd) marker packages. Scripted HTTP and Docker responses cannot establish public repository freshness, real installation, Java compatibility or a running server.

## Approval and capture order

Use an untrimmed .NET 10 host with System.Text.Json reflection enabled, as in the [preview example](../../../examples/auth-keycloak-alpine/README.md). The runtime policy, scope and acquisition receipt APIs reject reflection-disabled hosts with `Unsupported`. Malformed scope settings return `Invalid`. A missing or malformed prior receipt pin returns `Conflict` and never starts a new history.

1. Review a complete seed with source profile `keycloak-26.8.4`, version 1 runtime template `corretto-alpine`, one runtime matching the target, one builder frontend, no removals and six exact `RuntimePackageSpec` entries. Retain the [OCI index, platform manifest, config and ordered diff IDs](api-and-contracts.md) for every image. Use local bindings for all material. Name the index `apk-index` and packages `apk-<name>`. Set realistic byte ceilings for future revisions. The snapshot uses suite `v3.24`, component `main`, the single architecture, the exact index URL, the runtime archive as `keyringMaterialId`, and `APKINDEX.tar.gz` mapped to `apk-index`.
2. Author `RuntimeUpdatePolicy` schema version 1. Its canonical bytes bind the seed SHA-256, owner reference, Linux platform, repository directory including architecture and trailing slash, key filename, key-file SHA-256, algorithm and maximum fetch age in seconds (1 through 86400). Bind the SHA-256 of `Write()` to the reserved `runtime-update-policy` identity in the **independently supplied** [host trust policy](../Models.cs). Match the owner reference and explicitly authorize the origin, path, key, algorithm and every fixed material digest. Changing any of those bindings or a rule requires review. Never use a test key for a public package.
3. Have the host select a [protected acceptance scope](../RuntimeAcceptance.cs). Use the application identity from host configuration, `RuntimeProfileOperation.Profile.Id` and target platform. Pass the independently protected receipt digest to `RuntimeAcceptance.Resume(root, application, profileId, platform, head)`. Only the host creating a new scope can explicitly call `RuntimeAcceptance.FirstUse(root, application, profileId, platform)`. Never use a missing file or failed read to decide this.
4. For fresh network acquisition, call `KeycloakSecurity.AcquireRuntimePackagesAsync` with only the fixed local bindings. The library authenticates HTTPS using the system trust store, disallows redirects and content encoding, timestamps the raw index using system UTC, and requests only the six selected files. Authorize the exact repository directory for these requests. No retry can choose older bytes after a verification failure.
5. For an external acquisition service use `KeycloakSecurity.ResolveRuntimePackagesAsync(seed, trust, bindings, update, acceptance, receipt, token)`. Bind all files by stable ID. The trusted service authenticates HTTPS, saves the raw signed index and records the original UTC time once. It supplies a protected SHA-256 for the UTF-8 receipt containing exactly `indexUri`, `snapshotDigest` and `acquiredUtc`. Call `RuntimeAcquisitionReceipt.Read(bytes, authenticatedSha256)` with that independent digest. Keep it outside the candidate directory. Hashing an unauthenticated file at read time cannot establish its origin. The 1–86400 second limit bounds fetch age only. Future times, missing receipts and expired inputs fail new resolution and capture.
6. Inspect `candidate.Recipe` and `candidate.WritePreview()`. Dispose the candidate after capture to release private downloads. The [archive API](../RuntimeArchive.cs) repeats authorization, selection and signature verification on private copies. Passing the exact recipe to the ordinary capture overload fails. The returned plan contains the verified exact recipe and a new receipt identity.

```csharp
using var candidate = await KeycloakSecurity.AcquireRuntimePackagesAsync(
    seed, trust, fixedBindings, update, acceptance, token);
using var plan = await KeycloakSecurity.CaptureAsync(candidate, trust, absentArchive, token);
var receiptSha256 = plan.ResolutionDigest!;
var context = await KeycloakSecurity.MaterializeAsync(plan, absentContext, token);
var arguments = context.CreateDockerBuildArguments(localTag, token);
// The trusted host runs Docker with these arguments and checks its exit code.
var image = await KeycloakSecurity.ResolveLocalImageAsync(plan, localTag, token);
var evidence = await KeycloakSecurity.InspectAsync(plan, image, token);
```

Use the [offline build procedure](../README.md#public-workflow). The inspection result and its JSON identify the exact image. Only the inspector can produce an in-process verified result. Retain the image evidence independently. Preview, capture, build and inspection leave the accepted head unchanged.

## Retention, replay and acceptance

Protect the accepted journal separately from [retained artifacts](material-retention.md). Use a private, access-controlled local Unix directory with atomic hard links, no symlink components and a stable physical path. Never let a candidate choose the protected root, application, expected digest, approval or clock. Preserve the host's last committed digest independently, including across restores. Journal entries live under a SHA-256 of the application, profile ID and platform. Each immutable receipt occupies the unique slot of its predecessor. The host owns durable backup and recovery of the directory and head together. This filesystem adapter assumes trusted local storage and writers. It cannot protect against a host administrator rewriting both copies or provide a distributed transaction.

- Preserve the complete absent-directory capture. Its version 1 `resolution.json` includes the scope, prior digest, original acquisition, policy and signer, seed and exact recipe, version changes, package hashes, installed inventory with dependencies, and plan and effective capture-policy digests. The `objects` directory holds `snapshot.json` and verified inputs named by lowercase SHA-256. Keep the original host policy separately. Pin `plan.ResolutionDigest` from the trusted capture outside that directory.
- Call `ReopenRuntimeAsync(directory, pinnedDigest, currentTrust, acceptance, token)` to reopen the accepted head or a protected pending capture with that same predecessor. It validates retained bytes and signatures, the exact dependency vector, current authority and withdrawals. It preserves the original plan identity and acquisition time. Rebuilds do not run a highest-version search or require the mirror to retain the packages. A successful replay cannot renew the snapshot for a new resolution.
- Only after independent image acceptance, pass the host-issued `RuntimeImageApproval` binding the resolution SHA-256 and complete `KeycloakInspectionImage` to `AcceptRuntimeAsync(directory, currentTrust, acceptance, evidence, approval, token)`. Do not derive approval from the inspection alone. The method reopens and verifies the archive, compares the plan, recipe, policy and image with live evidence, and atomically appends one successor. Save the returned resolution SHA-256 as the next protected head. A lost response requires reconciling the exact journal slot and independent approval with the host owner. Never overwrite a winning writer or assume a fresh scope.
- For an independently authorized rollback use `ReopenRollbackAsync(directory, new RuntimeRollbackApproval(head, targetDigest), currentTrust, acceptance, token)`. The target must be an accepted ancestor. Each trust policy pins one update policy. If the ancestor used a different policy, the owner must separately authorize its exact pin under current withdrawals for that invocation. Keep the current head's normal update policy intact. Never restore an obsolete copy of the trust store to bypass a withdrawal. The method returns an offline plan and never changes acceptance or floors. Database rollback is a [separate operation](migration.md#rollback-and-database-state).
- The journal flushes the receipt before linking it. The host must durably persist the directory entry before recording the returned head. A crash between writes requires recovery from the independent approval and protected backup. The journal rechecks the chain, including all six prior versions, up to 65,535 accepted receipts and 1 GiB per read. Each receipt is at most 8 MiB. Preserve history and request an owner-reviewed migration before reaching a bound. Treat stale writers and missing or corrupted history as `Conflict`. Follow the [typed diagnostics](diagnostics.md) for cancellation, trust and material failures. Do not log raw causes or local paths.

### Package choices

| Name | Signed origin | Controlled mode | Floor |
| --- | --- | --- | --- |
| busybox, busybox-binsh, ssl_client | busybox | LatestRevision | 1.37.0-r34 |
| libcrypto3, libssl3 | openssl | MinimumVersion | 3.5.10-r0 |
| zlib | zlib | Exact | 1.4-r0 plus the platform SHA-256 |

Each rule has `name`, `origin`, `version` and optional `mode`. Omitting the mode selects Exact, which alone requires `sha256`. LatestRevision holds the complete upstream string before the final numeric revision. MinimumVersion permits a new upstream version within the approved branch. Use MinimumVersion for all six public qualification entries. Raise floors by approving a new policy. Never lower them to accommodate mirror lag.

[Selection](../AlpinePackageSelection.cs) orders origins ordinally and compares complete compatible vectors, including unchanged base providers, version constraints and conflicts. Duplicate conflicting identities, ties, unsupported grammar, ambiguous provider ownership and exhausted bounds fail closed. Install-if triggers are outside this solver. The offline installer receives only the six files and inspection rejects unlisted inventory changes. [Verification](../AlpineRepository.cs) reads the approved key from the pinned runtime. This profile accepts one signer and explicit APK signature identifiers RSA256, RSA512 or legacy RSA (SHA-1). Q1 identifies the compressed control member. Record SHA-256 separately for the entire package.

[Preview](../RuntimePackageResolution.cs) requires all six selected index records to name the target architecture before it reads any APK. A selected `noarch` record fails with `Unsupported`. The signed `busybox-binsh` control may still declare `noarch` beneath a target-specific index record.

During a partial upgrade such as a zlib update, the installed `busybox-binsh` from the BusyBox origin may already be at the selected version with architecture `noarch`. [Selection](../AlpinePackageSelection.cs) accepts that installed label against the target-specific index only when the origin, Q1, size, dependencies and providers agree. [Preview](../RuntimePackageResolution.cs) then checks that the [authenticated APK control](../AlpineRepository.cs) confirms `noarch`. Two signed index entries still have to match exactly. The recipe retains the index architecture and inspection compares the installed database with the signed control architecture. [Recipe validation](../Validation.cs) requires an initialized component list containing only `main`. A default or empty list fails with `Invalid`.

The [resource ceilings](api-and-contracts.md#resource-ceilings) apply. This profile further limits the raw index to 8 MiB, individual packages to 16 MiB and expansion to 32 MiB per input. See [typed diagnostics](diagnostics.md). For Conflict review the origin, floors and dependencies. For ProvenanceRejected check acquisition time, owner approval and key withdrawal. For DigestMismatch or MaterialUnavailable recover the exact retained bytes. Never retry an older candidate to hide failed verification.

## Inspect the complete runtime

[Inspection](../Inspection.cs) first compares the application tree with the materialized context. [Alpine inspection](../AlpineInspection.cs) requires the ordered base diff IDs and compares every other path, including `/opt`, in both directions. An unchanged node must retain its type, length, SHA-256, link target, mode, UID and GID. For example, the base Java launcher and certificate stores must survive unchanged. A new alias, linked parent, unrelated file or missing directory fails the check.

The offline installation can change only these parts of the runtime.

* Each signed APK supplies its own files and symlinks. Check the actual bytes or link target, mode and ownership. Superseded files must belong to the upgraded package in the pinned installed database and disappear from the final tree. On the native ARM64 fixture this removes `/usr/lib/libz.so.1.3.2` and installs the signed `libz.so.1.4` target.
* [Install metadata](../AlpineInstallMetadata.cs) checks the complete installed package set and compressed size field `S`, including unchanged packages. It preserves unchanged records, reconstructs updated records from signed control fields, directories, file metadata and Q1 file identifiers, derives `/etc/apk/world` from the base and signed checksums and checks the append to `/var/log/apk.log`, including the total derived from the installed size fields `I`. [Script verification](../AlpineScripts.cs) compares the installed scripts and triggers with the pinned baseline and authenticated controls without executing them.
* For the retained Alpine 3.24 profile, `apk-tools 3.0.9-r0` runs the signed BusyBox trigger on a BusyBox upgrade or when an upgrade writes or retires files in a watched directory. The [log check](../AlpineInstallMetadata.cs) accepts the signed patterns `/bin`, `/sbin`, `/usr/bin`, `/usr/sbin`, `/lib/modules/*` and `/usr/lib/modules/*`. The wildcard covers one directory component. An OpenSSL-only or zlib-only update confined to ordinary library and configuration directories must omit the trigger line. Missing expected lines and extra lines both fail inspection.
* Account files `/etc/passwd`, `/etc/group` and `/etc/shadow` and their trailing-dash backups must match the expected BusyBox upgrade and locked Keycloak account at UID 1000 and GID 0. Each file retains the mode and owner of the original. The installation date constrains shadow day fields only. It has no authority over acquisition freshness.

This profile targets the observed Alpine 3.24 upgrade of six existing packages. A different installer layout, transaction sequence, account migration or update crossing midnight UTC may require review. Do not exempt a whole directory to accommodate drift. The [regression fixtures](../../ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineRuntimeInspectionTests.cs) preserve the base layers while changing individual runtime facts. The native Linux ARM64 replay observed 22 changed paths, including 11 generated files. A replay alone cannot qualify a final image.

## Corretto module rule

The [bounded OCI reader](../OciReader.cs) can measure one regular file at `/usr/lib/jvm/java-21-amazon-corretto/lib/modules` up to **160 MiB (167,772,160 bytes)**. The rule applies only to the reviewed `docker.io/library/amazoncorretto` runtime in the `corretto-alpine` v1 profile for `linux/arm64` or `linux/amd64`. The source, runtime and update policy must target the same platform. The host must independently authorize the complete seed and fixed material bytes. The signed APK update mechanism cannot change the base. A new base, even one with a five-byte increase, requires new review and exact graph pins.

[Capture](../CapturedPlan.cs) retains the verified platform and the measured file size, SHA-256, layer position, mode and ownership in memory with every ordered compressed layer digest and rootfs diff ID. [Inspection](../Inspection.cs) verifies the platform and layer prefix before reading the module in the retained baseline and in the actual export. Even identical layers cannot carry the allowance across platforms. The `runtime:corretto-modules` observation reports the expected and observed SHA-256. Recompression, flattening, a new copy in an upper layer, a duplicate, a whiteout or writing through a linked ancestor fails, even if the last visible bytes look correct. The base’s `JAVA_HOME` value and its stock `default-jvm` and `jre` links must survive unchanged. All parent directories must exist when the reader encounters the module and remain directories in the merged tree. The member must have a plain unprefixed USTAR regular header. Extended name and size substitutions cannot grant the allowance.

[Link checks](../CorrettoBase.cs) resolve components within the archive, including links defined later, before applying `..`. A link to the image root or another ancestor exposes the module through an alternate path. If a missing component makes such a route ambiguous, a later entry must resolve it safely before the link disappears or inspection finishes. Only the two stock JVM aliases may point to the Java home. A hard link to a symbolic link could change how a relative target resolves, so this profile rejects it. Each walk permits up to 40 link expansions with the existing 4,096-character path bound. Component tracking consumes the metadata budget.

The [other resource ceilings](api-and-contracts.md#resource-ceilings) still apply, including cumulative expansion, metadata and selected payload budgets. The reader streams the file without retaining its contents. The frontend, other runtime files, added layers and standalone local-tag resolution retain the ordinary 128 MiB member ceiling. [Regression tests](../../ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineCorrettoTests.cs) use synthetic compressed layers and a scripted Docker adapter.

## Image handoff

For the [branded proof](https://github.com/forge-trust/AppSurface/issues/1009), keep artifact groups before the runtime operation. Preserve the original OpenTelemetry API JAR, pristine 1.67.0 replacement and host-captured two-class repair as three independent digests. The archive owner must verify the derived bytes and bind the final destination. Never attach the upstream URL or pristine digest to the repaired file. Supply the reviewed upstream template member via `TemplateBaseline`. Bind the reviewed executable launcher under `/opt/keycloak/bin/` as a theme input and set that same `EntrypointPath`. The supervised profile owns its exact wrapper digest, setting prefix, approved URL values, theme destination and upstream template identity. Replace any synthetic template hash with independently reviewed bytes before a live capture. Neither the wrapper nor the [stock launcher](https://github.com/keycloak/keycloak/blob/26.8.4/quarkus/dist/src/main/content/bin/kc.sh) requests Bash.

Use the [offline build and inspection sequence](../README.md#public-workflow) from materialization onward. Keep the captured plan alive and resolve the local tag with [`KeycloakSecurity.ResolveLocalImageAsync(plan, tag, cancellationToken)`](../DockerInspection.cs) before calling `KeycloakSecurity.InspectAsync(plan, identity, cancellationToken)`. The tag-only overload has no authenticated base evidence. Hand off the verified evidence, recipe, policy, plan and context digests and the exact `KeycloakInspectionImage` manifest, config, platform and ordered diff IDs. Require matching identity before supervised launch, including the single configured wrapper, user `1000:0` and `KC_RUN_IN_CONTAINER=true`. A tag, scripted export or successful version probe alone cannot qualify the wrapper or sign-in.

## Public input observations on 2026-12-20 UTC

The macOS ARM64 host used a Linux ARM64 Docker engine. The raw Keycloak 26.8.2 and Corretto 21 Alpine indexes matched the [issue pins](https://github.com/forge-trust/AppSurface/issues/991). Observed SHA-256 values below are historical observations only. They confer no owner approval or reusable freshness receipt.

| Input | linux/amd64 | linux/arm64 |
| --- | --- | --- |
| Keycloak manifest | `75b5c435a83b530caba5923922f93d47b2e3f8b4ad9e79200581122996653e55` | `694f168ad7d7e4f6bfd95b228d14dcd5d0a8300b2aba8a6d95dcfc848c8aa92b` |
| Corretto manifest | `affe683cb1d6d6ade7f023fba442428df1a4d549a90c5f59c70925f61b8281c4` | `557e5ba80f43286033ccdff58f0c1b1d05419b04832f3757de815c6c26d93beb` |
| [Alpine main](https://dl-cdn.alpinelinux.org/alpine/v3.24/main/) index | x86_64 at 07:03:36, `3b58d73136a746128f6fedc46e6b05730bd5f3f04efa5b108c9c021ef119856e` | aarch64 at 07:03:37, `805741d8c4a72840dbcf6eff6da92bb8db5050841beb46fdfc2816d857a73ae2` |
| Runtime key file | `207e4696d3c05f7cb05966aee557307151f1f00217af4143c1bcaf33b8df733f` | `d11f6b21c61b4274e182eb888883a8ba8acdbf820dcc7a6d82a7d9fc2fd2836d` |

Both index signatures verified against the corresponding pinned runtime keys. OpenSSL 3.5.10-r0 and zlib 1.4-r0 were available for each target. AMD64 offered BusyBox 1.37.0-r35. All six APKs verified and installed offline under emulation, with 29 installed packages. ARM64 offered only 1.37.0-r32 for all three BusyBox packages. Resolution rejected that snapshot against r34.

On 2026-12-21 at 01:47:55 UTC the ARM64 fixture verified the signed main index `v3.24.4-370-g0bac0979b35` with SHA-256 `8509ba50de8a20cf1db0730204435b0db018aca47c5ab1186a0e2ad412e08dd5`. All three BusyBox packages met the floor at r35. The six APKs installed offline on the native ARM64 fixture, with 29 inventory entries and 22 package payloads checked. This observation grants no approval or persistent acceptance. Fetch and verify a fresh snapshot for each native worker. Both complete native image builds, final inspection, vulnerability scans, supervised integration and [independent published package acceptance](../../../releases/release-authoring-checklist.md) remain outstanding.
