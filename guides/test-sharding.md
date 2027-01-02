# Test sharding

Some test classes change state that belongs to the whole process: environment variables, the working
directory, `Console.Out` or `Environment.ExitCode`. xUnit can only keep those classes safe by running
them one after another, in collections marked `DisableParallelization`. In a large test project that
serial queue sets the length of the whole test run.

Test sharding gives each such group its own test host process. The groups stay serial inside their
process and run side by side with each other. No test is removed, skipped or changed.

## How it works

A test project opts in with a `TestHosts` property that lists host names:

```xml
<PropertyGroup>
  <TestHosts>coverage-workflow;coverage-native</TestHosts>
</PropertyGroup>
```

Test classes or methods join a host with an xUnit trait named `TestHost`:

```csharp
[Collection("CoverageGate process state")]
[Trait("TestHost", "coverage-workflow")]
public sealed class CoverageFanInWorkflowTests
```

For an unfiltered `dotnet test` (or [`task test`](../CONTRIBUTING.md#repository-tasks)), the
[sharding targets](https://github.com/forge-trust/AppSurface/blob/main/eng/msbuild/TestSharding.targets)
build the project once and then start one host per listed name, plus a `default` host. Each named
host runs the tests whose trait matches its name. The `default` host runs every test that matches
none of the listed names. The console prints one result summary per host.

The hosts therefore always cover the whole assembly exactly once. A test with no trait, or with a
trait value that is not listed in `TestHosts`, runs in the `default` host.
The [sharding target tests](https://github.com/forge-trust/AppSurface/blob/main/tests/ForgeTrust.AppSurface.Testing.Tests/TestShardingTargetsTests.cs)
check the started hosts and their filters in real MSBuild. Extend them when you change the targets,
because a host whose filter matches no test still exits 0.

## When sharding steps aside

The project runs in a single host, exactly as the stock SDK target would run it, when the caller:

- filters tests (`--filter`) or lists them (`--list-tests`);
- collects coverage or other data (`--collect`). Under
  [`appsurface coverage run`](../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-coverage-run) the
  MSBuild targets step aside and `coverage run` starts the hosts itself; see
  [hosts under coverage run](#hosts-under-coverage-run);
- collects coverage through coverlet.msbuild (`-p:CollectCoverage=true`), which instruments the one build
  output in place and writes one report;
- requests blame or diagnostics (`--blame*`, `--diag`) or passes a runsettings file;
- names a logger output file (a `LogFileName`, `LogFilePath` or `LogFilePrefix` logger argument), or uses the
  JUnit, NUnit or xUnit logger (`--logger junit`), whose default `TestResults.xml` every host would overwrite;
- passes `-p:TestSharding=false`.

These runs already select a subset or expect one result file per project. The trx logger names each run's file
uniquely, so `--logger trx` without a file name stays sharded and writes one file per host. Another logger that
writes a fixed file name would keep only one host's results: pass `-p:TestSharding=false` with it.

A project with `TargetFrameworks` runs its hosts inside each framework's test run: `dotnet test` tests the
frameworks as the SDK always does, and each framework splits into its hosts.

## Hosts under coverage run

`appsurface coverage run` reads the same `TestHosts` property and the same traits, and starts the
hosts itself. It has to, because coverage needs more than a filter per host:

- Coverlet rewrites assemblies in place, so each host runs on its own copy of the build output.
- Each host writes its own coverage report, and `coverage run` combines them into the one report
  per project that the rest of the coverage tooling expects.
- `coverage run` already decides how many test processes run at once. Hosts count against that
  budget, where plain `dotnet test` starts every host of every project at once.

It also checks the partition before running anything: the hosts' test listings must add up to the
project's unfiltered listing, test by test.

A host takes one `--parallelism` slot, the same slot a one-host project takes, so a non-exclusive
project's hosts share the parallel budget with the other projects. The hosts of an exclusive
project, and of the only project in a run, bypass that global process budget and are bound by
`--test-host-parallelism`. Hosts are used with the collector driver, when at least two are permitted
by the process and host limits, and never when the caller passes a test filter. Configured resource
capacities can still serialize an eligible set of hosts. The
[CLI reference](../Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-test-hosts) has the full list
of conditions, the files written per host, the `timings.json` fields and the five host diagnostics
(`ASCOV143` to `ASCOV147`). `--no-test-hosts` turns hosts off for a run.

A configured [resource capacity](../Cli/ForgeTrust.AppSurface.Cli/README.md#resource-capacities-for-shared-test-environments)
also applies to each host, including in exclusive and one-project runs. Resource IDs can be declared
with xUnit `TestResource` traits or evaluated MSBuild `TestHostResource` items. A trait adds a
requirement to the assigned host and does not create one. Resource capacity counts admitted listing
and test commands through cleanup. It does not limit the number of tests or connections inside a host,
and overlapping xUnit collections keep their existing behavior. A resource wait holds no partial
capacity, so a host that needs both a database and browser waits until both fit. Other eligible hosts
can use free capacity. The [resource timing reference](../Cli/ForgeTrust.AppSurface.Cli/README.md#resource-data-in-timingsjson)
explains how to distinguish resource waits from process or host-slot waits.

## PostgreSQL in solution coverage

The [solution producer](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#ci-collection-overlap-and-scheduling)
and [shell wrapper](https://github.com/forge-trust/AppSurface/blob/main/scripts/coverage-solution.sh) use
`--resource-capacity postgres=1` with two host slots by default. The wrapper honors an explicit
`COVERAGE_PARALLELISM` for the project limit. A [Durable PostgreSQL](../Durable/ForgeTrust.AppSurface.Durable.PostgreSql.Tests/ForgeTrust.AppSurface.Durable.PostgreSql.Tests.csproj)
command can now overlap unrelated work. Keep time-sensitive suites on the
[exclusive list](https://github.com/forge-trust/AppSurface/blob/main/scripts/coverage-exclusive-projects.txt)
when contention outside the database can also break their timing guarantees.

Declare `<TestHostResource Include="postgres" />` in projects that start PostgreSQL containers.
In [CLI tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/ForgeTrust.AppSurface.Cli.Tests.csproj) only
`default` and `evidence-reuse` use the database. The [discovery rules](../Cli/ForgeTrust.AppSurface.Cli/README.md#resource-capacities-for-shared-test-environments)
conservatively extend the claim to all CLI hosts while custom facts are present. Give the CLI
listings first priority so that the database queue starts while other work is available. Check the
`--dry-run --no-build` plan against current binaries before assuming a host can overlap a database
command. Filtered native runs keep their own selection and two project slots.

The [resource command tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageResourceCommandTests.cs)
launch the scheduler and bounded producer in separate processes. For the two fallback baselines,
run the [coverage gate](../Cli/ForgeTrust.AppSurface.Cli/CoverageGate.cs) as an external command
to check both successful and failing exits. Run repeated gate comparisons with the same command
descriptor, absolute paths and a private console. Keep the four-minute deadline, 100% line and
branch thresholds and zero tolerance. Check the JSON result and the diagnostic on failure.

## When to add or change a host

Check for repeated setup first. Use the [coverage run timings](../Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-test-hosts)
to find the slow host, then group its JUnit durations by class. Time individual tests separately from
the host because case durations can overlap and host time also includes discovery and collection.
See [Sharing fixture setup](#sharing-fixture-setup) for examples of work that can run once per
class, checkout or compiler context.

Add a host when a serial collection or one long serial class is the last thing running in a
project that otherwise finishes much earlier. Check the per-host durations that `dotnet test` prints
before and after.

- Put all classes that share a non-parallel collection in as few hosts as the timing needs. Every
  host pays test discovery and start-up once.
- Split a collection across hosts only when it guards state inside one process: static fields,
  environment variables or the current directory. A collection that guards files, ports or other
  machine-wide resources must keep all of its classes in one host, because hosts run at the same
  time. Each project's `TestHostContractTests` names its process-local collections, and
  [`TestHostContract.FindCollectionProblems`](https://github.com/forge-trust/AppSurface/blob/main/tests/ForgeTrust.AppSurface.Testing/README.md#keep-test-hosts-and-traits-in-step)
  fails for any other split. `Candidate packaging` in Aspire.Tests is the example of a collection
  that must stay whole: its classes share the checkout's package build outputs.
- Prefer a class-level trait. Use method-level traits only to split one long class, and then remove
  the class-level trait: a test that carries two listed host names runs in both hosts.
- Hosts of one project run at the same time, so tests in different hosts must not share fixed
  ports, fixed file paths or other machine-wide resources. Tests that already tolerate other test
  projects running beside them meet this bar.
- A host reserves every capped resource required by any assigned test for the scheduled command's
  lifetime. A brief resource-using test can therefore keep a reservation while a longer test in the
  same host runs. Put tests with different resource needs in separate hosts when that shortens the
  reservation, while keeping process-local collections together.
- Leave ordinary parallel-safe classes untagged. They already run concurrently in the `default`
  host.

Choose a different approach when the tests do not need process-wide state at all. Removing the
shared state and the non-parallel collection is better than adding a host.

## Test groups are a separate label

A test host says where a test runs. A test group says which named set a test belongs to, so a filter can
select it:

```csharp
[Trait("TestHost", "coverage-state")]
[Trait("TestGroup", "lifecycle-cli")]
public sealed class CoverageFanInSolutionCoverageProducerTests
```

```bash
dotnet test Cli/ForgeTrust.AppSurface.Cli.Tests --filter "TestGroup=lifecycle-cli"
```

- A test has at most one host and may carry several groups.
- Moving a class to another host never changes its groups, and the reverse.
- A group is not listed in the project file and starts no host. A filtered run uses a single host.
- An evidence policy can select a group by name with `"filter": { "group": "lifecycle-cli" }` on a
  [test producer entry](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#selecting-a-test-group).
  The group ID there is limited to `A-Z`, `a-z`, `0-9`, `.`, `_` and `-`, so keep trait values to those.
- A new class joins a group only when it carries the trait. A selector that should pick up new classes by
  name, such as `FullyQualifiedName~CoverageFanIn`, stays a name filter.

`lifecycle-cli` is the first group. It marks the three classes that the
[native selector inventory](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/native-coverage-test-selectors.txt)
lists by class name under the same set name. The inventory is still what CI reads. An
[evidence policy](../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#selecting-a-test-group) can
select the group by name; the [design note](../docs/designs/test-groups-and-hosts.md) records why the
repository's own policy does not do so yet.

## Pitfalls

- The [fixture source scanner](../tests/ForgeTrust.AppSurface.Testing.Tests/TestFixturePathPolicyTests.cs)
  prunes live `bin.host-<name>-<eight lowercase hex digits>` copies before walking their contents.
  These are temporary build outputs that another host can remove during the scan. Keep authored
  sources outside those reserved directories.
- Keep `TestHosts` and the trait values in step. A renamed host that is still used in a trait is
  not lost, but it moves to the `default` host and lengthens it. Each sharded project has a
  `TestHostContractTests` class that fails on this drift and on a test with two host names; add
  the same test, built on the [host contract helper](https://github.com/forge-trust/AppSurface/blob/main/tests/ForgeTrust.AppSurface.Testing/README.md#keep-test-hosts-and-traits-in-step),
  when a new project opts in.
- Sharding only applies to the VSTest path used by `dotnet test`. IDE test runners start their own
  single host and ignore `TestHosts`.
- A sharded project prints several summaries. Add the totals when comparing test counts with an
  unsharded run.
- Hosts compete for CPU. Splitting a CPU-bound group into many hosts can lengthen each one.

## Current hosts

| Project | Hosts |
| --- | --- |
| [`ForgeTrust.AppSurface.Cli.Tests`](https://github.com/forge-trust/AppSurface/blob/main/Cli/ForgeTrust.AppSurface.Cli.Tests/ForgeTrust.AppSurface.Cli.Tests.csproj) | `coverage-workflow`, `coverage-native`, `coverage-state`, `evidence-reuse` |
| [`ForgeTrust.AppSurface.Aspire.Tests`](https://github.com/forge-trust/AppSurface/blob/main/Aspire/ForgeTrust.AppSurface.Aspire.Tests/ForgeTrust.AppSurface.Aspire.Tests.csproj) | `path-policy`, `native-consumer`, `candidate-packaging` |
| [`ForgeTrust.RazorWire.IntegrationTests`](https://github.com/forge-trust/AppSurface/blob/main/Web/ForgeTrust.RazorWire.IntegrationTests/ForgeTrust.RazorWire.IntegrationTests.csproj) | `docs`, `docs-source-routes`, `docs-consumer-layout` |

## Sharing fixture setup

Share inputs only while their identity stays fixed. Keep mutable files, outputs and observations
private to each case. When a test changes an input, it needs a fresh observation of that input.

### Coverage fan-in and publication

In [CLI fan-in tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInNativeCollectionTests.cs),
an xUnit class fixture can own an immutable Git history or a healthy capture. Give every mutation a
private copy, output directory and artifact store. Cases that modify Git state need their own checkout.
The [applicability tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInApplicabilityTests.cs)
share the committed source, manifest and worker histories across read-only comparisons. Fork
the worker checkout before adding a replay commit. That preserves the worker-only revision and
lets both comparisons use the same replay head. Each case gets a fresh policy and artifact store.
When only the expected v3 patch hash is needed, use an [independent Git diff](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInFixtureSource.cs)
between the known ancestor and head. Share that hash only for the fixed source edit. Keep both
raw and patch views in parser tests. Check the requested base, merge base and head in the metadata
published by acceptance. For a new edit, copy the baseline for the selected Git object format and
read a fresh source identity after committing.

The [Aspire producer tests](../Aspire/ForgeTrust.AppSurface.Aspire.Tests/EvidenceCoverageFanInProducerTests.cs)
share a two-commit checkout and the payload bytes from one healthy primary capture and composition.
Use [publication](../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/CoverageFanInPublication.cs)
to register each copy in a private store. Its completion marker belongs to that physical directory.
Keep each acceptance directory and writer private. Import tests need only the captured payloads
before composing the imported report. Aggregate-only and supplementary policies need their own generations.

The [workflow tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInWorkflowTests.cs)
prepare each history only through the last required stage. A source-only case can borrow the
patch checkout without running capture, composition or acceptance. Read completed baseline payloads
once per directory. For a receipt fault, replace the receipt in a private copy of the file map
before publishing it. The case's own marker and store must describe the altered bytes. Tests
of replacement still publish a healthy generation first. For transport faults, copy the original native
capture before changing any bytes. Run the clean verification before the source-change probe
on the same accepted generation and check its files after each read.

The [platform parity tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInParityTests.cs)
share the payloads from the original successful capture, three imports, composition, acceptance
and verification. Run this sequence once on demand, even if a mutation runs first. Close the
producer store before opening a case's private store. The receipt binds the policy and input
manifest hashes, so publish those exact payloads with new generation markers and the original
import status. Only copy the composition when the case needs it. Check that the republished
composition passes acceptance and verification. For replacements, publish the primary separately
from its producer inputs or give the sender and receiver independent copies of the first import.
For raw collector tampering, reject a fresh damaged import first, then corrupt only the case's
private copy of a valid import before composition.

The [native collection tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInNativeCollectionTests.cs)
use one primary capture with two producers on the same platform. One declares its projects and
one inherits the primary list. Check both inventories, imported bytes and replacement generations
before accepting the combined result. Corrupt and restore each producer separately so verification
must detect either change. Compare the restored bytes after each change and verify the complete
result again after both repairs. To test the 10,000-entry discovery limit, move one directory from a
single invocation to a second project and give it its own report. Both scans must fail for the
cumulative entry count.

For [native replacement failures](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInNativeCollectionTests.cs),
import a valid bundle once. Start each fault with a fresh transport and check every receiving file
against the same snapshot after rejection. Finish with a valid replacement and check its new generation.

The [coverage consumer tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInConsumerIntegrationTests.cs)
can use the same primary capture, composition and patch plan for direct acceptance and delivery by
the [EvidenceHost producer](../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/EvidenceCoverageFanInProducer.cs).
Give each acceptance its own output. Verify the first result again after delivery, then refuse the
same paths with a different patch hash. Keep aggregate-only acceptance on a separate policy.

### Git comparisons and native coverage

The [screenshot baseline tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInVisualBaselineGitFixtureTests.cs)
share two read-only replacement histories, one with a measured source edit and one without.
An independent Git process computes the expected patch hash once per history with a 30-second
deadline. Each case creates its own policy, reports and output store. For a different edit, copy the committed tree, including its index and objects,
then commit and verify a new Git identity. Stage new paths explicitly for additions and renames.
Tracked replacements can use a single `git commit --all`.

For screenshot, applicability and aggregate-only rejection cases, finish all checkout edits before preparing
the primary capture, optional synthetic supplement and composition.
The [fixture query runner](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInFixtureQueries.cs)
runs seven processes per immutable history for the Git version, configuration, repository metadata,
HEAD, status, index and SDK version. Each capture and composition must request all seven queries.
Serial setups on the same history can reuse successful answers. Give a private copy its own runner.
Keep each case's reports and published files outside the checkout. Run public acceptance and
verification with live processes, and exercise the full public workflow in the success cases.
Always use live processes for tests of checkout, environment or SDK changes.

In the [applicability tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInApplicabilityTests.cs),
the aggregate-only cases and the exact empty comparison read the unchanged baseline directly.
Use the [fixture query runner](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInFixtureQueries.cs)
for the rejection side of the paired aggregate and branch-mode tests. Both sides run live acceptance.
Keep an empty comparison separate from a patch with no added lines. One real commit can
delete a file, rename another and add an empty file. Check each record's kind, old and new
paths and empty ranges, then independently verify the accepted result.

The [native workflow tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInNativeWorkflowTests.cs)
commit their two revisions once and [copy the repository](https://github.com/forge-trust/AppSurface/blob/main/tests/ForgeTrust.AppSurface.Testing/README.md#run-git-in-repository-fixtures)
before any restore. Copying `obj` would carry absolute paths into other cases. Each test still runs
its own Git and SDK operations against the private tree when the scenario requires them.
Submodule cases can share a parent commit that pins a read-only remote. Copy the parent
before initializing the submodule. Let Git clone it at the final location and check its HEAD
before changing replacement refs, the active setting or index flags in that private checkout.
Restore the pinned test project only after installing the submodule.
Run primary and both native collections with a clean inactive submodule through import, composition,
acceptance and verification. Give the stale-binary check its own test so the fourth collection
does not share the same two-minute inactivity window on macOS. Restore and build the small consumer
in one command in a private checkout, then commit a failing test there. Check that refusal
of `--no-build` preserves the old assembly and that a forced rebuild replaces it, records the
failed project and leaves the native capture unpublished.

The [v3 diff tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInV3DiffTests.cs) create one
Git history per object format. Check every spelling, rename and deletion against the same mixed
patch, then use separate comparisons for the empty commit and the annotated tag. Build trees
from Git objects so the filesystem cannot normalize or reject a test filename.

### CLI evidence and SDK queries

The [CLI evidence repository fixture](../Cli/ForgeTrust.AppSurface.Cli.Tests/EvidenceTestRepository.cs)
initializes Git once per test class. Use its empty checkout for tests that need untracked inputs.
The [reuse session tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/EvidenceReuseSessionCoverageTests.cs)
commit one tracked input before copying. Give each test its own files, Git index, objects and receipt
store. Keep the real initialization for environment isolation tests. Create linked worktrees and
independent clones with Git so the repository namespace checks exercise those relationships.

The [receipt fallback tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageEvidenceReceiptInventoryTests.cs)
and [CLI receipt tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/EvidenceReuseCliCoverageTests.cs) use
[two live SDK queries](../Cli/ForgeTrust.AppSurface.Cli.Tests/FixedCoverageQueries.cs) for a fixed
solution and one import-free project. Check the checkout, SDK pin, file contents and arguments
before replaying the listing and properties. Each eligible case must still ask for both queries.
In the [contention tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/EvidenceSdkIdentityFailureCoverageTests.cs),
wait for the owner to enter the producer before starting the reader. Run the SDK version, Git and
receipt checks again for each invocation. Keep queries live when project evaluation or SDK selection can change.
The staged SDK version reporter can change independently of the pinned SDK used for evaluation.
For a literal settings path, reuse only the solution listing and the constant property values.
Read the settings file again at every probe and run the actual MSBuild preflight for execution.
Each case reports both the number of requested queries and the number of SDK processes launched.

The [test producer fixture](../Cli/ForgeTrust.AppSurface.Cli.Tests/TestEvidenceProducerProcessTests.cs)
shares one successful SDK evaluation, restore and build across four sequential filters of one
unchanged project. Each filter runs discovery, and each nonempty selection runs the tests again.
Check the exact process sequence after each filter so a repeated build identifies its triggering case.
Create a new runner when changing source or build inputs. Keep the build-failure and lock-drift
checks independent. [Early reuse refusals](../Cli/ForgeTrust.AppSurface.Cli.Tests/EvidenceReuseSessionCoverageTests.cs)
can use an absent root when the invalid options must fail before any repository or store access.
The [producer session tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/EvidenceProducerReuseSessionTests.cs)
copy an uncommitted input into each private checkout. A linked worktree gets its version from
the committed tree. Keep keys distinct when reading two producers' state in one repository namespace.

### Discovery and reload settings

The [SDK discovery fixture](../Cli/ForgeTrust.AppSurface.Cli.Tests/DotnetCliTestRunSourceSdkTests.cs)
builds one executable test assembly. Start its driver directly in a fresh process for each inherited
environment. Evaluate the project once in that process and let the producer run real VSTest discovery
and execution for each filter. The [coverage reload fixture](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageReloadSdkTests.cs)
uses both frameworks for driver selection and conflicting settings. Exercise each refusal once
with the SDK and keep both drivers in the [workflow tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageRunReloadTests.cs).
Compile the library under test once against a framework both probe targets can use. Pair
`net10.0` and `net9.0` with a `net9.0` library when the offline cache has matching packs.
Otherwise pair `net10.0` and `net10.0-windows` with a `net10.0` library. Keep the projects
in sync on fallback. A warm cache can hide a dependency on `NETStandard.Library.Ref` that
the locked restore does not supply. Each host instruments its own copy of the library.
Verify a hit in that library for every published report.
For each driver, restore and build both probe frameworks once before switching between mixed and
unset settings. The collector exercises the automatic mixed build. The MSBuild driver exercises
the explicit unset build. Launch the other settings with `--no-build` on the same assemblies.
Keep the selected-framework rewrite as a real build and reuse the multi-target restore.
Each side of the rewrite needs just two SDK queries, one for the project and one for the selected
framework. Check that [resource discovery](../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/README.md#run-scoped-resource-dispatch)
sees the new declarations and drops the old ones. Reset the settings file to unset before each
rewrite so a stale plan would inject the wrong default. Exercise each explicit settings pair once with
real hosts and keep both driver combinations in the workflow tests.
The path cases and both single-target driver launches share one build. Keep their VSTest hosts,
environment observations and coverage reports separate. Restore the single target before the first case.
Reusing a multi-target restore can leave VSTest without its adapter, even when the command exits successfully.

### Durable storage and template checks

The [installed doctor matrix](../Cli/ForgeTrust.AppSurface.Cli.Tests/DurableDoctorInstalledToolTests.cs)
can reuse a database when the next setup replaces every previous change. For example, test the
missing retention index with a live heartbeat, then clear the heartbeat and create the malformed
index. Compare the database fingerprint after every installed command. Keep unrelated schema,
privilege and function faults in separate databases.

The installed test reads project references and package IDs in one traversal. By default its locked
restore uses static graph evaluation with a private package directory and HTTP cache. Linux solution
coverage instead uses the [same-run candidate](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#coverage-and-package-producers)
from the locked producer. Installation always uses a private feed, home and cache. The test hashes
the inputs again after installation and after running the commands. Check the test output for
elapsed milliseconds per stage before attributing a slowdown to the build or to PostgreSQL.

The [preflight index tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/DurablePreflightIntegrationTests.cs)
can share a private database and role configuration because every variant drops and recreates the
entire index. Check each caller, the catalog signature, session exit and advisory locks after every
replacement. Keep cases that change roles, grants or other schema objects in separate fixtures.

[PackageIndex timing tests](../tools/ForgeTrust.AppSurface.PackageIndex.Tests/DurableTemplateTimingWorkflowTests.cs)
expand the immutable template once per runner. Write fresh inputs into each sample and let its
restore or test command produce assets. The [simulated PostgreSQL runtime](../tools/ForgeTrust.AppSurface.PackageIndex.Tests/DurableTemplateNativePostgreSqlTests.cs)
advances its own clock between cleanup probes. Keep real processes on system time so a late
postmaster or an open listener blocks cleanup for the full observation window.

### Docs, browser tests and visual baselines

For [Docs lifecycle tests](../Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocs920ClosureTests.cs),
stage the real Razor sources and settings once under the test output. Leave the static web root
absent so the host does not watch missing assets. The fixture opts out of Python harvesting
because its only source is a Markdown page.
Each of the 385 Development hosts creates its own file watchers, harvests the page and serves both requests.
The first host uses the ordinary startup order. The remaining hosts discover MVC actions before
startup validates the status pages. This keeps each host's Razor watcher active during view lookup.
No services or watcher subscriptions cross hosts. The test reports elapsed time for startup,
Razor and Docs requests separately before checking every provider for leaks.
[View tests](../Web/ForgeTrust.AppSurface.Docs.Tests/RecommendedPagesViewTests.cs) that supply a
model need a small sidebar source tree even when startup harvesting is disabled. Rendering the
layout can still start a harvest.

The [read-only evaluator cases](../Web/ForgeTrust.AppSurface.Docs.Tests/RepositoryAppSurfaceEvaluatorDocsTests.cs)
share one index for the same Markdown inputs and sanitizer. The fixture creates its caches only
after the first successful Markdown load. Its [harvest lifetime](../Web/ForgeTrust.AppSurface.Docs/Services/AppSurfaceDocsHarvestLifetime.cs)
drains accepted work before disposing the memo and cache. Teardown must leave an unused index
uninitialized. Keep independent caches when testing
invalidation, changing harvesters or [measuring a cold generation](../Web/ForgeTrust.AppSurface.Docs.Tests/RepositoryRecommendationResourceMeasurements.cs).
The [recommendation checks](../Web/ForgeTrust.AppSurface.Docs.Tests/RepositoryRecommendationCorpusCollection.cs)
share the standalone repository snapshot for route and ranking assertions. Use this fixture only
for read-only checks with the same four harvesters. The separate measurement collection creates
its own caches and keeps the original overlap and cold-start scenarios.
The [repository link checks](../Web/ForgeTrust.AppSurface.Docs.Tests/DocAggregatorTests.cs)
share sanitized output only for the same immutable HTML string. Markdown-only and combined C#
harvests still build separate route maps, and rewritten strings go through the sanitizer again.
Each [LikeC4 source build](../Web/ForgeTrust.AppSurface.Docs.Tests/AppSurfaceDocsLikeC4SourceTreeBuildTests.cs)
restores and builds in one MSBuild invocation. Pass the isolated layout properties to both phases.
An explicit restore property set replaces the build properties during restore.

In [RazorWire loading tests](../Web/ForgeTrust.RazorWire.IntegrationTests/RazorWireFormLoadingPlaywrightTests.cs),
hold the request while asserting pending state. Once released, the MVC action can run without
the sample's demonstration delay. Use the browser clock for JavaScript timers. Browser navigation
deadlines and server delays still run in real time.

The [social card tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/SocialCardRendererTests.cs) start
Chrome on the first render in the class. Each renderer owns its handler and cache, and each capture
uses a new browser context. Keep tests of startup, cancellation and cross-origin cache behavior
independent. The [PNG diff tests](../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInVisualBaselinePngTests.cs)
share read-only Git histories for screenshot, source-only and empty changes. An identical text
query can reuse its result within one history. Charge the bytes to the current reader's budget,
honor its cancellation token and inject failures after looking up the clean response. Keep blob
requests, attribute overrides and deadlines private to each reader.

### Aspire compiler contexts

In [Aspire compiler tests](../Aspire/ForgeTrust.AppSurface.Aspire.Tests/PathPolicyCompilerContextTests.cs),
consumers of the same source-built packages can share a compiler workspace. Verify each owner's
assembly binding and keep its restore inputs separate from other versions. Opposite preprocessor
conditions can share a graph when distinct source files identify each expected diagnostic.
Use `netstandard2.1` for discovery or ordering when the fixture can restore its reference pack.
Keep `netstandard2.0` where the package-backed restore is part of the proof.
For reference overrides, give each caller a unique symbol in the shared library. Assert which
call binds to the framework in Release so an assembly from another caller cannot pass.
Exercise directory and project response files on separate owners alongside a pair of ordinary
projects. Let the ancestor directory response select both frameworks for its nested project.
Check its symbol in both compilations and give the other response file a distinct symbol.
Neither symbol should reach the batch. Check that an adjacent project override and an ancestor
default both contribute to linked-source discovery. For a response above the snapshot, check
both frameworks on two owners in one inventory process, even when only one owner is selected.
A malformed second project must name the failing owner. Keep an expansion-sensitive response
path in the direct query case to exercise the separate discovery and framework processes.
For nested builds, use independent parent globs. Put parent and child response files in
different trees and check each owner's symbol before and after ordering restores through
the query counts and final bindings. Check that independent outermost parents share one
[compiler traversal](../tools/ForgeTrust.AppSurface.Evidence.Validation/PathPolicyCompilerBatch.cs)
and their ordinary children share a later one. Keep nested parents and nearest-owner fallbacks
out of the first traversal, even if the restored filter leaves only one eligible parent.
Use one compiler log to check that both restore warnings and standard-output notices stay
out of the JSON result. For staged programs, check direct selection with ordinary inventory
and owner expansion with a response file. Both must bind each program to the shared seed
without pulling the other program into its compilation.

For [explicit fixture owners](../tools/ForgeTrust.AppSurface.Evidence.Validation/PathPolicyFixturePlan.cs),
request only staged files. Selecting an ordinary source too can hide a missed batch. Check the
inventory and batch counts, each owner's classification and the separate compilation for each group.
Keep one sibling out of the request and prove that it participates in binding without producing a result.

An explicit reference and one created by a build target can share this setup. Keep the case
where restore first reveals the target separate so the initial traversal must stop and replan.
Check the two-framework ordering restore once with no response files. To check lockfile
selection, give two locked .NET consumers a locked .NET Standard dependency and select all
three owners. They should share a single ordering restore. Only the consumers may compile
together. A separate graph can exercise the caller that needs its own restore alongside
the other isolated callers.
For transitive dependencies, route both clients through the same bridge and check which
assembly supplied the nested type. Check the flat graph and the graph with unselected nested
projects against the [capture plan](../tools/ForgeTrust.AppSurface.Evidence.Validation/PathPolicyCapturePlan.cs).
Use the real SDK for the graph with a selected parent and assert both batch counts and individual
captures. Keep that parent free of response files so the overlap itself must order it ahead of
the clients. The parent can share one ordering restore with both batches. Check a rejection
in an imported restore hook separately so a traversal cannot silently skip that hook.
An explicit reference can likewise order a caller without extra response-file queries.
For compatibility inputs, put both Config versions in one verified manifest and check the
candidate and historical type bindings in three separate compiler captures.
To compare early imports, put the same independent owner in an individual build and
a traversal. Keep its props in its own directory and verify both package and generated sources.
Keep co-located selected projects in a different directory from co-located dependencies.
For custom imports, give each condition its own library, then include a consumer of both
libraries. Use the linked source selected by driver response properties and the early-import
project as the two ordinary peers. Only those two should enter the batch.
When several owners corrupt their compiler output, check each actual capture separately.
The public load stops on the first invalid owner, which can hide later failures.
For changes to the compiler input list, batch a directly selected project with an initially empty
owner. Check that only files in the captured compiler arguments reach each owner, including
late additions with uppercase extensions. Keep separate Git snapshots for tests that depend on
which input changed. Direct and transitive callers can share an inventory when each parent
has its own compile glob and the test checks the correct parent type for each caller.

For the [compatibility compiler tests](../Aspire/ForgeTrust.AppSurface.Aspire.Tests/PathPolicyCompilerContextTests.cs),
emit the version-specific Config type directly into the fixture package. Keep the candidate and
historical feeds isolated. A historical-only merge-base scan can [copy verified packages](../tools/ForgeTrust.AppSurface.Evidence.Validation/PathPolicyCompatibilityInputs.cs)
from the head scan. Check the copied bytes before creating a new source map and keep each scan's
cache and lock files separate. Each consumer must still restore from its verified package set, preserve
its authored lock file and bind the expected type without compiler errors. Use a real SDK pack
when the producer or package layout is itself under test.

### Path-policy repository scans

For [repository scans](../Aspire/ForgeTrust.AppSurface.Aspire.Tests/RepositoryPathPolicyTests.cs),
direct response-file edits can share a Git comparison when their directory scopes are disjoint.
Link each source from outside the edited directories and assert its own symbol, line and owner.
Keep indirect includes in separate comparisons. Any edit can trigger all automatic files that
contain an include. Give the safe alias comparison just the production and test projects. Keep
the nested owner on both sides of the comparison that verifies multi-owner findings.

When editing a [Docs project](../Web/ForgeTrust.AppSurface.Docs/README.md) symbol,
include an ordinary project reference alongside the direct and transitive overlay callers. Check each unchanged caller's diagnostic and owner against the
same Git comparison. A single project edit can add a link and enable another call in a file
that already has an exception. Require exactly one diagnostic per file and check the approved
call stays excluded. The filtered baseline build checks both warning delivery and a dependency
outside the selected roots. Keep a separate comparison with zero solution roots to verify the
supplemental build follows the same dependency without building an unrelated broken project. The compiler
test that mixes solution and response-file owners runs without a progress observer so it also
covers that path.

Change only one directory build input per comparison. Both `Directory.Build.props` and
`Directory.Build.targets` can trigger a repository-wide scan. Test the linked source and an
external importer against that same edit. For independent file and project renames, verify that
both snapshots actually scanned both owners. When testing exceptions, take the keys from the
reported diagnostics and check exactly which bindings remain after approval. Several approvals
can share a successful line-shift check. Invalidate each one separately because the
[verifier](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#repository-filesystem-path-policy)
stops at the first invalid approval, before compiling the baseline.

Run repository comparisons through the validator entry point with a fresh console per invocation.
Each comparison still creates real Git snapshots and starts its own SDK processes. Keep executable
tests for help, success, findings and check errors so the exit codes and output streams stay covered.
For file-based scripts, a legacy call shared by the shebang baseline and the commented revision
proves both were compiled. Check the new script call and the newly included file separately.
Use the same locked self-comparison for existing findings, generated debug documents and the
linked exception. Check the Git index and checkout line endings of the linked file explicitly.
Help, option rejection and pre-cancelled commands need only a private directory. Run help through
the executable and give each rejected option its own invocation of the validator parser.

The `path-policy` host runs the compiler and [repository scan](../Aspire/ForgeTrust.AppSurface.Aspire.Tests/RepositoryPathPolicyTests.cs)
collections on the two existing xUnit threads.

### Local evidence and receipts

The `native-consumer` host runs
[local evidence tests](../Aspire/ForgeTrust.AppSurface.Aspire.Tests/LocalEvidenceWorkflowTests.cs)
that need exclusive access to process state. These fixtures can share a successful `dotnet --info`
identity only when their local [SDK pin](https://github.com/forge-trust/AppSurface/blob/main/global.json), launcher, environment and command options
match. Changes to the pin or SDK search paths require live queries. Recheck binary hashes, Git
state and configuration on every capture. Prepare the [Git copy inventory](../tests/ForgeTrust.AppSurface.Testing/TestGitCommandRunner.cs)
after creating the comparison commit. Each case still gets private files, objects, refs and index.
When a test only advances the comparison ref, copy the template's empty child commit with
the repository. Update the private ref from the expected baseline without checking out another
branch. For queue tests, create the archive and receipt once, then check their bytes after
cancellation or refusal. Exercise reuse while the producer slots are occupied.

Within a [local evidence workflow test](../Aspire/ForgeTrust.AppSurface.Aspire.Tests/LocalEvidenceWorkflowTests.cs),
use a verified replacement pass as the baseline for the next input change. Change one input
at a time and check the reason for each miss. Keep scope changes on the original policy because
a policy edit can select additional producers. For replay failures, force a fresh execution for
each fault and compare the retained archive with the original successful bytes. Keep tracked,
untracked and ignored build directories under different parents so that case-insensitive
filesystems preserve all three paths. When testing explicit output and forced execution against
one matching pass, check that the explicit run preserved both the managed archive and its receipt.
For damaged receipts and archives, verify reuse after each repair before damaging the next file.

### Package builds and authentication fixtures

Keep candidate packaging together because those tests share checkout outputs.
[Pack command tests](../Aspire/ForgeTrust.AppSurface.Aspire.Tests/NativeEvidenceProgramTests.cs)
can use content-only packages to exercise real NuGet archive creation, failure logging and missing
output detection. Keep compiled assemblies and independent admission in the
[packed consumer journey](../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#packed-producer-reuse-package-proof).
The [native candidate fixture](../Aspire/ForgeTrust.AppSurface.Aspire.Tests/NativeCandidateFixture.cs)
shares the archive and committed consumer across cases. The producer already clones the source.
Only copy the source first for cases that change the original checkout. Keep the install, proof
and mutated files private.
[Report tamper cases](../Aspire/ForgeTrust.AppSurface.Aspire.Tests/NativeConsumerTamperTests.cs)
can copy the reports from one successful collection for the same consumer commit and CLI package
hash. The missing writer case can use the same inputs. Every case runs the installed gate before
checking report faults or writer failure. Keep source integrity, package identity and successful
acceptance journeys independent.

The [Auth reload](../Auth/ForgeTrust.AppSurface.Auth.Testing.Tests/PackedAuthReloadConsumerTests.cs)
and [Aspire package](../Aspire/ForgeTrust.AppSurface.Aspire.Testing.Tests/PackedPackageConsumerTests.cs)
fixtures each build their own dependency graph once. Use the [sequential pack driver](../tools/ForgeTrust.AppSurface.PackageIndex/PackageProjectBatch.cs)
for compatible outputs of that build. Keep each fixture's version, feed and restore isolation.
Verify each resulting package and run every consumer scenario against the selected bytes.
The Auth probe subscribes before replacing the settings file and checks the HTTP response again
after the new value arrives. Keep the full observation window for cases that must suppress reloads.

The [Alpine fixtures](../Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineFixture.cs)
use one ephemeral signer per xUnit class. Copy the default index and package bytes by architecture.
Sign replacements and control overrides separately. The
[final-image drift cases](../Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/AlpineResolutionTests.cs)
share a read-only captured plan after checking the unmodified image. Each case still builds and
inspects a private final image. Changes to the base, repository or captured files need a fresh plan.
For [signed repository inputs](../Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/Tests/SignedRepositoryFixture.cs),
share only the generated key pair. Rebuild the OpenPGP packets, certifications and signed bytes
for each case. Use a separate authority for wrong-signer tests and standalone fixture generation.
