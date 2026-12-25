# Independent Alpine package exercise

This is the pure-library input for [combined acceptance](../package-consumer/README.md). The [standalone consumer](Program.cs) compiles against exactly one NuGet package outside the checkout. Its [driver](verify.sh) creates an absent private output directory, copies the [SDK selection](../../../global.json), clears NuGet sources and fallback folders, restores into new caches, checks the package SHA-256 and runs the controlled cases. Use only trusted packages and a trusted parent directory. NuGet can execute build logic.

## Controlled run

On Unix with the pinned SDK and `shasum`, set `ROOT` to a fresh private physical path outside this checkout. From the checkout root run the [fixture exporter](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineConsumerExportTests.cs). It supplies disposable public keys, inert APKs and two independent test approvals. No private key leaves the test process.

```sh
export FIXTURES="$ROOT/fixtures" OUT="$ROOT/consumer"
APPSURFACE_ALPINE_FIXTURES="$FIXTURES" dotnet test Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests \
  --filter FullyQualifiedName~ExportsCanonicalOfflineConsumerInputs
```

For a local rehearsal set `VERSION=0.0.0-local.991` and `FEED="$ROOT/feed"`. Pack the [pure library](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/README.md) with the shared developer caches. Populate the flat feed with the matching third-party archives from the locked restore. For this revision they are BouncyCastle.Cryptography 2.7.0 and ZstdSharp.Port 0.8.8. Verify their NuGet content hashes against the [lock file](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/packages.lock.json). Set `PURE_SHA256` to the recorded archive SHA-256.

```sh
dotnet pack Auth/ForgeTrust.AppSurface.Auth.Keycloak -c Release -m:1 -p:RestoreLockedMode=true \
  -p:Version="$VERSION" -p:PackageVersion="$VERSION" -o "$FEED"
shasum -a 256 "$FEED"/ForgeTrust.AppSurface.Auth.Keycloak.*.nupkg
export VERSION FEED PURE_SHA256
sh tests/keycloak-identity-feasibility/alpine-consumer/verify.sh
```

After [release authorization](../../../releases/release-authoring-checklist.md), use a fresh output and the same exact published version and authorized package SHA-256 as [#888](https://github.com/forge-trust/AppSurface/issues/888). Set `FEED=https://api.nuget.org/v3/index.json` and repeat only the driver with fresh fixtures. Preserve restore metadata and both `controlled.json` records. Do not combine local and published results.

Each platform independently exercises mixed-policy BusyBox r34 → r35 with r34 absent, rejects upstream 1.37.1-r0 under LatestRevision and accepts it under a separate MinimumVersion test approval. The consumer checks all six context APK hashes, moves the original inputs out of reach, reopens the first pinned capture and compares plan and offline context digests. The [preview example](../../../examples/auth-keycloak-alpine/README.md) uses the same inputs. Test pins and explicit synthetic first use apply only inside these new test scopes. No test package executes. Protected acceptance and scripted image inspection are exercised separately by the [lifecycle tests](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineLifecycleTests.cs).

## Native qualification after approval

Both workers are **pending**. Neither historical repository observations nor fixture output can authorize live acquisition. Obtain independent approval for the exact [#991 seed, index pins and policy](https://github.com/forge-trust/AppSurface/issues/991), including the source, runtime and frontend archives, platform manifests, configs, ordered layer identities, reviewed signing key file, Java inputs, launcher and real upstream template baseline. Require the protected prior receipt chain or an explicit first-use decision for that scope. A missing platform, fresh signed snapshot, key authority or floor stops that worker. Never lower a floor or reuse the other result.

| Native Linux worker | Alpine v3.24 main | Separate records |
| --- | --- | --- |
| linux/amd64 | x86_64 | amd64 acquisition, build, rebuild, inspection, start, scans |
| linux/arm64 | aarch64 | arm64 acquisition, build, rebuild, inspection, start, scans |

1. Repeat the isolated consumer run per native worker. Attest actual host and Docker engine architecture, native execution, builder and tool versions independently. The [native entry point](Native.cs) checks process, OS, target and profile. Host controls must exclude emulation. Use a separate fresh physical working directory per worker with reviewed `seed.json`, `update.json` and `fixed/` containing non-APK files named by material ID. Use all six MinimumVersion rules at the [qualification floors](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/alpine-runtime.md#package-choices).
2. Export exact `VERSION`, `SOURCE_REVISION`, `TARGET`, `APPLICATION`, `TRUST_FILE`, `PROTECTED_ROOT` and `PRIOR_RECEIPT` from protected host configuration. Only a separately authorized new scope uses the literal `explicit-first-use`. Run the following stages from that directory. Save command logs and each JSON result independently.

```sh
(
    set -eu
    unset RESOLUTION_DIGEST
    CONSUMER="$OUT/bin/Release/net10.0/Consumer.dll"
    ALPINE_NATIVE_STAGE=acquire dotnet "$CONSUMER"

    # Retain this worker's ResolutionDigest from the acquisition JSON independently of archive/.
    # This pins the receipt and grants no approval.
    printf 'Disable networking on the builder and host, then paste the retained ResolutionDigest.\n' >&2
    IFS= read -r RESOLUTION_DIGEST
    printf '%s\n' "$RESOLUTION_DIGEST" | LC_ALL=C grep -Eq '^[0-9a-f]{64}$'
    export RESOLUTION_DIGEST

    ALPINE_NATIVE_STAGE=build LOCAL_TAG=local:qualified-first dotnet "$CONSUMER"
    ALPINE_NATIVE_STAGE=rebuild LOCAL_TAG=local:qualified-second dotnet "$CONSUMER"
)
```

3. Retain `archive/resolution.json`, all objects and each inspection JSON. Bind source revision, package version and archive SHA-256, native worker, repository URL, signed index digest and acquisition UTC, approved policy digest, selected names, versions and hashes, recipe, capture-policy, plan and context digests. Record both exact output manifests, configs, platforms and ordered diff IDs. Compare the same pinned resolution, context, installed inventory, package payloads, runtime observations, theme and launcher on both runs. Docker output identities can differ. Require the wrong-image negative control, both real starts and all [existing scan gates](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/profile-lifecycle.md#required-reevaluation-checklist).
4. The [branded launch owner](https://github.com/forge-trust/AppSurface/issues/1009) consumes the live plan and verified evidence in process. Reopen and inspect again in that host when crossing a process boundary. This driver never advances the journal, authorizes a launch or issues release acceptance. Use the [acceptance and rollback contract](../../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/alpine-runtime.md#retention-replay-and-acceptance) only after independent image acceptance.
