# Shared resource scheduling for TestHost

## Decision

Use **one dispatcher per [coverage run][cli]** to limit overlapping workloads that share a database or browser pool. A test declares what it uses. The dispatcher admits its whole host when every required slot is free. This lets two database hosts run alongside unrelated work even when the next ten projects in the queue need the same database.

[Issue #993](https://github.com/forge-trust/AppSurface/issues/993) builds on [TestHost PR #1001](https://github.com/forge-trust/AppSurface/pull/1001), originally reviewed at [b42c3cf2][base] and integrated with [c2e0badf](https://github.com/forge-trust/AppSurface/commit/c2e0badf60523179744ef07bb4205a2ceb52b5bb). The budget belongs to one invocation, including calls through [EvidenceHost][evidence]. Separate commands have separate budgets.

## D1. Runtime ownership

The [shared coverage engine][shared] owns two components. [CoverageResourceResolver](../../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/CoverageResourceResolver.cs) reads declarations and binds them to compiled files. [CoverageResourceDispatcher](../../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/CoverageResourceDispatcher.cs) owns admission, cancellation and accounting. The [workflow](../../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/CoverageRunResources.cs) passes the selected hosts and targets to the resolver and publishes the resulting job sets to the dispatcher. This keeps discovery out of the scheduler and preserves the existing watchdog and project aggregation.

The resolver limits recursive metadata name resolution to 128 levels. A cyclic or excessively deep
declaring type or resolution scope fails discovery with an invalid metadata diagnostic. With capacities
enabled, the runner withholds the affected command. If an admitted runner cancels independently,
the supervisor closes admission, cancels running siblings and preserves the initiating cancellation.
An already revoked grant cannot replace the original failure.

## What a slot limits

| Author or operator choice | Effect |
| --- | --- |
| [TestGroup][groups] | Selects tests. Groups may overlap. |
| [TestHost][hosts] | Assigns a test to one named host or the implicit `default`. |
| `[Trait("TestResource", "postgres")]` | Adds a requirement to the assigned host. Creates no hosts. |
| `--resource-capacity postgres=2` | Allows two admitted workloads claiming that ID across the run. An unsplit project counts as one workload. |

Reserve from admission through cleanup of the scheduled test command. [xUnit collections][xunit] can still overlap inside it. Two admitted hosts could run four database tests at once. [One existing test][race] deliberately needs a blocker, two readers and a writer. Connection counts, fixture lifetimes and test concurrency remain under their existing owners.

A five-second database test in a 100-second mixed host can reserve a slot for all 100 seconds. Move compatible database tests to a named host to narrow that window. Respect the [collection isolation rules][hosts] even at capacity one.

## Resolve requirements before launch

- The CLI parses repeatable `--resource-capacity id=limit` into a read-only `CoverageRunRequest.ResourceCapacities` map, empty by default. EvidenceHost wrappers pass the same arguments to the coverage command. Each invocation validates its own map and prints the same plan. Direct internal callers use that request. No new Evidence policy field or producer coordination.
- Use 1–64 ASCII letters, digits, dots, underscores or hyphens for IDs. Compare with ordinal case-insensitive equality. Reject duplicate limits, invalid declarations, unknown item targets and malformed options. Limits are positive decimal integers through 2147483647.
- Read evaluated MSBuild `TestHostResource` items by `Include` ID. Apply to every host unless `Host` names a declared host or `default`. Add static xUnit v2 method, class, base class and collection-definition traits. Use the closest inherited collection membership and include traits on its definition’s base classes. Resolve inherited facts and theory data separately from the nearest override’s method traits. For ambiguous virtual overloads reserve the project union. Count each ID once per host.
- Inspect compiled metadata without invoking attributes or fixtures. Key static requirements by target assembly, concrete type identity (module and type token), declaring module identity (assembly, module name and module version ID) and method token. Equal method tokens in different modules remain distinct. All theory rows inherit the method requirements. Apply the existing host filters to effective host traits. Unlisted names fall to `default`. Never join on display names. When assignment is ambiguous, give every possible host the union. Preserve the listing multiplicity check.
- Only static declarations count. Identify xUnit v2 by its attribute assembly identity. Other frameworks use MSBuild items. Detect nonstandard fact, data and trait discoverers by their attribute types and metadata. For custom discovery with uncertain routing, use the project union. Authors must declare runtime-only needs project-wide because computed traits are outside this contract. For an explicitly signaled custom trait discoverer with no project-wide declaration, reject enforcement if the resource set cannot be established. Surface unsupported discovery in the plan. An unreadable required assembly or base type is an error when enforcing limits.

### Build identity and compatibility

Decide [host selection][cli] first. `postgres=1` preserves an eligible split. When a filter, `--no-test-hosts`, execution limits, driver, inline build or multiple targets force one host, keep the caller selection and reserve the project union across applicable targets.

With any configured limits, validate all effective declarations before admitting the affected project. For an explicit project list, separate any inline build from execution. Use the same project, configuration, target framework, runtime, output overrides and MSBuild properties for evaluation, build and test. Preserve restore policy. Resolve each target’s `TargetPath` after build. Bind the target and every dependency read for metadata, including inherited declarations, to its resolved path, module identity and content digest. Before each listing and execution, re-resolve in the actual launch output and compare all three, rebasing paths only for verified isolated copies before instrumentation. Reject missing, redirected or changed dependencies before launch even if the target itself is unchanged. Forward only build-affecting arguments to the build. Preserve test-only arguments for execution. Reject conflicting inputs, unresolvable redirects or changed binaries. Reject a shared test output directory across projects. Keep build inputs and output files stable for the duration of the run. Honor explicit `--no-build`. A dry run never builds or starts tests and labels unavailable metadata unresolved.

With no limits, preserve the scheduler, build commands and verdict. Scan available metadata before execution. For cold inline builds, complete warning discovery against the built output afterwards. Warn about incomplete metadata or invalid declarations found only after execution and keep the original outcome. Invalid declarations found before launch still fail validation.

## Dispatch and settlement

On the original branch the [outer loop][outer] counts active projects. The [inner gate][inner] takes a host permit before a process slot. With enforcement, remove the active-project window. A project becomes active at first dispatch and finishes after merge. This status consumes no permit.

1. Preserve exclusive projects in order, each alone through report completion. Consider all parallel projects together. Each listing or execution consumes one per-project host slot and one global process slot through cleanup. Exclusive and only-project runs bypass only the global budget. Merge holds neither.
2. Static metadata inspection uses no slots. [Theory discovery][discovery] can execute data providers. For a split project, first resolve each test’s effective requirements, including its project, applicable host items, collection and inherited traits. Combine only the requirements of tests using identifiable standard xUnit `MemberData` or `ClassData`. Reserve that set for every listing and execution, even with a filter. Each execution also reserves its own host’s requirements, counting an ID once. Declare provider I/O on its owning test or applicable scope, or project-wide if uncertain. Ordinary static listings need no resources. Custom or unknown discovery still requires the full project union, as does single-host fallback. Preserve validation failures for unresolved required metadata. Publish a project’s ready hosts together once its partition passes. Other projects can proceed independently. See [D2](#d2-discovery-reservations).
3. On readiness or release, scan by planned project rank, then `default` and declaration order. Respect priorities and input-order or longest-first ranking among eligible jobs. Grant both applicable slots and every configured resource together to the first job that fits. Repeat until none fits. A waiter keeps its rank and holds nothing.
4. Serialize grants, launch authorization and terminal closure under one dispatcher lock. The dispatcher owns each grant until the guarded process start hands it to the runner. If closure wins, revoke unstarted grants exactly once. If launch wins, register with the [watchdog][watchdog] before starting the process under the lock. On synchronous launch error, settle the registration and close admission for fatal errors before another grant. Run asynchronous work outside it. This ordering assumes the operating system returns from process creation. A watchdog cannot preempt a stalled synchronous start. Release once after confirmed settlement, including failed starts, discovery and test failures.
5. A failing test contributes its results. Preserve isolated copies, host order for logs and first failure, original result order and one report, manifest and timing row per successful project. For required metadata or partition failure, log the project and cause, complete that project with exit 1, missing coverage and no current report. Continue independent projects. Fail the run and withhold passing gate and evidence claims.
6. Cancellation, fatal errors and watchdog timeouts close admission before draining. Mark unstarted projects skipped after termination. If cleanup cannot confirm exit, terminate with the original failure and never reassign uncertain capacity.

## D2. Discovery reservations

Consider a project with a default host and three named hosts. One fact uses a database. A separate theory reads colors from a standard data provider and uses a browser. Even when they share a host, the provider contributes only its own effective requirements to discovery.

| Claim | Listings claiming it | Executions claiming it |
| --- | --- | --- |
| Database on the fact | 0 of 5 | 1 of 4 |
| Browser on the provider | 5 of 5 | 4 of 4 |
| Either declared project-wide | 5 of 5 | 4 of 4 |

Placing the database item on the shared host would make it a requirement of the theory too. Use the narrowest scope that correctly describes the provider's I/O.

## What operators see

TestHost uses `ASCOV143` through `ASCOV147` for host diagnostics. Resource diagnostics use `ASCOV149` for missing limits and `ASCOV148` for invalid configuration or unverifiable metadata during enforcement.

Show effective requirements, limits and fallback reasons. Warn once per uncapped ID with `ASCOV149`, affected workload count and the option to set, even with zero options. Leave that ID unrestricted. Removing limits restores ordinary scheduling.

Extend `timings.json` with limits and peak reservations by ID. Record required and uncapped IDs per workload. Separate discovery from execution. Update the [CLI contract][timings] and readers to interpret `executionIndex` as planned rank, previously described as launch order. Add actual launch ordinal and monotonic start and finish offsets in milliseconds from run start, null for absent events. Use the first test launch for project order. Keep existing project `seconds`, including host waits, and allow old files without the new fields.

From readiness until grant or cancellation, recompute saturated required IDs on every capacity change. Count each interval with any such ID once, including simultaneous process or host limits. Record the union of blocking IDs. Pure slot waits contribute zero. A cancelled waiter retains elapsed wait. Never-ready work has null wait. Exclude test names and credentials. Reservations measure scheduling pressure. Database utilization needs independent measurement.

## Admission traces

Use four workers and six independent projects to test the queue.

| Ready in rank order | Expected while A and B remain held |
| --- | --- |
| A, B require PostgreSQL | Both running, PostgreSQL at 2 of 2 |
| C requires PostgreSQL | Waiting |
| D requires PostgreSQL and browser | Waiting, browser at 0 of 1 |
| E, F have no requirements | Both running |

Set `--parallelism 4 --resource-capacity postgres=2 --resource-capacity browser=1` and use distinct non-exclusive projects. Release A and verify C starts before D. Release B and verify D takes both resources. Finish all work and verify zero reservations. Repeat with C, D and E as siblings in one split project with static facts, its partition already checked and `--test-host-parallelism 2`. E must run while C and D wait. After C starts, release B while E and C remain active. D must now wait solely for a per-project host slot, holding neither resource. Finish E and verify D starts. Use barriers and a controlled clock.

## Verification matrix

Use the case IDs below to find the corresponding checks in the linked test files.

| Area | Where to start |
| --- | --- |
| [Declarations][s1] | [Discovery tests](../../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageResourceDiscoveryTests.cs) cover U01–U09 and U11–U12. Start with `Resolve_UsesOnlyStandardProviderRequirementsForDiscoveryAndAddsThemToEveryHost` for provider scope and `Resolve_UsesAssemblyAndModuleIdentityWhenNamesAndMethodTokensMatch` for U03. |
| [Dispatch][s2] | [Dispatcher tests](../../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageResourceDispatcherTests.cs) use U13–U24 in their names. [Workflow tests](../../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageRunTestHostWorkflowTests.Resources.cs) cover U10 in `ResourceQueue_SingleHostUsesUnionAndKeepsCallerSelection` and exercise scheduling across projects. |
| [Diagnostics][s3] | [Workflow tests](../../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageRunTestHostWorkflowTests.Resources.cs) check warnings and timings. Start with `ResourceQueue_CancellationPreservesPendingTimingsAndNeverStartsTheBlockedHost` for a cancelled host and [drain tests](../../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageRunCancellationDrainTests.cs) for process cleanup. |
| [Command parity][s4] | [Command tests](../../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageResourceCommandTests.cs) exercise E01–E03 and I16 against compiled fixtures. |

The matrix describes what each case asserts, which regression would fail it and what the fixture cannot establish. Record outcomes against the tested revision in the pull request and [repository evidence][proof].

| Case | Protects | Fails when | No claim about |
| --- | --- | --- | --- |
| U01 | Put a database fact and a plain MemberData theory in the same host, then different hosts. Repeat with ClassData and inline rows. Only the fact's host claims the database. | a host aggregate contaminates listings or a row loses its method requirement | Runtime provider behavior or admission |
| U02 | Give one class a resource and a sibling class in another host none. Only the assigned host reserves it. | class scope crosses hosts or is missed | Runtime provider behavior or admission |
| U03 | Inherit declarations from two modules with equal method tokens and duplicate display names. Each concrete test keeps its true declarations. | a token or display name collision loses or swaps claims | Runtime provider behavior or admission |
| U04 | Give two collection members a browser trait through their definition. A standard provider spreads browser to all commands. Custom data spreads the project union. | collection propagation fails or custom discovery under-reserves | Runtime provider behavior or admission |
| U05 | Inherit collection membership and add a method trait. The host needs both and its unrelated sibling stays free. | base membership disappears or replaces the local trait | Runtime provider behavior or admission |
| U06 | Set a project item and a provider. Every command claims it once. Keep target-specific items in a multi-target fallback. | a target disappears or a project item is ignored | Runtime provider behavior or admission |
| U07 | Set a named item. Other hosts stay free until a provider in the named host makes the item necessary during discovery. | a named claim spreads before or vanishes during discovery | Runtime provider behavior or admission |
| U08 | Assign an item to default. Unassigned and unlisted tests land there. A static all-tests listing has no resource claim. | default is confused with an unfiltered listing | Runtime provider behavior or admission |
| U09 | Combine Postgres and postgres across collection, host, provider and project. Reserve one slot. | case variants or repeated declarations double-charge | Runtime provider behavior or admission |
| U10 | Collapse hosts with selection, driver, target or host-limit constraints. Reserve every applicable declared ID once. | a claim disappears when split planning returns no plan | Runtime provider behavior or admission |
| U11 | Reject empty, whitespace, non-ASCII and 65-character declaration IDs with location. Accept 1 and 64 legal characters. | an invalid ID passes or a boundary is off by one | Runtime provider behavior or admission |
| U12 | Reject a misspelled item host before launch, including when the current command would collapse hosts. | a spelling mistake silently removes enforcement | Runtime provider behavior or admission |
| U13 | Hold the first of two database jobs at capacity one. Only it can start. | two concurrent holders appear | Process termination or external utilization |
| U14 | Make three jobs ready at capacity two. Admit two, then refill once on release. | a third starts early or the second waits | Process termination or external utilization |
| U15 | Offer two jobs with only uncapped requirements. Let both eligible jobs run. | uncapped IDs consume a hidden slot | Process termination or external utilization |
| U16 | Omit all limits and compare launch order and process bounds to the existing scheduler. | the dispatcher changes ordinary scheduling | Process termination or external utilization |
| U17 | Repeat the same ID in two cases on a mixed host with capacity one. It runs with one grant. | the host waits for itself or double-counts | Process termination or external utilization |
| U18 | Keep database full and browser free. A job needing both waits and a browser-only job starts. | a partial grant holds the browser | Process termination or external utilization |
| U19 | Block a job on two IDs. Release only one, then both. It can start only after both fit. | a waiter holds an ID or either process permit | Process termination or external utilization |
| U20 | Offer eligible projects in input order with an earlier blocked project. Preserve relative order among eligible ones. | bypass changes input rank | Process termination or external utilization |
| U21 | Supply different prior durations and a missing duration. Use existing longest-first ranking among eligible jobs. | unknown timings or blocking reshuffle measured rank | Process termination or external utilization |
| U22 | Block a priority job and release its resource. It precedes lower eligible ranks at the next opportunity. | priority is ignored or the whole queue stalls | Process termination or external utilization |
| U23 | Tie durations. Preserve stable project rank and default then declared sibling order for ready jobs. | completion order changes ties | Process termination or external utilization |
| U24 | Release capacity with several eligible jobs. Refill to a fixed point and finish a finite backlog without leaks. | an eligible job needs another external wakeup | Process termination or external utilization |
| U25 | Bind two repeated limits including a 64-character ID, an unused ID and 2147483647. Keep forwarded test arguments unchanged. | a valid pair is dropped or the command swallows a test token | A working process limit |
| U26 | Omit the option. Both direct and wrapped commands have an empty budget map. | an implicit resource budget is created | A working process limit |
| U27 | Reject missing, empty and multiply separated pairs before execution. | malformed capacity launches tests | A working process limit |
| U28 | Reject blank, unsafe and 65-character IDs. Accept all documented punctuation at legal lengths. | the option and declaration grammars diverge | A working process limit |
| U29 | Repeat an ID with the same or different case. Reject it even if both numbers match. | last value silently wins | A working process limit |
| U30 | Pass a zero capacity. Report the invalid option and launch nothing. | a zero budget deadlocks a job | A working process limit |
| U31 | Pass negative, signed or nondecimal values. Reject before launch. | a malformed value becomes a valid grant | A working process limit |
| U32 | Pass 2147483648 and a much longer integer. Fail before execution with the same invalid option outcome. | overflow wraps, throws an unhandled error or admits a job | A working process limit |
| I01 | Run split and unsplit projects together. Check all-execution and listing claims for the D2 examples, stale target and dependency swaps, and invalid partitions. | an unrelated claim spreads, changed code starts, or a failed project passes | Database throughput or test isolation |
| I02 | Run the sibling trace. E starts ahead of C and D. D waits only for a host after B finishes, then starts after E. | a waiting sibling occupies a permit | Database throughput or test isolation |
| I03 | Run the six-project trace. A, B, E and F start. Release A then B. C then D start, with no residual grants. | the project window hides work or rank is lost | Database throughput or test isolation |
| I04 | Run an exclusive project before ordinary projects. Keep it alone through merge and enforce host and resource limits. | another project overlaps the barrier or a cap is bypassed | Database throughput or test isolation |
| I05 | Run only one split project with global parallelism one. Honor host and resource bounds independently. | the global budget serializes exempt hosts or resources go unchecked | Database throughput or test isolation |
| I06 | Exercise filters, disabled hosts, one host, driver, explicit inline, custom outputs, no-build and multiple targets. Keep selection and union. | a fallback drops an ID, silently rebuilds or changes selected tests | Database throughput or test isolation |
| I07 | Start two concurrent invocations with separate outputs and identical capacity one. Each gets its own first grant and returns to zero. | budget state leaks across commands | Cross-run coordination or service utilization |
| I08 | Remove all limits on cold and warm builds. Compare existing build and filter tokens, scheduling, result order and verdict. | ordinary scheduling, builds or results change | Cross-run coordination or service utilization |
| I09 | Inject pre-start failure in buffered and streamed listings and tests. Reject conflicting build inputs. Preserve cause and revoke once. | failure leaks a lease or admits new work after fatal closure | All operating-system failures |
| I10 | Fail two hosts in reverse completion order. Retain first failure by declaration, logs, normalization and one combined report where valid. | completion order wins or failed tests lose coverage | Database throughput or test isolation |
| I11 | Cancel before grant and between grant and launch for listing and execution. Preserve elapsed ready waits, skip pending work and forbid late starts. | an unstarted grant launches or settles twice | OS recovery from an unkillable child |
| I12 | Cancel during attached listing and execution, including late attachment. Drain before disposal and retain the original cancellation. | a replacement starts before confirmed exit | OS recovery from an unkillable child |
| I13 | Let the watchdog win at each launch boundary in both phases. Preserve the incident and terminal timing snapshot. | a timeout reopens admission or changes the primary cause | OS recovery from an unkillable child |
| I14 | Force a kill failure and an unconfirmed drain in each phase. Leave capacity unavailable and report the original failure. | unknown process state is treated as free | OS recovery from an unkillable child |
| I15 | Leave one ID uncapped across multiple hosts. Check ASCOV149 once, affected host count and remedy. Repeat cold, missing or late invalid metadata. | listings inflate the count, warnings repeat or late inspection changes the verdict | Cross-run coordination or service utilization |
| I16 | Run the CLI directly and through [EvidenceCommandProducer](../../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/EvidenceCommandProducer.cs) with `postgres=1` and four uncapped resources. Compare grants, warnings and results. Verify that `postgres=0` fails without satisfying the producer assertion. | the producer loses an argument, suppresses a limit or claims success on failure | Full EvidenceHost orchestration, cross-run coordination or service utilization |
| I17 | Try cold and warm dry runs. Show unresolved or known requirements, limits and fallback. Leave outputs untouched without build or test launch. | dry run launches work or asserts an unknown set is empty | Cross-run coordination or service utilization |
| I18 | Block on two resources at 0–5 and 3–8 ms, with a host wait through 10. Record both IDs and 8 ms. Check pure slot waits, cancellations and never-ready rows. | overlap counts twice or a slot-only interval adds time | Cross-run coordination or service utilization |
| I19 | Read old history, launch out of rank and skip a project. Round-trip rank, actual ordinal, offsets, seconds, nulls and peaks. Check validator and redaction. | history breaks or terminal rows invent starts or reveal private input | Cross-run coordination or service utilization |
| E01 | Run real split commands on one build with and without limits. Verify equivalent cases, outcomes, JUnit, line and branch sets, gate and per-project artifacts. | duplicates hide omissions, caps fail, or host merging alters coverage | Service load or elapsed-time improvement |
| E02 | Repeat each filtered and disabled-host selection with limits on and off. Assert full union, identical selected results and honest gate failures. | fallback changes selection, misses a claim or publishes false success | Service load or elapsed-time improvement |
| E03 | Remove the options and rerun on the same build with a new output root. Match the unrestricted baseline including warnings and unthrottled host overlap. | stale grants, files or settings survive rollback | Service load or elapsed-time improvement |

[base]: https://github.com/forge-trust/AppSurface/commit/b42c3cf2f92ce767a946bd2da089c3044fdbbacb
[cli]: ../../Cli/ForgeTrust.AppSurface.Cli/README.md#resource-capacities-for-shared-test-environments
[evidence]: https://github.com/forge-trust/AppSurface/blob/b42c3cf2/guides/evidencehost-cookbook.md
[groups]: https://github.com/forge-trust/AppSurface/blob/b42c3cf2/guides/test-sharding.md#test-groups-are-a-separate-label
[hosts]: https://github.com/forge-trust/AppSurface/blob/b42c3cf2/guides/test-sharding.md#when-to-add-or-change-a-host
[xunit]: https://xunit.net/docs/running-tests-in-parallel
[race]: https://github.com/forge-trust/AppSurface/blob/b42c3cf2/Cli/ForgeTrust.AppSurface.Cli.Tests/DurablePreflightIntegrationTests.cs#L645-L695
[outer]: https://github.com/forge-trust/AppSurface/blob/b42c3cf2/Cli/ForgeTrust.AppSurface.Cli/CoverageRun.cs#L2404-L2462
[inner]: https://github.com/forge-trust/AppSurface/blob/b42c3cf2/Cli/ForgeTrust.AppSurface.Cli/CoverageRunTestHosts.cs#L539-L603
[watchdog]: https://github.com/forge-trust/AppSurface/blob/b42c3cf2/Cli/ForgeTrust.AppSurface.Cli/CoverageRunWatchdog.cs#L630-L638
[discovery]: https://xunit.net/docs/config-runsettings#preenumeratetheories
[timings]: ../../Cli/ForgeTrust.AppSurface.Cli/README.md#resource-data-in-timingsjson
[s1]: https://github.com/forge-trust/AppSurface/issues/994
[s2]: https://github.com/forge-trust/AppSurface/issues/995
[s3]: https://github.com/forge-trust/AppSurface/issues/996
[s4]: https://github.com/forge-trust/AppSurface/issues/997
[shared]: https://github.com/forge-trust/AppSurface/blob/b42c3cf2/Evidence/ForgeTrust.AppSurface.Evidence.Coverage/ForgeTrust.AppSurface.Evidence.Coverage.csproj
[proof]: https://github.com/forge-trust/AppSurface/blob/b42c3cf2/CONTRIBUTING.md#local-verification
