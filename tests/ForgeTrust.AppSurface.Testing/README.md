# AppSurface test helpers

`ForgeTrust.AppSurface.Testing` provides repository-only fixture paths, subprocess tool selection and internal test-host support.

## Resolve automatic reload before creating a test host

Use [TestHostDefaults](TestHostDefaults.cs) in repository-owned fixtures. It keeps default JSON files
in their original order and turns off automatic reload unless a host or invocation requests it.
Setting the key after creating an eager builder leaves the original subscriptions in place.

| Fixture | Where to apply the default |
| --- | --- |
| Deferred generic host | Call `builder.WithTestConfigurationDefaults()` before `Build()`. It inserts a memory source below all host inputs, so command arguments stay intact. |
| Deferred web startup | Call `builder.WithTestWebConfigurationDefaults().Build()` after the last `ConfigureWebHost` call. Each web callback can import the web environment again, even when it only sets the listener URL. The helper preserves the order of explicit host inputs, including caller settings chained with `AddConfiguration`, for the reload key alone. A fallback from an earlier `WithTestConfigurationDefaults()` call stays below an explicit web choice. |
| Direct Aspire test graph | Pass `TestHostDefaults.GenericArguments()` to `DistributedApplication.CreateBuilder`, or supply existing arguments to `GenericArguments(args)`. The [typed test factories](../../Aspire/ForgeTrust.AppSurface.Aspire.Testing/README.md#configuration-reload-in-typed-tests) apply the same rule themselves. |
| Full or slim web host | Call `TestHostDefaults.CreateWebBuilder(options)` or `CreateSlimBuilder(options)`. Omit the options for a host without arguments. |
| Wrapper that creates its own web builder | Pass `TestHostDefaults.WebOptions(options)` or `TestHostDefaults.WebArguments(args)` only to the builder. These methods make private copies and prepend a fallback when needed. Keep the original arguments for command dispatch. |
| Repository-owned minimal API factory | Link [TestWebApplicationFactory.cs](../Shared/TestWebApplicationFactory.cs) in a test project that already references MVC Testing. Derive a configured factory with `WithWebHostBuilder` before creating a client. Leave caller-owned factories alone. |

For one web host, set `Args = ["--hostBuilder:reloadConfigOnChange=true"]` on its `WebApplicationOptions`.
For a test run, set `DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=true` on the test process.
Explicit false works the same way. A host argument wins over the run choice. Web hosts also honor
`ASPNETCORE_HOSTBUILDER__RELOADCONFIGONCHANGE` when the .NET choice is absent. Generic hosts ignore
that prefix. Manual refresh, in-memory changes and separately configured files retain their own behavior.
Use the original application builder for an independent production control. Never set process-wide
variables from an in-process test.

For a child process, pass `TestHostDefaults.ChildEnvironment(dotNet: null, web: "true")` to a launcher
that removes keys with null values. This isolates a web-only choice even if the parent uses a different
case or a colon instead of a double underscore. Pass two nulls to clear both choices. Add any polling
override separately to the returned dictionary. Each call creates a fresh dictionary and leaves the
parent environment intact.

[TestHostConfiguration](../Shared/TestHostConfiguration.cs) supplies the deferred fallback and prepares private
argument arrays in the Testing and Aspire assemblies. Its provider lookups use framework normalization.
Use the web mode only for web builders. Generic hosts, including Aspire graphs, use the .NET prefix alone.

The internal [TestConfigurationReload.Resolve](../Shared/TestConfigurationReload.cs) rule takes normalized values in
host, `DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE`, `ASPNETCORE_HOSTBUILDER__RELOADCONFIGONCHANGE` order.
Pass null for an absent value and omit the web key for a generic host. For example,
`Resolve("false", "true")` returns the host's explicit false. Empty or malformed text still wins its position
and yields a null `Enabled`. Preserve that input for framework diagnostics.

Only `Origin == Source.Default` allows a managed test adapter to supply false before the default JSON sources
are created. Checking `Enabled == false` alone loses the distinction between a missing value and an explicit
choice. Calling the rule never reads or changes the environment or installs a default. Keep the internal
copies in Testing, [Aspire](../../Aspire/ForgeTrust.AppSurface.Aspire/README.md) and
[Evidence.Coverage](../../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/README.md#test-reload-snapshots)
inside their own assemblies. Each project selects its namespace at compile time.

## Run Git in repository fixtures

[The shared Git runner](TestGitCommandRunner.cs) removes inherited `GIT_*` variables, runs Git with
explicit command and cleanup deadlines, and returns the exit code and untrimmed streams. Enable
system and global configuration isolation for fixtures that must ignore machine or user Git settings.
The fixture owns its repository-local configuration and decides whether to trim command output.

Use [`TestGitCommandRunner.PrepareFixtureCopy`](TestGitCommandRunner.cs) after seeding a small synthetic
repository in a class fixture. It enumerates the tree once, including empty directories, and returns
a copier that reads the files from the original tree for each destination. Keep the source alive
and unchanged until the last copy. Use `CopyFixtureRepository` for a single copy or to inventory the
source again after a change. The [Git inventory tests](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/RepositoryGitChangesTests.cs)
copy an empty configured repository so each case creates its own history. For an existing history,
the copy includes the index and objects. Give each test an unused destination. The source must be immutable,
self-contained and free of links or build outputs. Use Git itself for clone and checkout behavior.
For templates seeded by commits, pass `-c maintenance.auto=false -c gc.auto=0` to the fixture's
Git commands. A detached maintenance process can remove its temporary lock after inventory.
These command options leave user and repository configuration unchanged.

## Resolve dotnet for test subprocesses

Use `Resolve()` when configured SDK hints must remain authoritative. It prefers a fully qualified
`DOTNET_HOST_PATH`, then a host under `DOTNET_ROOT`, then the first existing candidate in `PATH`.
It accepts explicit host and root candidates even when the file is missing. Empty `PATH` entries
refer to the current directory. [Resolver implementation](TestDotnetHost.cs)

Use `ResolveExisting()` when the subprocess needs a host that exists on disk. It checks the same
three sources in order, skips missing candidates, and returns a fully qualified path. Relative
host hints, roots, and `PATH` entries resolve against the current directory. The host name under
`DOTNET_ROOT` and `PATH` is `dotnet.exe` on Windows and `dotnet` on other platforms.
Use `ResolveExisting()` for ordinary [coverage lease probe](../ForgeTrust.AppSurface.CoverageLeaseProbe/ProbeProcess.cs)
launches, including self-relaunches. Preserve an explicitly selected host or renamed apphost in tests
that exercise its identity. Pass the managed probe DLL to the host even when a native executable
started the parent.

The tests exercise both internal explicit-input overloads with temporary files and supplied
environment values. Keep these helpers limited to test subprocess host selection. Production
command validation follows its own rules. [Resolver tests](../ForgeTrust.AppSurface.Testing.Tests/TestDotnetHostTests.cs)

## Run the coverage lease probe

For tests that run the [probe](../ForgeTrust.AppSurface.CoverageLeaseProbe/Program.cs) with `dotnet`,
use [`CoverageLeaseProbeStager.ResolveAssemblyPath()`](CoverageLeaseProbeStager.cs). It uses the test
output's configuration and defaults to `net10.0`. Pass a target framework explicitly when the test
must match its own framework. The resolver only computes the path. Build the probe through a project
reference and check that the DLL exists before launch when the test needs a specific diagnostic.

Use [`Stage()`](CoverageLeaseProbeStager.cs) when the fixture needs a renamed executable. It copies
the build output into the fixture directory. Windows always appends `.exe`, so pass the name without
that suffix. Unix keeps the supplied name, which lets the settlement test exercise a Windows-style
name on Unix. Wait for the process to exit before calling `DeleteAfterExit()` on the staged executable.

For [SDK and Git identity tests](../ForgeTrust.AppSurface.CoverageLeaseProbe/ProbeImpersonation.cs),
stage the probe as `dotnet` or `git`. Use the matching root and mode variables from
[`IdentityProbeProtocol`](IdentityProbeProtocol.cs) to select a scenario. The renamed probe requires
a nonempty root. Use `TestPathUtils.PathUnder` with that root and the protocol's file names to read
process IDs or create the stop marker. Keep the directory until the probe and its children have exited.

## Exchange receipt settlement records

The [receipt settlement protocol](ReceiptSettlementProtocol.cs) defines the test-only JSON records and
file names used by the [probe](../ForgeTrust.AppSurface.CoverageLeaseProbe/SettlementProbe.cs) and its
[settlement tests](../../Cli/ForgeTrust.AppSurface.Cli.Tests/EvidenceReceiptSettlementProcessTests.cs).
Use its constants with `TestPathUtils.PathUnder` when locating records beneath the fixture's record root.
The [owned-child tests](../../Cli/ForgeTrust.AppSurface.Cli.Tests/EvidenceOwnedChildFailureCoverageTests.cs)
also use the heartbeat and root markers.

The [holder](../ForgeTrust.AppSurface.CoverageLeaseProbe/SettlementProbe.cs) starts the client with a
private input pipe. It publishes the execution ID, nonce and client PID together before sending the
execution ID through that pipe. If the holder exits first, the client sees EOF and exits with code 5
without starting a heartbeat. During cleanup, use the PID in the holder's record to join the client.
Its independent launch record is required for successful admission and may be absent after a failure.

The probe publishes complete JSON records by moving a temporary sibling into place. Heartbeats are
appended as newline-delimited JSON, so readers should ignore an unfinished final line. A stop request
contains the execution ID and nonce separated by `|`. The child continues until both match, including
when the controller has only partially written the marker. Tests should independently assert identities,
process exits, and receipt state after reading the shared record types.
Use `ReceiptSettlementProtocol.FormatStopMarker(executionId, nonce)` to write or compare the exact
marker. The formatter preserves whitespace and the reader uses ordinal comparison.

## Carry the SDK selection into fixtures

The repository's [`global.json`](../../CONTRIBUTING.md#local-setup) does not apply to a subprocess started in
temporary storage. When a test runs an SDK command there, call `TestSdkSelection.CopyTo(root)` on a directory at or
above its working directory, or commit `ReadRepositoryConfiguration()` when the fixture is a Git repository. Otherwise
a host that also has .NET 11 selects it while inheriting MSBuild settings from the .NET 10 test run, and evaluation fails.

Use `HasPinnedSdk(host)` only for a test of behavior that requires the exact pinned version. Contributors may have
only a newer .NET 10 SDK. CI always installs the exact version, so do not skip there.
[Implementation](TestSdkSelection.cs)

## Use `PathUnder` for full fixture paths

Use `TestPathUtils.PathUnder(basePath, segments)` whenever a test builds a full path under a repository root, temp workspace, project directory, output directory, or other trusted base.

```csharp
var projectPath = TestPathUtils.PathUnder(repoRoot, "Flow", "ForgeTrust.AppSurface.Flow", "ForgeTrust.AppSurface.Flow.csproj");
```

For dynamic relative values, pass the value through `PathUnder` instead of joining it directly:

```csharp
var outputPath = TestPathUtils.PathUnder(projectDirectory, outputRelativePath);
```

`PathUnder` rejects rooted segments, Windows absolute-looking segments, blank segments, and parent traversal before returning the normalized full path.

When a tool reports the physical location of a trusted fixture directory, compare the two paths
with [`TestPathUtils.ResolveDirectoryAliases(path)`](./TestPathUtils.cs). It walks each directory
component and follows links, including a macOS `/var` alias. Native names such as `C:feed` on Unix
remain intact. A link can lead outside the original
tree. Keep using `PathUnder` to construct fixture paths, and resolve aliases only for comparison
or when the subprocess must use the physical directory.

## Use `RelativePath` only for relative strings

Use `TestPathUtils.RelativePath` when the test needs a validated relative string, for example an expected manifest value or a path-shape assertion.

```csharp
var manifestPath = TestPathUtils.RelativePath("packages", "package-index.yml");
```

`RelativePath` does not prove a full path is under a base. If the next operation reads, writes, creates, deletes, or probes a file under a base, use `PathUnder`.

## Common migrations

Repo-root file read:

```csharp
var repoRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
var workflow = File.ReadAllText(TestPathUtils.PathUnder(repoRoot, ".github", "workflows", "build.yml"));
```

Temp workspace child file:

```csharp
var readmePath = TestPathUtils.PathUnder(tempRoot, "docs", "README.md");
Directory.CreateDirectory(Path.GetDirectoryName(readmePath)!);
File.WriteAllText(readmePath, "# Docs");
```

Dynamic relative output:

```csharp
var outputPath = TestPathUtils.PathUnder(projectDirectory, outputRelativePath);
```

Relative path returned to production code:

```csharp
var relativePath = TestPathUtils.RelativePath("docs", "README.md");
```

Apply the same rule to literal expectations as to fixture setup. For example, use `TestPathUtils.PathUnder(tempRoot, "docs", "README.md")` on the expected side of an assertion. Use direct `Path` operations for primitives such as `Path.GetDirectoryName` above or when a test specifically exercises platform path semantics. See the [filesystem path policy](../../CONTRIBUTING.md#filesystem-paths).

## Policy failures

The existing xUnit policy test catches dynamic `Path.Join` and `Path.Combine` calls with path-like argument names in test code. The PR [repository path-policy verifier](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#repository-filesystem-path-policy) adds symbol-aware checking for production and test source. It checks resolved calls to `Path.Join` or `Path.Combine` directly, including literal-only calls, aliases, static imports, generated names, and paths built in expected-value assertions. For hand-built strings, it follows local assignments and copies within the same method to filesystem path parameters. Strings used only as URLs, display text, or file contents pass that check. The verifier compares changed occurrences against the PR merge base. See the [contributor policy](../../CONTRIBUTING.md#git-aware-pull-request-check) for the complete rule and local command.

Use `TestPathUtils.PathUnder` for full fixture paths, including expected full paths in assertions. Use `TestPathUtils.RelativePath` when a validated relative string is the intended result and no filesystem operation uses it directly. The relative helper does not establish containment beneath a root. Add the Testing project reference and `Using Include="ForgeTrust.AppSurface.Testing"` entry when a test project needs these helpers.

Preserve the root and every child segment when replacing a flagged expression. Pass each array entry and named segment to `PathUnder`. Use a manual rewrite when spans, side effects, or complex expressions cannot be safely separated. A missing helper reference is reported with the project setup needed to use the test helper.

Use direct `Path` operations for primitives such as temp-root lookup and filename extraction, or when a test specifically needs platform path semantics. A helper implementation may use the primitive it wraps. For authored relative links that must resolve `..` segments before a separate containment assertion, document that requirement and use a reviewed occurrence-specific exception. The [allowlist](./path-policy-allowlist.yml) requires an exact unique occurrence, category, and reason. Its current entries cover the [PathUnder implementation](./TestPathUtils.cs), which joins a validated relative value before checking containment, and the [RazorWire README link test](../../Web/ForgeTrust.RazorWire.IntegrationTests/RazorWireReadmeContractTests.cs), which resolves authored links using platform semantics before asserting containment. An unchanged occurrence may survive line movement. An edited expression, duplicate, copied call, or new filesystem use needs a fresh review and cannot inherit another occurrence’s exception.

Repository scans ignore generated build output, Git metadata, gstack artifacts, and local dependency cache copies such as `.pnpm-store` so restored tooling snapshots do not create unrelated policy failures.

## Keep test hosts and traits in step

Projects that opt in to [test sharding](../../guides/test-sharding.md) list host names in a `TestHosts`
property and assign tests with `[Trait("TestHost", "<name>")]`. `TestHostContract.FindProblems(declaredHosts, TestHostContract.ReadTestHosts(assembly))`
compares the two and returns one message per problem: a listed name no test uses, a trait value that is not
listed, a trait value that matches a listed name except for case (the test still runs in that host, but both
should use the same case), a duplicate or reserved (`default`) listed name, and a test that carries two host names
and would run in two hosts. It also reports a listed name `appsurface coverage run` would refuse. Names must start
with an ASCII letter or digit, contain 1 to 64 ASCII letters, digits, dots, underscores or hyphens, and cannot end
in a period or name a Windows device such as `CON`, `PRN`, `AUX`, `NUL`, `COM1`–`COM9` or `LPT1`–`LPT9`, even with
an extension. Duplicates and `default` are compared without regard to case.

`TestHostContract.FindCollectionProblems(assembly, processLocalCollections)` is a second check for xUnit test
collections. A collection stops its tests from running at the same time, but hosts are separate processes that run
at once. Splitting a collection across hosts is safe only when it guards state inside one process, such as static
fields, environment variables or the current directory. The check reports every split collection the project has
not named as process-local, and every named collection that is no longer split. Untagged classes count as the
`default` host.

```csharp
Assert.Empty(TestHostContract.FindCollectionProblems(typeof(TestHostContractTests).Assembly, ["CoverageGate process state"]));
```

Do not name a collection that guards files, ports or other machine-wide resources. Keep all of its classes in one
host instead.

The checks read xUnit attributes by type name, so this helper project still has no package references. They do
not decide how tests should be grouped; the guide covers when a host is worth adding.

Each sharded project runs both checks from one test with `TestHostContract.FindAllProblems`, which also reports a
project that declares no host. Use it instead of calling the two checks separately, so a check added later reaches
every project.

```csharp
Assert.Empty(TestHostContract.FindAllProblems(typeof(TestHostContractTests).Assembly, projectFile, ["CoverageGate process state"]));
```
[Contract implementation](TestHostContract.cs)
