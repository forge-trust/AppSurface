# Corretto and Alpine runtime experiment

[Issue #991](https://github.com/forge-trust/AppSurface/issues/991) tracks the runtime work for [the supervised image proof](https://github.com/forge-trust/AppSurface/issues/1009). This source-only slice exercises the six-package policy with signed synthetic snapshots. The [current supported profile](profile-lifecycle.md#current-supported-shape) remains the schema 1 Ubuntu recipe. No Alpine image has passed the release or supervised launch gates.

## Run the controlled proof

From the repository root on a supported Unix host, run the [focused tests](../../../CONTRIBUTING.md#local-verification).

```sh
dotnet test Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests --filter 'FullyQualifiedName~Alpine|FullyQualifiedName~CanonicalGolden'
```

[AlpineResolutionTests](../../ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineResolutionTests.cs) builds a synthetic schema 1 seed per target. The [signer](../../ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineFixture.cs) creates a disposable test key and two signed [APK v2](https://github.com/alpinelinux/apk-tools/blob/master/doc/apk-v2.5.scd) snapshots. The second replaces all three BusyBox packages at r34 with r35. The test removes the source files, rematerializes the first snapshot and compares both context manifests. An independent tiny OCI export and scripted Docker responses exercise inspection. The test does not execute the marker packages, Java or a real Docker build.

## Approval and capture order

The [internal resolution API](../RuntimePackageResolution.cs) is a test seam. Its caller is the trusted consumer host. It has no public CLI or persistence contract yet.

1. Review a complete seed with source profile `keycloak-26.8.2`, version 1 runtime template `corretto-alpine`, one runtime matching the target, one builder frontend, no removals and six exact `RuntimePackageSpec` entries. Retain the [OCI index, platform manifest, config and ordered diff IDs](api-and-contracts.md) for every image. Use local bindings for all material. Name the index `apk-index` and packages `apk-<name>`. Set realistic byte ceilings for future revisions. The snapshot uses suite `v3.24`, component `main`, the single architecture, the exact index URL, the runtime archive as `keyringMaterialId`, and `APKINDEX.tar.gz` mapped to `apk-index`.
2. Author `RuntimeUpdatePolicy` schema version 1. Its canonical bytes bind the seed SHA-256, owner reference, Linux platform, repository directory including architecture and trailing slash, key filename, key-file SHA-256, algorithm and maximum fetch age in seconds (1 through 86400). Bind the SHA-256 of `Write()` to the reserved `runtime-update-policy` identity in the **independently supplied** [host trust policy](../Models.cs). Match the owner reference and explicitly authorize the origin, path, key, algorithm and every fixed material digest. Changing any of those bindings or a rule requires review. Never use a test key for a public package.
3. Pass the protected original acquisition receipt and acceptance state as `RuntimeUpdateState`. The host authenticates the HTTPS acquisition time, URL and raw snapshot digest. A local read cannot renew that time. Supply explicit first use with no prior digest or floors only when creating a new protected record. Otherwise provide the prior receipt digest and all six high-water versions from that record. Scope records to application, profile and platform. The slice validates their shape and enforces floors. Host authentication, durable history verification and compare-and-swap after independent acceptance remain integration work.
4. Call `KeycloakSecurity.ResolveRuntimePackagesAsync(seed, trust, bindings, update, state)` with the reviewed seed digest and files for this snapshot. The host stages the selected candidates by stable ID. The resolver independently derives the permitted versions from the signed index, then verifies the supplied files. A missing or wrong selected file fails the attempt. `RuntimePackageResolution.Write()` returns a path-free preview receipt. Preview never advances acceptance.
5. Pass that result and the current trust policy to the internal `CaptureAsync` overload. It repeats authorization and resolution against verified private copies. Supplying only a derived recipe and digests to the ordinary overload is rejected. Retain `Write(plan.Digest)` as `resolution.json` with the canonical policy, receipt chain, exact recipe and [retained objects](material-retention.md). Never overwrite earlier receipts. A captured plan can materialize again without resolving. Reopening old receipts under current revocations, separately authorized rollback and persistent store transactions remain pending. Never lower the automatic floor on rollback.

Both operations report failures through [Keycloak diagnostics](diagnostics.md). If the token is already cancelled, preview reports `Cancelled` in the `Acquisition` phase and candidate capture reports it in the `Capture` phase. Both report `None` for effects and `NoRetry` for recovery. Capture creates no snapshot in this case. Handle the [typed exception](../Models.cs) without logging local paths or raw causes.

### Package choices

| Name | Signed origin | Controlled mode | Floor |
| --- | --- | --- | --- |
| busybox, busybox-binsh, ssl_client | busybox | LatestRevision | 1.37.0-r34 |
| libcrypto3, libssl3 | openssl | MinimumVersion | 3.5.10-r0 |
| zlib | zlib | Exact | 1.4-r0 plus the platform SHA-256 |

Each rule has `name`, `origin`, `version` and optional `mode`. Omitting the mode selects Exact, which alone requires `sha256`. LatestRevision holds the complete upstream string before the final numeric revision. MinimumVersion permits a new upstream version within the approved branch. Use MinimumVersion for all six public qualification entries. Raise floors by approving a new policy. Never lower them to accommodate mirror lag.

[Selection](../AlpinePackageSelection.cs) orders origins ordinally and compares complete compatible vectors, including unchanged base providers, version constraints and conflicts. Duplicate conflicting identities, ties, unsupported grammar, ambiguous provider ownership and exhausted bounds fail closed. Install-if triggers are outside this solver. The offline installer receives only the six files and inspection rejects unlisted inventory changes. [Verification](../AlpineRepository.cs) reads the approved key from the pinned runtime. This slice accepts one signer and explicit APK signature identifiers RSA256, RSA512 or legacy RSA (SHA-1). Q1 identifies the compressed control member. Record SHA-256 separately for the entire package. For busybox-binsh a target-specific index may refer to a signed noarch payload. Preserve the index architecture and compare the installed database with the signed control architecture.

The [resource ceilings](api-and-contracts.md#resource-ceilings) apply. This profile further limits the raw index to 8 MiB, individual packages to 16 MiB and expansion to 32 MiB per input. See [typed diagnostics](diagnostics.md). For Conflict review the origin, floors and dependencies. For ProvenanceRejected check acquisition time, owner approval and key withdrawal. For DigestMismatch or MaterialUnavailable recover the exact retained bytes. Never retry an older candidate to hide failed verification.

## Inspect the complete runtime

[Inspection](../Inspection.cs) first compares the application tree with the materialized context. [Alpine inspection](../AlpineInspection.cs) requires the ordered base diff IDs and compares every other path, including `/opt`, in both directions. An unchanged node must retain its type, length, SHA-256, link target, mode, UID and GID. For example, the base Java launcher and certificate stores must survive unchanged. A new alias, linked parent, unrelated file or missing directory fails the check.

The offline installation can change only these parts of the runtime.

* Each signed APK supplies its own files and symlinks. Check the actual bytes or link target, mode and ownership. Superseded files must belong to the upgraded package in the pinned installed database and disappear from the final tree. On the native ARM64 fixture this removes `/usr/lib/libz.so.1.3.2` and installs the signed `libz.so.1.4` target.
* [Install metadata](../AlpineInstallMetadata.cs) checks the complete installed package set and compressed size field `S`, including unchanged packages. It preserves unchanged records, reconstructs updated records from signed control fields, directories, file metadata and Q1 file identifiers, derives `/etc/apk/world` from the base and signed checksums and checks the append to `/var/log/apk.log`, including the total derived from the installed size fields `I`. [Script verification](../AlpineScripts.cs) compares the installed scripts and triggers with the pinned baseline and authenticated controls without executing them.
* Account files `/etc/passwd`, `/etc/group` and `/etc/shadow` and their trailing-dash backups must match the expected BusyBox upgrade and locked Keycloak account at UID 1000 and GID 0. Each file retains the mode and owner of the original. The installation date constrains shadow day fields only. It has no authority over acquisition freshness.

This profile targets the observed Alpine 3.24 upgrade of six existing packages. A different installer layout, transaction sequence, account migration or update crossing midnight UTC may require review. Do not exempt a whole directory to accommodate drift. The [regression fixtures](../../ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineRuntimeInspectionTests.cs) preserve the base layers while changing individual runtime facts. The native Linux ARM64 replay observed 22 changed paths, including 11 generated files. A replay alone cannot qualify a final image.

## ARM64 Corretto module rule

The [bounded OCI reader](../OciReader.cs) can measure one regular file at `/usr/lib/jvm/java-21-amazon-corretto/lib/modules` up to **160 MiB (167,772,160 bytes)**. The rule applies only to the reviewed `docker.io/library/amazoncorretto` runtime of the Linux ARM64 `corretto-alpine` v1 profile. The host must independently authorize the complete seed and fixed material bytes. The signed APK update mechanism cannot change the base. A new base, even one with a five-byte increase, requires new review and exact graph pins.

[Capture](../CapturedPlan.cs) retains the measured file size, SHA-256, layer position, mode and ownership in memory with every ordered compressed layer digest and rootfs diff ID. [Inspection](../Inspection.cs) verifies this prefix and remeasures the file in the retained baseline and in the actual export. The `runtime:corretto-modules` observation reports the expected and observed SHA-256. Recompression, flattening, a new copy in an upper layer, a duplicate, a whiteout or writing through a linked ancestor fails, even if the last visible bytes look correct. The base’s `JAVA_HOME` value and its stock `default-jvm` and `jre` links must survive unchanged. All parent directories must exist when the reader encounters the module and remain directories in the merged tree. The member must have a plain unprefixed USTAR regular header. Extended name and size substitutions cannot grant the allowance.

The [other resource ceilings](api-and-contracts.md#resource-ceilings) still apply, including cumulative expansion, metadata and selected payload budgets. The reader streams the file without retaining its contents. The frontend, other runtime files, added layers, AMD64 and standalone local-tag resolution retain the ordinary 128 MiB member ceiling. [Regression tests](../../ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineCorrettoTests.cs) use synthetic compressed layers and a scripted Docker adapter.

## Image handoff

The earliest usable fixture is the synthetic test above. For the [branded proof](https://github.com/forge-trust/AppSurface/issues/1009), keep artifact groups before the runtime operation. Preserve the original OpenTelemetry API JAR, pristine 1.67.0 replacement and host-captured two-class repair as three independent digests. The archive owner must verify the derived bytes and bind the final destination. Never attach the upstream URL or pristine digest to the repaired file. Supply the reviewed upstream template member via `TemplateBaseline`. Bind the executable wrapper as a theme input at `/opt/keycloak/bin/appsurface-entrypoint.sh` and set that same `EntrypointPath`. The server host supplies `APPSURFACE_PRIVACY_URL`, `APPSURFACE_TERMS_URL` and `APPSURFACE_SUPPORT_URL` at launch. Neither the wrapper nor the [stock launcher](https://github.com/keycloak/keycloak/blob/26.8.2/quarkus/dist/src/main/content/bin/kc.sh) requests Bash.

Use the [offline build and inspection sequence](../README.md#public-workflow) from materialization onward. For this internal fixture, keep the captured plan alive and resolve the local tag with [`KeycloakSecurity.ResolveLocalImageAsync(plan, tag, cancellationToken)`](../DockerInspection.cs) before calling `KeycloakSecurity.InspectAsync(plan, identity, cancellationToken)`. The tag-only overload has no authenticated base evidence. Hand off the verified evidence, recipe, policy, plan and context digests and the exact `KeycloakInspectionImage` manifest, config, platform and ordered diff IDs. Require matching identity before supervised launch, including the single configured wrapper, user `1000:0` and `KC_RUN_IN_CONTAINER=true`. A tag, scripted export or successful version probe alone cannot qualify the wrapper or sign-in.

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
