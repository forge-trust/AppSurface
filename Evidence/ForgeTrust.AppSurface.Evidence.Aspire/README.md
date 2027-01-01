# ForgeTrust.AppSurface.Evidence.Aspire

`ForgeTrust.AppSurface.Evidence.Aspire` provides the separate, consumer-owned `EvidenceHostBootstrap` lifecycle for resource-backed and browser E2E evidence. It keeps test/evidence code out of the normal application `AppHost`: no application host discovers or invokes it automatically.

Read the [EvidenceHost guide](https://github.com/forge-trust/AppSurface/blob/main/start-here/evidencehost.md) first. `EvidenceAspireApplication.StartAsync(...)` can build and start an explicitly consumer-composed `DistributedApplication` and bind a named Aspire health condition to a declared evidence resource. The package never discovers an application, provisions cloud resources, creates a Docker sandbox, attests an artifact, or operates a dashboard.

For opt-in local receipt reuse, use the canonical [reuse guide](../../guides/evidence-reuse.md), including the exact prepared-run factory contract and the cooperative child-lifetime requirement. A prepared host must build only its `RequiredResourceIds`, use the returned `ArtifactDirectories` map for producer roots, and retain its resource scope until settlement.

An admitted child that loses its completion channel leaves settlement unknown. Joining its disconnected handler
does not authorize disposal of prepared producers or the transferred application scope, even when a producer
raises a fatal failure. The failure still propagates; the consumer must follow the [stopped-environment recovery
procedure](../../guides/evidence-reuse.md#admission-failure-and-safe-retry) before releasing retained owners.

Disposing an active prepared run requests its resource factory's cancellation before joining the run. A factory
must observe that token and clean its partial construction; disposal joins actual work rather than treating
cancellation as settlement. See the [prepared-host lifecycle](../../guides/evidence-reuse.md#migrating-an-existing-prepared-host).

The [lifecycle inventory](../../guides/evidence-prepared-lifecycle.md) records the host-admission handoff: a scope
returned after cancellation or disposal won is cleaned without starting readiness or producers; disposal after
admission joins the already-owned execution.

<!-- appsurface-release-guidance: begin -->
## Release Guidance

This AppHost-oriented package follows the coordinated AppSurface release policy.
Before using a prerelease build in an AppHost, development, or test environment,
check the [package chooser](https://github.com/forge-trust/AppSurface/blob/main/packages/README.md) and [release hub](https://github.com/forge-trust/AppSurface/blob/main/releases/README.md) for publication status,
compatibility guidance, and readiness.
<!-- appsurface-release-guidance: end -->

## Explicit bootstrap

```csharp
using ForgeTrust.AppSurface.Evidence.Aspire;

await using var host = EvidenceHostBootstrap.Create(plan, registration =>
{
    registration.AddResource(evidenceApplication.CreateHealthReadiness("postgres", "postgres"));
    registration.AddProducer(browserE2eProducer);
    registration.SetEnvelopeVerifier(githubActionsEnvelopeVerifier);
});

var manifest = await host.RunAsync();
```

The plan decides which registrations are required. `EvidenceHostBootstrap` rejects missing resources/producers, waits for declared readiness in dependency order, applies resource and producer deadlines, catches producer failures, closes the manifest, and cleans owned disposable registrations in reverse registration order. It executes exactly once.

## Named plans in prepared hosts

The host API has no separate profile selector. A consumer can call the public [`EvidencePlanner.ResolveProfile`](../ForgeTrust.AppSurface.Evidence.Planner/README.md#named-profile-selection) with its trusted `EvidencePolicy` and exact profile ID, then pass that plan to `EvidenceHostBootstrap.PrepareAsync` or `Create`. This keeps policy selection in the shared planner while the consumer retains ownership of explicit producer and resource registrations.

Before configuring or starting resources, prepared admission checks plan integrity, then uses the planner's internal `MatchesRecordedSelection(EvidencePlan)` check to replay the recorded selection against its policy snapshot and compare plan digests. A named plan’s `RequestedProfileId` must match its selected declaration. Named plans carry no changed paths or patch digest. Named selection and [test groups](../ForgeTrust.AppSurface.Evidence.Contracts/README.md#test-groups-in-contract-12) use 1.2 unless any profile declares [structured scoped parallelism](../ForgeTrust.AppSurface.Evidence.Contracts/README.md#scoped-project-isolation), which requires 1.3. Any [prebuilt test declaration](../ForgeTrust.AppSurface.Evidence.Contracts/README.md#protected-test-build-contract) takes precedence and requires 1.4. Changed-path plans replay from their recorded paths under either version. Preparation reports `reuse.plan_invalid` for a legacy plan carrying a named selector and `reuse.patch_named_profile` when a named plan is supplied with `EvidenceHostOptions.CapturedPatch`. Register every selected producer and resource as usual, including identities needed for reuse decisions. Named selection changes plan identity and claim scope. Consumer-owned browsers and services still require explicit registrations.

`EvidencePreparedRun.Plan` exposes the frozen plan used for execution and digest binding. Its selected profile and policy snapshot include read-only copies of the test projects and scoped coverage projects and sources. To change a declaration, resolve the updated policy and prepare a new run.

Use named planning for an overall-only profile that must run when the checkout has no changed paths. A profile with patch-bound coverage still needs a path-selected plan and the exact captured patch. Keep the [protected workflow's independent expected plan and artifact binding](../../guides/evidencehost-cookbook.md#named-full-runs-on-protected-main) outside the host API.

After execution cancellation or deadline expiry, `EvidenceHostOptions.ProducerCleanupTimeout` gives producers a separate ten-second grace period to stop their children before registrations are disposed. Set a positive value up to one minute when a producer needs a different cleanup bound. This grace never extends successful execution or changes a timed-out result. If any producer remains active after the grace period, cleanup fails and the host preserves registrations rather than deleting a workspace still in use. The consumer then owns recovery of those resources after the producer has actually stopped.

Use a separate, explicit app lease when resources must be started for this evidence run:

```csharp
var builder = DistributedApplication.CreateBuilder(args);
// Consumer-owned AddPostgres, projects, fixtures, and resource configuration go here.
await using var evidenceApplication = await EvidenceAspireApplication.StartAsync(builder, cancellationToken);
```

Register a readiness adapter with the EvidenceHost. `CreateHealthReadiness(...)` waits for native Aspire health alone. When that condition is insufficient and a declared HTTP status must also pass, use [`CreateHttpReadiness(...)`](#http-readiness-adapter). The adapter owns the probe clients it creates; the existing `EvidenceAspireApplication` remains the sole owner of the `DistributedApplication`, and the normal development AppHost remains unaware of the evidence run.

## HTTP Readiness Adapter

The HTTP adapter composes one declared EvidenceHost resource with native Aspire health, one explicitly named endpoint, and the shared status-only HTTP probe. It does not move `EvidenceHostBootstrap` or its readiness contracts to another assembly, and it does not require `Aspire.Hosting.Testing`. Use it when a resource becoming healthy is necessary but the producer also requires one HTTP status condition before running. Keep browser, response-body, credential, and business assertions in the producer.

```csharp
IEvidenceResourceReadiness EvidenceAspireApplication.CreateHttpReadiness(
    string evidenceResourceId,
    string resourceName,
    string endpointName,
    string probePath,
    TimeSpan timeout,
    EvidenceAspireHttpReadinessOptions? options = null);
```

`evidenceResourceId` must match a declared EvidenceHost resource. `resourceName` and `endpointName` select the exact Aspire resource and endpoint; no ambient lookup occurs. `probePath` is a relative or root-relative path which must resolve to the endpoint's same HTTP(S) scheme, IDN host, and effective port. `timeout` is an explicit finite positive readiness budget. The EvidenceHost cancellation token is also honored, and its resource deadline may shorten this adapter budget.

`EvidenceAspireHttpReadinessOptions.Http` defaults to a new [`HttpReadinessOptions`](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Readiness/README.md#httpreadinessoptions) instance. Its request timeout defaults to three seconds, retry delay to 250 ms, success predicate to exact HTTP 200, and `MaxAttempts` to null (deadline-only). A configured attempt cap must be positive. `CreateProbeClient` is an optional `Func<Uri, HttpClient>`; null selects the adapter's owned native default. A supplied factory is called at most once for each individual readiness wait, after native health and endpoint resolution. It must return a fresh client; the adapter owns and disposes that client before that wait settles. A null result is terminal invalid configuration. Concurrent and sequential waits do not share client or deadline state.

The adapter starts one monotonic deadline for the wait, resolves the named endpoint asynchronously inside its remaining budget, and calls the shared probe core without restarting that budget. Requests use GET with headers-only completion and never read response bodies. Every response is disposed. Retryable conditions are a rejected status, `HttpRequestException`, and an identifiable request or shorter client timeout; caller cancellation, overall deadline expiry, predicate errors, and programming/configuration failures are terminal. When `MaxAttempts` is reached, no extra delay or request is made. The default success predicate accepts exact 200, so select another status only when the producer's declared precondition requires it.

The adapter's disposal closes admission, cancels and drains already admitted waits including their per-wait client cleanup, then releases its registration with the existing application lease. Each health or HTTP adapter retains a separate registration; only the last adapter release stops and disposes the application. Disposing one adapter therefore leaves another adapter's admitted waits and probe clients intact. Dispose every adapter you create, including adapters that were never waited on. Repeated disposal of the final adapter and direct application disposal join the same application cleanup result, including failure. Do not dispose `EvidenceAspireApplication` directly while a readiness wait is active. The deadline remains cooperative: a transport that ignores cancellation and awaited cleanup may remain pending beyond the wait budget. This contract does not claim whole-host timeout terminalization or fold the separate [#859 cleanup coordination](https://github.com/forge-trust/AppSurface/issues/859) into this adapter.

The canonical [EvidenceHost guide](https://github.com/forge-trust/AppSurface/blob/main/start-here/evidencehost.md#aspire-http-readiness), [readiness cookbook](https://github.com/forge-trust/AppSurface/blob/main/guides/evidencehost-cookbook.md#http-readiness-in-an-ordinary-aspire-test), [neutral probe reference](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Readiness/README.md), and the existing lease's preparation record for [issue #778](https://github.com/forge-trust/AppSurface/issues/778) explain which layer owns startup, transport, and evidence policy.

## Public extension points

| Type | Consumer responsibility |
| --- | --- |
| `IEvidenceResourceReadiness` | Bind a declared resource id to an Aspire health/readiness condition. Never report ready merely because a container was created. |
| `IEvidenceProducer` | Perform one typed coverage, API, or browser E2E assertion and return only its declared assertion ids. |
| `IEvidenceExecutionEnvelopeVerifier` | Validate protected CI inputs without putting secret values into a plan or manifest. |
| `EvidenceHostRegistration` | Register each resource, producer, and verifier directly in code. Duplicate and ambient registration are rejected. |
| `EvidenceHostOptions` | Require an envelope for a targeted run when the consumer's policy needs it. |

## Execution envelopes and observations

Release profiles always require an explicit verifier. For a targeted profile, set `EvidenceHostOptions.RequireTrustedEnvelope` to `true` to require one. It defaults to `false`. In v1, `Accepted` controls whether execution can proceed. An accepted envelope records `ValidatedNotAttested` even when the verifier returns `Attested: true`.

The [trusted EvidenceHost example](https://github.com/forge-trust/AppSurface/blob/main/examples/evidencehost-trusted/README.md) registers a verifier and a
digest producer from protected code. It resolves the expected plan independently, then uses
`PrepareAsync` to check it against the candidate and the current CI attempt before opening the release input.
The workflow owns the provenance of those inputs and the isolation of the job.

| Required envelope | Direct host `RunAsync` | `EvidenceHostBootstrap.PrepareAsync` |
| --- | --- | --- |
| No verifier registered | Returns a manifest with envelope status `Unavailable` | Throws `EvidenceHostException` with code `ASEVD302` |
| Verifier rejects the plan | Returns a manifest with envelope status `Invalid` | Throws `EvidenceHostException` with code `reuse.envelope_invalid` |

In either failure case the host skips readiness and producer execution. Direct registration code has already run. To defer resource startup until verification succeeds, create resources inside the prepared run's factory. The prepared host carries the verification result into execution without calling the verifier again.

Both execution APIs default `observationOnly` to `false`. Setting it to `true` limits the claim to informational use. Required envelope checks still apply and accepted runs can still start resources and execute producers. See the [release evidence recipe](https://github.com/forge-trust/AppSurface/blob/main/guides/evidencehost-cookbook.md#release-evidence) for gate checks and isolation requirements.

## Pitfalls

- Do not add the EvidenceHost to a normal AppHost or production startup path.
- Do not use a started process as readiness. Wait for the resource condition the producer actually needs.
- Do not swallow cleanup errors. They invalidate the collected evidence rather than leaving a passing claim behind.
- Do not use reflection or assembly scanning to find producers; explicit registration is the trust boundary.

## Owned workspaces and command budgets

Use `EvidenceWorkspace.Create(existingParent, options)` for temporary fixtures and installed tools. It allocates a fresh random child and removes only that child on `DisposeAsync`. Keep durable Evidence artifacts outside scratch. The default `EvidenceWorkspaceOptions` allow 512 MiB of logical files, require 256 MiB of free volume space, and bound inspection to 100,000 entries and depth 64. `CheckBudget()` throws `EvidenceWorkspaceBudgetException` on exhausted byte limits and rejects unsupported links or inventory traversal. See [Windows inventory retries](#windows-inventory-retries) for retry behavior. The budget exception exposes observed and allowed bytes and grants no permission to clean caller-owned files.

Cleanup clears a file's read-only attribute only after verifying the owned root and rejecting links in its bounded inventory. This supports Git objects and installed packages on Windows. Caller-owned files outside that fresh child retain their bytes and attributes; a read-only caller file never grants cleanup authority.

`EvidenceCommandRunner.RunAsync` launches explicit argv with an absolute working directory, optional environment overrides and a positive timeout of at most 4,294,967,294 milliseconds (the cancellation timer limit). Unsupported bounds are rejected before starting a process. Combined stdout/stderr capture defaults to 1 MiB (maximum 256 MiB). `EvidenceCommandResult.OutputTruncated` must prevent assertions that require complete output. Timeout and cancellation use the operating system's process-tree termination through .NET; stable `EvidenceCommandException.Code` values identify start, timeout, budget, capture, drain or cleanup failure without echoing argv, output or environment values. Commands must run in the foreground and keep their children within that lifetime. Deliberately detached daemons are unsupported: once a parent has exited, portable process-tree termination cannot guarantee recovery of escaped descendants. Inherited pipes that remain open fail the bounded drain and cannot produce a complete claim.

Check `EvidenceCommandException.CleanupUnconfirmed` before deleting scratch or retrying an operation that shares command resources. It is true when process exit or closure of both redirected streams could not be confirmed. A drain or capture failure can carry this state under its own error code. Preserve the affected workspace while its cleanup remains unconfirmed.

Bind a workspace check to the request to enforce capacity while work runs:

```csharp
await using var workspace = EvidenceWorkspace.Create(scratchParent);
var request = new EvidenceCommandRequest(dotnetPath, ["--version"], workspace.RootPath, TimeSpan.FromSeconds(30))
{
    CheckBudget = _ => { workspace.CheckBudget(); return ValueTask.CompletedTask; },
};
var result = await new EvidenceCommandRunner().RunAsync(request, cancellationToken);
```

The runner checks before launch and samples while the process runs with a 250 ms delay between completed checks. Traversal itself takes time; sampling is not a kernel disk quota. A producer must keep its workspace available until all children stop, implement `IAsyncDisposable`, and let EvidenceHost observe cleanup failure. `GetPath` permits only workspace-relative destinations and rejects existing linked ancestors. Ownership markers and retained metadata detect basic replacement. Linux x64 and ARM64 retain a directory descriptor and compare device/inode identities because its reported creation timestamp can change when children change. Windows retains a no-follow directory handle and compares the volume serial number and all 128 file-ID bits using [FileIdInfo](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_id_info); timestamps and copied marker bytes cannot authorize a different directory object. The internal `EvidenceWorkspaceWindowsIdentity` helper opens existing directories with metadata access, read/write/delete sharing and extended drive/UNC paths; it rejects reparse points, nondirectories and unavailable identity instead of falling back to timestamps. Other platforms retain creation timestamps. Native handles close after successful owned cleanup, failed admission, or explicit lease release. A rejected cleanup retains its handle so the original can be restored and retried; callers must retain the lease while resolving that failure. Windows can keep an externally deleted directory pending until its handle closes, so replacement tests rename the original before recreating its path. These helpers require trusted workspace writers and are not an adversarial filesystem sandbox. Do not concurrently rename or replace their roots.

The [packed storage journey](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md) uses the internal `EvidenceWorkspace.ReleaseOwnership()` operation when child cleanup is unconfirmed. This closes native identity handles and leaves the workspace and its ownership marker in place. The lease is closed after the call, so subsequent path and budget operations fail and disposal leaves the directory in place. Use this terminal operation only when the workspace must be preserved.

`EvidenceCommandProducer` adapts a successful command to an explicitly registered assertion evaluator. Nonzero exit, truncated output, undeclared/empty assertions, timeout and budget failure cannot produce successful assertions. Domain checks remain the evaluator's responsibility: exit zero alone does not prove test execution or coverage. Diagnostics stay bounded and secret-safe, but captured output may contain secrets; review/redact it before writing declared artifacts. See the [native validation recipe](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md) for independent package, file and report assertions.

### Windows inventory retries

Budget inventory can overlap a child deleting workspace descendants. On Windows, the internal `EvidenceWorkspace.MeasureWithRetry` repeats a complete measurement up to four times after the initial attempt, with 10, 40, 100, and 250 ms of backoff, only for exact access-denied (`0x80070005`), sharing-violation (`0x80070020`) and delete-pending (`0x8007012F`) HRESULTs from filesystem access. Each attempt validates the owned root first and validates it again after a successful measurement. Partial results are discarded; a persistent failure still fails the check. Ownership validation, inventory bounds, byte limits and free-space checks are never retried or waived. Friend assemblies exercise this boundary with explicit measurement and validation delegates; production supplies the actual bounded inventory and operating system. Generic command budget failures retain the stable `budget_check_failed` code and report only a fixed callback phase (`before_start`, `during_execution` or `after_execution`) and numeric HRESULT. Original exception text, custom type names and inner exceptions are not retained. The [packed storage journey](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md) includes that safe message in its failure diagnostic.

## Verified coverage fan-in

`EvidenceCoverageFanIn.VerifyAsync(request, cancellationToken)` retains the historical schema-v1 capture, report and gate contract. New integrations use the [schema-v2 Coverage API and installed commands](../../guides/coverage-fan-in.md#native-schema-v2-workflow); the two schemas cannot mix. `EvidenceCoverageFanInRequest` requires trusted expected commit, tree, SDK, configuration, workflow run/attempt, solution test-project inventory, primary capture, three native capture directories, composed reports, both gate reports and expected diff base. Inputs must come from a trusted CI channel; supplying a matching self-authored request is not authentication.

`EvidenceCoverageFanIn.CaptureAsync(EvidenceCoverageCaptureRequest, cancellationToken)` validates a successful producer report and copies its bytes into a fresh capture directory with a checksummed `manifest.json`. Native requests require the raw collector report and exact native test selection; solution requests require the timing file and complete `.slnx` test-project inventory. `ComposeAsync(EvidenceCoverageFanInRequest, cancellationToken)` requires one solution capture and exactly one Linux, Windows and Darwin capture from the same workflow run, then writes `coverage.cobertura.xml`, `primary-paths.cobertura.xml` and the existing `verification.json` receipt. It does not consume gate outputs: run the coverage gates on the generated reports, then call `VerifyAsync` with both gate JSON files. Commit, tree, SDK and workflow values are caller-supplied trusted inputs, not signatures. Capture and composition destinations must be fresh, and producer files must remain outside the capture destination.

The verifier validates bounded manifest/XML inventories and checksums, rejects duplicate JSON object properties, verifies original collector normalization and full solution execution, and recomputes class/method coverage observations. Primary aggregate and composed patch gates keep their existing 95/85 thresholds, 0.5 tolerance and Codecov patch mode; measurable patch denominators must remain nonempty and cannot decrease. Gate results retain their independent primary measurement. `EvidenceCoverageFanInResult` exposes verified counters and manifest hashes; invalid evidence raises `InvalidDataException` and cannot close an obligation. The native [acceptance tool](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#verified-native-coverage-fan-in) registers this check as an explicit producer.

Read next: [Evidence contracts](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Contracts/README.md), [planner](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Planner/README.md), and the [E2E recipe](https://github.com/forge-trust/AppSurface/blob/main/guides/evidencehost-cookbook.md#resource-backed-browser-e2e).

If a readiness wait fails and disposing its owned probe client also fails nonfatally, the original readiness exception stays primary. Only the fixed `Data["AppSurface.Readiness.CleanupFailure"] = ReadinessFailureCategory.CleanupFailure` marker is added on a best-effort basis; no raw secondary exception is retained. A nonfatal client cleanup failure after an otherwise successful condition produces a safe `Cleanup` / `CleanupFailure` diagnostic. Fatal client cleanup or diagnostic-storage failures (`OutOfMemoryException`, `StackOverflowException`, `AccessViolationException`, or `AppDomainUnloadedException`) propagate unchanged after per-wait bookkeeping is restored, following the host's existing fatal-exception policy. Explicit adapter disposal still joins and reports the existing lease's original cleanup failure. See the [diagnostic contract](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Readiness/README.md#readinessexception).

During explicit HTTP adapter disposal, admitted waits and clients drain before application-registration release. If cancellation callbacks or registration cleanup contain a process-fatal failure, including inside a nested `AggregateException`, every disposal caller observes the same original fatal exception. Multiple nonfatal cleanup failures retain their aggregate result. This is adapter-local failure handling; it does not change the host-wide cleanup contract.

The same nested-aggregate classification applies when a per-wait client is disposed or secondary diagnostic storage throws: an original fatal leaf takes precedence over ordinary readiness failures and safe cleanup summaries. The shared [neutral readiness diagnostic contract](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Readiness/README.md#readinessexception) retains the adapter's existing fatal-type policy.

The internal `EvidenceBoundedReadStream` shares cumulative read-size and cancellation enforcement between fan-in JSON and XML readers. It owns and disposes its input, supports synchronous and asynchronous reads, and rejects seeking or writing. File-size preflight alone is insufficient because a file may grow after inspection; each read rechecks the same limit. This helper is an internal verification seam, not an additional public API.

Workspace admission tests use the internal `EvidenceWorkspace.CreateWithAdmissionHooksForTests` factory to inject a failure after fresh-root allocation or after retaining its identity, before marker creation. It executes the same creation and rollback path as `Create`; its callbacks never replace filesystem observations or cleanup decisions. Use this seam only in friend-assembly tests that verify the original exception, owned-empty-root cleanup, and preservation of unknown entries or partial markers. Application code uses `Create` and supplies no hooks.

Fan-in JSON rejects duplicate property names at every object depth, including objects nested in arrays. Ambiguous policy, identity, receipt or gate fields cannot be accepted by choosing one occurrence. This applies to all untrusted JSON evidence parsed by the verifier.

## Coverage fan-in producer

`EvidenceCoverageFanInProducer` adapts a [neutral Coverage acceptance request](../../Coverage/ForgeTrust.AppSurface.Coverage/README.md) to one explicit producer declaration, assertion ID and required result artifact slot. It calls the supported acceptance API, requires the exact current independently accepted generation with completed cleanup, and successfully writes the terminal result through the declared Evidence artifact writer before returning an assertion. It never accepts a caller-supplied success boolean or an older operation result. `requirePatch` defaults to true; an explicit aggregate-only baseline cannot satisfy that obligation. `requireObservedPrimary` additionally requires a locally collected primary. The delivered `primaryImported` flag is separate from the original `observation`: an imported primary may retain `CollectedExecution` but cannot satisfy this requirement. Imported supplements remain eligible under the current-run policy.

The v3 producer result now adds `contractVersion: 3`, `reportProfileId`, and `patchApplicability`, preserving the complete primary/composed line/branch outcomes in the Evidence artifact. For a v3 patch request, the adapter requires `PatchAccepted` plus four complete, valid `measured` or `notApplicable` metrics with matching `changedLines`; valid N/A is accepted. `requirePatch` controls whether an aggregate-only result may close the obligation when no patch was requested. It is not a measured-only switch. V2 retains its historical result projection and `PatchAccepted` check. Pin the expected contract version and preserve all four metrics when consuming v3. This producer change does not change the repository's selected v2 policy; fresh same-run/attempt shadow proof remains pending. See the [v3 `PatchAccepted` pitfall and consumer decision rules](../../guides/coverage-fan-in.md#api-outcomes-and-decision-rules).

For patch acceptance, the [resolved plan](../ForgeTrust.AppSurface.Evidence.Planner/README.md#canonical-v3-resolvepatch-recipe) must contain `PatchSha256`. Generate the UTF-8 patch with the linked version-specific recipe from the same repository root and source revision. Pass the exact bytes, including the final newline, to `EvidencePlanner.ResolvePatch`. A patch with the same changed paths but different bytes cannot close the obligation. An explicit aggregate-only request does not need a patch digest.

The request's gate must exactly match the selected plan and producer declaration's explicit `CoverageGate`: aggregate/patch thresholds, tolerance and patch-line mode. Aggregate-only declarations omit patch thresholds. Missing or different requirements are rejected before acceptance or result delivery, so a weaker request cannot close a stricter obligation.

Historical replay, invalid declarations, missing result delivery, cancellation, failed gates, incomplete cleanup and stale generations leave the obligation unsatisfied. Postcommit delivery failure preserves the accepted artifact and returns failure with a reconciliation action; it does not silently rerun or pretend the generation never committed. The [fan-in guide](../../guides/coverage-fan-in.md) defines schemas, limits and portable receiving custody. The original `EvidenceCoverageFanIn.VerifyAsync(EvidenceCoverageFanInRequest, token)` continues to verify historical schema-v1 artifacts under its original strict policy. The repository's current policy-selected native acceptance remains v2; v3 actual-source, native, selected-producer and budget exit proof is pending.
