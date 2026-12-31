# AppSurface CLI

Use [appsurface durable doctor](../../Durable/runtime-doctor.md) for a non-mutating store/runtime diagnosis in text or version-one JSON. It accepts environment-source names and optional paired worker/actual-threshold inputs, and supplies explicit exits and next actions. Clean output links the [canonical Durable worker starter](../../start-here/durable-worker.md) while requiring the diagnosed application's own composition verifier; its null command does not invent or execute that verifier.

For `appsurface durable schema` rollout of migration 0011, follow the [canonical heartbeat retention deployment and recovery guide](../../Durable/heartbeat-retention-operations.md#deploy-schema-11). Pending preflight is an expected downtime finding; activation requires the complete reviewed-manifest gate and the [combined deployment receipt procedure](../../Durable/heartbeat-retention-operations.md#complete-runtime-set-preflight-and-proof-checklist).

The **AppSurface CLI** is the command-line home for repository-level AppSurface workflows. It is packaged as a .NET tool with the command name `appsurface`.

The first public verb family is `docs`, which replaces the earlier standalone `appsurfacedocs preview --repo .` idea with AppSurface-owned preview and export commands:

```bash
appsurface docs --repo .
appsurface docs export --repo . --output ./dist/docs --mode cdn --strict
appsurface docs verify-archive --catalog ./docs-versions.json --version 1.2.3
```

`appsurface docs` runs the same AppSurface Docs standalone host used by CI and integration tests. It forwards AppSurface Docs configuration into that host instead of duplicating harvesting, routing, static web asset, or MVC setup in the CLI. `appsurface docs export` starts that same host in-process, binds an internal loopback listener, and delegates static crawling plus CDN validation to the RazorWire export engine. `appsurface docs verify-archive` checks one catalog-pinned exact release tree locally before deploy.

The CLI also includes public coverage commands for private-by-default CI coverage enforcement. `appsurface coverage run` discovers or accepts instrumented .NET test projects, writes local coverage artifacts, and merges Cobertura through the package-owned ReportGenerator dependency in the same command. `appsurface coverage merge` fans in existing Cobertura shards from matrix or custom test workflows without reading a consumer tool manifest. `appsurface coverage gate` evaluates the merged local Cobertura XML, writes JSON and Markdown reports, and can append the same Markdown to GitHub Actions step summaries without uploading coverage data to a hosted coverage service. [`appsurface coverage storage`](../../guides/coverage-storage.md) manages registered history, warnings, pinning, restore, and bounded cleanup without changing coverage collection or thresholds. `appsurface coverage clean` previews or explicitly removes those private artifacts; its default ownership-marker mode is narrow, while [`--all`](#appsurface-coverage-clean) provides a deliberate worktree-wide `TestResults` sweep.

`appsurface evidence` adds a contract-first evidence layer above those local tools. It resolves a checked-in changed-risk policy from explicit paths or a CI-provided diff, explains the selected profile before work begins, diagnoses external prerequisites, records canonical plan/manifest artifacts, and refuses to call an incomplete or skipped profile complete evidence. Start with the [EvidenceHost guide](../../start-here/evidencehost.md).

`appsurface release compose` gives any consumer project the same append-only release-note workflow AppSurface uses: each change adds its own Markdown entry, then one release owner validates and composes a deterministic note. It does not run AppSurface's repository-owned release cockpit, touch a shared `CHANGELOG.md`, create tags, or publish packages.

### Coverage proof levels and driver boundary

There are two different coverage questions, and they have different commands:

| Need | Sequence | What it proves |
| --- | --- | --- |
| Validate a repository's local coverage setup | `coverage run --dry-run` → `coverage run` → `coverage gate` | The selected VSTest projects can produce the normal AppSurface artifacts and satisfy the repository's thresholds. |
| Validate a packed CLI candidate before publication | PackageIndex `verify-packages` | The owned `Smoke.Tests` collector fixture executes `Smoke.Calculator` and retains its class, line, and branch facts from the selected raw report through the merged report. |

Start local readiness with `coverage run --dry-run`. It checks discovery, collector capability, scheduling, and artifact paths without running tests or cleaning output. Run `coverage run` next, then run `coverage gate` against its merged `coverage.cobertura.xml`. That local sequence is the normal consumer workflow; it does not claim semantic raw-to-merged proof for an arbitrary application graph.

The packaged proof is a release-validation workflow, not a replacement for that local sequence. PackageIndex installs the packed CLI in a clean fixture, selects exactly one manifest-bound `Smoke.Tests` report, validates the owned `Smoke.Calculator` class/line/branch invariants in the raw report, copies and hashes that shard, merges it, and independently validates the same invariants in merged Cobertura. The proof also retains the existing artifact, gate, excluded-project, patch-target, and canary checks. It is an owned fixture guard, not a certification of every consumer application.

Keep the assurance boundary explicit:

- The default `collector` driver is the semantic proof path for the packaged fixture and the supported VSTest integration for local runs.
- `--coverage-driver msbuild` is an explicit VSTest compatibility path for projects that directly reference `coverlet.msbuild`. It proves artifact compatibility only; it is not equivalent to the packaged collector's semantic raw-to-merged proof.
- `coverage merge` is fan-in only. Use it for externally produced Cobertura shards, then use `coverage gate`; it does not prove that AppSurface's collector observed an owned consumer.
- `--no-clean` is an intentional retention escape hatch. Preserved reports and patch-target files can be stale until a later gate refreshes them or a nonpatch gate removes them.
- Native Microsoft Testing Platform (MTP) execution is a separate runner/integration boundary. The v1 collector path rejects MTP rather than switching drivers to satisfy a proof. Capture the runner and direct coverage-package classification, then use a separate MTP path or issue when MTP is selected or the facts conflict.

`appsurface secrets` manages the first-secret workflow for [LocalSecrets](../../Config/ForgeTrust.AppSurface.Config.LocalSecrets/README.md): initialize a local namespace, set one key, verify presence without printing the value, list names, explicitly migrate retained macOS Keychain records to v2 or an exact stored identifier to a logical key, delete keys, and run doctor diagnostics for platform availability.

`appsurface pwa verify` checks install metadata or the optional server-known push-readiness surface served by `ForgeTrust.AppSurface.Web`. Push readiness includes worker/helper evidence and may report an optional VAPID-backed rail as `not-configured` on a no-provider sample. Install verification remains the default schema-v2 contract. Push verification is additive schema v3 evidence and keeps browser support, installation state, permission, subscription, notification display, and delivery outside the verifier's claims.

`appsurface canary poll` turns an existing protected named-canary evaluation into one bounded, read-only deployment decision. It owns the caller-visible poll cadence, deadline, response compatibility validation, and safe output; the application still owns authentication, proof evaluation, deployment actions, and traffic decisions.

## Durable PostgreSQL schema commands

The source-preview CLI ships the following explicit deployment command family:

```bash
appsurface durable schema status
appsurface durable schema script --from-version <reviewed-version>
appsurface durable schema preflight --role-pairs-file <reviewed-file> --migration-owner-role <reviewed-owner>
appsurface durable schema apply --apply
```

`script` is offline and deterministic from a reviewed installed version. The online `status`, `preflight`, and
explicit `apply --apply` operations resolve only the named `APPSURFACE_DURABLE_CONNECTION` environment variable by
default; deployments normally pass `--connection-env APPSURFACE_DURABLE_MIGRATION_CONNECTION`. None of these commands
accepts a connection-string argument or prints a connection string, credential, or environment-secret value.
`apply --apply` is the only database-mutating command in this family; it is an explicit migration-owner action and
is never performed by application startup. `script --output` can atomically publish or replace the named local file,
but it never opens a database connection. Write generated SQL only to an operator-controlled directory: atomic
publication protects readers from partial content, but it cannot make a directory shared with an untrusted local
principal safe from path replacement. `apply --apply` has a 45-minute overall deadline for the current migration
chain; migrations 0010 and 0011 each retain a 330-second command deadline. Plan the maintenance window with the
[heartbeat retention operations guide](../../Durable/heartbeat-retention-operations.md).
Both `--role-pairs-file <path>` and `--migration-owner-role <name>` are required for every preflight, including a
one-pair deployment. The file is the complete version-1 manifest also passed to the package role recipe; there is no
default, partial input, inline JSON, or catalog-derived expected set. Credentials remain environment-variable-only
through `--connection-env <NAME>`. Read the same unchanged file for each distinct runtime credential and retain its
SHA-256 with the reviewed deployment record. The [canonical operations guide](../../Durable/heartbeat-retention-operations.md#complete-runtime-set-preflight-and-proof-checklist)
documents the four proof stages, recipe ordering, owner review, deadlines, guard lifetime, receipt contents, and closed
gates.

Input is read once before database access, strict UTF-8 without BOM, at most 64 KiB and depth 8. It requires exactly
`version: 1`, `pairs`, 1–32 pairs, and exactly `dispatcher`, `runtime`, and `dispatcher_profile` in each pair;
profiles are explicit `full` or `work_only`. Duplicate decoded JSON properties, comments, trailing commas, unknown or
missing fields, wrong types, empty/control-containing names, duplicate role names across role kinds, and names over
63 UTF-8 bytes fail. Names are preserved exactly and resolved by exact database name to unique OIDs. The independently
reviewed owner uses the same name constraints, must resolve exactly once, and cannot overlap a pair role. Do not trim,
case-fold, normalize, truncate, interpolate, or infer the owner from catalog state.

One preflight is one read-only snapshot and one bounded operation: a dedicated nonpooled connection acquires the
package shared migration/recipe/epoch fence before RepeatableRead, verifies schema-history compatibility and structural
facts, completes and unlocks, then disposes before success. The endpoint must be session-affine; transaction- and
statement-pooling proxies are unsupported. Ambient enlistment and multiplexing are disabled. The 30-second total
online deadline includes connection and fence waits; work is limited to 28 seconds and cleanup may consume at most
the remaining 2 seconds. Timeout, cancellation, broken transport, uncertain unlock, cleanup failure, or unknown result
is a nonzero result with no success output. A one-slot runtime pool must not cause a nested connection acquisition.

Client disposal does not acknowledge PostgreSQL backend exit; the [termination protocol](https://www.postgresql.org/docs/16/protocol-flow.html#PROTOCOL-FLOW-TERMINATION)
closes the client without waiting for backend acknowledgement. The [preflight integration tests](../ForgeTrust.AppSurface.Cli.Tests/DurablePreflightIntegrationTests.cs)
and [backend-exit tests](../ForgeTrust.AppSurface.Cli.Tests/DurablePreflightIntegrationTests.LongRunning.cs)
therefore observe the exact application-name session exiting after success, expected connection rejection, and caller cancellation,
using the existing ten-second polling window within the same 30-second deadline as the preflight call. Cancellation remains configured
for 400 ms in the writer-fence regression; its preceding writer stays locked until backend exit is observed, so releasing the
writer cannot hide a reader cleanup failure. The tests retain the expected SQLSTATE or timeout category, final zero-session
assertions, and immediate fence-release checks. A held real backend must still fail observation; the barrier neither retries
the preflight, makes a rejected caller succeed, nor renews its deadline.

The manifest authorizes the expected set; database policies and ACLs are evidence only. Checks require every expected
role to resolve exactly once and be a restricted LOGIN leaf with no forbidden attributes, membership edges, or
database/package-object ownership; exact raw runtime targets on all managed policies; exactly the heartbeat runtime
and owner policies with required expressions and forced RLS; expected owner agreement across schema, table, functions,
owner policy, and ACL; exact owner-plus-runtime function ACLs with EXECUTE for every runtime and no grant option or
unexpected grantees; no effective runtime heartbeat DELETE/TRUNCATE; the pruning function's exact four-argument
signature, integer/non-set return, SECURITY DEFINER and search path; the due-health function's integer-argument
identity, reviewed owner and complete runtime ACL; and a valid, ready, nonunique ascending retention index with the
required keys and no predicate/expression. Raw target and ACL sets are checked before joins; all runtimes must pass,
not merely one. Related #823 policy targets are checked for exact set consistency. This is not a general database
doctor, a full function-body audit, or PostgreSQL-enforced lane row isolation.

The safe success output contains schema compatibility, caller evidence kind and validated caller/pair, the explicit
owner role, runtime count, manifest SHA-256, StoreId, and nullable active epoch. It contains no connection value,
password, raw manifest, SQL, provider exception, or ACL text. The result distinguishes a manifest `runtime` credential from an `owner-diagnostic` caller. `session_user` and
`current_user` must resolve to the same OID. Owner diagnostics can aid repair but never count toward runtime coverage;
each distinct pair needs its own successful runtime credential. Results preserve StoreId and nullable active epoch.
Preflight does not bootstrap or rotate epoch; deployment activation requires a matching StoreId and nonempty reviewed
epoch across every runtime and lane proof.

The CLI's individual result does not itself authorize activation. The deployment coordinator must hold a separate
dedicated owner guard session continuously across all runtime invocations, both lane proofs, and activation. Any
loss, cancellation, failed/partial pass, repeated credential, deployment-identity mismatch, or incomplete cleanup
invalidates the whole set and requires a fresh complete rerun. See the canonical guide for the four exact candidate
and published package scenarios. Source/integration proof is not exact-package proof, and a candidate receipt cannot
substitute for restoring and verifying public-feed artifacts.

Internally, the CLI owns an immutable validated request containing ordered pairs, distinct expected role names, the
independently validated owner name, and SHA-256 of the original manifest bytes. `IDurableSchemaCommandService` accepts
that request for one bounded operation and returns schema compatibility, evidence kind (`runtime` or
`owner-diagnostic`), validated caller identity and pair index when applicable, StoreId, nullable epoch, and stable
failed-check categories with optional validated pair/role identifiers. It carries no raw JSON, connection string, SQL,
provider message, or unvalidated server-controlled role text. Cancellation flows through the bounded online operation;
the operation owns and releases its data source, physical connection, fence, and transaction before success. This is a
CLI-owned internal contract, not a public PostgreSQL provider preflight API. Ordinary schema compatibility callers
continue to use provider status; the documented internal `ReadStatusInTransactionAsync` seam exists only to reuse
compatibility checks inside this operation's already-owned snapshot.

`DurableRoleManifest.ReadAsync(path, cancellationToken)` owns the file stream and delegates its single bounded read to the internal `ReadStreamAsync(stream, cancellationToken)` boundary. The stream overload reads forward from the current position, accepts at most 65,536 bytes, hashes and parses only complete input, and never seeks, retains, or disposes the caller-owned stream. It preserves partial-read cancellation and maps read failures to a fixed secret-safe input error. Internal callers must dispose their stream even when reading or validation fails; the public CLI continues to require a manifest file path.

`ReadCallerAsync(connection, transaction, request, cancellationToken)` classifies the credential inside that same
snapshot. It neither opens a connection nor changes session identity or owns the transaction. It resolves
`session_user` and `current_user` to catalog OIDs and rejects an assumed role or changed backend before returning
the validated runtime pair or owner-diagnostic identity. Keep this internal seam on the already fenced session;
calling it alone cannot establish schema, structural, cleanup, or combined activation evidence.

The preferred production flow remains: generate and review the offline schema script, apply all pending numbered
migrations (currently through `0011`) in order, apply the complete version-1 role-pair manifest with the matching
released PostgreSQL provider package's `contentFiles/any/any/configure-postgresql-roles.sql`, run status and preflight,
then explicitly enable [`AddWorkerHost()`](../../Durable/ForgeTrust.AppSurface.Durable.PostgreSql/README.md#run-a-worker-host). For recovery,
check status, correct and review the forward-only script, then retry; never delete migration history. The
[`durable-postgresql` example](../../examples/durable-postgresql/README.md) is a local proof, not production
operations guidance. The provider package's packaged recipe is checked byte-identical to the canonical source by
[`verify-packed-consumers.sh`](https://github.com/forge-trust/AppSurface/blob/main/Durable/verify-packed-consumers.sh); keep the package release/schema version
matched to the migration and hash the exact reviewed manifest file used for certificate evidence. See the
[role manifest, grant profiles, and rollout contract](../../Durable/ForgeTrust.AppSurface.Durable.PostgreSql/README.md#role-recipe-contract)
and the [operator migration/rollback sequence](../../Durable/operational-assessments.md#migration-and-role-reconciliation).
For one or multiple pairs, use the same complete reviewed manifest and explicit owner on every preflight. Missing,
partial, mismatched, or failed evidence keeps activation closed; the role recipe may refuse drift and must not be
described as an automatic repair for every failure. Follow [safe Durable diagnostics](../../troubleshooting/durable-diagnostics.md#schema-11-complete-runtime-preflight) and rerun the full reviewed set after repair.

Future CLI authentication is design-only today. The [authenticated command design](docs/authenticated-command-design.md) keeps auth centered on protected command execution, uses `appsurface docs publish --archive ./dist/docs --site <site>` as the first protected command wedge, and requires browser/loopback PKCE, RFC 8628 device flow, CI no-prompt behavior, secure token-cache boundaries, `ASCLI1xx` diagnostics, and packed-tool readiness proof before auth commands ship.

<!-- appsurface-release-guidance: begin -->
## Release Guidance

AppSurface ships as a coordinated package family. Before installing this package
from a prerelease feed, check the [package chooser](https://github.com/forge-trust/AppSurface/blob/main/packages/README.md) and [release hub](https://github.com/forge-trust/AppSurface/blob/main/releases/README.md)
for current release risk, migration guidance, and readiness.
<!-- appsurface-release-guidance: end -->
## Install

Install the published tool from NuGet:

```bash
dotnet tool install --global ForgeTrust.AppSurface.Cli --prerelease
```

Update an existing global install with the same package id:

```bash
dotnet tool update --global ForgeTrust.AppSurface.Cli --prerelease
```

Verify the installed global or tool-path command reports the package SemVer exactly:

```bash
appsurface --version
```

Prerelease installs print values such as `0.1.0-rc.1`, without a leading `v` or build metadata. Use the package artifact manifest, publish ledger, or release note when you need build provenance beyond the package version.

Use a local tool manifest when you want the command version pinned per repository:

```bash
dotnet new tool-manifest
dotnet tool install ForgeTrust.AppSurface.Cli --prerelease
dotnet tool run appsurface --version
dotnet tool run appsurface docs --repo .
dotnet tool run appsurface coverage run --solution ./MyApp.slnx --dry-run
dotnet tool run appsurface coverage run --solution ./MyApp.slnx
dotnet tool run appsurface -- release compose --root .
dotnet tool run appsurface coverage gate --coverage ./TestResults/coverage-merged/coverage.cobertura.xml --min-line 95 --min-branch 85 --diff-base origin/main --min-patch-line 95 --patch-line-mode codecov --min-patch-branch 85
```

Update the repo-scoped tool version with:

```bash
dotnet tool update ForgeTrust.AppSurface.Cli --prerelease
dotnet tool run appsurface --version
```

## Commands

### `appsurface release compose`

Use this command when multiple contributors or automated work streams need to describe release-facing changes without all editing the same living note or changelog. Each change writes one independent entry file; a release owner composes those entries in deterministic filename order. The command works in any project that adopts the small Markdown convention below—its section names belong to the consumer's template, not to AppSurface.

Create a stable living-note template once, with one marker per section:

```markdown
# Unreleased

## Added
<!-- appsurface:unreleased-entries section="added" -->

## Fixed
<!-- appsurface:unreleased-entries section="fixed" -->
```

Then let each change add its own file under `releases/unreleased.entries/`. File names must be `YYYY-MM-DD-topic.md`, and the first line selects one template section:

```markdown
<!-- appsurface:unreleased-entry section="added" -->

- Added a consumer-facing capability.
```

Entries may contain ordinary Markdown and nested `###` headings, but not new `#` or `##` sections, nested directories, symbolic links, composition markers, terminal control characters, or a section that the template does not declare. Section identifiers use lowercase letters, digits, and single hyphens. Relative Markdown links are rebased from an entry to the composed destination. Without `--output`, preview composes as though the template is the destination; with `--output`, both preview and `--apply` compose for that output file. Consequently, when the template and selected output live in different directories, those two previews can contain different relative link targets. Links inside inline, fenced, and indented code examples remain unchanged. Templates and entries may use tabs and normal line breaks, but other control characters are rejected so a preview cannot alter the maintainer's terminal.

Preview the complete composed document without writing any files:

```bash
dotnet tool run appsurface -- release compose --root .
```

Write a versioned or reviewable release note only after inspecting the preview:

```bash
dotnet tool run appsurface -- release compose \
  --root . \
  --output releases/v1.4.0.md \
  --apply
```

`--apply` always requires a distinct `--output`; the command never overwrites the stable template, deletes source entries, creates tags, updates a shared `CHANGELOG.md`, or publishes anything. It rejects pre-existing links in selected path components, but should run under an operator-controlled root: pathname validation cannot make a directory shared with an untrusted local principal safe from a replacement after validation. Keep changelog rollover and entry consumption in your own reviewed release workflow. AppSurface's repository-owned [`./eng/release`](../../tools/ForgeTrust.AppSurface.Release/README.md) cockpit adds those project-specific responsibilities and itself uses this same composition component; it is not part of the public tool contract.

| Option | Default | Behavior |
| --- | --- | --- |
| `--root <directory>` | Current directory | Existing physical project root that bounds all selected paths. Linked roots and linked path components below the root are rejected. |
| `--entries <directory>` | `releases/unreleased.entries` | Flat append-only entry directory below `--root`. A missing directory composes an empty template. |
| `--template <file>` | `releases/unreleased.md` | Markdown template below `--root` that declares entry sections with composition markers. |
| `--output <file>` | Standard output | Destination below `--root`. Without `--apply`, reports the exact prospective write; with `--apply`, it must differ from `--template`. |
| `--apply` | Off | Writes the composed document to `--output`; otherwise the operation is preview-only. |

Start with this command when the problem is concurrent release-note or changelog authoring. Use the repository cockpit only when you own AppSurface's versioned evidence, package policy, tag binding, and publication workflows.

### `appsurface canary poll`

Use this command after an application has registered and protected a [named canary](../../Web/ForgeTrust.AppSurface.Web/README.md#named-canary-endpoints). It is not a liveness or readiness probe, does not trigger synthetic work, and never changes deployment state.

For a hands-on protected-trigger → proof → poll example, start with the [named-canary adoption lab](../../examples/named-canary-lab/README.md). It demonstrates how a caller can gate on the CLI exit code while the application keeps ownership of the workflow, evidence, and release decision.

AppSurface is open source: this CLI is a reusable deployment-proof client, while each application remains responsible for its protected endpoint, authorization policy, and deployment decision.

For a reproducible repository-local install, use this first-success path. The marker and token values remain in environment variables and must never be put directly on the command line:

```bash
dotnet tool install --local ForgeTrust.AppSurface.Cli --prerelease

export APPSURFACE_CANARY_TOKEN="..."
export APPSURFACE_CANARY_MARKER="deploy-$(git rev-parse --short HEAD)"

dotnet tool run appsurface -- canary poll \
  --url https://app.example.com \
  --name forwarding.alpha-evidence \
  --bearer-token-env APPSURFACE_CANARY_TOKEN \
  --marker-env APPSURFACE_CANARY_MARKER \
  --fresh-since 2026-07-30T00:00:00Z
```

A successful first result has this safe shape:

```text
PASS canary=forwarding.alpha-evidence attempts=1 elapsed=42ms
```

The command accepts only an application base URL, preserves any base path when it appends `/_appsurface/canaries/{name}`, and permits HTTP only for `localhost`, `127.0.0.1`, and `::1`. It does not follow redirects, sends no request before validating options and environment sources, and never renders markers, credentials, raw headers, raw URLs, or response bodies.

`pass` is the sole successful outcome. `pending` waits until the caller-owned deadline; `fail`, `stale`, and `not-configured` immediately return exit `3` with their exact outcome in text or JSON. `--json` writes one machine-readable terminal result with a diagnostic code, next action, and documentation URL. All non-pass text results start with a stable `ASCAN4xx` diagnostic and include the next action plus this section's documentation link.

| Exit | Diagnostic | Meaning | Operator action |
| ---: | --- | --- | --- |
| 0 | — | `pass` | Continue the deployment decision. |
| 2 | `ASCAN401` / `ASCAN402` | Invalid local option or environment source. | Correct the option or environment variable before retrying. |
| 3 | `ASCAN403` | `fail`, `stale`, or `not-configured`. | Read the exact result: investigate failure, refresh proof, or configure the host dependency. |
| 4 | `ASCAN404` | Authorization, route, redirect, media, or envelope protocol failure. | Verify host authorization and the named-canary compatibility core. |
| 5 | `ASCAN405` | Recoverable transport failures exceeded the configured allowance. | Restore target availability, then retry the deployment step. |
| 6 | `ASCAN406` | Caller-owned total deadline expired. | Increase `--timeout` only when the proof workflow genuinely needs longer. |
| 130 | `ASCAN408` | Caller cancelled polling. | Rerun when the deployment operation should continue. |

The default total timeout is `5m`, the default cadence is `5s`, and the default maximum consecutive recoverable transport failures is `3`. Any `--timeout` and `--interval` pair is capped at `300` scheduled attempts, preventing an accidental high-frequency poll from overwhelming the protected endpoint. A valid `Retry-After` response is an advisory lower bound on the next wait; the CLI still owns scheduling and never sleeps beyond its total deadline. Bearer and identity values are limited to 16 KiB; each custom header value is limited to 4 KiB and all custom header values together to 16 KiB. `--github-summary` writes an escaped, bounded step summary when `$GITHUB_STEP_SUMMARY` exists; `--no-github-summary` suppresses it. A summary write warning (`ASCAN407`) never changes the already-decided exit code.

For GitHub Actions, pass values through `env:` and let the exit code gate the job:

```yaml
- name: Verify named deployment canary
  env:
    APPSURFACE_CANARY_TOKEN: ${{ secrets.DEPLOY_OPERATOR_TOKEN }}
    APPSURFACE_CANARY_MARKER: deploy-${{ github.run_id }}
  run: >-
    dotnet tool run appsurface -- canary poll
    --url https://app.example.com
    --name forwarding.alpha-evidence
    --bearer-token-env APPSURFACE_CANARY_TOKEN
    --marker-env APPSURFACE_CANARY_MARKER
    --fresh-since 2026-07-30T00:00:00Z
```

Use `--identity-token-env` when the workflow already acquired an identity token. Hosts with another application-owned authorization header can use repeatable `--header-env HEADER=VARIABLE`; it is mutually exclusive with the Bearer modes and rejects reserved transport and canary headers. This command does not acquire, cache, or refresh tokens; does not install an authentication scheme; and does not ship a composite Action or a deployment controller.

### `appsurface pwa verify`

Verify a running AppSurface Web app:

```bash
appsurface pwa verify --url https://app.example.com
appsurface pwa verify --base-url http://localhost:5055 --entry-path /account/resume --json
```

If Ctrl+C cancels verification before the report is written, the command exits 130 without writing a JSON report. Treat an interrupted invocation as missing evidence.

The verifier accepts HTTPS origins plus localhost, `127.0.0.1`, and `::1` development origins. Use `--entry-path` for the real HTML page a user lands on after auth, resume, or setup redirects; the path is app-root-relative and is resolved under any path base in `--url` or `--base-url`. The verifier follows same-origin, same-base-path redirects for entry, manifest, diagnostics, icon, service-worker, and offline fallback requests, and fails when a redirect leaves that boundary.

`--surface install|push|all` selects the evidence surface. `install` is the default and preserves schema v2. `push` emits schema v3 server-known push-readiness evidence. `all` emits schema v3 with both install and push evidence. Entry-page discovery follows the selected surface: install looks for the manifest link, push looks for the AppSurface registration-helper metadata, and all checks both on the same entry page. `--expect-push enabled|disabled` applies only to `push` or `all` and defaults to `enabled`; passing it with `--surface install` is invalid. Install-only expectation flags are valid with `install` or `all`, not `push`. Use `--diagnostics-path /your/pwa-diagnostics` when the host changes `PwaOptions.DiagnosticsPath`; it defaults to `/_appsurface/pwa` and always probes that path's `status.json` child.

Use explicit assertions when CI should prove a product contract instead of only checking generic installability:

```bash
appsurface pwa verify \
  --base-url https://app.example.com \
  --entry-path /account/resume \
  --expect-start-url / \
  --expect-scope / \
  --expect-display standalone \
  --expect-theme-color '#2563eb' \
  --expect-background-color '#ffffff' \
  --expect-icon 192x192 \
  --expect-icon 512x512 \
  --json
```

The verifier reports stable `ASPWA2xx` diagnostics for manifest reachability, required manifest fields, required `192x192` and `512x512` icon tokens, optional expected icon declarations such as `512x512:maskable`, icon content types, decoded PNG dimensions when available, entry-page manifest links, `start_url`/`scope` consistency, development diagnostics, and offline service worker plus offline fallback reachability when the app enables an offline strategy. When diagnostics expose push configuration, `ASPWA257` records only that a push-capable worker was observed; registration, permission, subscription, and delivery were not evaluated. When no worker capability is enabled, the verifier probes the configured service-worker path and records proof that it is not mapped. JSON output uses `schemaVersion: 2`, preserves legacy `passed`, `origin`, `manifestPath`, and `diagnostics` fields, and adds `baseUrl`, entry URL, manifest fields, icon evidence, and structured diagnostic details for CI evidence. `origin` contains only scheme, host, and port; `baseUrl` includes the verified path base.

Push/all examples write named artifacts so CI can retain the bounded result:

```bash
mkdir -p artifacts

# Server-known push readiness only; writes schema-v3 evidence.
appsurface pwa verify \
  --surface push \
  --base-url https://app.example.com \
  --entry-path /account/resume \
  --expect-push enabled \
  --json > artifacts/pwa-push-readiness.json

# Install plus server-known push readiness; writes schema-v3 evidence.
appsurface pwa verify \
  --surface all \
  --base-url https://app.example.com \
  --entry-path /account/resume \
  --expect-start-url / \
  --expect-scope / \
  --expect-display standalone \
  --expect-icon 192x192 \
  --expect-icon 512x512 \
  --expect-push enabled \
  --json > artifacts/pwa-all-readiness.json

# Prove that a host intentionally has no push posture; writes schema-v3 evidence.
appsurface pwa verify \
  --surface push \
  --base-url https://install-only.example.com \
  --entry-path / \
  --expect-push disabled \
  --json > artifacts/pwa-push-disabled.json
```

The process exit code is authoritative. Treat a nonzero exit as failed verification even when a JSON artifact was written; the artifact is evidence for diagnosis, not a replacement for the command result. These checks inspect server-known configuration, generated routes, response headers, and HTML metadata only. They do not evaluate browser compatibility, installation, permission prompts, subscription state, notification display, click behavior, unsubscribe behavior, or push-service/browser delivery.

### `appsurface secrets`

Manage AppSurface local development secrets before a remote vault exists.

```bash
appsurface secrets init --app MyApp --environment Development
printf '%s' "<secret>" | appsurface secrets set Stripe:ApiKey --app MyApp --environment Development --stdin
appsurface secrets doctor --app MyApp --environment Development
appsurface secrets list --names-only --app MyApp --environment Development
appsurface secrets get Stripe:ApiKey --app MyApp --environment Development
```

On macOS, `get` can report terminal `local-secret-migration-required` when a readable v1 record has no v2 counterpart.
Run the matching namespace migration before retrying the AppHost:

```bash
appsurface secrets migrate --app MyApp --environment Development
DOTNET_ENVIRONMENT=Development dotnet run
```

`migrate` never prints values, retains v1 records for recovery, and never overwrites an existing v2 value. V2 becomes
canonical once present, so update it through `appsurface secrets set`. Keep `--app`, `--environment`, and `--prefix`
identical to the runtime LocalSecrets options. The [macOS v2 migration guide](../../Config/ForgeTrust.AppSurface.Config.LocalSecrets/docs/macos-keychain-v2-migration.md)
includes status meanings and a three-key CLI/AppHost smoke.

For an individual stored identifier, use the [logical-key migration workflow](../../guides/config-key-migration.md#localsecrets-journaled-migration):

```bash
appsurface secrets migrate-key --app MyApp --environment Development \
  --from-stored-key 'appsurface:MyApp:Development:Payments.ApiKey' --to 'Payments:ApiKey'
# Inspect the preview, then repeat with --apply to confirm.
```

`--from-stored-key` is the exact case-sensitive backend identifier printed by doctor;
it bypasses logical parsing. `--to` always uses strict colon syntax: dots stay literal,
so `Microsoft.Hosting.Lifetime` is one segment and `Logging:LogLevel:Microsoft.Hosting.Lifetime`
is three. The default preview prints the parsed segments, the selected backend's exact destination storage identity,
and command context without reading or changing values. Include the same optional
`--prefix`, `--store-file`, or `--secret-tool-path` selection on both invocations.
With `--apply`, the store holds its shared maintenance lease while copying, verifying,
publishing its index, and deleting the source through durable journal transitions.
Success prints the migration ID and `Complete`; a failure prints its durable 32-digit
migration ID when known, then preserves its safe recovery state for a retry of the
identical command. Fixed sentinel IDs from failures before journal creation are not
recovery IDs; retry the same exact command to discover any persisted journal. A backend without this capability returns
`local-secret-migration-unsupported`. Invalid destination syntax returns `config-key-invalid`
before store access. Neither preview nor apply prints secret values. Displayed
identifiers escape controls and stop at 256 characters plus a stable digest. If any
argument needs escaping or truncation, the command preview is omitted; repeat the
original invocation with `--apply`. Display-only truncation is never used as a
source or destination argument.

For a stalled file-backed migration, use
[`migrate-key recover`](../../Config/ForgeTrust.AppSurface.Config.LocalSecrets/README.md#recovering-an-unfinished-file-migration)
with the same namespace and `--store-file` path. Preview the failed `--migration-id` first, then pass
`--apply --state <previewed-state>` to retain its journal and let unrelated migrations proceed. The retained source
and destination remain protected, including case-only spellings. After reconciling the exact records, preview with
`--release` and confirm with `--release --apply --state <previewed-state>`. Recovery changes journal metadata only;
it never reconstructs, writes, or deletes a secret. `doctor` reports unresolved retained IDs as a successful
readiness warning. Do not remove the recovery sidecar or downgrade to a binary that ignores it before release.

`get` verifies presence and source without printing the secret value. `list` prints currently retrievable names only:
platform-backed stores validate indexed names against live values and silently remove stale names when validation and
repair succeed. If the platform store is locked, unavailable, or the index is corrupt, `list` fails with a paste-safe
diagnostic instead of hiding names it could not verify. `delete KEY` also repairs stale indexed names when the value is
already gone, while keys that never existed still report `local-secret-missing`.

`doctor` reports `Problem`, `Cause`, `Fix`, `Docs`, and `Retryable` so unsupported platforms, locked stores, and
headless sessions fail closed instead of falling through to file secrets. Use `--store-file <path>` only for
deterministic examples and tests; normal local development should use the OS-backed store when the platform adapter is
available. Use environment variables, key-per-file, or a remote vault for CI, containers, team environments, and
production.

When a command reports `local-secret-store-unavailable`, run `appsurface secrets doctor --app <app> --environment <env>`
for the same namespace. On Linux, verify the trusted `secret-tool` executable path and the current DBus or desktop
session. Startup failures before the platform command runs are reported as `Unavailable` with exception type, `HResult`,
and synthetic exit code only; raw OS exception messages, command paths, arguments, absolute paths, logical values, and
secret values are omitted by design.

For explicit file fallback, `doctor` can render these value-safe posture codes:

```text
local-secret-store-ready
local-secret-file-posture-repaired
local-secret-file-posture-degraded
local-secret-file-posture-unsupported
```

`ready`, `repaired`, and `degraded` are doctor-style readiness results and exit successfully so setup scripts can keep
moving. `degraded` still means the file fallback is weaker than the OS-backed store; on Windows it is expected because
v1 does not claim Windows ACL hardening, and on Unix it is reserved for paths AppSurface can open but cannot fully
prove. `unsupported` fails the command and points to a normal per-user file path or OS-backed storage. On Unix, unsafe
path shapes, loose existing directories, loose file mode bits, and writable non-sticky ancestors use `unsupported`
rather than `degraded`. The file fallback creates missing directories with `0700` mode bits and tightens JSON file mode
bits to `0600`; existing loose parent directories are rejected rather than modified in place. v1 does not claim
universal POSIX ACL proof.

On Linux, the OS-backed store runs Secret Service through `secret-tool`, but AppSurface does not execute `secret-tool`
from `PATH`. It uses `/usr/bin/secret-tool`, then `/bin/secret-tool`, unless you pass an explicit trusted absolute path:

```bash
SECRET_TOOL=/absolute/path/to/secret-tool
test -x "$SECRET_TOOL"
appsurface secrets doctor --app MyApp --environment Development --secret-tool-path "$SECRET_TOOL"
printf '%s' "<secret>" | appsurface secrets set Stripe:ApiKey --app MyApp --environment Development --secret-tool-path "$SECRET_TOOL" --stdin
```

Use `--secret-tool-path` for Nix, Linuxbrew, Guix, or custom prefixes after verifying the binary. The flag applies only
to the current CLI invocation; configure `AppSurfaceLocalSecretsOptions.LinuxSecretToolPath` in the app for runtime use.
`--secret-tool-path` and `--store-file` are mutually exclusive so `doctor` cannot report file-store readiness when you
meant to verify the Linux platform store.

#### `appsurface secrets transfer`

Create a value-free plan for a reviewed source-to-destination job, then revalidate and apply that artifact:

```bash
appsurface secrets transfer plan --config ./secret-transfer.json --job staging-to-production --out ./staging-to-production.plan.json
appsurface secrets transfer apply --config ./secret-transfer.json --plan ./staging-to-production.plan.json --apply --confirm staging-to-production
```

The JSON configuration declares named endpoints and exact jobs. `local` is the built-in LocalSecrets endpoint; Google
endpoints select either `applicationDefault` or a validated `credentialFile`. A job always supplies the logical key and
the exact remote source version or destination secret parent. Version 1 supports LocalSecrets-to-Google and
Google-to-Google transfer without exposing arbitrary `--from`/`--to` flags. Version 2 adds the deliberate,
plan-bound Google-to-LocalSecrets direction described below.

`credentialFile` requires an absolute regular-file path with owner-only file permissions. Its parent directories must
not use symbolic links and must not be writable by group or other users unless the directory uses the sticky bit.
Windows credential files fail closed because the CLI cannot verify an equivalent restrictive ACL; use explicitly
selected Application Default Credentials there.

`plan` performs metadata-only probes and records a configuration digest, expiry, canonical resources, and destination
preconditions. It never reads a secret payload. `apply --apply` requires the same configuration, rejects stale or changed
plans before reading values, and requires `--confirm <job>` when either endpoint is production-labelled. When a production job
declares `allowMutableLocalSource: true`, the same exact-job confirmation also acknowledges that the LocalSecrets value may
have changed since planning. Text and JSON summaries
may identify the requested plan or receipt artifact path. Summaries and plan/receipt JSON contain resources, actions,
diagnostic codes, and configuration/plan identity digests, but never secret values, payload bytes, secret-value hashes,
credentials, or raw provider exceptions.

Google destination secret parents must already exist. Without `--replace`, a Google destination with no enabled versions
receives its first enabled version, while a destination that already has an enabled version is skipped and independent
ready rows continue. With `--replace`, Google adds another enabled version to the existing secret parent and leaves older
versions under operator control.
The workflow never creates secrets, changes IAM, disables/destroys versions, rotates values, provisions Terraform, or
starts background synchronization. Writes are ordered but cross-secret atomicity is unavailable. During apply, the
workflow persists a value-free journal before the first mutation and updates it atomically after each row; the final
receipt is the durable summary used by `--resume` to skip rows already confirmed as written. A crash can therefore leave
a partial receipt, and an uncertain Google write is recorded as `IndeterminateWrite` and is never retried automatically.

##### Materialize one pinned Google version locally (v2)

For the complete local-test setup, including IAM prerequisites, guarded replacement, recovery, and runtime posture,
start with [Materialize a pinned remote secret for local testing](../../Config/ForgeTrust.AppSurface.Config.LocalSecrets/docs/materialize-remote-secrets-for-local-testing.md).

Use this direction when you already have Google Secret Manager IAM access and need a reproducible local integration-test
clone. It does not create Google secrets, change IAM, or display a value. Choose the version number through Google
Secret Manager metadata—for example, `gcloud secrets versions list db-password`—then use the full numeric resource.
Version aliases, including `latest`, are rejected for every remote-to-local transfer because the plan must bind one
immutable source. See Google's [version metadata guide](https://cloud.google.com/secret-manager/docs/view-secret-version)
for the metadata-only listing workflow.

```json
{
  "version": 2,
  "endpoints": [
    {
      "name": "production-gsm",
      "provider": "google",
      "environment": "production",
      "credential": { "mode": "applicationDefault" }
    }
  ],
  "jobs": [
    {
      "name": "clone-production-db-password",
      "source": "production-gsm",
      "destination": "local",
      "rows": [
        {
          "key": "Database:Password",
          "source": "projects/my-project/secrets/db-password/versions/42"
        }
      ]
    }
  ]
}
```

The Google source must have `secretmanager.versions.get` for planning and `secretmanager.versions.access` for apply.
Run `doctor` and use the same local namespace flags for both plan and apply:

```bash
appsurface secrets doctor --app MyApp --environment Production
appsurface secrets transfer plan --config ./remote-to-local.json --job clone-production-db-password --app MyApp --environment Production --out ./clone-production-db-password.plan.json
appsurface secrets transfer apply --config ./remote-to-local.json --plan ./clone-production-db-password.plan.json --app MyApp --environment Production --apply --confirm clone-production-db-password
```

`plan` performs metadata-only probes. `apply --apply` accesses the pinned value only after every row passes preflight,
then emits a value-free `CreatedLocalSecret`, `ReplacedLocalSecret`, or `RecoveredLocalSecret` result and receipt. A
local target is missing by default. An existing target is a `Conflict`; a replacement requires `--replace` at **plan**
time and exact `--confirm <job>` at apply time, even when the remote source is not production-labelled. Legacy or
unattested local values must be deleted explicitly and planned again.

The v2 coordinator supports the built-in platform store and file fallback after `doctor` and transfer-state posture
checks; `InMemoryAppSurfaceLocalSecretStore` is test-only. Custom `IAppSurfaceLocalSecretStore` implementations receive
the value-safe `local-secret-transfer-unsupported-store` diagnostic in v2.

If the process stops after the local write begins, do not retry it blindly. Run apply with `--resume <receipt>` so
AppSurface can compare the pinned remote and local values in memory while holding the same per-key lock. Equal values
commit the prepared transfer; missing, different, unreadable, corrupt, or unsafe state remains `Conflict` or
`IndeterminateWrite`. Reconcile with `appsurface secrets delete <key>` and a fresh plan when needed. Local deletion
clears local transfer evidence and never changes the Google Secret Manager version.

`Production` is a valid local namespace label. It does not turn the laptop into a production host. A host application
that resolves a local namespace other than `Development`, `Local`, or `Dev` must explicitly set
`LocalSecretsPostureMode.SingleMachineSelfHosted`; the transfer CLI does not make that host configuration.

### `appsurface evidence`

For the local reuse procedure and its current 1.1 compatibility limits, see the [producer reuse guide](../../guides/evidence-reuse.md).

Use EvidenceHost when a CI gate must explain why evidence is required for a changed path and must never promote a skipped or incomplete test profile into a full-coverage claim. Start with the [EvidenceHost guide](../../start-here/evidencehost.md). A selected coverage producer carries its exact `coverageGate` thresholds in the checked-in policy and `run` evaluates the existing gate in-process against that resolved policy.

```bash
appsurface evidence init --sample
appsurface evidence doctor --path src/Orders/SubmitOrder.cs
appsurface evidence explain --path src/Orders/SubmitOrder.cs
appsurface evidence run --diff-file ./artifacts/changed.patch --solution ./App.slnx
appsurface evidence verify ./TestResults/evidence/evidence-manifest.json
```

`init --sample` is safe to run in an existing repository: it creates a marked policy, host skeleton, and README and refuses to overwrite unmarked files. `doctor` reports selected Docker and browser prerequisites without starting tests or resources. Its `trusted-envelope` check reports `unverified` for every profile. See the [doctor result contract](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#doctor-preflight). `explain` writes `evidence-plan.json` and a concise human summary before any producer runs. `run` writes the plan, `evidence-manifest.json`, and `evidence-summary.json`; it also appends a short claim summary to `$GITHUB_STEP_SUMMARY` when that CI-provided path exists. `verify` validates plan and manifest binding and checks retained artifacts without rerunning producers.

The built-in producer reuses the private [`ForgeTrust.AppSurface.Evidence.Coverage`](../../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/README.md) engine used by `coverage run` and `coverage gate`; it writes the normal gate and patch-target artifacts beside its coverage output. When a policy requires patch thresholds, `evidence run` measures the same bounded `--diff-file` snapshot used to plan the selected profile, rather than reopening that path after execution starts. Browser E2E and resource-backed evidence belong in the separate consumer-owned [`ForgeTrust.AppSurface.Evidence.Aspire`](../../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/README.md) lifecycle. An explicit policy-selected empty profile may claim `NoEvidenceRequired`; unavailable capability, a coverage producer whose required tests were filtered, a failed producer, a missing assertion, an unready declared resource, or a failed declared coverage threshold produces `ClaimKind.None` and command failure. `--observation-only` records a diagnostic claim that is deliberately ineligible for a PR or release gate.

`run` also dispatches the preview built-in [`test` producer](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#test-producer-preview) for policies that declare test projects for paths with no production code to cover; it reports per-project counts and makes no coverage claim. A filter declared in the policy for a `test` producer is part of the selection, so that producer can still pass when every selected test runs and passes. Profiles that select the preview test producer require fresh execution. A fresh run deletes the earlier manifest, summary, and the selected test and scoped coverage producers’ artifact directories before it starts. See [Verifying evidence](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#verifying-evidence) for artifact layout, `--artifact-root`, and `--for-gate`.

Both full and scoped `coverage` producers use `Release` by default. Set `coverageExecution.configuration` to `Debug` in the policy to measure debug-only code. The test producer’s `--configuration` option applies separately.

A `coverage` producer may instead declare a [`coverageScope`](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#scoped-patch-coverage) block. `run` then runs only the declared test projects, scores changed lines under the declared sources from the declared assemblies' coverage, and closes `appsurface/coverage/patch-scoped@1`. It never evaluates overall thresholds, and `--reuse` is refused for it (`ASEVD220`).

The test producer defaults to `Release`. Use `--configuration Debug` to override it and `--locked-mode` to require a locked NuGet restore. See [Build configuration and locked restore](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#build-configuration-and-locked-restore).

`evidence explain` and `evidence run` also accept `--profile <id>` for an exact policy-declared named selection. The selector cannot be combined with `--path` or `--diff-file`, and `verify` takes the independently generated expected plan through `--plan` instead. See the [named selector reference](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#named-profile-selector) and [protected main workflow recipe](../../guides/evidencehost-cookbook.md#named-full-runs-on-protected-main).

The `run` summary and successful `verify` output remind readers to check manifest provenance and gate requirements separately.

For a protected Linux ARM64 test job, [`appsurface evidence prepare-tests`](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#protected-prebuilt-tests) runs one Release restore and build in Docker. Pass both `--test-build` and `--expected-test-build-sha256` to `explain`, `run` and `verify`. Each run discovers and executes the selection afresh. Read the [worker requirements and migration steps](../../guides/evidencehost-cookbook.md#protected-release-test-pilot) before enabling the pilot.

Ordinary workflows have no Docker sandbox. Evidence has no outbound telemetry, automatic assembly or test-project discovery, independent artifact attestation or semantic classifier that silently labels arbitrary getters or constructors low value. Keep generated-code exclusions and coverage thresholds explicit in the reviewed Evidence policy. See the [EvidenceHost cookbook](../../guides/evidencehost-cookbook.md) for policy, E2E, release-envelope, and incomplete-profile patterns.

### `appsurface coverage run`

Run instrumented .NET test projects and merge private Cobertura artifacts.

```bash
appsurface coverage run \
  --solution ./MyApp.slnx \
  --output ./TestResults/coverage-merged
```

`coverage run` is the public package-consumer coverage orchestrator for private .NET repositories. It supports `.sln` and `.slnx` discovery, repeated `--test-project` selection, a default output directory that matches `coverage gate`, bounded parallel scheduling, per-project logs, stable per-project artifact directories, safe cleanup of AppSurface-owned outputs, managed JUnit test-result artifacts, optional slow-test diagnostics, and a package-owned ReportGenerator merge. Package consumers do not need a separate merge step: the command finishes by writing the merged `coverage.cobertura.xml` artifact. Cleanup also removes the UUID-named temporary files from an interrupted `coverage gate`, but leaves arbitrary dotfiles untouched. `--no-clean` preserves existing owned artifacts, including patch-target files produced by an earlier gate, so it is an explicit retention escape hatch and may leave stale targets until a later gate refreshes or removes them. It does not mutate consumer projects, install tools into the consumer repo, read the consumer `.config/dotnet-tools.json`, upload coverage, call GitHub APIs, or store trends.

#### Coverage artifact retention

The [coverage storage guide](../../guides/coverage-storage.md) defines the retention model and ownership boundaries. In `coverage run`, `--artifact-retention managed` (the default) removes raw Cobertura duplicates only after the canonical report is published and verified byte-identical; `full` retains them. In `coverage merge`, both accepted values retain every selected shard staged under `reportgenerator-input/`; managed does not prune those public-contract inputs. `--no-clean` skips pre-run cleanup and, for run, preserves raw duplicates in either mode; selected canonical files may still be replaced. Retention does not alter collection, merging, or gate thresholds. This behavior is implemented on this branch for the next release; installed-package availability depends on the package version, so check that version's help and release notes.

Per-project `coverage-normalization.log` files are the extended diagnostic channel for secondary cleanup warnings. They are deliberately separate from `dotnet-test.log`, which is [replayed to the console](#project-log-replay). The same warning appears as `coverageCleanupDiagnostic`, with its `coverageCleanupLog` path, in `timings.json`; `coverageCleanupLog` is `null` when AppSurface could not append the warning. Treat a warning as evidence that a temporary `.coverage.*.tmp` file may remain; the primary normalization outcome and the test result keep their original outcome.

The v1 contract assumes selected test projects use VSTest and are already instrumented with Coverlet. The default `collector` driver requires one direct `coverlet.collector` reference in every selected project. Native .NET 10 Microsoft Testing Platform execution is intentionally rejected because it uses a different runner and `coverlet.MTP`; see the [.NET test runner selection](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-test) and [Coverlet integration](https://github.com/coverlet-coverage/coverlet) guidance. No managed test result export happens by default. Use `--test-results junit` when AppSurface should own top-level JUnit artifacts, and make sure every selected test project references `JunitXml.TestLogger`. `junit` is the only managed test-result format supported in this release; `trx` and TUnit-compatible parsing are reserved for follow-up work. `--logger` remains raw `dotnet test` pass-through and does not create AppSurface-managed artifacts.

Exclusive projects always run first, in stable input order, so resource-sensitive suites do not wait for an ordinary parallel batch to drain. The remaining projects use input order by default. For repositories with enough projects for long-tail timing to matter, pass `--schedule longest-first` so non-exclusive projects with longer prior durations start first after exclusive projects complete. The first run usually has no timing history and keeps unknown projects in input order; later runs can reuse the previous output directory's `timings.json` automatically.

#### Longest-first timing estimates

The scheduler uses each project's active command time from the previous [timings file](#coverage-run-artifacts).
For one test process it uses the interval from `startMs` to `finishMs`. For [split projects](#coverage-run-test-hosts)
it combines the listing and host intervals, counts overlaps once and leaves out gaps between commands.
It rounds down to whole seconds after combining the intervals. A project that waited ten minutes for
a slot and ran for thirty seconds contributes a thirty-second estimate to the next run.

The plan records this estimate in `scheduledSeconds`, bounded by the previous project's elapsed `seconds`.
Older rows and rows without complete, valid command intervals use `seconds` directly. A split row needs
one unfiltered listing and one listing per host. Explicit priorities and exclusive projects keep their
precedence. To measure an entire run, use the elapsed time of the coverage command.

#### Resource capacities for shared test environments

Use resource capacities when selected projects or test hosts share a bounded external service such as one database or browser pool. A capacity applies across all applicable workloads in one `coverage run` invocation. Separate invocations have separate budgets and do not coordinate with one another. An unsplit project is one workload, regardless of its test count.

Declare resources at the scope that uses them. An xUnit v2 `TestResource` trait on a method, class, base class, or collection definition adds that requirement to the assigned test host. Collection membership is inherited. An override can inherit a fact or theory. The nearest method in that chain with traits supplies the method traits. When virtual overloads cannot be distinguished, the scheduler reserves the project union. A trait does not create a host. For custom trait discovery, declare runtime-only requirements project-wide. Enforcement rejects an explicit custom trait discoverer with no project-wide declaration. An evaluated MSBuild `TestHostResource` item declares a resource by its `Include` value. Without `Host`, it applies to every host. With `Host`, it applies only to that named host or `default`.

Declare both [test hosts](../../guides/test-sharding.md#how-it-works) in the test project. Assign browser tests with `[Trait("TestHost", "browser-tests")]` and database tests as shown below. The project item reserves PostgreSQL for every host. Remove that item if only hosts containing tests that declare PostgreSQL need a slot.

```xml
<PropertyGroup>
  <TestHosts>database;browser-tests</TestHosts>
</PropertyGroup>
<ItemGroup>
  <TestHostResource Include="postgres" />
  <TestHostResource Include="browser" Host="browser-tests" />
</ItemGroup>
```

```csharp
[Trait("TestHost", "database")]
[Trait("TestResource", "postgres")]
public sealed class PostgresRepositoryTests
{
    [Fact]
    public void ReadsFromPostgres() { /* test body */ }
}
```

Pass one or more `--resource-capacity id=limit` options to define the run's budgets.

```bash
appsurface coverage run \
  --solution ./MyApp.slnx \
  --parallelism 4 \
  --resource-capacity postgres=2 \
  --resource-capacity browser=1
```

Resource IDs contain 1–64 ASCII letters, digits, dots, underscores, or hyphens. IDs compare with ordinal case-insensitive equality. A capacity is a positive decimal integer from `1` through `2147483647`. Duplicate IDs are invalid, including duplicates that differ only by case. Declarations for the same ID are counted once per workload.

With configured capacities, the scheduler admits a listing or test command only when all of its configured resources and applicable process and host slots fit together. A waiting command holds no partial reservation, so unrelated eligible work can proceed. `--parallelism` limits non-exclusive project processes in a multi-project run, including host listings. Exclusive projects and a run with one project bypass that global process budget. `--test-host-parallelism` still bounds the commands of each split project, and resource capacities apply to every run.

The resource plan prints configured limits, discovery requirements, per-host requirements, and any fallback reason. `--dry-run` leaves outputs untouched and does not build or start tests. If an inline build has not produced assemblies for static metadata inspection, the plan marks those requirements unresolved. Treat an unresolved set as unknown, even when no IDs are printed.

Resource reservations last for the scheduled command through cleanup. A start that wins the race with cancellation registers the process before the dispatcher admits another command. The watchdog cannot interrupt a stalled operating system call to create that process. Reservations limit scheduled commands. They do not limit test cases or connections inside a host process. xUnit collections can overlap within an admitted host. A short database test can therefore keep its host's reservation for the duration of a much longer command. Place tests with different resource needs in separate hosts when that shortens the reservation window, while following the [host isolation rules](../../guides/test-sharding.md#when-to-add-or-change-a-host).

Discovery has a narrower rule for standard theory providers. In an eligible split project, the combined effective requirements of tests using identifiable xUnit v2 `MemberData` or `ClassData` apply to every listing and execution, including filtered listings. Each execution also reserves its own host's requirements. Put provider I/O requirements on the provider test, its applicable class or collection, a matching host item, or the project item when the provider's needs are uncertain. A plain provider does not spread an unrelated database requirement to its listings. For example, suppose a project has four hosts, one database fact, and an unrelated `MemberData` theory that lists colors. Only the fact's host reserves PostgreSQL. All five listings can run without it. If the provider declares a browser requirement, all four host executions and all five listings reserve the browser. When host splitting is unavailable, the project uses the union of its applicable requirements. Custom or unknown discovery also uses that project union.

The [scheduling design](../../docs/designs/coverage-resource-dispatcher.md) explains how the shared coverage engine resolves declarations, admits hosts, and measures waits.

An EvidenceHost command wrapper that invokes `coverage run` can forward the same `--resource-capacity` arguments. The wrapped invocation owns its own budget. The built-in in-process Evidence coverage producer continues to create a request with an empty resource-capacity map by default. Its producer settings do not add resource limits. See the [EvidenceHost guide](../../start-here/evidencehost.md), the [Evidence producer contract](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md), and the [shared coverage engine reference](../../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/README.md#run-scoped-resource-dispatch).

| Diagnostic | Meaning | Operator action |
| --- | --- | --- |
| `ASCOV149` | A declared resource ID has no configured capacity. One warning reports that ID and the number of affected workloads, including when no capacity options were supplied. The ID remains unrestricted. | Add `--resource-capacity <id>=<limit>` when the shared service needs a bound, or leave it uncapped intentionally. |
| `ASCOV148` | A limit or declaration is invalid, a `Host` target is unknown, or the runner cannot verify a required assembly at the selected output path. | Check `id=limit`, traits and MSBuild items. For a missing or changed binary, rebuild the selected target and its dependencies before retrying. |

When any capacity is configured, the runner validates declarations and test metadata before admitting the affected project. For explicit projects that normally build inline, it builds separately and passes `--no-build` to the test command. An explicit `--no-build` still skips the build. A solution run with projected build switches or environment overrides builds the selected test projects individually so a framework, runtime or output option stays scoped to those projects. Set a distinct output directory for each project. Enforced runs reject projects whose evaluated targets share a directory. Keep project inputs and binaries stable throughout the run. A digest check cannot protect against another process rebuilding files after the check. The SDK passes `dotnet test -e` values to MSBuild, so the same overrides reach evaluation and build. Keep secrets out of command arguments and diagnostic build logs. Forwarded build properties, configuration, framework, runtime, and output paths must identify a consistent output. Ambiguous options can fail validation. Target assemblies and required dependencies are checked again before each listing and execution. An invalid declaration, unknown host target, unreadable required assembly, or changed dependency is reported with `ASCOV148` before an affected workload starts. A project with a project-scoped metadata failure has no current coverage report. Independent projects can continue where the failure is scoped to one project, and the run cannot report a passing gate. Without capacities, the ordinary scheduler and build behavior remain in effect. The runner still inspects available declarations for uncapped-resource warnings, and invalid declarations found during preflight can fail validation. For an unrestricted inline build, the runner validates MSBuild items before launch and reads traits from the assembly after the build. An old DLL cannot block a rebuild with stale traits. Invalid traits found after the build produce a warning and preserve the test outcome. Dry runs and runs that skip the build still inspect the existing assembly.

When forwarding build options through `--test-argument`, use separate tokens or attach the value with
`=` or `:` (for example, `--framework:net10.0`). With a capacity configured, the runner forwards
`--self-contained` (also `--sc`, optionally followed by `true` or `false`), `--no-self-contained`
and `--version-suffix` to the build and uses the equivalent
`SelfContained` and `VersionSuffix` MSBuild properties for discovery and test execution. Conflicting
values, including a different value supplied through `-p:`, fail before the build with `ASCOV148`.
Version suffixes cannot contain commas or semicolons because MSBuild treats them as property separators.
The build receives `--use-current-runtime` (also `--ucr`). Discovery and execution use the resolved
`RuntimeIdentifier` property. For `--arch amd64`, restore and evaluation use the SDK's `x64` runtime
suffix. Only the build receives `--no-incremental` and `--no-dependencies`. These flags have no effect
when the build is skipped. In [MSBuild mode](#coverage-driver-selection), projection stops at `--`.
Collector mode reserves that separator for runsettings.

#### Resource data in `timings.json`

Resource timing fields are additive. Existing project fields remain present, including `hosts: null` for an unsplit project. Older timing files without these fields remain readable.

| Location | Fields and meaning |
| --- | --- |
| Root object | `resourceCapacities` maps each configured ID to its limit. `peakResourceUsage` maps each ID to the highest simultaneous reservation count during the run. |
| Unsplit `projects[]`, split `hosts[]`, and `project.listings[]` rows | `requiredResources` and `uncappedResources` are string arrays. `launchOrdinal` is the 1-based actual launch order. On a project row it is the first actual test launch for that project. `startMs` and `finishMs` are monotonic offsets from run start, and are null when the event did not occur. |
| Listing rows | `host` is null for the whole-project listing and contains the host name for a per-host listing. |
| Unsplit project, host, and listing rows | `resourceWaitMs` counts elapsed intervals when at least one required capped resource was saturated. It includes intervals that also wait for a process or host slot, and overlapping resource blocks count once. Pure slot waits add no resource wait. `blockingResources` is the union of resource IDs that blocked the workload. A cancelled waiter retains its elapsed resource wait, while work that never became ready has a null wait. |

`executionIndex` continues to mean planned schedule rank. It does not indicate which command started first when a higher-ranked workload waits. Use `launchOrdinal` for observed launch order. Existing project `seconds` continues to include scheduling waits, including host and resource waits.

To roll back the limits, remove the `--resource-capacity` options from the CLI command or its wrapper and keep the same build, selection, and other run options. The ordinary scheduler resumes without a resource budget. Resource declarations may remain for later adoption and can produce `ASCOV149` warnings while uncapped. For a parity check, use a fresh output directory and compare case multiplicities, outcomes, JUnit inventory, covered line and branch-arm sets, and gate verdicts as described by [#997](https://github.com/forge-trust/AppSurface/issues/997).

#### Already Has Coverlet

```bash
dotnet new tool-manifest
dotnet tool install ForgeTrust.AppSurface.Cli --prerelease
dotnet tool run appsurface coverage run --solution ./MyApp.slnx --dry-run
dotnet tool run appsurface coverage run --solution ./MyApp.slnx
dotnet tool run appsurface coverage gate --coverage ./TestResults/coverage-merged/coverage.cobertura.xml --min-line 85 --min-branch 75
```

Use `--dry-run` before the first real CI run to confirm project discovery, collector
capability, exclusive scheduling, and artifact paths without running tests or cleaning
the output directory.

### `appsurface coverage clean`

The default mode cleans only AppSurface-owned coverage output. It uses the `.appsurface-coverage-output` ownership marker, removes only known AppSurface-owned coverage artifacts that a normal `coverage run` refreshes, preserves unrecognized files beside them, and never creates a missing output directory. Preview the standard output first:

```bash
appsurface coverage clean
```

When the listed coverage artifacts are expected, explicitly delete them:

```bash
appsurface coverage clean --apply
```

`--apply` is required: omitting it changes no files. `--output ./TestResults/coverage-merged` is the default, but a different existing AppSurface-owned output can be selected with `--output`. A populated output without the valid ownership marker fails closed with `ASCOV109`; an absent or empty unmarked directory is a no-op. This narrow default is the right choice for normal coverage maintenance because it never treats a generic folder name as proof that AppSurface owns its contents.

For a one-time worktree reclamation sweep, use the explicit broader mode:

```bash
appsurface coverage clean --all --root .
appsurface coverage clean --all --root . --apply
```

`--all` scans descendant directory names equal to `TestResults` without regard to case, reports the approximate regular-file bytes, and does not delete nearby names such as `TestResults-old`, `bin`, `obj`, or arbitrary artifacts. The root itself is never deleted, even when it is named `TestResults`; pass its parent directory to remove that folder. Point `--root` at one worktree—its default is the current directory—and do not run cleanup while tests or coverage collection are writing into the same tree.

For a bounded local-trust boundary, `--all` rejects a filesystem root and linked scan root, and does not traverse symbolic links or reparse points. A link inside a removed `TestResults` tree is unlinked with that tree, but its target is never read or removed. The displayed reclaimed total is an estimate measured before deletion, excludes linked content, and may differ if a process changes files between preview and apply. Deletion stops at the first filesystem failure; directories removed before that failure remain removed, so close the process holding the named path and rerun the command. Neither mode cleans `bin`, `obj`, package caches, Git worktrees, or remote artifacts.

| Option | Default | Behavior |
| --- | --- | --- |
| `--output <directory>` | `TestResults/coverage-merged` | AppSurface coverage output inspected by the default marker-owned mode. Cannot be combined with `--all`. |
| `--all` | Off | Scan every descendant `TestResults` directory below `--root` instead of only known AppSurface coverage artifacts. |
| `--root <directory>` | Current directory | Existing physical worktree scan boundary for `--all`; it is never deleted. Invalid without `--all`. |
| `--apply` | Off | Deletes the entries discovered for the current invocation; otherwise the command is a preview. |

| Diagnostic | Meaning | Operator action |
| --- | --- | --- |
| `ASCOV109` | The default coverage output path is unsafe or is not AppSurface-owned. | Use a dedicated output created by `coverage run` or `coverage merge`. |
| `ASTEST101` | The `--all` cleanup root is invalid, missing, or cannot be inspected. | Pass an existing readable worktree directory such as `--root .`. |
| `ASTEST102` | The `--all` root is a filesystem root, symbolic link, or reparse point. | Choose one physical non-root worktree directory. |
| `ASTEST103` | A `--all` discovered directory could not be deleted. | Close file handles for the reported path and retry `--apply`; already-removed directories stay removed. |
| `ASTEST104` | The `--all` worktree could not be enumerated or measured completely. | Restore readable filesystem access and retry before applying cleanup. |

### `appsurface coverage storage new-domain`

When a persisted schema-v1 coverage domain cannot prove continuity with its current native directory identity, the CLI refuses to open it. Preserve the complete old domain and use `coverage storage new-domain --output <absolute-path>` to preview a fresh destination beneath an existing physical parent; trailing directory separators are normalized. Add `--apply` to atomically create the empty private root and initialize its metadata; existing paths are always refused, and no history or pins move to the new domain. Text output distinguishes preview from creation and gives the next action. JSON reports no side effects for pre-creation refusal and partial effects for interrupted initialization after root creation. Multi-file initialization can leave private partial state if interrupted; preserve it and choose another destination. This command does not open the degraded domain, print the raw destination, or change `APPSURFACE_ARTIFACT_HOME`. After successful creation, select the same path you chose for future commands. See the canonical [coverage storage recovery guide](../../guides/coverage-storage.md#replacing-a-domain-whose-identity-no-longer-matches) before making that change.

#### Add Coverlet First

```bash
dotnet add tests/MyApp.Tests/MyApp.Tests.csproj package coverlet.collector
dotnet tool run appsurface coverage run --test-project tests/MyApp.Tests/MyApp.Tests.csproj
dotnet tool run appsurface coverage gate --coverage ./TestResults/coverage-merged/coverage.cobertura.xml --min-line 85 --min-branch 75
```

Add `coverlet.collector` to every selected VSTest project that should contribute coverage. `coverage run` evaluates direct package references before cleanup, build, or tests, but it intentionally does not edit project files or add packages on the consumer's behalf.

#### Coverage Driver Selection

`--coverage-driver collector|msbuild` selects the VSTest Coverlet integration. `collector` is the immediate default and never silently falls back. Each collector invocation writes into a unique `collector-results/<run-id>/` directory, requires exactly one well-formed `coverage.cobertura.xml`, and atomically replaces the canonical per-project artifact only after validation. This prevents a successful test exit with a missing data collector, stale `--no-clean` output, or multiple attachments from looking like current coverage.

Use `--coverage-driver msbuild` only as an explicit compatibility path for a project that directly references `coverlet.msbuild`. The command prints a reliability warning because VSTest termination can interrupt the MSBuild integration before hit data is persisted. Migrate back to `coverlet.collector` rather than relying on a fallback.

Collector mode owns `--collect`, `--results-directory`, the `--` runsettings separator, coverage runsettings, and `--settings`/`-s`. MSBuild mode owns the Coverlet `/p:` properties. Passing conflicting tokens through `--test-argument` fails before discovery or output mutation. `--include` and `--exclude` map to the selected driver's native configuration.

#### Test configuration reload

Both [coverage drivers](#coverage-driver-selection), [fan-in](../../guides/coverage-fan-in.md) and the [coverage evidence producer](../../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/README.md#test-reload-snapshots) default automatic .NET JSON configuration reload to off in test hosts. Initial configuration still loads. To exercise file changes, set `DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=true` for the run or set that variable in the project's [VSTest runsettings](https://learn.microsoft.com/en-us/visualstudio/test/configure-unit-tests-by-using-a-dot-runsettings-file). An explicit host argument still wins.

Preflight checks only the selected frameworks. It resolves `VSTestSetting` ahead of `RunSettingsFilePath`, including permitted command-line overrides. For each environment key, literal VSTest arguments after `--` take precedence over settings file values, followed by caller `--environment` and inherited values. The .NET key wins over `ASPNETCORE_HOSTBUILDER__RELOADCONFIGONCHANGE`. A web-only choice leaves third-party generic hosts on their usual defaults. Retain the collector's ownership of `--settings` and the separator.

[Preflight](../../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/CoverageReloadPlan.cs) must determine the effective settings before it starts any test. It rejects response files, `-p:TargetFrameworks`, and a `VSTestCLIRunSettings` command-line property or nonempty project value. Use literal arguments and select one framework with `--framework`. Keep test arguments within 1,024 tokens, 16,384 characters per token and 65,536 characters in total. Split long filters across runs. Use a readable [runsettings file](../../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/CoverageReloadSettings.cs) of at most 64 KiB with an unqualified `RunSettings` root and no DTD.

Relative paths in `VSTestSetting` and `RunSettingsFilePath` start at the test project's directory, including values passed with `-p:`. In MSBuild driver mode, a relative `--settings` or `-s` argument starts at the directory where the workflow invokes `dotnet test`. This is the solution directory for solution runs and the current directory for explicit projects. Use an absolute path when these directories contain different files with the same name.

The [SDK argument projection](../../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/CoverageReloadPlan.cs) recognizes split and joined property options, including `--p`, `--p:` and `--p=`. Quote a whole property value to preserve commas or semicolons. Preflight resolves `--output` or `-o` and `--artifacts-path` from the test invocation directory, preserving a supplied trailing separator. Explicit MSBuild properties take precedence over the output, artifacts and runtime options in either order. Keep commas and semicolons out of the artifacts path because the SDK passes it as an unquoted property.

The SDK treats `--environment NAME` as an explicit empty value. After `--`, VSTest trims keys and ignores empty assignments such as `RunConfiguration.EnvironmentVariables.NAME=`. An empty inline assignment cannot clear a file setting.

With [resource capacities](#resource-capacities-for-shared-test-environments), spell an empty environment value as `--environment NAME=`. The scheduler needs an explicit assignment to reproduce the build environment. Avoid conflicting build options. The scheduler rejects ambiguous inputs before building. Discovery and collection use the same reload choice after the build, including settings supplied through `--p:RunSettingsFilePath=...`.

When every target is unset, the workflow appends one inline environment leaf after the VSTest separator. When some targets set the .NET key and others omit it, an implicit build runs separately in the same project slot. The test then runs once with `--no-build --no-restore` and a private fallback if it is still needed. Existing builds and `--no-build` are respected. AppSurface adds no reload variable to restore or build.

AppSurface rechecks settings after a separate solution or project build. If an inline default would override a file that currently has no reload setting, AppSurface builds that project separately and reads the file again before injecting anything. Use `--build` if a build changes which file is selected, introduces a previously undeclared file or removes an explicit choice. A build inside a single `dotnet test` command leaves no opportunity to recheck before that command starts its test host.

Both stages share the [project log](#project-log-replay) and deadline. A nonzero implicit build exit skips that project's tests, records the exit code in `timings.json` and fails the run. Other projects can finish or take the next available slot. Cancellation and [watchdog termination](#coverage-run-hang-diagnostics) still stop scheduling.

If a web-only target shares a launch with an unset target, or settings cannot be verified, [ASCOV117](#coverage-run-diagnostics) stops the affected launch. Initial preflight checks every project before preparing output. If a separate build introduces a conflict, the scheduler stops assigning projects, waits for active siblings and writes terminal timings. Align the choices or select a declared framework with `--test-argument=--framework --test-argument=net10.0`. The [single-report requirement](#coverage-driver-selection) still applies. Multi-target collectors can emit several attachments and MSBuild can emit framework-suffixed filenames. These remain subject to `ASCOV115`.

Child processes and [caller-owned auth factories](../../Auth/ForgeTrust.AppSurface.Auth.Testing/README.md#configuration-reload-in-a-factory)
can inherit the test host's environment. Pass `--hostBuilder:reloadConfigOnChange=true` to a single
host before construction when only that host needs to observe edits. An independently launched app
keeps its own defaults. For [typed Aspire tests](../../Aspire/ForgeTrust.AppSurface.Aspire.Testing/README.md#configuration-reload-in-typed-tests),
the run setting reaches profile activation as well as the graph.

[Evidence test discovery and execution](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#test-producer-preview)
share this default. [Coverage receipt reuse](../../guides/evidence-reuse.md#coverage-reload-and-reuse) checks
the inherited setting and selected settings bytes again. Include the solution, selected test projects and
effective settings files in the producer's declared inputs.

#### Project manifests and packaged semantic proof

Each executed project writes `coverage-project.json` beside its per-project `coverage.cobertura.xml`. Schema version 1 is intentionally small and dependency-free:

```json
{
  "schemaVersion": 1,
  "projectPath": "tests/MyApp.Tests/MyApp.Tests.csproj",
  "slug": "MyApp.Tests-0123abcd"
}
```

`projectPath` is the normalized solution-relative test-project path; `slug` is the CLI-owned artifact-directory identity. The manifest is capped at 16 KiB of UTF-8 JSON, and consumers must reject larger files before parsing. PackageIndex consumes this manifest instead of inferring identity from a directory name or recursively searching for an arbitrary XML file. A packaged proof must find exactly one manifest for `Smoke.Tests/Smoke.Tests.csproj` and a regular sibling `coverage.cobertura.xml`; missing, malformed, oversized, unsafe, duplicate, or mismatched manifests fail closed.

The PackageIndex semantic parser accepts only the bounded Coverlet/ReportGenerator Cobertura shape needed by the owned proof: `coverage`, `sources`, `source`, `packages`, `package`, `classes`, `class`, `methods`, `method`, `lines`, `line`, `conditions`, and `condition`. It prohibits DTDs and entities, uses a null XML resolver, caps each document at 1 MiB, and enforces maximum depth 32 and 10,000 elements. Unsupported required shapes, missing identity attributes, unsafe filenames, duplicate identities, or invalid numeric fields are tool-compatibility failures. A valid shape with missing or zero expected semantics is a coverage defect.

For both raw and merged reports, the owned fixture requires one `Smoke` package, one `Smoke.Calculator` class with a normalized filename ending in `Smoke/Calculator.cs`, an executed line with positive hits, and `Sign` line 7 with positive hits plus `branch="True"`, `condition-coverage="100% (2/2)"`, and one `jump` condition at `100%`. The proof compares these semantic facts, not XML bytes; ReportGenerator may legitimately change document structure during merge.

PackageIndex writes the public-safe `coverage-cli-consumer-proof.evidence.json` beside the existing private `coverage-cli-consumer-proof.md`. Evidence schema version 1 contains only `verdict`, `packageVersion`, optional `packageArtifactDigest`, `driverBoundary { runner, integration, directPackages, assuranceLevel }`, `raw { outcome, optional artifactRelativePath, optional sha256, invariants[] }`, `merged { outcome, optional artifactRelativePath, invariants[] }`, and `failures[] { code, scope, cause, nextAction, evidenceRelativePath }`; every unavailable optional field is omitted rather than emitted as `null`. The driver-boundary runner is a configured proof identifier; the raw and merged outcomes state whether semantic validation actually ran. Evidence excludes command arguments and full invocation traces, working directories, NuGet sources/configuration, absolute paths, raw XML, credentials, and arbitrary output excerpts. `CPV` codes describe packaged semantic proof; `ASCOV` codes remain authoritative for the public CLI run, merge, and gate.

Manifest and evidence schemas evolve additively and by version. Schema-1 readers reject unknown required structure and unsupported major versions with an actionable incompatibility result. When upgrading Coverlet, ReportGenerator, or the runner:

1. Capture one isolated generated-fixture raw and merged report.
2. Confirm it stays within the documented Cobertura subset and preserves the owned class/line/branch invariants.
3. Run the focused PackageIndex fixture suite and `verify-packages`.
4. Update the versioned schema/subset documentation and evidence consumers together if the contract changed; do not silently broaden the parser.

#### Coverage Run Watchdog

The [merge adapter](./CoverageRun.cs) releases its process reservation when an in-process merge
returns, fails or is cancelled. A generator that launches a child must implement the supervised
merge and give its reservation to the process runner so the watchdog can track that child through exit.

Every discovery, capability preflight, build, test, merge, diagnostics, and artifact phase has its own monotonic progress clock. Positive child-process output bytes and explicit phase transitions count as progress; output from one parallel project never resets another project's clock. `--heartbeat-interval` defaults to `30s` and accepts `0` to disable heartbeats. `--no-progress-timeout` defaults to `10m`. Durations use exactly `0` or a positive lowercase integer followed by `ms`, `s`, `m`, or `h`, with a 30-day maximum; zero is valid only for the heartbeat interval.

The repository's [solution coverage script](https://github.com/forge-trust/AppSurface/blob/main/scripts/coverage-solution.sh) forwards `--logger "console;verbosity=normal"` so completed tests produce observable progress. Minimal console logging can withhold successful test results until the final summary, allowing a healthy sequence of short tests to exceed the no-progress budget. This logging choice keeps fail mode, the 10-minute watchdog, and the automatic VSTest hang policy unchanged; a test that stops producing output still times out. Run [`./scripts/verify-coverage-progress-fixture.sh`](https://github.com/forge-trust/AppSurface/blob/main/scripts/verify-coverage-progress-fixture.sh) to verify that a quiet healthy sequence fails, the same sequence with completion logging passes, and a deliberately hung test still fails. All three probes use the same isolated 10-second budget; they do not change the solution lane's defaults. Set `WORK_DIR` to retain the probe artifacts in a chosen directory, or omit it to use an owned temporary directory.

`--watchdog fail` is the default: it cancels a stalled operation, requests whole-process-tree termination through supervisor-owned process leases, applies one bounded cleanup budget, attempts the incident artifact, and exits `124` with `ASCOV121`. `--watchdog warn` writes a classified warning and attempts to commit `coverage-watchdog.json`, then lets the run continue. The terminal diagnostic reports the artifact path only after atomic commit; `Artifact: unavailable` with `ASCOV122` means termination remains authoritative but no incident artifact was committed. `--watchdog off` disables stall classification but leaves explicitly configured heartbeats available. Both `warn` and `off` disable AppSurface's automatic VSTest hang timer. Watchdog artifacts contain normalized operation metadata, byte counts, safe switch names, and relative project/log paths—not raw output, argument values, environment values, or secrets.

The shared [watchdog supervisor](../../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/README.md) monitors and shuts down independently of the caller's synchronization context. Disposal cancels pending artifact publication and joins in-flight monitor work under its existing bounds, including sequential process cleanup and incident writing in fail mode or a bounded diagnostic after a monitor fault. It then drains an active writer for at most the configured incident-write bound. It does not need a UI or test continuation queue to run. If a writer is still blocked, it retains its commit gate, console, and private bootstrap directory until its observed completion releases those resources and removes any staged file. A completed disposal therefore does not imply that deferred cleanup has finished or that an incident artifact was committed. This scheduling behavior preserves the existing write bounds, fail-mode cancellation, and coverage acceptance rules.

The shared [process runner](../../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/README.md) also starts both output-copy tasks independently of the caller's synchronization context, including when child output is already buffered. This lets stdout and stderr reach their mandatory byte-accounting callbacks concurrently while preserving separate stderr capture and the existing output limits, fault identity, cancellation, and drain behavior. Accounting callbacks remain synchronous and must be short and thread-safe; no timeout or coverage acceptance rule changes.

#### Coverage Run Hang Diagnostics

With the default `--watchdog fail`, AppSurface requests VSTest hang blame during the test phase when at least `90s` remain in the test-phase budget. It appends `--blame-hang`, `--blame-hang-timeout <duration>`, and `--blame-hang-dump-type none`; no dump is requested. The VSTest timeout is per test invocation and fixed at launch. The wrapper's `--no-progress-timeout` is an output-sensitive per-operation watchdog; Evidence also has a producer deadline. A VSTest timer can stop a legitimate quiet test while the wrapper is receiving other output, and the wrapper can stop a sequence of shorter tests before VSTest's timer expires.

For remaining budget `B`, AppSurface reserves `min(60 seconds, B / 3)` and rounds the resulting VSTest timeout down to whole seconds. `180s` yields `120s`; the CLI's default `10m` yields `9m`. Evidence counts time spent in discovery/build: a `180s` producer deadline with `30s` already elapsed leaves `150s` and yields a `100s` VSTest timeout. The reserve is a best-effort opportunity for VSTest's `Sequence.xml`, `Sequence_<id>.xml`, or `<id>_Sequence.xml` artifact to flush and be summarized. Below `90s`, automatic blame is skipped (`skipped-short-budget`), while the outer watchdog/deadline remains active. No VSTest timer runs during discovery, build, merge, or gate.

`--test-argument` forwards one literal token per occurrence and accepts split (`--test-argument --blame-hang`) or joined (`--test-argument=--blame-hang`) forms. A split value always consumes the next token, even when it begins with a dash. This is a complete command containing the original five-token example from #815:

```bash
dotnet tool run appsurface coverage run \
  --test-project tests/MyApp.Tests/MyApp.Tests.csproj \
  --test-argument --blame-hang \
  --test-argument --blame-hang-timeout \
  --test-argument 120s \
  --test-argument --blame-hang-dump-type \
  --test-argument none
```

Those tokens reach `dotnet test` in order as `--blame-hang --blame-hang-timeout 120s --blame-hang-dump-type none`. Any user token equal to `--blame` or beginning `--blame-` (case-insensitive, including `=` and `:` values) claims the whole group: all supplied tokens pass through unchanged and AppSurface appends no automatic tuple, even if the manual group is incomplete. In MSBuild mode `--settings`/`-s` also claims the group. AppSurface inspects the file for [reload choices](#test-configuration-reload) and leaves its blame policy to the caller. Manual settings can enable dumps. The caller owns their timeout, disk use, and artifacts. Collector manual runs remain inspectable within their invocation directory. MSBuild manual runs use caller-owned result paths and are reported as `unscoped`, not as missing.

For MSBuild fail mode without a manual blame switch or settings file, AppSurface reserves its results-directory ownership before discovery, even if the later budget is too short to enable automatic blame. It supplies a unique directory for each project invocation when blame is active, and rejects user `--results-directory`, `--results-directory=VALUE`, or `--results-directory:VALUE` tokens before the test-host `--` separator with `ASCOV101` (a split option without its value uses the incomplete-option diagnostic). Tokens after `--` are forwarded as test-host arguments and cannot override VSTest's owned results directory. If manual blame/settings suppresses automatic blame, or watchdog mode is `warn`/`off`, existing MSBuild results-directory pass-through is preserved and no ownership claim is made.

`timings.json` keeps its existing top-level contract and adds optional per-project `hangDiagnostics` with `schemaVersion: 1`, `source` (`automatic`, `manual`, `none`), status, scoped relative sequence paths, safe last-started names, and effective VSTest timeout. `automatic` means AppSurface actually appended its no-dump tuple; `manual` means a user blame token or MSBuild settings file claimed the group; `none` means no blame was requested. Readers that do not recognize this optional object's schema version must ignore it and continue reading the base timings fields. Statuses distinguish `found`, `missing`, `disabled`, `skipped-short-budget`, `not-started`, `unscoped`, `name-omitted`, and invalid or limited inspection (`malformed`, `oversized`, `escaping`, `duplicate`, `unreadable`, `inspection-limited`, `unavailable`). Names are untrusted; the summary says “last started test,” never “hung test.” Evidence results contain neither names nor XML contents.

| Diagnostic status | Meaning and next step |
| --- | --- |
| `found` | One or more scoped sequences were read; inspect their listed relative artifacts to correlate the last-started tests with the project log. |
| `name-omitted` | A sequence exists, but a test name was absent or failed the conservative display allowlist; inspect the artifact locally if appropriate. |
| `missing` | No sequence appeared in this invocation's owned directory; check the project log and whether the host exited before VSTest flushed. |
| `disabled` / `skipped-short-budget` / `not-started` | Automatic blame was disabled, the launch budget was under `90s`, or the planned test did not start; choose fail mode with a sufficient budget when a sequence is needed. |
| `unscoped` | Manual MSBuild blame/settings own the result path; inspect the caller's configured results directory. |
| `malformed` / `oversized` / `duplicate` / `unreadable` | The sequence could not be safely interpreted; inspect the owned artifact locally and preserve the primary test failure. |
| `escaping` | A link or path left the owned result tree; use a fresh dedicated output directory and investigate local filesystem changes. |
| `inspection-limited` | Traversal, XML, count, or time limits were reached; inspect the bounded set of scoped paths and the project log. |
| `unavailable` | Child-process drain was unconfirmed or the owned directory could not be established; inspect the project log after the process stops. |

| Ending actor | Primary outcome | Diagnostic behavior |
| --- | --- | --- |
| VSTest host or test process exits nonzero | Test failure, usually `ASCOV120` | Inspect a flushed sequence if present; a missing or invalid sequence does not change the failure. |
| AppSurface watchdog wins | `ASCOV121`, exit `124` | Drain the process tree, then inspect the sequence if cleanup is confirmed; otherwise record `unavailable`. |
| Evidence producer deadline wins | Evidence `TimedOut`, no assertions | Drain and write best-effort terminal timings; the Evidence result may point to the regular owned `coverage/timings.json` artifact. |
| Caller cancels | Caller cancellation | Drain and write best-effort terminal timings; secondary inspection never replaces cancellation. |

The actor that ends the operation determines the outcome: VSTest host termination remains a test failure (usually `ASCOV120`); AppSurface watchdog termination remains `ASCOV121` and exit `124`; an Evidence producer deadline remains `TimedOut` with no assertions. A healthy individual test longer than the computed VSTest timeout may be terminated even if other output keeps the wrapper active. In `coverage run`, increase `--no-progress-timeout` to give that test headroom, or choose `--watchdog warn`/`off` to disable automatic blame. In Evidence, increasing `TimeoutSeconds` helps only while the remaining producer deadline limits the timer; its fixed 10-minute no-progress watchdog caps the automatic VSTest timer at 9 minutes and exposes no watchdog or test-argument opt-out. See the [#815 migration note](../../releases/issue-815-vstest-hang.md).

#### Require a non-sandboxed runner

`--require-non-sandbox` is an opt-in preflight for coverage workflows that must use an unrestricted host. It fails with `ASCOV116` before discovery, output cleanup, build, or test execution when an explicit sandbox marker is enabled: `CODEX_SANDBOX`, `SANDBOX_MODE`, `IN_SANDBOX`, or `IS_SANDBOX`. Values `0`, `false`, `off`, and `no` disable a marker. The diagnostic names the marker but never renders its value.

The guard does not infer a sandbox from generic Docker, container, or CI signals: those are valid coverage hosts and would create false positives. It also cannot prove that an unmarked environment is unrestricted. Use the option as a fail-fast policy for known agent sandboxes, not as an isolation detector or a sandbox escape mechanism. The repository wrapper enables the check by default; set `COVERAGE_REQUIRE_NON_SANDBOX=false` only when the restriction is intentional:

```bash
COVERAGE_REQUIRE_NON_SANDBOX=false ./scripts/coverage-solution.sh
```

Options:

- `--solution`: Solution file used for discovery. Supports `.sln` and `.slnx`. When omitted, the current directory must contain exactly one `.sln` or `.slnx`.
- `--test-project`: Repeatable explicit test project path. Supplying one or more values skips solution discovery.
- `--exclude-test-project`: Repeatable normalized segment glob that excludes matching solution-discovered test projects from coverage execution. It cannot be combined with `--test-project`, and every pattern must match at least one discovered test project.
- `--output`: Coverage output directory. Defaults to `TestResults/coverage-merged`.
- `--configuration`: Build/test configuration. Defaults to `Debug`.
- `--parallelism`: Positive integer for how many non-exclusive test processes run at once. A project that runs in one host is one process; each [test host](#coverage-run-test-hosts) of a project is one process. Defaults to `2`. Exclusive projects and a run of exactly one project bypass this global process budget. Any configured resource capacities and the applicable host limit still apply.
- `--resource-capacity`: Repeatable `id=limit` pair for the maximum number of admitted workloads claiming a resource. Defaults to no configured capacities. See [resource capacities for shared test environments](#resource-capacities-for-shared-test-environments) for ID constraints, declaration rules, warnings, and timing fields.
- `--no-test-hosts`: Runs every project in one test host, even when it declares `TestHosts`. See [test hosts](#coverage-run-test-hosts).
- `--test-host-parallelism`: Most test hosts of one project that run at once. `0` (the default) uses half the logical processors, and never more than the project has hosts. On a machine with 3 or fewer logical processors that is 1, so projects run in one host and the run log says so; set the option explicitly on small CI runners that should still split. A non-exclusive project in a run of several projects is also bound by `--parallelism`. Configured resource capacities apply to each host in every run.
- `--schedule`: Project scheduling mode. Use `input-order` for stable input order or `longest-first` to start longer non-exclusive projects first. Defaults to `input-order`.
- `--schedule-timings`: Explicit `timings.json` file for `--schedule longest-first`. When omitted, longest-first reads the previous `timings.json` from the current output directory before cleanup.
- `--priority-test-project`: Repeatable non-exclusive project path or file name to schedule before duration-sorted projects when `--schedule longest-first` is used.
- `--no-restore`: Passes `--no-restore` to build and test commands.
- `--build`: Builds the solution once before tests, including explicit-project runs.
- `--no-build`: Skips the solution build before tests.
- `--include`: Coverlet include filter. Omit it to use Coverlet's project defaults.
- `--exclude`: Coverlet exclude filter. Defaults to `[*.Tests]*,[*.IntegrationTests]*`.
- `--coverage-driver`: VSTest coverage driver, `collector` or `msbuild`. Defaults to `collector`; no fallback occurs.
- `--dry-run`: Prints discovery, scheduling, and artifact paths without running tests.
- `--list-projects`: Lists selected and skipped projects without running tests.
- `--no-discover-exclusive`: Disables automatic exclusive classification for integration or Playwright-shaped projects.
- `--exclusive-test-project`: Repeatable project path or file name that should run exclusively.
- `--exclusive-test-project-file`: Reads solution test project basenames to run exclusively from a UTF-8 policy file.
- `--logger`: Repeatable `dotnet test` logger value forwarded as `--logger:<value>`.
- `--test-argument`: Repeatable extra argument token appended to every `dotnet test` invocation. Supports split and joined forms; split form consumes exactly the next token, including dash-prefixed values.
- `--test-results`: Managed test-result format. Use `junit` to write AppSurface-owned top-level JUnit files. Other values fail before tests run.
- `--slow-test-diagnostics`: Writes `slow-test-diagnostics.md` and `.json` from managed JUnit results. The Markdown starts with a bounded, failure-first test summary (counts, failed projects, and safely truncated failure evidence), then records slow-test timing diagnostics. This implies `--test-results junit`.
- `--no-clean`: Preserves existing AppSurface-owned output instead of cleaning known coverage artifacts first. Existing patch-target files therefore remain until a later gate refreshes them or runs without a patch source.
- `--verbosity`: `dotnet test` verbosity. Defaults to `minimal`.
- `--heartbeat-interval`: Heartbeat interval. Defaults to `30s`; exact `0` disables heartbeats.
- `--no-progress-timeout`: Positive per-operation progress timeout. Defaults to `10m`.
- `--watchdog`: Stall response, `fail`, `warn`, or `off`. Defaults to `fail`; `warn` and `off` disable automatic VSTest blame.
- `--require-non-sandbox`: Fails before discovery or mutation when a known sandbox environment marker is enabled. Disabled by default.

Duration-aware scheduling starts exclusive projects before all non-exclusive projects. If discovery returns `A.Tests`, `Browser.IntegrationTests`, and `B.Tests`, the browser project runs first; AppSurface then orders the non-exclusive projects according to the selected schedule. This prevents an exclusive resource-sensitive project from waiting for an unrelated parallel batch to drain.

```bash
dotnet tool run appsurface coverage run \
  --solution ./MyApp.slnx \
  --parallelism 4 \
  --schedule longest-first
```

Use `--schedule-timings` when CI stores the previous run's timings somewhere other than the output directory:

```bash
dotnet tool run appsurface coverage run \
  --solution ./MyApp.slnx \
  --schedule longest-first \
  --schedule-timings ./artifacts/previous-coverage/timings.json
```

Use `--priority-test-project` for a known bottleneck that should start first even when its timing is missing or temporarily shorter. Priority projects must match one selected non-exclusive project. Duplicate, unmatched, ambiguous, or exclusive priority values fail before tests run so a typo does not silently change CI behavior.

#### Exclusive Project Policy File

Use `--exclusive-test-project-file` to apply a repository policy to solution discovery. A relative policy-file path resolves from the current working directory. The file must use strict UTF-8 without a byte-order mark and LF or CRLF line endings. Each nonblank line must contain one project basename with no directory separators. Basenames are case-insensitively unique, and each entry must match exactly one discovered solution test project using case-insensitive matching. Blank lines are ignored. The final entry may omit its line terminator.

The command reports unreadable files, invalid encoding or line endings, duplicate entries, and missing or ambiguous project matches with `ASCOV101` before capability preflight, build, or test-suite execution. The option requires solution discovery, so it cannot be combined with explicit `--test-project` selection. Repeatable `--exclusive-test-project` remains available to external callers and can be combined with a policy file.

The repository [shell coverage wrapper](https://github.com/forge-trust/AppSurface/blob/main/scripts/coverage-solution.sh) and [solution coverage producer](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#coverage-and-package-producers) forward the policy-file path to this command.

#### Exclude Discovered Test Projects

Use repeatable `--exclude-test-project` values when a solution contains test projects that should still compile but must not participate in coverage execution:

```bash
dotnet tool run appsurface coverage run \
  --solution ./MyApp.slnx \
  --exclude-test-project "**/MyApp.Browser.Tests.csproj" \
  --exclude-test-project "tests/*Generated.Tests.csproj" \
  --dry-run
```

Patterns match solution-relative project paths after separators are normalized to `/`, and matching is case-insensitive on every operating system. A filename-only pattern matches the last path segment. `*` matches zero or more characters within one segment; `**` matches zero or more complete path segments and must occupy a complete segment. All other characters, including `?`, are literal. Exact paths and leading `..` segments are supported for projects that the solution references outside its directory.

Patterns are intentionally strict: roots, drive-qualified or UNC paths, `.`, non-leading `..`, repeated or trailing separators, embedded `**`, empty values, and case-insensitive duplicates are rejected. Every normalized pattern must match at least one discovered test project; stale patterns fail with `ASCOV112` before project reads, output cleanup, build, scheduling, or tests. Matching a non-test solution entry does not satisfy a pattern.

`--list-projects` and `--dry-run` print every skipped project and every matching exclusion pattern in stable solution and command-line order. Exclusions cannot be combined with explicit `--test-project` selection, and an excluded project cannot also be targeted by `--exclusive-test-project` or required as the only `--priority-test-project` candidate. If exclusions remove every discovered test project, the command fails with `ASCOV105` and reports pattern match counts.

This option controls test execution, not the build graph. The default solution build still compiles excluded projects; use `--no-build` only when an earlier build already proved the solution. Do not confuse `--exclude-test-project` with Coverlet's `--exclude`, which filters instrumented assemblies while the test project still runs, or with `--no-discover-exclusive`, which changes scheduling classification without removing any project.

#### Coverage run artifacts

Artifacts are local and private by default:

- `coverage.cobertura.xml`: Merged Cobertura file consumed by `coverage gate`.
- `summary.txt`: Human-readable merged line and branch coverage summary.
- `timings.json`: Machine-readable build, test, merge, schedule, managed test-result, diagnostics, artifact, log, and exit-code data. Per-project entries include `originalIndex` for stable artifact naming and `executionIndex` for planned schedule rank. `launchOrdinal` records actual launch order, with the project row using its first actual test launch. `executionStatus` is `pending`, `running`, `completed`, `terminated`, or `skipped-after-terminal`; `coverageArtifactStatus` is `produced`, `missing`, `multiple`, `unreadable`, `escaping`, `malformed`, or `skipped-after-terminal`. `coverageCleanupLog` and `coverageCleanupDiagnostic` record a non-fatal staged-file cleanup warning and its dedicated log-append result; the path is `null` if the log append failed. `coverageFile` is non-null only when the current invocation produced and normalized that artifact, so `--no-clean` cannot make a retained stale file look current. Optional per-project `hangDiagnostics` is described in [Coverage Run Hang Diagnostics](#coverage-run-hang-diagnostics); unknown versions of that object do not change the base timings contract. Resource capacities, peak usage, per-workload requirements, launch times and resource waits are described in [resource data in `timings.json`](#resource-data-in-timingsjson). Terminal failures write a best-effort snapshot after launched projects are drained so automation can distinguish work that failed from work that never started.
- `reportgenerator-summary.txt`: Text summary from the package-owned ReportGenerator merge when available.
- `junit-coverage-<index>-<project-name-hash>.xml`: AppSurface-managed JUnit test results when `--test-results junit` or `--slow-test-diagnostics` is used.
- `slow-test-diagnostics.md` and `slow-test-diagnostics.json`: A bounded failure-first test-result summary, slow-test evidence, parser warnings, metadata completeness, and diagnostic overhead when `--slow-test-diagnostics` is used. The Markdown summary caps failed-test detail and total size for GitHub Actions; use the managed JUnit XML and project logs for complete evidence. The command writes these files through private same-directory staging files; a later normal clean run removes only GUID-named staging or backup remnants from an interrupted publication, while `--no-clean` preserves existing output.
- `projects/<project-name-hash>/coverage.cobertura.xml`: Per-project Coverlet Cobertura output.
- `projects/<project-name-hash>/coverage-project.json`: Schema-versioned project identity manifest consumed by PackageIndex proof; it contains the normalized solution-relative project path and CLI-owned slug.
- `projects/<project-name-hash>/collector-results/<run-id>/`: Unique raw collector attachment tree retained for diagnosis.
- Invocation-owned VSTest sequence files (`Sequence.xml`, `Sequence_<id>.xml`, or `<id>_Sequence.xml`): Preserved under the current invocation's results directory when available; inspect locally alongside the safe last-started-test summary.
- `projects/<project-name-hash>/dotnet-test.log` contains the project's full `dotnet test` output, preceded by any [separate implicit build](#test-configuration-reload) output. The console shows a [bounded replay](#project-log-replay). For a project that ran in [test hosts](#coverage-run-test-hosts), it holds every host's log in host order, each under a `--- test host <name> (exit <code>, <seconds>s, <count> tests listed) ---` line.
- `projects/<project-name-hash>/hosts/_all/list-tests.log` and `projects/<project-name-hash>/hosts/<host>/list-tests.log`: The unfiltered and per-host test listings used for the partition check, when the project ran in test hosts.
- `projects/<project-name-hash>/hosts/<host>/`: One host's `dotnet-test.log`, its raw `collector-results/<run-id>/` tree (Coverlet JSON, and Cobertura when the run keeps it), its own `coverage.cobertura.xml` until the project report is published, and `junit.xml` when managed test results are on. After a clean run with `--artifact-retention managed` (the defaults) publishes the project report, the hosts' Cobertura files are removed, so the project directory holds exactly one `coverage.cobertura.xml`, as a project without hosts does. `--no-clean` or `--artifact-retention full` keeps them. The project's `collector-results/<run-id>/test-hosts/coverage.cobertura.xml` is the combined report before normalization.
- `projects/<project-name-hash>/coverage-normalization.log`: Secondary collector-artifact cleanup diagnostics that are intentionally not replayed to the console.
- `coverage-watchdog.json`: Latest classified watchdog warning or termination, when one occurs.
- `.appsurface-coverage-output`: Ownership marker containing `AppSurface coverage output directory`; it allows future runs to clean only known AppSurface-owned artifacts.

`coverage run` rejects unsafe output paths such as filesystem roots, the current working directory, the user home directory, the solution directory, test project directories, files, symbolic links or reparse points in any existing path component or artifact descendant, invalid ownership markers, and populated directories that do not carry the AppSurface ownership marker. An output tree created by an older version without the marker is not inferred to be owned from generic names such as `projects` or `summary.txt`; choose a fresh directory instead of adding a marker to an arbitrary populated tree. Validation is repeated through retained filesystem handles before cleanup so an ancestor replacement fails closed instead of redirecting deletion. This retained-handle guarantee covers output preparation and cleanup; later build, test, and report writes use the prepared path normally, so the output directory and its ancestors must remain trusted for the rest of the invocation. On Windows, staged report promotion requires delete sharing across the retained output path; the lease still rejects competing direct write handles on the output directory, but it cannot protect an output path shared with an untrusted local principal from rename or replacement. Use a dedicated artifact directory for CI, for example `TestResults/coverage-merged`, and do not replace or relink it while the command is running.

`coverage run`, `coverage merge`, and `coverage gate` are the supported CLI coverage surfaces. The package artifact verifier installs the packed `ForgeTrust.AppSurface.Cli` tool in a clean fixture and proves all three coverage commands, including patch-target creation and stale-target removal plus a deliberately failing gate that must still write reports, before publication. Grouped CLI execution and TRX/TUnit result parsing remain separate follow-up work.

Use this GitHub Actions shape for a private pull request workflow that already has Coverlet instrumentation. GitHub's checkout action fetches one commit by default; `fetch-depth: 2` is enough to keep the default pull request merge checkout and let the patch gate compare against the merge commit's base parent without fetching full history:

```yaml
- uses: actions/checkout@v5
  with:
    fetch-depth: 2
    persist-credentials: false
- uses: actions/setup-dotnet@v5
  with:
    dotnet-version: 10.0.x
- run: dotnet tool restore
- run: dotnet restore ./MyApp.slnx
- run: dotnet tool run appsurface coverage run --solution ./MyApp.slnx --configuration Release --no-restore --test-results junit --slow-test-diagnostics
- name: Gate coverage
  shell: bash
  env:
    COVERAGE_GATE_DIFF_BASE: ${{ github.event_name == 'pull_request' && 'HEAD^1' || '' }}
  run: |
    gate_args=(coverage gate --coverage ./TestResults/coverage-merged/coverage.cobertura.xml --min-line 85 --min-branch 75)
    if [[ -n "$COVERAGE_GATE_DIFF_BASE" ]]; then
      gate_args+=(--diff-base "$COVERAGE_GATE_DIFF_BASE" --min-patch-line 85 --min-patch-branch 75)
    fi
    dotnet tool run appsurface "${gate_args[@]}"
- uses: actions/upload-artifact@v4
  if: always()
  with:
    name: coverage
    path: |
      TestResults/coverage-merged/coverage.cobertura.xml
      TestResults/coverage-merged/summary.txt
      TestResults/coverage-merged/timings.json
      TestResults/coverage-merged/junit-*.xml
      TestResults/coverage-merged/slow-test-diagnostics.md
      TestResults/coverage-merged/slow-test-diagnostics.json
      TestResults/coverage-merged/coverage-watchdog.json
      TestResults/coverage-merged/coverage-gate.json
      TestResults/coverage-merged/coverage-gate.md
      TestResults/coverage-merged/coverage-patch-targets.json
      TestResults/coverage-merged/coverage-patch-targets.md
      TestResults/coverage-merged/projects/**/dotnet-test.log
      TestResults/coverage-merged/projects/**/coverage-normalization.log
```

GitHub's default `pull_request` checkout is the synthetic merge commit. `fetch-depth: 2` brings in the merge commit and its base parent, so `--diff-base HEAD^1` reports the pull request changes as tested by the job without fetching the full repository. If `fetch-depth: 2` is omitted, `actions/checkout` fetches only `HEAD`, `HEAD^1` is unavailable, and the gate fails closed with `ASCOV010`. If a workflow checks out the pull request head instead, use a head-vs-base source for that same tree; do not reuse merge-ref coverage artifacts with a head diff.

#### Coverage run test hosts

The unfiltered listing, each host listing and the collecting hosts share the [test configuration reload decision](#test-configuration-reload). Discovery forwards the caller's framework, property and environment choices while keeping its own filter and logging. When coverage builds first, it checks both the host declarations and reload settings again before listing tests.

A test project can run its tests in several test host processes at once. This helps a project whose slow test collections must stay serial inside one process (they change environment variables, the working directory or the console) and so queue behind each other. The [test sharding guide](../../guides/test-sharding.md) explains how to choose hosts and how the same declaration works for plain `dotnet test`.

A project opts in with one MSBuild property and a trait on its tests:

```xml
<PropertyGroup>
  <TestHosts>coverage-workflow;coverage-native</TestHosts>
</PropertyGroup>
```

```csharp
[Trait("TestHost", "coverage-workflow")]
public sealed class CoverageWorkflowTests { }
```

`coverage run` then starts one `dotnet test` per named host, with `--filter TestHost=<name>`, and one `default` host with `--filter "TestHost!=<a>&TestHost!=<b>"` for every other test. Together the hosts run exactly the tests of a one-host run.

What `coverage run` does for a project with hosts:

1. **Checks the partition.** It lists the project's tests once without a filter and once per host, against the uninstrumented build output. Every listed test must be listed by exactly one host. Otherwise the project fails with `ASCOV144` before any test runs.
2. **Gives each host its own copy of the build output.** Coverlet rewrites assemblies in place, so two collecting hosts must never share a directory. The copy renames the first directory of the output path under the project (`bin.host-<name>-<id>/Debug/net10.0/`), so it keeps its depth and its configuration and framework directory names. Tests that walk up from their base directory, or read those names to find a sibling project's output, behave as before. Add `*.host-*/` to `.gitignore`, and add `<DefaultItemExcludes>$(DefaultItemExcludes);*.host-*/**</DefaultItemExcludes>` to the project (or a `Directory.Build.props`) so a copy a killed run left behind is never picked up by the SDK's default `Compile`, `None` or `Content` globs. It is deleted when the host ends. On file systems with copy-on-write clones (APFS, Btrfs, XFS with reflink) a copy uses almost no extra disk; elsewhere it costs the size of the output per running host.
3. **Runs the hosts side by side.** Each host collects Coverlet JSON and Cobertura. How many run at once depends on the project:
   - A **non-exclusive** project draws from the `--parallelism` budget. That option bounds test processes, and a host counts as one, the same as a project that runs in one host. With `--parallelism 4`, a project with six hosts and two one-host projects never have more than four test processes between them. This is what lets a project with serialized test collections use the parallel slots without being marked exclusive.
   - An **exclusive** project, or the **only project** of a run (for example `--test-project X`), bypasses the global `--parallelism` budget. `--test-host-parallelism` bounds its hosts, and configured resource capacities still apply.
4. **Combines the hosts' coverage into one project report.** Line hits are summed. Branch coverage is combined per branch arm from the JSON reports, because Cobertura records only a covered count per line and cannot say which arms two hosts took. Rates are recomputed with Coverlet's rounding. The result is the report a one-host run would write, apart from hit counts that differ from run to run anyway. If two hosts report different methods, lines or arms the project fails with `ASCOV145`; nothing is guessed.
5. **Publishes the same per-project files as before**: one `coverage.cobertura.xml`, one `coverage-project.json`, one `dotnet-test.log`, one JUnit file and one row in `timings.json`. The row gains a `hosts` array with each host's `host`, `seconds`, `exitCode`, `log` and `listedTests`; it is `null` for a project that ran in one host. The project's exit code is the first failing host's.

Hosts are used only when all of the following hold. Otherwise the project runs in one host exactly as it always has, and the run log says why (`Test hosts: <project> runs in one host (<reason>).`):

- **At least two of its hosts may run at once.** A non-exclusive project is bound by `--parallelism` and `--test-host-parallelism`; an [exclusive](#exclusive-project-policy-file) project, and the only project of a run, bypass the global process budget and remain bound by `--test-host-parallelism`. Configured resource capacities also apply. With a process or host limit of one, hosts would only run one after another, so the project stays in one host. Resource capacities can still serialize hosts in an otherwise eligible split project.
- **The collector driver is selected.** The `msbuild` driver stays single-host.
- **Hosts need finished output to copy.** Use a solution run, `--build`, or `--no-build` to allow splitting. An explicit project that would normally build inline stays in one host and reserves the project union, even when a resource capacity moves its build ahead of test execution.
- **No test argument selects or lists tests** (`--filter`, `--list-tests`, a `TestCaseFilter` setting) or moves the output (`OutDir`, `--output`, `-o`). A caller's filter is honored as given and is not combined with host filters. The partition check lists the default build output, so a run whose tests read another output would check the wrong build.
- **No logger writes one fixed file.** A `--logger` value, or a `--test-argument` logger, with `LogFilePath=` would be written by every host, and the file would end up holding one host's results. Loggers that write per run, such as `trx;LogFileName=`, go to each host's own results directory and keep hosts on.
- **`--no-test-hosts` is not passed.** Under `--no-test-hosts` the `TestHosts` list is not checked either, so an invalid list does not stop the run.

A project that sets `TargetFrameworks` always runs in one host under `coverage run`, and the run log has no line for it, because `coverage run` reads one build output per project. Plain `dotnet test` still splits each framework's run into its hosts; see [test sharding](../../guides/test-sharding.md#when-sharding-steps-aside).

The host names are checked before the run. Each is 1 to 64 ASCII letters, digits, `.`, `_` or `-` and starts with a letter or digit. Names cannot end in a period or name a Windows device such as `CON`, `PRN`, `AUX`, `NUL`, `COM1`–`COM9` or `LPT1`–`LPT9`, even with an extension. `default` and duplicates are rejected without regard to case. An invalid list fails with `ASCOV143`. The partition check runs its listings with `DOTNET_CLI_UI_LANGUAGE=en`, because it reads the English header that `dotnet test --list-tests` prints, so a machine set to another language still uses hosts.

Pitfalls:

- **A test with two listed `TestHost` traits fails the partition check.** It would run twice.
- **An unlisted or mistyped trait value is not an error.** The test runs in `default`. Only names in `TestHosts` get a host.
- **A host with no tests is an error**, not an empty success. It usually means a renamed host.
- **Each host's JUnit file is removed before the host starts**, even under `--no-clean`. The files under `hosts/<name>/` are inputs to the project's JUnit file, so a host that exits without writing one contributes nothing rather than an earlier run's results.
- **The project's JUnit file is removed when the hosts' files cannot be combined**, for example when one is not JUnit XML. The run prints `Test hosts: Junit results for <project> could not be combined` and publishes no JUnit file for that project, so `--no-clean` cannot leave an earlier run's file in its place.
- **Automatic hang diagnostics read one results directory.** When a host fails, the last-started-test summary comes from the first failing host whose tests started. A host that stopped with `ASCOV146` before its tests started is skipped, unless every failing host did.
- **A crash can leave a `bin.host-<name>-<id>` directory in the project directory.** It is safe to delete when no coverage run is active.
- **A project's `seconds` in `timings.json` includes host and resource waits.** Use the [longest-first timing estimate](#longest-first-timing-estimates) to understand how command time affects the next run's order.
- **A test that depends on the literal directory name `bin` in its own base path sees `bin.host-<name>-<id>` instead.** Read the name from the path, or keep that test out of hosted projects.
- **More hosts is not always faster.** Each host is a full test process with its own children. Measure before raising `--test-host-parallelism` above the default.

#### Project log replay

After all selected test projects finish, `coverage run` replays each `dotnet-test.log` between `--- BEGIN <project> ---` and `--- END <project> (exit <code>) ---`, in stable project order. This applies to passing and failing projects. A log of at most 80,000 characters is replayed unchanged. A longer log is replayed in this order:

1. Its first 10,000 characters.
2. `[log truncated; see full log on disk]` and a line with the number of omitted characters.
3. The failed tests found in the omitted text, with error message and stack trace. Each failure is limited to 4,000 characters and all failure detail to 32,000. Failures past that limit are listed by name in up to 8,000 more characters, then counted.
4. Its last 30,000 characters, which normally hold the run totals or the reason a test host stopped.

Use the replay to see which tests failed, and use the [artifact files](#coverage-run-artifacts) for complete evidence. Failures come from the English VSTest console result lines, so `--test-results junit` is not required. Localized output, a custom console logger, or a crash may leave nothing to recognize. The replay then prints `[no failed test results recognized in the omitted text]`, which does not mean that every test passed: check the exit code and the full log. A failure that the first or last part already shows in full is not repeated or counted in step 3.

#### Coverage Efficiency Evidence Workflow

AppSurface’s repository-only [Coverage Efficiency Evidence workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/coverage-efficiency.yml)
is a manual `cold`/`warm` comparison path for [issue #728](https://github.com/forge-trust/AppSurface/issues/728),
not a new public `coverage run` option or an ordinary pull-request gate. It invokes the existing
`./scripts/coverage-solution.sh` lane with `BUILD_CONFIGURATION=Release`,
`BUILD_NO_RESTORE=true`, `COVERAGE_PARALLELISM=2`, and an empty `COVERAGE_GATE_DIFF_BASE`.
The empty diff base intentionally measures the aggregate coverage lane, rather than the synthetic
pull-request merge diff. The workflow preserves the wrapper’s `--require-non-sandbox` protection,
runs only from the trusted default branch with read-only contents permission and no secrets, and uses a fixed 14-day,
`if-no-files-found: error` artifact contract.

Open `environment-manifest.json` in the retained `coverage-efficiency-evidence` artifact before
comparing samples. It records exact coverage-step start/end timestamps and duration, commit/run URL,
runner OS/image, .NET SDK details, Docker and pinned PostgreSQL image evidence, Node/pnpm, and the
Playwright browser inventory. The same artifact packages the explicitly allowlisted `timings.json`,
managed JUnit XML, per-project `dotnet-test.log` and any emitted `coverage-normalization.log`,
slow-test diagnostics, Cobertura/summary output, `reportgenerator-summary.txt` when emitted, coverage-gate reports,
and `resolved-serial-set.json`. That private report identifies each exclusive barrier and the preceding
parallel batch it drains. Read `evidence-completeness.json` before trusting a sample: `captureStatus`
describes whether capture completed, `artifactContractComplete` says whether the required evidence set
is complete, and `artifactContractErrors` lists any contract failures. The workflow deliberately does
not upload an unbounded `TestResults` tree.

The primary metric is the high-resolution monotonic duration of the coverage-wrapper invocation. `timings.json` project `seconds`
starts before project execution and ends after coverage normalization, so it is end-to-end project-run
attribution rather than test-process time. Use its schedule fields with `resolved-serial-set.json` to
reconcile issue-named, explicit, automatic, and actual serial-set projects. Do not treat a shorter project value as an improvement
unless the same cold or warm class also lowers the exact step’s five-sample median by at least 15% and
five seconds without moving delay to an adjacent barrier batch.

Use `coverage run --dry-run` or `--list-projects` to inspect selected projects, automatic
exclusivity, and artifact paths before a run. Those commands are preflight only: they do not produce a
baseline sample. The committed [issue #728 evidence templates](https://github.com/forge-trust/AppSurface/tree/main/artifacts/issue-728-test-efficiency)
define the scope reconciliation, candidate admission, timing formulas, failure-injection proof, and
no-change-ceiling handoff. If Docker/PostgreSQL or Chromium is unavailable, a runtime fingerprint
differs, an artifact is incomplete, or a sample class remains noisier than 10% after its one retry,
the workflow retains the diagnostic artifact but fails the sample. Fix or record that condition and do
not make a time claim.

### `appsurface coverage merge`

Merge existing Cobertura shards that another workflow already produced.

```bash
appsurface coverage merge \
  --source ./TestResults/coverage-shards \
  --output ./TestResults/coverage-merged
```

Use `coverage merge` when a CI matrix, custom test harness, or non-AppSurface test producer already writes Cobertura files and you only need AppSurface's package-owned fan-in plus `coverage gate` artifacts. Use `coverage run -> coverage gate` for normal package-consuming .NET repositories where AppSurface should discover projects, invoke `dotnet test`, and merge the Coverlet output. In this repository, the default no-argument `./scripts/coverage-solution.sh` lane runs that pair with repository thresholds; focused selection and shard fan-in always use the public CLI commands above.

When `coverage merge` receives exactly one validated shard, it still runs the package-owned ReportGenerator dependency and writes its normal summary/timings artifacts. Its final merged Cobertura starts from the validated ReportGenerator output, then restores only the staged source's direct class-line branch/condition details that ReportGenerator can omit during a no-op transformation; the resulting report remains gate-compatible and has no external DTD. With two or more shards, the merged Cobertura comes from ReportGenerator as usual.

The v1 source contract is intentionally narrow. `--source` must point to an existing directory. The command recursively selects files named exactly `coverage.cobertura.xml`, sorts them by ordinal path, validates that each selected file has a Cobertura `<coverage>` root, and prints the discovered count plus the first few relative paths. A single shard is valid. Files named `Cobertura.xml`, arbitrary `*.xml`, or non-Cobertura XML are not accepted by v1; rename or copy producer artifacts to `coverage.cobertura.xml` before merging.

Options:

- `--source`: Required directory containing one or more `coverage.cobertura.xml` shard files.
- `--output`: Coverage output directory. Defaults to `TestResults/coverage-merged`.

Artifacts are local and private by default:

- `coverage.cobertura.xml`: Merged Cobertura file consumed by `coverage gate`.
- `summary.txt`: Human-readable merged line and branch coverage summary.
- `timings.json`: Machine-readable merge duration, selected shard count, selected input paths, ReportGenerator exit code, and merged Cobertura path.
- `reportgenerator-summary.txt`: Text summary from the package-owned ReportGenerator merge when available.
- `reportgenerator-input/`: AppSurface-owned staged copies of selected inputs, using deterministic sanitized shard directories.
- `.appsurface-coverage-output`: Ownership marker that allows future merges to clean only known AppSurface-owned merge artifacts.

`coverage merge` rejects unsafe output paths such as filesystem roots, the current working directory, the user home directory, files, source/output overlap in either direction, and populated directories that do not carry the AppSurface ownership marker. Use separate shard and output directories, for example `TestResults/coverage-shards` and `TestResults/coverage-merged`.

Use this GitHub Actions fan-in shape when matrix jobs upload Cobertura shard artifacts:

```yaml
jobs:
  test:
    strategy:
      matrix:
        shard: [unit, integration]
    steps:
      - uses: actions/checkout@v5
      - uses: actions/setup-dotnet@v5
        with:
          dotnet-version: 10.0.x
      - run: dotnet restore ./MyApp.slnx
      - run: dotnet test ./tests/${{ matrix.shard }} --collect:"XPlat Code Coverage"
      - uses: actions/upload-artifact@v4
        if: always()
        with:
          name: coverage-${{ matrix.shard }}
          path: '**/coverage.cobertura.xml'

  coverage:
    needs: test
    steps:
      - uses: actions/checkout@v5
        with:
          fetch-depth: 2
          persist-credentials: false
      - uses: actions/setup-dotnet@v5
        with:
          dotnet-version: 10.0.x
      - run: dotnet tool restore
      - uses: actions/download-artifact@v4
        with:
          pattern: coverage-*
          path: ./TestResults/coverage-shards
          merge-multiple: false
      - run: dotnet tool run appsurface coverage merge --source ./TestResults/coverage-shards --output ./TestResults/coverage-merged
      - run: dotnet tool run appsurface coverage gate --coverage ./TestResults/coverage-merged/coverage.cobertura.xml --min-line 85 --min-branch 75 --diff-base HEAD^1 --min-patch-line 85 --min-patch-branch 75
      - uses: actions/upload-artifact@v4
        if: always()
        with:
          name: coverage
          path: |
            TestResults/coverage-merged/coverage.cobertura.xml
            TestResults/coverage-merged/summary.txt
            TestResults/coverage-merged/timings.json
            TestResults/coverage-merged/coverage-gate.json
            TestResults/coverage-merged/coverage-gate.md
            TestResults/coverage-merged/coverage-patch-targets.json
            TestResults/coverage-merged/coverage-patch-targets.md
```

#### Coverage Merge Diagnostics

Every merge diagnostic uses the `ASCOV130` through `ASCOV139` range and includes the problem, likely cause, exact fix, and docs anchor.

| Code | Meaning | Fix |
| --- | --- | --- |
| `ASCOV130` | The required source path is missing, invalid, unreadable, or not a directory. | Pass `--source` with an existing readable directory that contains shard artifacts. |
| `ASCOV131` | No `coverage.cobertura.xml` files were found. | Download or copy shard artifacts under `--source`, keeping the exact file name. |
| `ASCOV132` | A selected input is malformed, unreadable, or not Cobertura XML. | Regenerate the shard or remove non-Cobertura files before rerunning. |
| `ASCOV133` | Source and output overlap or alias each other. | Keep downloaded shards and merged artifacts in separate dedicated directories. |
| `ASCOV134` | The package-owned ReportGenerator dependency was not found. | Restore or reinstall `ForgeTrust.AppSurface.Cli` so its package dependencies are present. |
| `ASCOV135` | ReportGenerator failed, did not produce merged Cobertura, or produced malformed merged Cobertura. | Inspect selected shards and ReportGenerator output, then rerun after fixing the inputs. |
| `ASCOV136` | The output path is unsafe or not AppSurface-owned. | Use a dedicated AppSurface-owned output directory. |
| `ASCOV137` | Staging or artifact writes failed. | Use a writable dedicated output directory and rerun. |
| `ASCOV138` | A source or output path shape could not be normalized safely. | Use ordinary directory paths without invalid characters or unsupported path forms. |
| `ASCOV139` | AppSurface staging did not preserve every selected shard. | Clean the output directory or choose a fresh output path, then rerun. |

#### Coverage Run Diagnostics

Every `ASCOV###` diagnostic includes the problem, likely cause, exact fix, docs anchor, and a log path when a project log is available.

| Code | Meaning | Fix |
| --- | --- | --- |
| `ASCOV101` | A command option, project path, or exclusive project policy file or selection is invalid. | Correct the option value, pass an existing test project, or use a valid dedicated output path. |
| `ASCOV102` | Solution discovery or `dotnet sln <solution> list` failed. | Pass a valid `.sln`/`.slnx`, fix the solution file, or use repeated `--test-project`. |
| `ASCOV103` | No Coverlet Cobertura files were produced. | Add the package required by the selected driver to every selected VSTest project, then rerun. |
| `ASCOV104` | ReportGenerator merge failed. | Inspect per-project Cobertura files and rerun with `--dry-run` to verify selected projects. |
| `ASCOV105` | Discovery selected no test projects, including when exclusions remove every test project. | Narrow `--exclude-test-project`, rename test projects to match `*Tests.csproj`, or use explicit `--test-project` values without exclusions. |
| `ASCOV106` | The merged Cobertura file is malformed. | Regenerate coverage and inspect ReportGenerator output. |
| `ASCOV109` | The output path is unsafe or not AppSurface-owned. | Use a dedicated artifact directory such as `TestResults/coverage-merged`. |
| `ASCOV110` | `dotnet build`, `dotnet test`, or process startup failed. | Fix the build/test failure and inspect the listed project log. |
| `ASCOV111` | An unsupported managed test-result format was requested. | Use `--test-results junit`, omit `--test-results`, or keep custom loggers on `--logger`. |
| `ASCOV112` | An exclusion pattern matched no discovered test project. | Run with `--list-projects`, then correct or remove each stale `--exclude-test-project` pattern. |
| `ASCOV113` | The runner or evaluated direct package references are incompatible with the selected driver. | Use VSTest and add `coverlet.collector`, or explicitly select `msbuild` with `coverlet.msbuild`. |
| `ASCOV114` | The package-owned ReportGenerator dependency was not found. | Restore or reinstall `ForgeTrust.AppSurface.Cli` so its package dependencies are present. |
| `ASCOV115` | Collector output was missing, multiple, malformed, or escaped its invocation directory. | Inspect the project log and raw collector results, fix the producer, and rerun. |
| `ASCOV116` | `--require-non-sandbox` found an enabled sandbox marker. | Run coverage outside the sandbox or omit the option when the restriction is intentional. |
| `ASCOV117` | Selected frameworks have incompatible reload choices, settings are ambiguous or unreadable, or an implicit build cannot be separated safely. | [Select one framework or align the settings](#test-configuration-reload). Check file access, environment aliases and forwarded arguments. If the build needs extra options, build first and use `--no-build`. |
| `ASCOV120` | One or more test, merge, manifest, or artifact steps failed. | Open `timings.json` and per-project logs listed above, fix the reported failure, then rerun. |
| `ASCOV121` | Fail-mode watchdog termination claimed the run. | Inspect the reported watchdog artifact path and project logs; if the path is unavailable, use the ASCOV122 detail, then fix the stall or tune the timeout and rerun. |
| `ASCOV122` | A bounded watchdog artifact write or promotion failed. | Use a writable dedicated output directory; the process cancellation outcome remains authoritative. |
| `ASCOV123` | A failed collector-artifact normalization also left its staged temporary file behind. | Inspect the project's `coverageCleanupLog` in `timings.json`, then remove the `.coverage.*.tmp` file after confirming no coverage run is active. |
| `ASCOV143` | A project's `TestHosts` property names an invalid host, lists `default`, or lists a host twice. No artifact is created. | List each host once, separated by semicolons, using letters, digits, `.`, `_` and `-`, starting with a letter or digit (at most 64 characters). See [test hosts](#coverage-run-test-hosts). |
| `ASCOV144` | The [test hosts](#coverage-run-test-hosts) of a project do not partition it: a listing failed, a host lists no test, a test is listed by two hosts, or no host lists it. No test of that project ran. | Read the listings under `projects/<project-name-hash>/hosts/`. Remove the second `TestHost` trait from the named test, fix or remove the empty host, or pass `--no-test-hosts`. |
| `ASCOV145` | The coverage reports of a project's test hosts could not be combined, because two hosts report different methods, lines or branch arms, or a report is unreadable. The project publishes no report. | Rebuild so every host copies the same output, inspect `projects/<project-name-hash>/hosts/<host>/collector-results/`, or pass `--no-test-hosts`. |
| `ASCOV146` | A [test host](#coverage-run-test-hosts) could not prepare its files: it could not copy the project's build output, or could not remove an earlier `--no-clean` run's test results from `hosts/<host>/`. The usual causes are a full disk, a locked file or a read-only directory. That host's tests did not run, so the project fails like one whose tests fail (`ASCOV120`); other projects still run. | Free disk space, close the program holding the file or make the directory writable, then rerun; or pass `--no-test-hosts`. |
| `ASCOV147` | Warning. After a [hosted project](#coverage-run-test-hosts) published its report, a host's own `coverage.cobertura.xml` could not be removed. The project still succeeds, but its directory holds more than one Cobertura report, which the evidence validator refuses. | Remove the named file, or rerun once the program holding it has closed it. |
| `ASCOV148` | A resource capacity option or declaration is invalid, a host target is unknown, or a required assembly cannot be verified. | Check the option, traits and MSBuild items. Rebuild missing or changed binaries, then rerun. |
| `ASCOV149` | A declared resource ID has no configured capacity. One warning reports the ID and affected workload count. | Add `--resource-capacity <id>=<limit>` to bound the shared resource, or leave it unrestricted intentionally. |

### `appsurface coverage gate`

Enforce a private coverage quality gate from an existing Cobertura XML file.

```bash
appsurface coverage gate \
  --coverage ./TestResults/coverage-merged/coverage.cobertura.xml \
  --min-line 95 \
  --min-branch 85 \
  --diff-base HEAD^1 \
  --min-patch-line 95 \
  --min-patch-branch 85
```

`coverage gate` is the stable v1 coverage API. It does not run tests, merge shards, upload coverage, call GitHub APIs, or store trends. It reads one Cobertura file, evaluates line and branch percentages, optionally estimates changed-line and changed-branch coverage from exactly one patch diff source, writes `coverage-gate.json` and `coverage-gate.md`, prints the result, and exits nonzero when any configured threshold fails. When `$GITHUB_STEP_SUMMARY` is set, the Markdown report is appended by default so GitHub Actions logs show the gate result without requiring Codecov or another hosted dashboard. Use `--no-github-summary` when a workflow wants only file artifacts. When exactly one of `--diff-base`, `--diff-file`, or `--diff-stdin` is supplied, the gate also writes `coverage-patch-targets.json` and `coverage-patch-targets.md` in the selected output directory, regardless of whether patch thresholds were configured.

Options:

- `--coverage`: Cobertura XML file to evaluate. Defaults to `TestResults/coverage-merged/coverage.cobertura.xml`.
- `--min-line`: Minimum line coverage percentage from `0` through `100`. Defaults to `0`.
- `--min-branch`: Minimum branch coverage percentage from `0` through `100`. Defaults to `0`.
- `--tolerance`: Grace margin from `0` through `100` subtracted from every configured overall and patch threshold before evaluation. Defaults to `0.5`.
- `--diff-base`: Git ref or commit compared with `HEAD` for patch coverage. When set, the command runs `git --no-pager --no-replace-objects diff --unified=0 --no-ext-diff --no-textconv --src-prefix=a/ --dst-prefix=b/ --relative <base>...HEAD --` from the repository root. It uses standard path prefixes and disables external diff drivers and text converters so the gate measures the committed source.
- `--diff-file`: Unified diff file for patch coverage. Use this for CI systems that can download a pull request or compare diff without fetching full repository history.
- `--diff-stdin`: Read unified diff text from stdin. Use this with pipes or redirected input; interactive stdin fails fast so local terminals do not appear hung.
- `--diff-label`: Optional display label for the selected patch source in JSON, Markdown, and GitHub summaries.
- `--repository-root`: Repository root used to normalize Cobertura paths and diff paths. Defaults to the Git worktree root when available, otherwise the current directory.
- `--min-patch-line`: Minimum changed-line coverage percentage from `0` through `100`. Requires exactly one patch source: `--diff-base`, `--diff-file`, or `--diff-stdin`. Omit it to report changed-line coverage without gating on it.
- `--patch-line-mode`: Changed-line calculation mode, either `measurable` (the backwards-compatible default) or `codecov`, case-insensitive. Requires exactly one patch source.
- `--min-patch-branch`: Minimum changed-branch coverage percentage from `0` through `100`. Requires exactly one patch source. Omit it to report changed-branch coverage without gating on it.
- `--output`: Directory for `coverage-gate.json`, `coverage-gate.md`, and, when patch evaluation is active, both patch-target files. Defaults to the coverage file directory; the standard `coverage run` output is `TestResults/coverage-merged`.
- `--github-summary`: Append Markdown to `$GITHUB_STEP_SUMMARY` when it is set. Enabled by default.
- `--no-github-summary`: Suppress GitHub step summary output.

Use the default tolerance to absorb insignificant coverage-report rounding differences. Set `--tolerance 0` for strict enforcement. The effective threshold is never lower than `0`, and console output plus Markdown reports show the effective overall and patch thresholds. JSON reports include `tolerancePercent` and `effectiveThresholds`, while preserving configured `thresholds` for existing automation; invalid tolerance values fail with `ASCOV007` before report generation.

The command accepts Cobertura root attributes such as `line-rate`, `branch-rate`, `lines-covered`, `lines-valid`, `branches-covered`, and `branches-valid`. XML parsing disables DTD processing and external resolution. Coverage counts must be non-negative, covered counts cannot exceed valid counts, rates must be from `0` through `1`, and zero valid line or branch counts fail with `ASCOV006` because a quality gate with no measurable denominator is misleading.

Patch coverage counts added or modified diff lines, intersects those lines with Cobertura `<class filename>` and `<line number hits>` entries, and reports covered/measurable lines. The default `measurable` mode counts a Cobertura line as covered when `hits > 0`, preserving the original local gate behavior. `codecov` mode retains only changed lines present in Cobertura and counts a line as covered when `hits > 0` and it has no branch data or full condition coverage (`covered == valid`); partial condition coverage therefore counts as an uncovered line, matching Codecov's patch-line calculation. Lines absent from Cobertura remain excluded in both modes, including test-only or otherwise non-instrumented modules that Codecov excludes. The patch-line mode affects only the patch line metric; `--min-patch-branch` remains a separate branch-condition metric and still counts changed Cobertura conditions. When a diff has no measurable changed lines or no measurable changed branches, the corresponding patch metric reports `100%` and says so explicitly in Markdown. Empty diffs and valid deletion-only diffs are accepted. Adding or deleting an empty file adds no measured lines in either a SHA-1 or SHA-256 Git repository. Malformed diffs from any source fail with `ASCOV015` before coverage is evaluated; this includes paths that cannot be represented safely by the patch path format. External examples include HTML login pages and JSON API errors.

#### Agent-actionable patch targets

The target artifacts are a compact local remediation queue derived from the same diff and
Cobertura evidence as the gate. They are written beside the existing reports in the selected
gate output directory; the default `coverage run` location is `TestResults/coverage-merged`.
The directory is already ignored by the repository's existing
[`TestResults` rule](https://github.com/forge-trust/AppSurface/blob/main/.gitignore), so target files are intentionally not added as separate
`.gitignore` entries and should remain private local artifacts.

Target extraction is threshold-independent: supplying exactly one of `--diff-base`, `--diff-file`,
or `--diff-stdin` writes both `coverage-patch-targets.json` and `coverage-patch-targets.md`, even
when `--min-patch-line` and `--min-patch-branch` are omitted. The JSON is schema version 1 with
repository-relative `path`, one-based `line`, `reasons`, `lineCovered`, optional condition counts,
and `gateDimensions`. Reasons are limited to `uncovered-line` and `partial-condition`; the
report does not infer a missing Boolean outcome, test project, test name, or source excerpt.
Lines not reported by Cobertura appear only as bounded `notMeasuredSamples` context, never as
targets. In `codecov` mode a partial condition contributes to the patch-line target semantics;
in `measurable` mode a covered line with a partial condition is branch-only, while an unexecuted
line remains a line target.

For an active patch comparison, an empty `targets` queue means the patch is fully covered for the
selected gate semantics. A nonpatch gate intentionally removes the two target files from the
validated output directory, so their absence after a nonpatch run is expected and prevents stale
work from being consumed. A report-file create, replace, or delete failure is an artifact I/O
failure reported as `ASCOV019`; check the named path and use a writable dedicated output directory.
The gate rejects symbolic-link or reparse-point output components, stages each report before
promotion, and retains the validated output directory while it removes reports. On Windows the
lease denies competing direct writes on the output directory but permits delete sharing across the
retained output path for staged promotion, so a shared output directory remains a
trusted-local-principal boundary. Do not relink, replace, or run a second gate against that
directory until the first command finishes.

The local agent loop is:

1. Read `coverage-patch-targets.md` (or inspect the JSON).
2. Open each named source `path:line`.
3. Identify the relevant test project from the source and repository structure.
4. Run `dotnet test <project> --no-restore` to validate the focused behavior.
5. Run the full coverage workflow and one final full `coverage gate` to refresh the queue and prove
   the result.

`coverage run --no-clean` preserves owned target files exactly like other owned artifacts. Use it
only when that retention is intentional; the preserved queue can be stale until the next gate
refreshes it with a patch source or removes it with a nonpatch gate.

Reports are private local artifacts:

```json
{
  "passed": false,
  "coverage": "/repo/TestResults/coverage-merged/coverage.cobertura.xml",
  "tolerancePercent": 0.5,
  "thresholds": {
    "line": 95,
    "branch": 85,
    "patchLine": 95,
    "patchBranch": 85
  },
  "effectiveThresholds": {
    "line": 94.5,
    "branch": 84.5,
    "patchLine": 94.5,
    "patchBranch": 84.5
  },
  "patchLineMode": "codecov",
  "patchDiffSource": {
    "kind": "git-base",
    "label": "HEAD^1",
    "strictness": "local-git",
    "diffBase": "HEAD^1",
    "path": null,
    "bytes": 1024,
    "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
    "empty": false
  },
  "line": {
    "covered": 80,
    "valid": 100,
    "percent": 80
  },
  "branch": {
    "covered": 30,
    "valid": 50,
    "percent": 60
  },
  "patchLine": {
    "diffBase": "HEAD^1",
    "changed": 28,
    "measurable": 20,
    "covered": 18,
    "percent": 90
  },
  "patchBranch": {
    "diffBase": "HEAD^1",
    "changed": 28,
    "measurable": 8,
    "covered": 7,
    "percent": 87.5
  }
}
```

Use `coverage gate` after `coverage run`, or after any other private coverage workflow that produces a local Cobertura file:

```yaml
- uses: actions/checkout@v5
  with:
    fetch-depth: 2
    persist-credentials: false
- uses: actions/setup-dotnet@v5
  with:
    dotnet-version: 10.0.x
- run: dotnet tool restore
- run: dotnet restore ./MyApp.slnx
- run: dotnet tool run appsurface coverage run --solution ./MyApp.slnx --configuration Release --no-restore
- name: Gate coverage
  shell: bash
  env:
    COVERAGE_GATE_DIFF_BASE: ${{ github.event_name == 'pull_request' && 'HEAD^1' || '' }}
  run: |
    gate_args=(coverage gate --coverage ./TestResults/coverage-merged/coverage.cobertura.xml --min-line 95 --min-branch 85)
    if [[ -n "$COVERAGE_GATE_DIFF_BASE" ]]; then
      gate_args+=(--diff-base "$COVERAGE_GATE_DIFF_BASE" --min-patch-line 95 --min-patch-branch 85)
    fi
    dotnet tool run appsurface "${gate_args[@]}"
- uses: actions/upload-artifact@v4
  if: always()
  with:
    name: coverage
    path: |
      TestResults/coverage-merged/coverage.cobertura.xml
      TestResults/coverage-merged/summary.txt
      TestResults/coverage-merged/timings.json
      TestResults/coverage-merged/coverage-gate.json
      TestResults/coverage-merged/coverage-gate.md
      TestResults/coverage-merged/coverage-patch-targets.json
      TestResults/coverage-merged/coverage-patch-targets.md
      TestResults/coverage-merged/projects/**/dotnet-test.log
      TestResults/coverage-merged/projects/**/coverage-normalization.log
```

CI upload is optional and is not part of the local remediation workflow. If an existing workflow
already uploads `TestResults/coverage-merged`, include both target files above in that same
artifact list; do not add a workflow, hosted consumer, or code-writing agent just to retain them.

For repositories with an existing coverage producer, replace the `coverage run` step and the `--coverage` path with the command and Cobertura file path your test setup actually produces.

Use `--diff-base origin/main` for local development or simple CI jobs that already fetched the base ref. Use `--diff-file` when CI already produced a unified diff artifact, and use `--diff-stdin` when another command streams unified diff text:

```bash
git --no-pager --no-replace-objects diff --unified=0 --no-ext-diff --no-textconv --src-prefix=a/ --dst-prefix=b/ --relative origin/main...HEAD -- \
  | appsurface coverage gate --coverage ./TestResults/coverage-merged/coverage.cobertura.xml --diff-stdin --diff-label origin/main...HEAD --min-patch-line 95
```

For GitHub pull requests, prefer the default merge checkout with `fetch-depth: 2` and `--diff-base HEAD^1`. This keeps patch line numbers aligned with the tree that produced coverage while still avoiding full history. If `HEAD^1` cannot be resolved, the checkout is probably still at the default depth of `1`; add `fetch-depth: 2` to the checkout step. If your CI checks out the pull request head instead, generate or download a head-vs-base diff for that same tree and pass it with `--diff-file` or `--diff-stdin`.

Diagnostics use `ASCOV###` codes so CI logs are searchable:

| Code | Meaning | Fix |
| --- | --- | --- |
| `ASCOV001` | The Cobertura file is missing or `--coverage` is blank. | Produce coverage first or pass the correct file path. |
| `ASCOV006` | The Cobertura file is malformed or has unsupported/misleading metrics. | Regenerate coverage and verify counts/rates on the root `<coverage>` element. |
| `ASCOV007` | A threshold or tolerance is outside the `0` through `100` range. | Correct `--min-line`, `--min-branch`, `--min-patch-line`, `--min-patch-branch`, or `--tolerance`. |
| `ASCOV008` | GitHub step summary could not be written. | Check `$GITHUB_STEP_SUMMARY` permissions or add `--no-github-summary`. |
| `ASCOV009` | The report output path is unsafe. | Use a dedicated artifact directory, not a filesystem root or working directory. |
| `ASCOV010` | The diff base was blank or option-like (began with `-`), the command could not run or read `git diff` for changed-line coverage, or the diff exceeded 20 MiB. | Fetch the diff base, pass a valid local commit/ref to `--diff-base`, or reduce the comparison size. In GitHub pull request workflows using `--diff-base HEAD^1`, set `actions/checkout` to `fetch-depth: 2`; the default depth is `1` and does not include `HEAD^1`. |
| `ASCOV011` | A patch threshold was set without a patch diff source. | Pass exactly one of `--diff-base`, `--diff-file`, or `--diff-stdin`. |
| `ASCOV012` | Multiple patch diff sources were set. | Keep only one of `--diff-base`, `--diff-file`, or `--diff-stdin`. |
| `ASCOV013` | An external diff file/stdin artifact is missing, unreadable, or larger than 20 MiB. | Regenerate the unified diff artifact or pass a smaller diff. |
| `ASCOV014` | `--diff-stdin` was requested from an interactive terminal. | Pipe or redirect unified diff text, or use `--diff-file`. |
| `ASCOV015` | A diff from any source is malformed or cannot be parsed completely, including a path that cannot be represented safely. | Fix the diff producer or use portable repository-relative paths, then inspect the diff before rerunning the gate. |
| `ASCOV016` | Patch source metadata is invalid. | Correct `--diff-label` or `--repository-root`. |
| `ASCOV017` | `--patch-line-mode` is not `measurable` or `codecov`. | Use `measurable` or `codecov`. |
| `ASCOV018` | `--patch-line-mode` was supplied without a patch source. | Pass exactly one patch source or remove `--patch-line-mode`. |
| `ASCOV019` | A coverage-gate report artifact could not be created, replaced, or removed. | Check the named artifact path, permissions, and dedicated output directory, then rerun the gate. |
| `ASCOV020` | The gate ran successfully and coverage is below threshold. | Raise coverage or lower the threshold intentionally in source control. |

### `appsurface export`

Export a general AppSurface or RazorWire application through the product-facing CLI.

```bash
appsurface export --mode hybrid \
  --public-origin https://www.example.com \
  --live-origin https://api.example.com \
  --project ./src/MyApp/MyApp.csproj
```

The command shares the RazorWire export engine and accepts the same source choices as `razorwire export`: exactly one of `--url`, `--project`, or `--dll`, plus `--framework`, `--app-args`, and `--no-build` for launched apps. `--public-origin` rewrites same-origin canonical metadata to the public static host; it does not change crawl routing or app links. `--mode hybrid` by itself preserves application-style URLs and can support same-origin backend passthrough for RazorWire endpoints, including lazy anti-forgery token refresh. Hybrid still fails missing browser-delivered static assets with RazorWire `RWEXPORT003` diagnostics; fix missing CSS, image, script, stylesheet, module preload, icon, font, and asset-shaped preload/prefetch references instead of using hybrid as an asset-ignore mode. Exporter-managed artifact fetches handle redirects inside the shared engine before response content is read or written: same-origin redirects are allowed only when they stay inside the configured export origin and app path, while invalid redirects, redirect loops, and cross-origin or cross-path artifact redirects fail with RazorWire `RWEXPORT008`. Adding `--live-origin` enables split-origin rewriting for RazorWire-managed live surfaces. `--hybrid-credentials auto` is the default and includes credentials for managed live calls when a live origin is configured; `omit` is an advanced escape hatch for anonymous split-origin live endpoints. See the RazorWire [Hybrid Hosting With Cloud Run](../../Web/ForgeTrust.RazorWire/Docs/hybrid-hosting.md) guide for the local split-origin proof, Cloud Run live-origin recipe, CORS setup, and first-interaction cold-start tradeoff.

Static website deployment extras follow the same export boundary as `razorwire export`: seeds are app routes, exporter-owned provider artifacts such as `_redirects` are generated by the exporter, and opaque files such as `CNAME` belong in the deployment publish root through `--publish-root-extras ./deploy/export-extras.yml`. The manifest is explicit single-file copy only and fails with RazorWire `RWEXPORT007` when an extra is malformed, symlinked, reserved, collides with generated output, or targets an existing file. See the RazorWire CLI [Static website deployment extras](../../Web/ForgeTrust.RazorWire.Cli/README.md#static-website-deployment-extras) guidance for the provider table, GitHub Pages `CNAME` flow, and migration examples.

#### Social card images

In CDN and hybrid exports, set `--public-origin` to the origin readers visit. For example, run this
against a [site with a social card](../../Web/ForgeTrust.AppSurface.Web/README.md#social-card-tag-helper).

```bash
appsurface export --url http://localhost:5100 --public-origin https://example.org --output dist
```

The exporter discovers `og:image`, its alias `og:image:url`, `og:image:secure_url` and `twitter:image` in page heads, including
`404.html`. It crawls and validates local images even when they appear only in metadata. Absolute URLs
under the source app or public origin also resolve locally, including URLs starting with `//` that
name either host. External images stay external. Without
`--public-origin`, local image URLs stay relative and `RWEXPORT-CARD-002` warns that previews may omit them.
Relative image URLs resolve against the final page URL after redirects. Use public image URLs without
credentials. Missing-image diagnostics omit the query string and fragment.

Serve each local preview with its correct image type. If the path has an extension, it must match
the format. For example, use `.png` for a PNG so a static host cannot mistake it for an HTML document.
The exporter decodes the URL path once when choosing the filename. It reserves each image destination
to avoid overwriting another asset. Keep image responses within 32 MiB, even for ordinary links
and seeds that the crawler may visit before discovering a preview. The exporter checks
PNG raster data and verifies the container structure and presence of image data in JPEG, GIF, WebP,
AVIF, BMP and ICO files. Bitmap entries in ICO files need a complete AND mask, including row padding.
PNG entries do not need a separate mask. These checks cannot detect every decoding error. Other binary formats fail validation.
The raster size limits are 33,554,432 pixels and 65,535 pixels per side. Static PNGs also have a
65 MiB limit on decoded scanlines. Use a still PNG without animation or compressed text chunks.
Embedded PNG color profiles must fit within 4 MiB both before and after decompression.
GIF and WebP frame sizes count toward the cumulative pixel limit. Use a single opaque AV1
still for AVIF. The exporter verifies the primary item's dimensions, configuration and data
extent. Sequences, grids, auxiliary images such as alpha planes, and unsupported container
features fail validation. Convert those images to a still PNG before export.

Use a simple, self-contained SVG for a vector preview. The exporter publishes the original file,
so it only accepts static shapes, paths, text, groups, gradients and clipping with supported attributes
and at most 64 levels of nesting.
Scripts, event handlers, foreign content, external references, stylesheets, inline styles, processing
instructions and DTDs fail validation. Export complex art as PNG instead.

As with [other static assets](../../Web/ForgeTrust.RazorWire.Cli/README.md),
the exporter preserves cache-busting queries in metadata and fetches one file per path. Give different
image variants distinct paths.
For a mounted app, a static URL such as `/shop/preview.png` under the crawl base
`https://example.org/shop/` exports to `/preview.png`. The tag helper always takes app-relative paths.
If a card declares the exact path `/shop/preview.png`, that declaration takes precedence for
root-relative metadata on every page, regardless of crawl order.

For a generated image, add the [Web tag helper](../../Web/ForgeTrust.AppSurface.Web/README.md#social-card-tag-helper).
The CLI captures each distinct PNG path once. Every declaration for that path must agree on the source
and dimensions. Leave the source page out of links and seeds to keep it out of the export. Remove any
previously committed PNG and its seed before migrating. A missing seed can be replaced by a generated card,
but an existing artifact at that path fails the export. The crawler checks metadata-only references
after it has read all declarations. A seed or ordinary link to the same image still probes the route
for an existing file, regardless of which page it visits first. Use a fresh output directory and publish only on
exit code zero. A failed export can leave partial output.

The renderer looks for an installed Chrome, Chromium or Edge. Use `--browser-path` to select an executable
or set `APPSURFACE_BROWSER`. Point to the browser itself. A launcher that detaches the browser and
exits prevents the CLI from managing its lifetime. Without an override, the CLI searches platform install locations and then
`PATH`. Missing browsers fail with `RWEXPORT-CARD-001`. For a sandboxed browser such as Snap Chromium,
point `TMPDIR` at a writable directory shared between the CLI and the browser. For an export without generated cards,
`--skip-social-cards` removes matching image metadata across pages, leaves hand-written Twitter card settings intact and
continues validating unrelated static images. It never opens a browser or the card cache. The legacy
[`razorwire export`](../../Web/ForgeTrust.RazorWire.Cli/README.md) rejects card declarations.

**Captures require a trusted host or a job with an isolated loopback network.** The CLI launches a
temporary browser profile and controls the browser through a DevTools WebSocket on a loopback port.
Other processes sharing that loopback network can control the browser while it runs.

Design for static capture. The CLI blocks page scripts and CSS animation, waits for images, fonts and
layout, then captures at device scale 1. It selects light colors, reduced motion, normal contrast and
no forced colors. Use still images and fixed data. Serve assets and redirects within the crawl origin
and match the app path's letter case. Ship your own web fonts so the design works on Linux runners.
The renderer enforces the source page's Content Security Policy alongside its own restrictions.
Avoid client-side navigation and declarative shadow trees. The capture must stay on the audited
document and the exporter must be able to inspect every embedded image.
Serve linked and imported stylesheets from the app as `text/css`. Data URL stylesheets are blocked.
A fallback HTML response fails capture even
if it returns HTTP 200. Chrome decodes CSS background images. The exporter checks embedded image data, including
SVG text. Serve nested images separately. Nested data URLs, escaped URLs in SVG styles, internal DTDs
and XML processing instructions can prevent the audit and fail the export. The renderer checks up to
65,536 elements, 256 distinct embedded URLs and 48 MiB of serialized embedded URLs per card.
Each text resource, including SVG, must fit within the 8 MiB text audit limit. Embedded base64
images may omit padding. Captured raster assets use the same format checks as local previews.
The CLI limits each capture to 16,777,216 pixels and 16,384 pixels per side to bound memory use.
`RWEXPORT-CARD-003` identifies invalid declarations, output collisions and capture failures, including a
missing resource, a response over 32 MiB, a capture exceeding 60 seconds or an invalid PNG.
Check the source route and the resource named by the diagnostic.

The CLI keeps verified snapshots in `artifacts/social-cards` under the working directory. Reuse depends
on the crawl origin (including port), app path, source, viewport, browser and renderer version,
HTML and all fetched dependencies, including imported stylesheets, background images and web fonts.
The CLI rechecks these against the current app. A changed source policy invalidates the snapshot.
A response with `Cache-Control: no-store`, including a redirect or dependency, prevents reuse and
storage of the capture. Snapshots over 96 MiB are ignored.
Use a stable `--url` for repeat builds. A new port on a project or DLL launch requires a fresh capture.
System font fallback, a document too deep to inspect fully, embedded data URLs,
SVG images containing text or nested images, and other unverifiable inputs
also force a fresh capture. Keep timestamps and per-request nonces out of the card if you want
repeatable cache hits. The cache is disposable and belongs outside the publish directory.
Only reuse caches from trusted builds. The snapshots include dependency URLs and query strings,
so use public routes without credentials or signed secrets.

### `appsurface docs`

Preview AppSurface Docs for a repository checkout.

```bash
appsurface docs --repo .
```

Options:

- `--repo`, `-r`: Repository root to preview. Defaults to the current directory.
- `--project`: Consuming ASP.NET Core project to publish and preview.
- `--framework`: Target framework to publish when the project targets multiple frameworks. Requires `--project`.
- `--instance`: Named Docs instance to preview. Requires `--project`.
- `--urls`, `-u`: Explicit host URL binding, such as `http://127.0.0.1:5189`.
- `--port`, `-p`: Localhost-only AppSurface Web port shortcut forwarded to the AppSurface Docs host.
- `--all-hosts`: Binds `--port` previews to localhost and the all-hosts wildcard. Use this only when LAN, container, or other non-loopback preview access is intentional.
- `--strict`: Enables `AppSurfaceDocs:Harvest:FailOnFailure=true`, which fails startup when every configured harvester fails.
- `--route-root`: Route-family root for version and archive routes.
- `--docs-root`: Live docs preview root.
- `--public-origin`: Public origin used for absolute canonical metadata, such as `https://docs.example.com`. Use an absolute `http://` or `https://` origin only, with no path, query, or fragment. Do not include the docs route path. When unset, canonical metadata remains app-relative and app routes do not change.
- `--environment`, `-e`: Host environment forwarded to the AppSurface Docs host. Defaults to `Development` so the AppSurface Web deterministic per-workspace localhost URL is used when no endpoint is configured.
- `--startup-timeout-seconds`: Seconds to wait for the web host to start before failing fast. Defaults to `10`; use `0` to disable while investigating intentional pre-bind delays.

`appsurface docs preview` is an alias for the same behavior, kept so the old deferred shape maps cleanly to the new AppSurface command family.

When no endpoint is configured, the command runs the host in `Development` from the selected repository root and chooses the same stable localhost port for that repository or worktree. The CLI keeps routine ASP.NET Core lifecycle logs quiet, prints the resolved docs URL after Kestrel is listening, and then attempts to open that page in the system browser. If browser launch fails, the preview keeps running and reports the URL to open manually. Pass `--port`, `--urls`, `--environment Production`, or endpoint settings such as `ASPNETCORE_URLS`, HTTP/HTTPS ports, or Kestrel endpoints when you intentionally want to bypass that local preview default. `--port 5189` binds `http://localhost:5189`; add `--all-hosts` only when you intentionally want the wildcard binding `http://localhost:5189;http://*:5189`, which can expose the preview host beyond the local machine.

With `--project`, choose either `--urls` for one absolute loopback HTTP or HTTPS origin or `--port` for a loopback port. Supplying both stops preview before publishing. Fixed-port `localhost` addresses work. Use `http://127.0.0.1:0` for an ephemeral port because Kestrel rejects `http://localhost:0`. Repository-backed preview forwards multiple semicolon-separated addresses.

Preview and export use the consuming project's registrations and configuration. Call `services.AddAppSurfaceDocsProjectExportHandoff()` when registering the consuming host so the CLI can resolve its Docs routes and snapshot. When `--instance` selects a named instance, configure its source and routing in the instance's own configuration section. The CLI rejects `--repo`, `--route-root`, `--docs-root`, and `--public-origin` with `--instance` because a host can associate an instance name with any configuration section. Without `--instance`, these options target the default `AppSurfaceDocs` section. Explicitly blank `--project`, `--framework`, and `--instance` values are rejected.

Project-backed static export requires anonymous read access. An authorization-protected instance can render the viewer in the live project under its normal policy. Selecting that instance for static export produces a diagnostic before crawl and leaves the output archive unwritten. Published archives carry the viewer assets used at export time.

Packaged .NET tools usually do not carry ASP.NET Core static web asset manifests. The AppSurface CLI disables static web asset manifest loading for the preview host and relies on AppSurface Docs and RazorWire embedded asset fallbacks instead, so a global or local tool install stays self-contained.

### `appsurface docs likec4 build`

Generate the viewer assets for a consuming project that references the optional [LikeC4 package](../../Web/ForgeTrust.AppSurface.Docs.LikeC4/README.md).

```bash
appsurface docs likec4 build --project ./DocsHost/DocsHost.csproj
appsurface docs preview --project ./DocsHost/DocsHost.csproj
appsurface docs export --project ./DocsHost/DocsHost.csproj --output ./dist/docs --strict
```

`--project` selects an existing C# project. Use `--framework` to select a framework in a multi-target project. The command restores the project and calls the same MSBuild target as a normal configured build. Supply the model inputs and LikeC4 build options in the consuming project. When MSBuild reports that the target is missing, confirm that the project directly references `ForgeTrust.AppSurface.Docs.LikeC4`.

The explicit build uses the project's default MSBuild configuration, usually `Debug`. Set the `Configuration` environment variable to `Release` to check that configuration. Preview and export publish their own Release output and can reuse the [LikeC4 toolchain cache](../../Web/ForgeTrust.AppSurface.Docs.LikeC4/README.md).

For project-backed preview, `--strict` checks the selected instance's aggregate harvest health before opening its Docs root. Project export applies the selected snapshot's strict harvest and Markdown-fence checks.

### `appsurface docs export`

Export AppSurface Docs from a repository checkout or a consuming project to static files.

```bash
appsurface docs export --repo . --output ./dist/docs --mode cdn --strict
appsurface docs export --project ./DocsHost/DocsHost.csproj --output ./dist/docs --mode cdn --strict
```

```text
CLI creates a private run directory and launches the published project
  -> consuming host checks anonymous access and pins the Docs snapshot
  -> child writes the route, concept, diagnostic, and asset handoff
  -> CLI validates the handoff before crawling and verifies the archive
  -> CLI stops the child and removes the private run directory
```

Use an output directory dedicated to the selected export. The generated archive includes the viewer from the pinned snapshot.

Use `cdn` when the output folder will be uploaded to GitHub Pages, Netlify, S3, or a plain CDN. Use `hybrid` only when the exported pages remain behind app-aware routing or live RazorWire frames, forms, streams, or islands. Missing browser assets are never live-route escapes: a CSS reference such as `url('/img/map-image.png')`, an image path with the wrong casing, or a forgotten script file fails with `RWEXPORT003` until the asset is copied, corrected, externalized, or removed.

Options:

- `--repo`, `-r`: Repository root to harvest. Repository-backed export defaults to the current directory. A consuming project with no `--instance` can use this option to override the default Docs source root.
- `--project`: ASP.NET Core project that hosts AppSurface Docs.
- `--framework`: Target framework for the consuming project when framework selection is needed.
- `--instance`: Named Docs instance to export from the consuming project. Omit it to select the default instance.
- `--output`, `-o`: Output directory for exported static docs. Defaults to `dist/docs`; the directory must be missing or empty before export starts. CI should pass this explicitly and create a fresh output location per run.
- `--mode`, `-m`: Export mode. `cdn` is the default and validates plus rewrites managed URLs for plain static hosts. Use `hybrid` only when the output still sits behind application-aware routing. Hybrid tolerates missing live/page routes but still validates browser-delivered static assets.
- `--redirects`: Redirect alias materialization strategy. `html` is the default for GitHub Pages and generic static hosts; it writes tiny alias HTML fallback files. Use `--mode cdn --redirects netlify` for Netlify-compatible CDN publishing; export writes one root `_redirects` file with exact `301!` rules and does not emit alias HTML files. Netlify export rejects self-redirects and conflicting same-source rules after provider path encoding. `--redirects netlify` is rejected with `--mode hybrid`.
- `--seeds`: Optional path to a seed-route file. This is long-only because `-r` means `--repo` in AppSurface CLI commands.
- `--strict`: Enables `AppSurfaceDocs:Harvest:FailOnFailure=true`, which fails startup when every configured harvester fails. This is separate from `--mode cdn`, which validates the emitted static artifact and preserves `RWEXPORT00x` diagnostics.
- `--route-root`: Route-family root for version and archive routes.
- `--docs-root`: Live docs root. When `--seeds` is omitted, export seeds `/` and this resolved docs root, `/docs` by default.
- `--public-origin`: Public origin used for absolute canonical metadata in exported pages, such as `https://docs.example.com`. Use an absolute `http://` or `https://` origin only, with no path, query, fragment, or userinfo. The export host still crawls loopback internally; this option keeps public canonical links from using that private listener. When unset, canonical metadata remains app-relative and app routes do not change.
- `--live-origin`: Optional live origin for split-origin hybrid docs export, such as `https://api.example.com`. Use an absolute `http://` or `https://` origin only, with no path, query, fragment, or userinfo.
- `--hybrid-credentials`: Credential behavior for RazorWire-managed live calls in split-origin hybrid export: `auto` (default), `include`, or `omit`. `auto` includes credentials when `--live-origin` is set.
- `--environment`, `-e`: Host environment forwarded to the AppSurface Docs host. Defaults to `Production` for export.
- `--startup-timeout-seconds` sets the startup budget. For a consuming project, it covers publishing, binding the loopback listener, and validating the private handoff. Use `0` to wait without a deadline. The largest finite budget is `4294967.294` seconds.

Export does not expose `--port`, `--urls`, or `--all-hosts`. It binds `http://127.0.0.1:0` internally, resolves the actual Kestrel listener, crawls that URL, then stops the host. Before crawling, it validates the project handoff or reads route metadata from the in-process host. It registers every public canonical docs route as an export seed, registers redirect aliases for source-shaped Markdown URLs and declared aliases, and writes `.appsurface-docs-route-manifest.json` into the export root. Export writes `.appsurface-docs-concepts.json` for every public canonical winner, including pages without an authored ID; `identityCoverage` is `partial` if any page has no ID. It writes the index before `.appsurface-docs-release-manifest.json`, so the exact release manifest covers it. After all final files are materialized, export writes `.appsurface-docs-release-manifest.json`, hashes it, and prints the real copy-ready `releaseManifestSha256` catalog value. Before release hashing, export replaces private canonical-live-URL staging data with validated whole-root ordinary HTML artifact mappings and declares `htmlUrlBase: "export-root"`; see [Frozen archive artifact routes](../../Web/ForgeTrust.AppSurface.Docs/README.md#frozen-archive-artifact-routes). Static HTML keeps publish-root URLs, while frozen search JSON keeps its distinct archive metadata paths. This keeps unlinked-but-public docs pages exportable, gives each alias a proven canonical target before the selected redirect strategy materializes it, lets exact version archives preserve the route identity that existed when the release was captured, and gives the runtime a catalog-pinned integrity proof for mounted archive HTML, JavaScript, CSS, SVG, search payloads, and concept index. Export fails with `ASDOCSARCHIVE005` when unsupported hidden files such as `.nojekyll` or `.well-known/...` are present, so export exact releases to a clean directory before copying the pin. RazorWire `RWEXPORT00x` diagnostics come from the shared export engine: for `RWEXPORT003`, add/copy the missing browser asset, correct path casing, make the URL external/data/hash-only when appropriate, or remove the reference; for `RWEXPORT008`, keep exporter-managed artifact redirects on the same scheme, host, port, and app path, or model the destination as an external reference instead of a static artifact; for `RWEXPORT009`, remove symlinks, junctions, reparse points, or lexical escapes from the generated output tree before retrying. Do not hand-author `_redirects` inside the export output; use `--redirects netlify` so the exporter can validate and own that provider file. See the [version-switching guide](../../guides/version-switching.md) for concept ID authoring, pinned legacy maps, static serving output, and the two-release validation walk-through. Use the generic `razorwire export` command when exporting arbitrary RazorWire apps via `--url`, `--project`, or `--dll`; use `appsurface docs export` when AppSurface owns the AppSurface Docs repository host.

Generated docs export artifacts use the RazorWire [generated export artifact boundary](../../Web/ForgeTrust.RazorWire.Cli/README.md#generated-export-artifact-boundary). The guard covers `.appsurface-docs-route-manifest.json`, exported HTML/CSS/assets, docs partials, redirect alias HTML, `_redirects`, and `.appsurface-docs-release-manifest.json`. `RWEXPORT009` is a local filesystem boundary failure; `RWEXPORT008` is still reserved for unsafe HTTP redirects while fetching exporter-managed artifacts. Invalid nested recommendation data or missing same-tree HTML targets use [`RWEXPORT011`](../../Web/ForgeTrust.RazorWire.Cli/README.md#documentation-recommendation-export); correct the source data and re-export the complete tree before archive verification.

For split-origin AppSurface Docs publishing, keep `--public-origin` on the static docs origin and add `--live-origin` for RazorWire-managed live calls:

```bash
appsurface docs export \
  --repo . \
  --output ./dist/docs \
  --mode hybrid \
  --public-origin https://docs.example.com \
  --live-origin https://api.example.com
```

The RazorWire [Hybrid Hosting With Cloud Run](../../Web/ForgeTrust.RazorWire/Docs/hybrid-hosting.md) guide explains the local proof path, Cloud Run live-origin deployment, CORS credentials, lazy anti-forgery refresh, and first-interaction cold starts.

`appsurface docs export` intentionally does not expose `--publish-root-extras`. Exact AppSurface Docs archives are immutable release artifacts: `.appsurface-docs-route-manifest.json` and `.appsurface-docs-release-manifest.json` describe the files that belong to the archive, and deployment-owned files such as `CNAME`, `.nojekyll`, or `/.well-known/security.txt` must live in the surrounding publish root outside the exact release tree. Do not place opaque extras inside immutable exact release archives unless a future archive contract explicitly supports them. If a future docs export path wires extras by mistake, it should reject them before host startup with RazorWire `RWEXPORT007 [release-archive-incompatible]`. For raw provider files, do not copy `/_redirects` or `/_headers`; use `--redirects netlify` for Netlify redirects and wait for structured headers support instead of raw copy-through.

### `appsurface docs verify-archive`

Verify one exact release tree from a version catalog without starting the docs web host.

```bash
appsurface docs verify-archive --catalog ./docs-versions.json --version 1.2.3
appsurface docs verify-archive --catalog ./docs-versions.json --version 1.2.3 --trusted-release-root ./published-docs
appsurface docs verify-archive --catalog ./docs-versions.json --version 1.2.3 --max-rewritten-file-size-bytes 16777216
```

Options:

- `--catalog`: Path to the AppSurface Docs version catalog JSON file.
- `--version`: Exact version identifier to verify.
- `--trusted-release-root`: Trusted release root used to resolve `exactTreePath` entries. When omitted, paths resolve the same way as runtime defaults: relative to the catalog directory.
- `--max-rewritten-file-size-bytes`: Maximum UTF-8 byte size accepted per rewritten HTML/search input, concept index, pinned bridge, or complete switch artifact. The default is 4,194,304 bytes (4 MiB); supported values are 1 through 33,554,432 bytes (32 MiB). Use the same value for the host and [`docs-publication`](../../tools/ForgeTrust.AppSurface.Release/README.md#docs-publication); raising it also raises the existing HTML/search-input budget. See the [published tree rewrite limit](../../Web/ForgeTrust.AppSurface.Docs/README.md#published-tree-rewrite-limit).

The command loads the catalog, resolves the selected `exactTreePath`, and runs the same release archive verification used at runtime. Pass `--trusted-release-root` when the deployment sets `AppSurfaceDocs:Versioning:TrustedReleaseRootPath`; otherwise the local verifier may inspect a different relative tree than the host would mount. The rewrite limit is a resource guard, not an archive integrity bypass: only raise it for a measured exported file and configure the same limit on any host and publication command that use that archive. A larger limit also increases the accepted HTML/search-input budget. It exits nonzero when the version is missing, lacks a `releaseManifestSha256` pin, has a mismatched manifest digest, has missing or changed files, or contains handler-servable files not covered by the manifest. Optional concept identity is validated against the pinned canonical index and catalog bridge snapshot; see the [concept-switch artifact and diagnostic reference](../../Web/ForgeTrust.AppSurface.Docs/README.md#concept-switch-artifacts) and the [version-switching guide](../../guides/version-switching.md#diagnostics-and-correction) before changing catalog pins. The catalog pin proves local archive integrity relative to trusted host configuration; it is not a signature or build provenance attestation. For stable AppSurface releases, run this verifier before `./eng/release check --docs-catalog ...` or `./eng/release publish --docs-catalog ...`; the release tool then confirms the same catalog entry is recorded in release evidence before stable publishing can continue.

If the concept index exporter rejects an oversized canonical HTML file while collecting anchors, the diagnostic names the affected Docs route. Reduce the generated page or deliberately adjust the shared [published tree rewrite limit](../../Web/ForgeTrust.AppSurface.Docs/README.md#published-tree-rewrite-limit), then export again.

Migration map for repo-owned AppSurface Docs export:

| Old path | New path |
| --- | --- |
| `razorwire export --project Web/ForgeTrust.AppSurface.Docs.Standalone/...` | `appsurface docs export --repo .` |
| `AppSurfaceDocs__Harvest__FailOnFailure=true` | `--strict` |
| `--mode cdn` | `--mode cdn` |
| `--seeds <file>` | `--seeds <file>` |
| `--output <dir>` | `--output <dir>` |
| `AppSurfaceDocs__Routing__PublicOrigin=https://docs.example.com` | `--public-origin https://docs.example.com` |
| `--project` and `--framework` | use `appsurface docs export` for a consuming Docs project |
| `--dll`, `--url`, `--app-args`, `--no-build` | use `appsurface export` for arbitrary app export |

### `appsurface deployment gcp-cloud-run observe-execution`

Use this command to inspect one caller-selected Cloud Run Job execution against a published AppSurface bundle. It is read-only and never submits, cancels, retries, or mutates a Job. The bundle directory contains exactly `deployment-intent.v1.json`, `gcp-cloud-run-migration.tf.json`, and `gcp-cloud-run-migration.plan.json`, plus the optional ownership marker. Each artifact is bounded to 4 MiB and validated before `gcloud` starts. The CLI opens the artifacts and optional marker through no-follow regular-file admission; a non-regular entry such as a FIFO is rejected locally with `ASDEPLOY171` before provider observation.

```sh
appsurface deployment gcp-cloud-run observe-execution \
  --bundle-dir ./artifacts/schema-preparation \
  --job schema-preparation \
  --execution projects/my-project/locations/us-central1/jobs/schema-preparation/executions/exec-20261024 \
  --timeout 60s --poll-interval 2s --json
```

`--bundle-dir`, `--job`, and `--execution` are required. The execution must be the complete canonical resource `projects/{project-or-number}/locations/{region}/jobs/{physical-job}/executions/{execution}`. The project is matched against the configured project ID or explicitly configured project number; no ID/number inference or alias lookup occurs. `--timeout` defaults to `60s`; `--poll-interval` defaults to `2s`. The API contract itself has no duration defaults.

Value options accept both `--name value` and `--name=value`; embedded equals signs remain part of the value. Prefix a relative bundle directory beginning with `-` with `./` so its value cannot be mistaken for an option. The valueless `--json` switch must appear alone. Unknown, duplicate, missing, or malformed options return the safe `ASDEPLOY170` diagnostic before framework parsing.

The library path receives an existing `DeploymentRenderResult` from the target's `RenderAsync` call. It does not expose a public bundle loader. A trusted published directory can be reconstructed into that same immutable shape with the bounded three-file read below; the exact filenames and `DeploymentArtifact.Create` admission are part of the contract. This example assumes a caller-controlled directory and ancestors containing stable regular files, with no concurrent replacement while the files are read:

```csharp
using ForgeTrust.AppSurface.Deployment;
using ForgeTrust.AppSurface.Deployment.GcpCloudRun;

static async Task<CloudRunExecutionObservation> ObserveAsync(
    DeploymentRenderResult rendered,
    string logicalJobId,
    string executionResourceName,
    CancellationToken cancellationToken)
{
    var observer = GcpCloudRunExecutionObserver.Create();
    return await observer.ObserveAsync(
        new CloudRunExecutionObservationRequest(
            rendered, logicalJobId, executionResourceName,
            TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(2)),
        cancellationToken);
}

static async Task<DeploymentRenderResult> ReadPublishedBundleAsync(
    string directory,
    CancellationToken cancellationToken)
{
    string[] names =
    [
        "deployment-intent.v1.json",
        "gcp-cloud-run-migration.tf.json",
        "gcp-cloud-run-migration.plan.json",
    ];
    var artifacts = new List<DeploymentArtifact>(names.Length);
    foreach (var name in names)
    {
        var path = Path.Combine(directory, name);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var bytes = new MemoryStream(capacity: 4 * 1024 * 1024);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = await stream.ReadAsync(buffer, cancellationToken);
            if (count == 0) break;
            if (bytes.Length + count > 4 * 1024 * 1024) throw new InvalidDataException();
            bytes.Write(buffer, 0, count);
        }
        artifacts.Add(DeploymentArtifact.Create(name, bytes.ToArray()));
    }
    return new DeploymentRenderResult("gcp-cloud-run", artifacts.AsReadOnly());
}
```

The production construction is `GcpCloudRunExecutionObserver.Create()`. Tests inject `new GcpCloudRunExecutionObserver(reader, timeProvider)` with `IBoundedGcloudExecutionReader`; there is no arbitrary executable or unbounded-runner API. The published directory must already be trusted and complete; callers must also apply the CLI's strict reparse-free path admission and ownership checks rather than treating this compact reconstruction as a replacement for the full CLI loader. The direct `FileStream` opens shown above do not provide the CLI's handle-based, no-follow, nonblocking regular-file admission; byte limits and asynchronous reads do not bound a FIFO open. For bundle directories that cannot meet the stable regular-file precondition, pass the existing rendered result to the library or use the CLI's bundle loader.

With `--json`, stdout receives exactly one versioned object containing only `schemaVersion: "1.0"`, `logicalJobId`, `executionResourceName`, `state`, `configurationMatched`, RFC 3339 UTC `observedAt`, and `diagnosticCode`. It has no raw provider JSON, stderr, command arguments, secret/environment values, credentials, provider messages, or exception text. On caller cancellation the command attempts one safe `Unknown`/false envelope only before any output failure; after the first stdout write/flush failure it suppresses further writes and returns 130 even when the envelope cannot be delivered. Ordinary output failure is `ASDEPLOY188` and returns 2; unexpected internal failure is `ASDEPLOY189` and returns safe `Unknown`. Text-mode failures write only fixed safe problem/cause/fix/recovery guidance and the canonical reference link to stderr.

Captured CLI output from a synthetic response (the timestamp is the local receipt time of this offline probe; no live provider read or certification is claimed):

```json
{"schemaVersion":"1.0","logicalJobId":"schema-preparation","executionResourceName":"projects/demo-project/locations/us-central1/jobs/schema-preparation/executions/schema-preparation-run","state":"Succeeded","configurationMatched":true,"observedAt":"2026-10-25T01:25:10.9564400+00:00","diagnosticCode":"ASDEPLOY183"}
```

| Exit | Meaning | Caller action |
| ---: | --- | --- |
| 0 | Matching configuration and terminal success. | Continue caller-owned acceptance. |
| 1 | Matching configuration with workload failure or remote cancellation. | Apply caller-owned recovery; no automatic retry. |
| 2 | Invalid input, unknown evidence, mismatch, provider/read/output/cleanup failure. | Correct or investigate; no stale-state promotion. |
| 3 | Last matching `Running` evidence at a clean deadline. | Decide whether to issue a new observation. |
| 130 | Caller cancellation. | Resume only under caller control. |

For an offline quickstart, use the neutral `schema-preparation` and `catalog-refresh` fixtures to exercise identity, configuration, state, and swapped-execution rejection. The repository's local evidence was produced with .NET 10 and `gcloud` 576.0.0 on Darwin arm64; that is a reproducibility note, not a live-read or compatibility claim. A separately authorized provider read, if performed, uses the caller's existing `gcloud`, credentials, and inherited `PATH`; values must not be placed in the bundle or output. The v1 shape proves gen2 configuration and implicit Cloud SQL socket annotation; v2 proves typed Cloud SQL volume attachment and the `/cloudsql` mount. Neither proves filesystem permissions, IAM effectiveness, database reachability, or application acceptance. See the [Cloud Run package reference](../../Deployment/ForgeTrust.AppSurface.Deployment.GcpCloudRun/README.md#exact-cloud-run-execution-observation) and [adoption recipe](../../Deployment/adoption.md#observe-an-existing-execution).

See the [two neutral execution consumers example](../../examples/cloud-run-execution-consumers/README.md) for an offline contract walkthrough.

The JSON envelope above was captured from the built CLI with an owned synthetic read response. The [neutral consumer sample](../../examples/cloud-run-execution-consumers/README.md) uses the library directly and prints its PascalCase record fields; it exercises the same observer but has its own sample output format:

```sh
dotnet run --project examples/cloud-run-execution-consumers/CloudRunExecutionConsumers.csproj -- schema-preparation
```

POSIX CI can capture and branch on all five exits without automatic retry, submission, or cancellation:

```sh
set +e
appsurface deployment gcp-cloud-run observe-execution --bundle-dir "$BUNDLE_DIR" --job "$JOB_ID" --execution "$EXECUTION_RESOURCE" --timeout 60s --poll-interval 2s --json
status=$?
set -e
case "$status" in
  0) echo "execution matched and succeeded" ;;
  1) echo "execution matched but failed or was remotely cancelled"; exit 1 ;;
  2) echo "observation was unknown or invalid"; exit 2 ;;
  3) echo "execution is still running at the observation deadline"; exit 3 ;;
  130) echo "observation was cancelled by the caller"; exit 130 ;;
  *) echo "unexpected observation exit"; exit 2 ;;
esac
```

## Development

The CLI's PostgreSQL integration fixtures apply their port-binding policy before container startup.
With a Unix-socket Docker daemon, published PostgreSQL ports bind to `127.0.0.1`;
Docker still chooses the host port. This prevents a wildcard binding from sharing a port with an existing
loopback binding and sending fixture credentials to another server. TCP and named-pipe Docker endpoints
retain their configured bindings so remote daemon access remains available. This policy changes only test
container networking; authentication, readiness assertions, and timeout limits still apply.

Run the tool from source while developing:

```bash
dotnet run --project Cli/ForgeTrust.AppSurface.Cli -- docs --repo .
```

Use `--strict` for CI-like validation when an all-failed harvest should stop the preview before the host begins serving.

Run the export command from source while developing:

```bash
dotnet run --project Cli/ForgeTrust.AppSurface.Cli -- docs export --repo . --output ./dist/docs --mode cdn --strict
```

## AppSurface coverage fan-in

`appsurface coverage fan-in capture|compose|accept|verify` calls the neutral [Coverage facade](../../Coverage/ForgeTrust.AppSurface.Coverage/README.md). Each command takes a strict versioned `--request` JSON file; writing operations require an explicit fresh `--result` file, and `capture --collect` runs supervised collection before capture. `--json` writes one terminal JSON document to stdout with progress/diagnostics on stderr. Read the [fan-in request, exit, trust and recovery contracts](../../guides/coverage-fan-in.md#installed-commands-and-request-schema) before scripting a pipeline. The repository's [dogfood adapter](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Coverage.Dogfood/Program.cs) supplies its complete strict policy to installed commands.

V3 requests may set `request.policy.diffPolicyId` to `appsurface-visual-baseline-png-v1` to cover a PR that replaces AppSurface docs screenshots. Omit the field to use the default text diff policy. See [screenshot baseline updates](../../guides/coverage-fan-in.md#screenshot-baseline-updates).

> **Pitfall:** With v3, `PatchOutcome == "PatchAccepted"` includes valid N/A dimensions. Pin the expected `contractVersion: 3` and preserve all four primary/composed line/branch applicability outcomes. V3 accepts valid N/A without an additional N/A or measured-only switch; `PatchAccepted` alone does not include those four metric details. See the [canonical outcome and artifact reference](../../guides/coverage-fan-in.md#api-outcomes-and-decision-rules).

Capture/compose success does not accept coverage. Aggregate-only acceptance records `PatchNotRequested`; patch-required acceptance retains the independently required primary aggregate and conservative composed patch gates. Verification is read-only validity of existing evidence, never proof of fresh execution. Schema-v1 evidence uses the historical compatibility path; v1, v2 and v3 envelopes, captures and receipts cannot mix or relabel old evidence as current. The repository build explicitly selects v3 for pull requests requiring native coverage. The standalone Dogfood adapter defaults `--contract-version` to 2 and selects v3 with value `3`. The v3-only `result.accounting` object reports logical `usedBytes`/`limitBytes`; it is internal proof telemetry, not a public API or a DOM/RSS/wall-time measure. The [v3 reference](../../guides/coverage-fan-in.md#opt-in-schema-v3-report-based-patch-applicability) defines the homogeneous-capture, accounting and rollout requirements.

With `capture --collect`, native capture always retains the indexed original collector report, exact project mapping, and successful timings for every declared inventory of one or more projects. Direct capture uses `rawCoveragePath` for exactly one project, with optional bounded-XML `coveragePath` and no `timingsPath`, or `rawCoveragePaths` plus complete `timingsPath` for an indexed inventory, including one project, with neither `coveragePath` nor `rawCoveragePath`. Primary capture requires `coveragePath` and successful `timingsPath` and uses neither raw selector; import has no report or timing selectors. `coveragePath` on single-project native capture does not determine measurements. Schema-v2 capture and the established single-project files `collector.cobertura.xml`, `coverage.cobertura.xml`, and `manifest.json` remain unchanged. Loads and imports independently compare canonical class, method, line, occurrence, and root-total facts with the retained originals; old v2 single-report captures that contain a folded, reconstructed, or inflated hybrid projection must be recaptured from originals into fresh output. The [native raw-input and migration contract](../../guides/coverage-fan-in.md#portable-inputs-replay-and-replacement) documents the exact rules.
