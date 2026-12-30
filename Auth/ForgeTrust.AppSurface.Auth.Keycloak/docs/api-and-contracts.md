# API and JSON contract

The separate #888 identity declarations are documented in the [immutable identity configuration reference](../../../docs/identity-configuration.md).
The [run-scoped credential-reference reference](../../../docs/client-credential-reference.md) covers guarded client reads,
including the qualified platform and custody limits. Supported adapter lifecycle acceptance remains pending the
[lifecycle gate](../../../docs/plans/issue-888-keycloak-identity-readiness.md#feasibility-results).

## Public entry points

`KeycloakCanonicalJson.ReadRecipe(ReadOnlySpan<byte>)` and `ReadPolicy` reject unknown, duplicate, missing, trailing, or incorrectly typed JSON properties and validate the closed schema. `Write` emits the canonical bytes used for recipe and policy identities. Canonical bytes, rather than formatting or file paths, produce the recipe SHA256.

`KeycloakSecurity.CaptureAsync` accepts a `KeycloakSecurityRecipe`, an independently approved `KeycloakMaterialTrustPolicy`, `KeycloakCaptureInputs`, and an absent destination. It returns `CapturedKeycloakPlan` only after all declared material is copied and verified. `CapturedKeycloakPlan.Digest`, `RecipeDigest`, `PolicyDigest`, `Platform`, and `Mode` are stable evidence fields. Dispose the plan after accepted operations complete.

`KeycloakSecurity.MaterializeAsync` accepts an accepted plan and an absent context directory. `KeycloakBuildContext.Digest`, `DirectoryPath`, and `RepairedCliSha256` identify the result. `Verify` revalidates the context. `CreateDockerBuildArguments` returns fixed Docker 29-compatible arguments and validates the local tag; it never invokes Docker or publishes.

Archive repair preserves the captured source file's Unix mode when installing the transformed bytes. The context manifest records that restored mode, and `Verify` checks it along with the repaired digest. The host's file-creation umask does not define the repaired archive's permissions; see the [engine decision guide](engine.md) for the transformation boundary.

`KeycloakSecurity.ResolveLocalImageAsync` accepts a host image reference and returns the immutable `KeycloakInspectionImage` resolved by the Docker 29 containerd adapter. The adapter is the safe handoff from a mutable local tag to the actual manifest, config, platform, ordered diff IDs, and full export hash checks. It does not trust image labels. Classic Docker image stores that expose only config metadata fail as unsupported because they cannot prove the selected manifest graph. `KeycloakSecurity.InspectAsync` accepts that resolved identity and the plan, returning `VerifiedKeycloakImageEvidence` only after every declared check, each actual theme file hash, and, in security mode, the read-only probe pass. Theme-only inspection instead preserves the source configuration and filesystem outside the declared application tree, and explicitly reports that security customization was not evaluated. A config digest of all zeroes, an unrelated image, reordered layers, or a changed theme file must fail.

## Complete input files

`recipe.json` contains the entire `KeycloakSecurityRecipe`: schema version 1, source index and platform identity, runtime/frontend identities, ordered operations, `templateBaseline`, mode, Keycloak version, entrypoint, theme inputs, captured material IDs, source profile, every material reference, and resource limits. `templateBaseline` is either `null` or an object with `archivePath`, `archiveSha256`, `entry`, `sha256`, and `materialId`. Security mode requires one reviewed runtime profile. Runtime/frontend and source archives need their exact index, selected manifest, config, and ordered diff IDs. When a theme destination ends in `.ftl`, the baseline object is mandatory and its archive member must match the reviewed captured source material during capture.

A `themeInputs` row whose `destinationPath` equals `entrypointPath` supplies the captured entrypoint bytes, including when that path is the default `/opt/keycloak/bin/kc.sh`. Materialization verifies the captured digest and installs that input with mode `0755`, replacing the source script. With no matching row, the default entrypoint retains its source bytes; a custom entrypoint requires exactly one matching input. Other theme inputs retain mode `0644`. Review the entrypoint as executable material under the same [capture and material-retention contract](material-retention.md); changing the caller's original file after capture does not replace the accepted bytes.

The canonical recipe example for a reviewed `.ftl` theme therefore includes:

```json
"templateBaseline": {
  "archivePath": "/opt/keycloak/lib/lib/main/org.keycloak.keycloak-themes-26.7.2.jar",
  "archiveSha256": "<sha256 of the retained source archive>",
  "entry": "themes/keycloak/login/login.ftl",
  "sha256": "<sha256 of the exact retained entry>",
  "materialId": "source-material-id"
}
```

The values above are contract-shaped examples only. Supply the actual retained archive and entry hashes from the reviewed fixture manifest; do not copy placeholder values into a recipe.

`policy.json` contains the independent owner approval reference, exact HTTPS origins and path mappings, exact coordinate mappings, digest map, signing fingerprints and algorithms, withdrawn keys, and historical release hashes. It cannot broaden the recipe.

`bindings.json` contains `reviewedRecipeId` equal to the lowercase SHA256 of `KeycloakCanonicalJson.Write(recipe)` and `localInputs` entries with `materialId`, local path, SHA256, and a maximum byte bound. Each local binding must name an explicit `CapturedHostInputs` entry. A cached downloadable material retains its exact HTTPS URI and must pass the same origin, namespace, digest, metadata and signed-repository checks as a newly acquired input. Only a material explicitly marked `CapturedHostInput` may omit its URI. In the compiled sample, relative `localPath` values resolve against the directory containing `bindings.json`; command-line project/input/output arguments still resolve from the current working directory. Local paths are capture-only and never enter recipe identity.

The checked-in [neutral fixtures](../../../examples/auth-keycloak-security-recipes/fixtures/README.md) contain complete inputs for both target platforms. Their `target-platform.json` is a retained observation, not an expected result for a fresh build. For direct SDK callers, `target-platform.json` contains the host-observed final `manifestDigest`, `configDigest`, `platform`, and ordered `diffIds`. The caller supplies this identity from the actual immutable image. The sample resolves its explicit local tag through `ResolveLocalImageAsync`; callers that already hold verified immutable identities can supply those directly to `InspectAsync`.

Materials must preserve the original source archive and exact retained runtime/frontend archives, indexes, manifests, configs, signed OS indexes, package bytes, themes, and replacement artifacts. The entrypoint is a captured, canonical path under `/opt/keycloak/bin/`; the generated Dockerfile encodes it as a JSON argument array. Missing associations are rejected. A source digest alone is insufficient to prove an embedded module coordinate.

## Resource ceilings

The validation ceiling is 1 GiB per material, 65,536 archive entries, 1 GiB expanded archive bytes, 1 GiB output bytes, and a 300-second operation deadline. The recipe may choose lower values. The bounded readers also apply their narrower format limits: release 1 MiB, keyring 8 MiB, compressed package index 8 MiB, expanded package index 32 MiB, Maven archive 256 MiB, and a manifest entry 16 MiB with a 64 KiB manifest main section. The engine keeps acquisition aggregate bounded and cleans owned staging/context scratch after failure.

OCI regular members have a 128 MiB default ceiling. Original source verification retains its 256 MiB ceiling. The internal [Corretto module rule](alpine-runtime.md#corretto-module-rule) permits one canonical regular member up to 160 MiB in a verified Linux ARM64 or AMD64 runtime base. A final image must preserve the platform, exact base and file. All added layers retain the 128 MiB limit. Archive transformation retains its separate 64 MiB entry limit.

These are finite input, archive, output, and deadline bounds, not a promise about process RSS. The implementation reserves metadata and uses bounded BCL streams/collections; the metadata reserve must not be described as a 512 MiB RSS guarantee. Callers should budget host memory for the selected material and Docker 29 build separately.

## Host preconditions

The supported profile is Unix file modes, Docker 29-compatible offline OCI build support with the containerd snapshotter, an absent destination for each operation, and a host that can provide the complete explicit JSON and local captured bindings. The managed package uses only its two declared runtime dependencies; ZstdSharp.Port is used for compressed Debian payloads. Python is confined to CI harnesses and is not required by the package or sample. The host owns process supervision, image tagging, registry publication, secrets, and deployment.

## Observed evidence

Passing evidence includes the plan, canonical recipe and independent policy digests; safe source/runtime/frontend index, manifest, config and platform identities; evaluated operation profile versions; reviewed template baseline; inspector/transformer versions; and actual expected/observed checks. Each check carries a stable `Id`, declared `OperationId`, and `Outcome` of `passed`. Failed or unsupported checks throw a [typed diagnostic](diagnostics.md) and cannot produce passing evidence. In security mode, filesystem scope is the complete application tree, complete installed-package inventory, signed package payloads and explicit runtime profile facts. Unrelated host-composed paths outside the application tree are outside those checks; security evidence does not assert a complete root-filesystem allowlist. Theme-only mode additionally requires preservation of the source filesystem outside the application tree. Image references, host input paths, process output and realm data are excluded. Evidence is an observation record; [scan and release gates](host-prerequisites.md) remain separate.


## Ownership and evolution

Read [profile review/retirement](profile-lifecycle.md), [material retention](material-retention.md), and [coherent-version/schema migration](migration.md#coherent-versions-and-schema-changes) before changing approved inputs. Captured plans permit accepted concurrent readers with separate output destinations. Dispose only after all accepted operations return; disposal prevents new entry but preserves snapshot files for explicit host cleanup. Missing/tampered/disposed inputs cannot establish new passing evidence. Keep every absent-destination precondition and inspect unknown effects before retry; the [four recovery procedures](diagnostics.md#four-recovery-walkthroughs) describe those cases.


For correlated progress and the distinction between host receipts, stage records and passing observations, read the canonical [stage-events contract](stage-events.md) and [sample output-file reference](stage-events.md#sample-output-files).


## Internal bounded stream contracts

The Debian reader's `Slice`, `SingleByteReadStream`, `TokenCheckingStream`, `Limited` and `Sink`, the signed repository's `BoundedReadStream`, and the OCI reader's `HashingStream` and `Deadline` are internal implementation types exposed to the existing friend test assembly. They do not add SDK entry points or caller extensibility. They let tests verify the real parser transport boundaries without private reflection: exact byte hashing, array/span equivalence, bounded expansion, cancellation, partial reads, capabilities, and rejection of seek/write operations on read-only streams. `Slice` leaves the enclosing package lifetime with the caller; these wrappers do not grant ownership of caller streams. The parser owns and disposes its enclosing file/decompressor separately.


`AtomicFilePublication` is the internal same-filesystem create-if-absent boundary for completed evidence, acquired materials, repaired archives and binary exports. Unix hosts use the standard `link` primitive to create the destination only if no filesystem node exists, then best-effort remove the owned staging name; they never fall back to a partial copy or replacement rename. Windows uses the framework non-overwrite move; capture and inspection profiles remain Unix-only. Link creation is the commit point. A failed staging-name cleanup after commitment preserves the accepted output and does not report publication failure. The compiled sample links this same internal source for its host/progress sidecars; consumers of the package need no source file or external executable at runtime. See [filesystem prerequisites](host-prerequisites.md) for the supported host boundary.

The internal `ContextMaterialization.MaterializeAsync` prepares `ContextMaterializationResult` from its private stage before publishing the directory: the manifest identity, expected final-file hashes and final-directory modes all describe that prepared tree. Its optional `metadataPrepared` and `publishDirectory` callbacks are internal friend-test seams for deterministic preparation and publication controls. After metadata preparation, the method checks cancellation again immediately before the directory move; the public [`KeycloakSecurity.MaterializeAsync`](#public-entry-points) path does not expose a callback and uses the normal same-parent directory move. After materialization, [`KeycloakBuildContext.Verify`](#public-entry-points) revalidates the manifest and tree when the host is about to use the context. Revalidation detects changes observed during that check; it does not lock the directory or prevent later host mutations. Keep the destination private to the host and verify it at the use boundary, following the filesystem limits in [host preconditions](host-prerequisites.md) and typed failures in [diagnostics](diagnostics.md).

The internal `ResolveLocalImageCoreAsync` and `InspectCoreAsync` orchestrations are the same implementations used by the public resolver and inspector. Their optional internal `DockerInspectionCommand` seam permits deterministic protocol-failure controls in the friend test assembly; production public entry points always choose the fixed Docker adapter. This grants no caller-provided observation, command callback, executable path or shell extension through the SDK API. Scripted transport tests complement the retained actual-image gates and cannot satisfy those gates by themselves.

The internal OCI stream boundaries `OciReader.Spool` and `OciReader.ReadBounded` are intentionally available to the friend test assembly. `Spool` writes an owned scratch file while enforcing the declared length, incremental SHA-256 and invocation deadline; its caller owns scratch cleanup after rejection. `ReadBounded` allocates only the preflighted fixed metadata length, requires exactly that many bytes and end-of-stream, and checks cancellation between reads. They accept already bounded internal parser inputs; they add no public transport, extraction or policy extension point. Tests supply independent short, growing and wrong-digest streams directly to these production boundaries.

Recipe and policy JSON readers accept at most **1 MiB (1,048,576 UTF-8 bytes)**, including whitespace, and depth 64. Oversized input throws `JsonException` before the reader copies the span or constructs a JSON DOM. This fixed control-document ceiling is independent of material/archive resource settings; split an unsupported oversized declaration with its owner rather than raising material limits. The compiled sample applies the same ceiling to recipe, policy and bindings files through an opened fixed-length bounded read before parsing, and rejects a file that grows during that read.
