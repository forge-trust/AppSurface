# EvidenceHost: risk-mediated CI without coverage theater

Already building a test project in a protected job? The [Release test pilot](../guides/evidencehost-cookbook.md#protected-release-test-pilot)
can use those binaries when AppSurface controls that build. Each run discovers and executes tests again.
Keep your ordinary test gate until you have verified the worker and measured the full cost.

For local producer reuse, complete public API reference, prepared-host recipe, recovery decisions, and pitfalls, continue to the [Evidence producer reuse guide](../guides/evidence-reuse.md). Reuse is opt-in and never upgrades local restored results into gate-eligible claims.

EvidenceHost is AppSurface's contract-first approach to CI evidence. Its purpose is simple: make a meaningful change visibly prove the risk it introduces, while allowing an explicitly low-risk change to pass without someone inventing tests for incidental lines.

It is not a replacement for a test framework, coverage collector, GitHub Actions, Aspire AppHost, Docker, or a hosted coverage dashboard. It starts no infrastructure by default and has no outbound telemetry.

For AppSurface repository validation, keep the two workflows distinct. The direct `package-recipe` command in the [validation reference](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#run-the-direct-package-journeys) runs fixed package journeys outside EvidenceHost and writes `native-validation-receipt.json`; its receipt carries no claim or gate authority. The policy-backed `local`, `plan`, and `run` workflows select changed-path evidence; execution writes the EvidenceHost manifest consumed by the repository gate. CI's `collect` command snapshots event changes for that policy workflow. A direct receipt is useful package validation, but it does not substitute for a policy-selected manifest.

## The first five minutes

Install the [AppSurface CLI](../Cli/ForgeTrust.AppSurface.Cli/README.md), then create the deliberately small policy starter:

```bash
appsurface evidence init --sample
appsurface evidence doctor --path docs/README.md
appsurface evidence explain --path src/Orders/SubmitOrder.cs
```

[`doctor`](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#doctor-preflight) reports structural
prerequisites. Each profile shows `unverified trusted-envelope`. A registered verifier in the consumer's
protected workflow validates the release envelope.

The generated policy maps `docs/**` to an explicit `no-evidence` profile and sends every unmatched path to a non-empty conservative coverage profile. `explain` tells a developer, before tests start, which profile won, which rule selected it, which producers must run, and which obligations they must close.

```text
Evidence plan: targeted-coverage (targeted)
Why: conservative:targeted-coverage
Changed paths: src/Orders/SubmitOrder.cs
Obligations: changed-behavior-covered
Required producers: coverage
Required resources: none
```

That is the desired “quiet when right, obvious when wrong” interaction: a docs-only PR does not chase coverage; a behavior-bearing change states its required evidence up front.

## From a change to a claim

For the sample `SubmitOrder.cs` change, the [planner](../Evidence/ForgeTrust.AppSurface.Evidence.Planner/README.md)
selects the coverage producer and the `changed-behavior-covered` obligation. Stop at `explain` to inspect
that choice. Run the plan to collect results. A [verifier](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#verifying-evidence)
can then check the manifest and its files without rerunning coverage.

:::likec4 appsurface verification
The verifier compares the expected plan with the recorded results. For a protected gate, supply the independently expected plan and use --for-gate to require an eligible claim.
:::

## What a claim means

EvidenceHost has five honest outcomes:

| Claim | May gate? | Meaning |
| --- | --- | --- |
| `TargetedComplete` | Pull request | Every selected producer passed and closed every selected obligation. |
| `ReleaseComplete` | Release only | The release profile completed and an explicit CI envelope verifier accepted the run. v1 is still not independently attested. |
| `NoEvidenceRequired` | Pull request | A checked-in, explicit empty profile matched the changed paths. It never means “tests were skipped.” |
| `ObservationOnly` | No | A useful diagnostic run that cannot satisfy a gate. |
| `LocalReusedComplete` | No | A successful local run restored at least one producer result. Its eligibility is `Informational`; it cannot satisfy a protected gate. See the [producer reuse guide](../guides/evidence-reuse.md). |

Anything else has `ClaimKind.None`: a filtered test suite standing in for a coverage assertion, missing browser runtime, unavailable Docker dependency, timed-out producer, or unsatisfied assertion is incomplete evidence—not a partial pass. This is intentional. A repository-wide gate on an incomplete test profile is a configuration error, and EvidenceHost makes that condition visible instead of encouraging a misleading green badge.

A filtered suite can close two kinds of assertion. The first is the [scoped patch coverage](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#scoped-patch-coverage) assertion, whose projects, sources and assemblies are written in the policy; it answers only for changed lines under those sources. The second is the selection-completeness assertion of the preview [`test` producer](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#test-producer-preview), whose projects and filters are written in the policy. That claim means "every selected test ran and passed". It does not mean the tests exercise the change, so a route that replaces broader evidence with it should first replay a known regression that the selected tests catch.

## Choose the smallest path

| Situation | Use | Why |
| --- | --- | --- |
| A protected schedule or manual run must execute an overall profile with no path diff. | [Named profile workflow recipe](../guides/evidencehost-cookbook.md#named-full-runs-on-protected-main) | The checked-in workflow selects one exact policy profile, produces a named plan, and gates the exact run artifact against an independently generated expected plan. |
| Existing coverage command needs clearer scope and artifacts. | [`appsurface evidence`](../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-evidence) | Policy planning, diagnostics, canonical plan/manifest, and GitHub summary. |
| An Aspire resource needs its native healthy condition only. | [Aspire resource notifications](https://learn.microsoft.com/dotnet/aspire/testing/accessing-resources) | Use Aspire's health wait when resource health is the complete precondition. |
| A test needs one profile-based AppHost started and an HTTP status condition checked. | [Typed AppSurface Aspire fixture](../Aspire/ForgeTrust.AppSurface.Aspire.Testing/README.md#http-readiness-fixture) and the neutral [HTTP readiness package](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Readiness/README.md) | One startup budget covers typed profile creation, build, start, native health, endpoint allocation, and the HTTP check. Ordinary tests do not need an EvidenceHost plan or producer and make no EvidenceHost claim; see the [claim-free AppHost example](../examples/aspire-apphost/README.md#deterministic-profile-test). |
| Consumer has PostgreSQL, a browser, or a real E2E journey to prove. | [`ForgeTrust.AppSurface.Evidence.Aspire`](../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/README.md) | A separate explicit EvidenceHost waits for consumer-owned readiness, runs typed producers, and cleans them up. Its optional HTTP adapter composes native health with one declared HTTP condition. |
| You are writing a producer, external gate, or policy editor. | [`ForgeTrust.AppSurface.Evidence.Contracts`](../Evidence/ForgeTrust.AppSurface.Evidence.Contracts/README.md) and [`Planner`](../Evidence/ForgeTrust.AppSurface.Evidence.Planner/README.md) | Stable contracts and deterministic diff-to-plan resolution. |
| A pull request touches one package, and running every test project for it costs more than the evidence is worth. | [Scoped patch coverage](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#scoped-patch-coverage) | Runs only the declared test projects and closes one assertion when the changed lines under the declared sources meet the patch thresholds. It never evaluates overall coverage, so keep a repository-wide gate on another route. |
| A changed path has no production code to cover: a workflow, a script, release tooling. | Preview [`test` producer](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#test-producer-preview) | Runs the test projects the policy declares and closes one assertion only when every selected test ran and passed. It makes no coverage claim, and its filter is declared in the policy and bound into the plan. |
| You only need numeric Cobertura thresholds. | [`appsurface coverage gate`](../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-coverage-gate) | Keep the current private, local coverage gate; EvidenceHost does not hide its configured threshold. |

Use `--profile <id>` when the trusted workflow already chooses a declared profile and no changed-path routing is intended. The workflow must supply its policy and exact case-sensitive profile ID from the protected checkout. Choose overall-only coverage for named runs. For [patch coverage](../Evidence/ForgeTrust.AppSurface.Evidence.Planner/README.md#named-profile-selection), use changed-path selection with a captured patch. Upgrade the CLI, contracts, planner, prepared host and verifier together. Named plans use contract 1.2 by default. [Scoped project isolation](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#isolating-scoped-projects) requires 1.3. Any [prebuilt test declaration](../Evidence/ForgeTrust.AppSurface.Evidence.Contracts/README.md#protected-test-build-contract) raises the contract to 1.4, even in an unselected profile.

## Aspire HTTP readiness

The [neutral readiness package reference](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Readiness/README.md) documents `HttpReadinessProbe.WaitAsync`, its defaults, safe diagnostics, and transport limits. Use its standalone probe when the application and `HttpClient` already exist. Use [Aspire's native HTTP health checks](https://aspire.dev/reference/api/csharp/aspire.hosting/resourcebuilderextensions/methods/) when they fully express the required condition. Add the [typed startup fixture](../Aspire/ForgeTrust.AppSurface.Aspire.Testing/README.md#http-readiness-fixture) when the test also needs the profile-based AppHost lifecycle under the same deadline.

Readiness checks only the declared HTTP status condition after Aspire reports the selected resource healthy. The default predicate is exactly HTTP 200; it does not read a body or prove browser behavior, authentication, business state, or evidence obligations. Keep those assertions in the owning test or producer. The deadline is cooperative: synchronous factories and callbacks, transports that ignore cancellation, and awaited cleanup can outlast it.

Each adapter created by an [Evidence.Aspire application lease](../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/README.md#http-readiness-adapter) retains its own application registration. Disposing an HTTP readiness adapter closes admission and drains that adapter's HTTP waits before releasing its registration. A health-only adapter retains a registration but does not cancel or drain its native health wait; finish or cancel and await that wait before disposing the adapter. Only the final adapter release stops the application. Dispose every adapter, and finish all readiness work before directly disposing the application lease.

## Keep test and application hosts separate

An EvidenceHost is not a specialized production `AppHost`. Keep it in consumer test/CI composition and register every resource and producer explicitly:

```csharp
await using var host = EvidenceHostBootstrap.Create(plan, registration =>
{
    registration.AddResource(postgresReadiness);
    registration.AddProducer(orderSubmissionBrowserE2e);
});

var manifest = await host.RunAsync();
```

There is no assembly scanning, ambient resource discovery, hidden Docker provisioner, or automatic E2E selection. The policy is the control plane; the consumer's code owns what “ready” and “asserted” mean.

## What v1 deliberately does not decide

The first release does not classify arbitrary C# constructors, property accessors, generated code, or “trivial” lines as low value. A heuristic with false negatives would let a behavior-bearing change escape. Existing coverage exclusions remain the appropriate mechanism for known generated or excluded source. A future classifier must be versioned, observable, and conservative before it can alter a gate.

Similarly, v1 validates a registered release envelope but labels it `ValidatedNotAttested`. It does not claim artifact attestation, cross-job aggregation, Docker sandboxing, trend analytics, or an AppSurface-hosted dashboard.

## Read next

For ordinary validation of a supplied package, use the [direct package recipe](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#run-the-direct-package-journeys); it writes a native validation receipt and makes no EvidenceHost claim. For AppSurface's changed-path solution coverage, package checks, and native acceptance, use the [policy-backed local workflow](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#local-development), which plans and runs the checked-in policy and retains a verifiable manifest for completed execution.

AppSurface's own [native CI policy](https://github.com/forge-trust/AppSurface/blob/main/.github/evidence.policy.json) now selects those journeys from the
real PR diff. The [local development command](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#local-development)
uses the same policy for committed, staged, unstaged and untracked changes, packing only when required.
The [shared CI recipe](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#shared-policy-and-ci)
documents profile combination, conservative fallback, retained artifacts and manifest gates. The same
policy now selects full solution coverage and package checks as well as native acceptance. Local `all`
runs every selected producer; CI executes verified native, coverage and package projections without
repeating unrelated producers on each platform.

For the in-progress coverage artifact retention behavior, see the [coverage storage guide](../guides/coverage-storage.md). Evidence coverage producers default to managed retention, accept an additive `coverageArtifactRetention` value of `managed` or `full`, and keep the legacy declaration constructor shape. Retention changes raw duplicate preservation only; it does not change collection or gates. The CLI's `--no-clean` preservation boundary wins in either retention mode. The guide describes the source change under development; it does not assert installed-package proof or measured savings.

- [EvidenceHost cookbook](../guides/evidencehost-cookbook.md)
- [CLI evidence command reference](../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-evidence)
- [Evidence contract reference](../Evidence/ForgeTrust.AppSurface.Evidence.Contracts/README.md)
- [Aspire lifecycle reference](../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/README.md)
- [HTTP readiness reference and troubleshooting](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Readiness/README.md#troubleshooting)
