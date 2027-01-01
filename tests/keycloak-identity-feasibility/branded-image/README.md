# Branded server conformance fixture

[Issue #1009](https://github.com/forge-trust/AppSurface/issues/1009) connects [recipe inspection](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/api-and-contracts.md) to [supervised execution](../../../docs/supervised-keycloak-execution.md). Orchard and Harbor are synthetic. Their local tests have no publication, migration, or production authority.

## Support matrix

| Boundary | Pinned requirement | Current proof |
| --- | --- | --- |
| Regression | 26.7.2, Temurin/Ubuntu, Jackson, stock `kc.sh` | Existing [schema 1](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/profile-lifecycle.md) and [legacy volume](../../../docs/supervised-keycloak-execution.md#legacy-volume-migration) controls remain in force |
| Candidate source | `quay.io/keycloak/keycloak:26.8.4@<reviewed platform manifest digest>` | Preparation only. The supplied multi-platform source index is `sha256:d6fa62cdbf02f731d58ecc23d26dc90d3696a7bd839d6452189ad19b454bb165`; ARM64 is `sha256:9e492e285f1fc43166e7d57dc3c65dc0bb4ed91655e09277e6ba7b10be619824`, and AMD64 is `sha256:0e7db0ed311b10b5e379c6a6315a6c107b05e58e4b2eeb3ee551a9d2c8400f4f`. No image acceptance or live qualification is implied |
| Candidate runtime | The separately selected Corretto/Alpine runtime for 26.8.4 | Recipe, platform-specific packages, current authority and inspection remain pending. Do not reuse 26.8.2 image or package evidence |
| Java | Guava 33.7.2-jre and MariaDB 3.5.11 are unchanged source JARs. OpenTelemetry API, common and context remain one 1.62.0 → 1.67.0 replacement group | Both platforms measured Guava SHA-256 `b530942257fb935f8b2cfaa5f8eb5bd59c555fd8e8d01b8ce98912e077ea606c` and MariaDB SHA-256 `42604178b9e57ec08ee0035079961516f086e455d0141f0b22c6eff29fb2fff4`, matching the prior pins. Require these exact hashes at their 26.8.4 source JAR paths and declare no replacement groups for them. Use one closed OpenTelemetry group with the three coordinates, its API repair, then runtime |
| Branded launch | `1000:0` image config, `KC_RUN_IN_CONTAINER=true`, one reviewed executable, three exact public HTTPS links | Synthetic wrapper and Docker observations only |
| Theme | Candidate Harbor overlay against the selected Linux platform source manifest, copied FreeMarker template with reviewed upstream member, read-only live source, caches disabled | Both 26.8.4 theme archives have SHA-256 `bb174cbfa8e4a13af0987a18127547f3fd2c83adc6e39bb87f913987629a20ae`. Their extracted `theme/base/login/login.ftl` members are 7,747 bytes with SHA-256 `8b179d40968e07776b9c9c4b46103f8e3489eaaa249d18be202ddcd3da565e34`, matching the public tag comparator and prior baseline. The real Harbor override adds a five-line, three-link navigation block |
| Supervision | macOS ARM64 host, Linux ARM64 image, private bootstrap and pinned transport | The [offline registration harness](../integrated-host/README.md) checks Skoolit and Google settings and rejects stale image references. Existing and fresh test volumes, restart, shutdown, recovery and browser proof require separately authorized candidate qualification |

## Java handoff

The [reviewed replacement list](https://github.com/forge-trust/skoolit/blob/132ea576a6fcdac48f756771b2aaec37a0437183/deploy/keycloak/Dockerfile) preserves the filenames under `/opt/keycloak/lib/lib/main/`. For 26.8.4, require the unchanged Guava and MariaDB hashes at their source JAR paths and omit replacement operations for both. Use one closed [artifact replacement group](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/Models.cs) for the three aligned OpenTelemetry modules. Pin their original JARs from the selected source and independently approve the new Maven bytes. A whole-JAR replacement cannot retain the new API while restoring only two old classes, so bind and replay the derived API repair as a separate material.

Only `io/opentelemetry/api/internal/ConfigUtil.class` and `io/opentelemetry/api/internal/InstrumentationUtil.class` come from 1.62.0. Everything else, including the propagator, must match 1.67.0. The repaired API is a distinct derived material. Preserve the original, pristine replacement and derived SHA-256 values separately. Never assign the upstream Maven download digest or URL to the derived output.

[OpenTelemetryApiRepair.CreateAsync](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/ArchiveTransformer.OpenTelemetry.cs) is the public preparation step. Supply the two paths and their approved digests in writable, private staging, an absent output and a cancellation token with the enclosing operation deadline. It checks metadata versions and input hashes on private copies, refuses signed archives, aliases and versioned shadows, stores entries without compression with normalized order, timestamp and file or directory modes, then reopens and compares the complete inventory before atomic publication. Limits are 4,096 entries, 1 MiB per entry, 8 MiB compressed per input and output, and 32 MiB expanded per archive. Invalid inputs fail with `InvalidDataException`. Cancelled or failed copies cannot replace a prior output.

For [capture](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/CapturedPlan.cs), bind the pristine JAR and derived JAR as separate materials. Pin the derived hash in the API replacement at the original 1.62.0 destination and the host policy, with `CapturedHostInput` and a local binding. Keep the independently verified original digest in the replacement's original reference. The inspector must report the derived hash at that destination. Pass the returned `OpenTelemetryApiRepair` directly to the server binding. For 26.8.4, the single closed artifact-replacement group covers API, common and context only. The branded inspection also compares the two unchanged Guava and MariaDB source JAR hashes and all selected file observations. The repair is outside schema 1 and its Jackson transformer. A whole-JAR observation alone cannot attest how those bytes were derived. Retain the two inputs and replay the bounded repair for comparison before accepting that digest. JVM linkage with the SDK and exporter remains a live check.

## Image and launch handoff

### Review the complete profile

The [review declaration](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakBrandedProfile.cs)
selects one executable, two HTTPS origins, a public setting prefix and one theme with one upstream template.
Review those fields **together** with the plan and manifest in a trusted host. The adapter compares bytes and
identities. It cannot determine whether a script or template is safe or whether an operator controls a domain.
Never turn a candidate's own values into its approvals.

| Independent input | Orchard control | Harbor control |
| --- | --- | --- |
| Wrapper and destination | [entrypoint.sh](entrypoint.sh) at `/opt/keycloak/bin/appsurface-entrypoint.sh` | [entrypoint.sh](harbor/entrypoint.sh) at `/opt/keycloak/bin/harbor-entrypoint.sh` |
| Wrapper SHA-256 | `31a2dbb4efe0a79b291c9ec3edb4be889686bfe51361a19aad7ca512673dcd6d` | `c8090049cddb1233438e81051131f7c59897a04a2c1c183d3bc93e980055022b` |
| Setting prefix and exact links | [APPSURFACE](fixture.json) | [HARBOR](harbor/fixture.json) |
| Legal and support origins | `https://orchard.example` and `https://help.orchard.example` | `https://legal.harbor.example` and `https://desk.harbor.example` |
| Mounted theme root | [theme](theme/) at `/opt/keycloak/themes/orchard` | [theme](harbor/theme/) at `/opt/keycloak/themes/harbor` |
| Upstream member below `theme/base/` | [login/footer.ftl](baseline/login/footer.ftl) | [login/login.ftl](harbor/baseline/login/login.ftl) |
| Synthetic member SHA-256 | `3e81a9f78b2c15268b29e1f3a18ada54304c0d46fc7337bf966fdcb30a9b862e` | `ac0bdaa0d337ac803434ec5c44e7f3769a4d2ed267ae347a2486d168dd5b9b2e` |

Choose a wrapper matching `/opt/keycloak/bin/[a-z][a-z0-9-]{1,47}-entrypoint.sh`. Set the recipe's
`EntrypointPath` to that path and capture the wrapper there as a theme input. Inspect mode 0755, owner
`1000:0`, the single configured executable and `KC_RUN_IN_CONTAINER=true`. Require exact URL validation
and argument-preserving `exec` of [kc.sh](https://github.com/keycloak/keycloak/blob/26.8.4/quarkus/dist/src/main/content/bin/kc.sh).
Test the captured shell, Java, [kcadm.sh](https://github.com/keycloak/keycloak/blob/26.8.4/integration/client-cli/admin-cli/src/main/bin/kcadm.sh),
`readlink -f`, `dirname`, `grep`, `sed` and `xargs` on Alpine. The fixture wrappers exit 64 with only
the failed key on URL mismatch. No command, extra argument or arbitrary environment map is accepted.

Use a prefix matching `[A-Z][A-Z0-9]{1,31}` other than `KC`, `KCRAW`, `JAVA`, `JDK`, `QUARKUS` or `OTEL`.
The server alone receives `_PRIVACY_URL` and `_TERMS_URL` under that prefix with the legal origin plus
`/privacy/` and `/terms/`, and `_SUPPORT_URL` with the support origin plus `/support/`. Supply lowercase
ASCII HTTPS DNS origins with a dotted host and alphabetic suffix. Omit trailing slashes, ports, credentials,
paths, queries and fragments. These public links grant no callback or tunnel authority.

Use the [login theme name and source policy](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md#source-policy).
Capture the entire login tree at its reviewed destination, including any public
[asset catalog](harbor/theme/login/resources/img/assets.json) at exactly `login/resources/img/assets.json`.
The catalog must be pinned and inspected. Stock themes and other JSON paths keep the ordinary restrictions.
The only theme input allowed alongside the login tree and wrapper is the optional
[checksum list](harbor/theme-manifest.sha256) at `/opt/keycloak/theme-manifest.sha256`. It must match
the complete tree in ordinal path order, one lowercase SHA-256, two spaces, `<theme>/login/…` and LF
per file, encoded as UTF-8 without a BOM. Keep this file outside the editable theme root.
For live replay extract the actual member from the approved source JAR, pin its archive and member hashes in
`TemplateBaseline`, and review the override against it. Harbor's placeholder form cannot replace that review.
`TemplateSha256` hashes the upstream member. The customized template hash, source manifest digest and aggregate
baseline manifest digest identify different content.

### Register through the public adapter

Prepare the repair before capture. Retain the result in process or reproduce it from the two approved inputs
at a fresh output path. The [Alpine lifecycle](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/alpine-runtime.md)
must supply the captured plan and verified local ARM64 image. For [#991](https://github.com/forge-trust/AppSurface/issues/991) use its plan-aware `ResolveLocalImageAsync(plan, tag, cancellationToken)` for the Corretto base.
Pass the same plan to [inspection](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/Inspection.cs) and registration.
A serialized report, local tag, config ID or index alone cannot authorize launch.
The [standalone registration example](ReviewedBrandedLaunch.cs) takes the resulting plan and evidence
from the caller. Compile it in the AppHost with both candidate libraries. The host supplies the approved
paths, digests, credentials and test volume in this Harbor example.

```csharp
var repair = await OpenTelemetryApiRepair.CreateAsync(
    (originalJar, originalSha256), (pristineJar, pristineSha256), absentOutput, cancellationToken);

// The capture host passes the live plan and evidence to registration after inspection.
var profile = new AppSurfaceKeycloakBrandedProfile(
    "/opt/keycloak/bin/harbor-entrypoint.sh", approvedWrapperSha256,
    "HARBOR", "https://legal.harbor.example", "https://desk.harbor.example",
    "harbor", "login/login.ftl", approvedUpstreamMemberSha256);
var image = AppSurfaceKeycloakImageReference.Parse(approvedTaggedReferenceWithManifestDigest);
var review = new AppSurfaceKeycloakBrandedImageReview(approvedPlanDigest, image, profile, existingVolume);
var run = ReviewedBrandedLaunch.Register(builder, adminUsername, adminPassword, credentials,
    review, plan, evidence, repair, privateThemeCopy, reviewedBaselineDirectory, testVolumeName);
```

Use the same typed parameters, workload registration and `SupervisedRun.RunAsync` lifetime as
[the supervised example](../../../docs/supervised-keycloak-execution.md#register-and-run).
Keep administrator, broker, seed and client secrets in its private bindings. FreeMarker can render environment
values. Never put secrets in the image, URLs, arguments, environment or evidence.
Omitting [UseBrandedImage](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakSupervisedOptions.cs)
retains the stock path. Calling it selects the reviewed tagged reference for theme registration and the bare
manifest for local creation. The [binding](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/SupervisedKeycloakBrandedImage.cs)
requires matching security mode, platform, plan, recipe and policy digests, runtime probe checks and unique
file and baseline observations. An unsupported review fails with `ASKEYC010`. Registration requires the matching
theme, repository, manifest, mounted files and baseline. The source is checked again just before read-only mount.
Only edit a private live copy after launch and start from a fresh reviewed copy on restart.

The [Docker store](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/DockerInspection.cs) must resolve the bare
platform manifest to that same engine ID at preflight and again before creation. The created container must match
the recorded image, wrapper, three public links, user, mounts and isolation before start and cleanup. For the
standalone branded server, schema 4 preserves the wrapper and ordered assignment digest in `BrandedLaunchDigest`.
It stores no URLs. Keep the same adapter revision for recovery.

### Volume and stop evidence

Use a new test-owned name with `existingVolume = null` for the fresh case. For a previously created 26.8.4
test volume, set `AppSurfaceKeycloakBrandedVolumeReview(DaemonId, Name, CreatedAt, Mountpoint, DeviceMajor,
DeviceMinor, Inode, BirthSeconds, BirthNanoseconds)` from an independent record of the Docker metadata and
[physical root](../../../docs/local-keycloak-volume-identity.md). Keep private paths out of shared receipts.
Neither a matching UID nor this record proves the H2 version. Never approve a consumer or stock volume.
Missing, unexpected or changed volume metadata blocks reservation. A changed physical root blocks server launch
after the read-only observer. Preparation failure surfaces as `ASKEYC028`.

Run fresh, existing `1000:0`, mixed ownership and restart cases. Observe root and H2 ownership and modes
before and after each run. Historical UID requires matching root and database ownership when H2 exists.
Fresh or mixed data keeps the host-user rule. Verify restart without initialization and stable logical identities.
For each success, failure and cancellation retain independent stopped-before-clean observations and the
[supervised result](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/AppSurfaceKeycloakSupervisedOptions.cs)
fields `ExitCode`, `Code`, `OwnerId`, `ActiveRetained`, `StopSeconds` under the shared 30-second stop budget.
Exercise owner loss and [guarded recovery](../../../docs/supervised-keycloak-execution.md#shutdown-and-guarded-recovery).
Require `RecoveryOnlyCompleted`, `WorkloadsStarted=false` and `Cleared=true` only for verified stopped ownership.
Preserve uncertain markers and volumes.

## Reproduction and outstanding proof

Run the [synthetic handoff tests](../../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests/BrandedImageTests.cs) on any host. They require unchanged Guava and MariaDB source hashes, one three-coordinate OpenTelemetry group and the runtime operation, match the recovery schema to the whole container roster, and reject incomplete launch settings even for a stopped server. Run the commands below from the repository root on macOS ARM64 for the native supervised workflow cases. Other hosts skip those cases.

```sh
python3 -B -m unittest discover -s tests/keycloak-identity-feasibility/branded-image
node --test tests/keycloak-identity-feasibility/supervised-browser.test.mjs
dotnet test Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests --filter 'FullyQualifiedName~OpenTelemetryCompatibilityTests|FullyQualifiedName~ArchiveTests'
dotnet test Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests --filter 'FullyQualifiedName~Branded|FullyQualifiedName~SupervisedWorkflowTests|FullyQualifiedName~SupervisedRecoveryTests|FullyQualifiedName~SupervisedDockerTests|FullyQualifiedName~SupervisedImageTests|FullyQualifiedName~ThemeOptionsTests'
```

### Live replay after independent approval

For [combined acceptance](../package-consumer/README.md), record the frozen Git revision and fixture hashes.
Keep [#991](https://github.com/forge-trust/AppSurface/issues/991) records separate per Linux platform. Retain the
source index, platform manifest, config, platform and ordered diff IDs, update policy and resolution SHA-256,
recipe, policy, plan and context digests and the `appsurface-keycloak-observed-image-v1` input identities, output
image and checks. Match the approved ARM64 output manifest to both Docker observations and the launched server.
Record wrapper, baseline, theme and all three repair hashes and the sanitized volume and stop results above.

With the [prepared browser closure and configuration](../README.md) and running AppHost, use a new evidence
directory per loopback or approved HTTPS tunnel case. Set `ThemeEdit.Brand` to `harbor`, `InitialMarker` to
`harbor-first`, `EditedMarker` to `harbor-second` and `CssPath` to the private copy's absolute
`login/resources/css/acceptance.css` path. For Orchard use `orchard`, `orchard-first` and `orchard-second`.
The [driver](../supervised-browser.mjs) overwrites that copy. Omit Brand for unbranded replay. Unknown brands fail.

```sh
node "$DRIVER/supervised-browser.mjs" "$PUBLIC_CONFIG" "$PRIVATE_TEST_INPUT" "$CHROMIUM" "$BROWSER_OUT"
```

Require exit zero and a passing `receipt.json` with `resourcesClosed=true`, the matching
`harbor-rendered-public-links` or `orchard-rendered-public-links` assertion, served CSS before and after edit,
exact callback and post-logout challenges and expected local routes. Links are read before editing or submitting
credentials and never followed. Record the pinned backchannel and confidential code exchange from the web host,
and retain human provider evidence separately. Never retain credentials, cookies, codes or tokens.

The tests use synthetic class payloads, a stand-in launcher, simulated Docker and browser observations, and loopback listeners. Keep native AMD64 image coverage separate from ARM64. The reported ARM64 BusyBox r32 is below the required r34 floor. Pending for [#888](https://github.com/forge-trust/AppSurface/issues/888) are the immutable local image and receipt, actual launcher and H2 restart and recovery, served CSS and rendered links, exact loopback and approved tunnel callbacks, pinned backchannel, real code exchange and logout. Record human external-provider acceptance separately. Do not infer package, API or release approval.
