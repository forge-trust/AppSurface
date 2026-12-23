using System.Diagnostics;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Coverage.NativeInventory;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Runs the fixed test selections owned by repository CI under EvidenceHost.</summary>
/// <remarks>
/// Independent native acceptance owns both projects. When a sibling job runs native coverage, only the difference
/// between the two filters belongs here. The caller must require both jobs. This producer never asserts
/// coverage or imports results from another run. Linux solution coverage already tests both projects.
/// </remarks>
/// <param name="id">The selected standalone, full or supplemental declaration.</param>
/// <param name="settings">The selected SDK, checkout and fresh output directory.</param>
/// <param name="command">The host's bounded command runner.</param>
/// <param name="candidate">The verified native package for lifecycle tests. Focused build checks do not need it.</param>
internal sealed class RepositoryTestProducer(string id, RepositoryCheckSettings settings,
    Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>> command, ValidationSettings? candidate = null) : IEvidenceProducer
{
    // The host owns the overall deadline. No individual SDK command can outlive that budget.
    private const int TimeoutSeconds = 40 * 60;

    /// <summary>Independent acceptance owns all lifecycle cases.</summary>
    internal const string AllId = "native-lifecycle";

    /// <summary>Coordinated acceptance owns only cases outside the native coverage filter.</summary>
    internal const string RemainingId = "native-lifecycle-remaining";

    /// <summary>Closed set of standalone CI test selections. Each uses one project on the current checkout.</summary>
    internal const string ConfigId = "config-contract";
    internal const string KeycloakId = "keycloak-theme";
    internal const string TransportId = "durable-transport";

    /// <summary>Project covered in full by both solution and some scoped routes.</summary>
    internal const string TransportProject = "tools/ForgeTrust.AppSurface.PackageIndex.Tests/ForgeTrust.AppSurface.PackageIndex.Tests.csproj";

    /// <inheritdoc />
    public string Id { get; } = id;

    /// <summary>One project and its exact VSTest filter, included in the plan digest and retained result.</summary>
    internal sealed record Suite(string Project, string Filter);

    private static readonly Dictionary<string, Suite> StandaloneSuites = new(StringComparer.Ordinal)
    {
        [ConfigId] = new("Config/ForgeTrust.AppSurface.Config.Testing.Tests/ForgeTrust.AppSurface.Config.Testing.Tests.csproj", ""),
        [KeycloakId] = new(NativeCoverageProducerInventory.KeycloakAdapterTestProject, ""),
        [TransportId] = new(TransportProject, "FullyQualifiedName~DurableTemplateWorkflowTransportTests"),
    };

    /// <summary>Only standalone suites can run through validate-tests without a native package plan.</summary>
    internal static bool IsStandalone(string id) => StandaloneSuites.ContainsKey(id);

    /// <summary>Identifies declarations added by the validator after it validates the checked-in policy.</summary>
    internal static bool IsProjectedTest(string id) => id is AllId or RemainingId || IsStandalone(id);

    /// <summary>Projects the selected test obligation into a profile.</summary>
    internal static EvidenceProfile AddTo(EvidenceProfile profile, string id)
    {
        var producer = Declaration(id);
        return profile with
        {
            Producers = [.. profile.Producers, producer],
            Obligations = [.. profile.Obligations, new(id + "-0", "repository-change",
                "Require the tests assigned to this lane to pass.", [id], producer.AssertionIds.Single())],
        };
    }

    /// <summary>Binds the immutable project and filter inventory to a distinct assertion for each selection.</summary>
    internal static EvidenceProducerDeclaration Declaration(string id) =>
        new(id, "native-validation", "1.0.0+" + EvidenceDigest.CanonicalSha256(Suites(id)), [],
            [$"lifecycle/{id}@1"], [new("result", "proof", "application/json", true, 1024 * 1024)], TimeoutSeconds);

    /// <summary>Resolves the exact ordered project and filter pairs used for both planning and execution.</summary>
    /// <param name="id">A standalone suite, all lifecycle tests, or those remaining after native coverage.</param>
    /// <exception cref="ArgumentException">The requested selection is unknown.</exception>
    internal static Suite[] Suites(string id)
    {
        if (StandaloneSuites.TryGetValue(id, out var standalone)) return [standalone];
        if (id is not (AllId or RemainingId)) throw new ArgumentException("Unknown lifecycle selection.", nameof(id));

        var projects = NativeCoverageTestInventory.ReadNativeProjects();
        var result = new List<Suite>();
        foreach (var name in new[] { "Aspire", "Cli" })
        {
            var project = projects.Single(path => Path.GetFileName(path) == $"ForgeTrust.AppSurface.{name}.Tests.csproj");
            var lane = "lifecycle-" + name.ToLowerInvariant();
            var filter = id == RemainingId
                ? NativeCoverageTestInventory.ReadRemainingFilter(lane)
                : NativeCoverageTestInventory.ReadFilter(lane);
            if (filter is not null) result.Add(new(project, filter));
        }
        ValidationProof.Require(result.Count is > 0 and <= RepositoryCheckSettings.CoverageParallelism, "lifecycle project inventory");
        return result.ToArray();
    }

    /// <summary>Builds shared outputs before launching either test host. Waits for both hosts, even on failure.</summary>
    public async ValueTask<EvidenceProducerResult> ProduceAsync(EvidenceProducerContext context, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var stage = "preparation";
        try
        {
            ValidationProof.Require(context.Artifacts is not null, "lifecycle artifact writer");
            var suites = Suites(Id);
            foreach (var suite in suites)
            {
                stage = "restore " + suite.Project;
                await RunAsync(["restore", suite.Project, "--locked-mode"], cancellationToken);
                stage = "build " + suite.Project;
                await RunAsync(["build", suite.Project, "--configuration", "Release", "--no-restore"], cancellationToken);
            }

            stage = "test";
            var results = await Task.WhenAll(suites.Select(suite => TestAsync(suite, cancellationToken)));
            var receipt = EvidenceCanonicalJson.Serialize(new { SourceCommit = candidate?.ExpectedSourceCommit, results });
            await context.Artifacts.WriteAsync("result", "proof/result.json", receipt, cancellationToken);
            return new(Id, EvidenceProducerOutcome.Passed, context.Producer.AssertionIds, ElapsedMilliseconds: timer.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (EvidenceHostBootstrap.IsNonFatalException(exception))
        {
            return new(Id, EvidenceProducerOutcome.Failed, [], $"Repository tests failed during {stage} ({exception.GetType().Name}).",
                ElapsedMilliseconds: timer.ElapsedMilliseconds);
        }
    }

    private async Task<Result> TestAsync(Suite suite, CancellationToken cancellationToken)
    {
        var directory = PathUtils.PathUnder(settings.OutputDirectory, Id, Path.GetFileNameWithoutExtension(suite.Project));
        ValidationProof.Require(!Path.Exists(directory), "fresh lifecycle reports");
        Directory.CreateDirectory(directory);
        var report = PathUtils.PathUnder(directory, "junit-lifecycle.xml");
        string[] filter = suite.Filter.Length == 0 ? [] : ["--filter", suite.Filter];
        var elapsed = await RunAsync(["test", suite.Project, "--configuration", "Release", "--no-build",
            .. filter, $"--logger:junit;LogFilePath={report}"], cancellationToken);
        var cases = ValidationProof.ReadJUnitReports(directory, 1, cancellationToken);
        var skipped = cases.Where(test => test.Element("skipped") is not null).ToArray();
        ValidationProof.Require(cases.Count > skipped.Length && cases.All(test =>
            test.Element("failure") is null && test.Element("error") is null), "nonempty passing lifecycle report");
        // The Keycloak project contains conditional facts for both macOS and Linux ARM64.
        if (Id != KeycloakId && skipped.Length > 0)
        {
            ValidationProof.Require(Path.GetFileName(suite.Project) == "ForgeTrust.AppSurface.Cli.Tests.csproj"
                && skipped.All(test => IsExpectedPlatformSkip((string?)test.Attribute("classname"),
                    (string?)test.Attribute("name"), OperatingSystem.IsWindows())), "unexpected skipped test");
        }
        return new(suite, cases.Count - skipped.Length, skipped.Length, elapsed, await ValidationProof.HashAsync(report, cancellationToken));
    }

    /// <summary>Recognizes only named CLI facts that cannot run on the current lifecycle platform.</summary>
    /// <param name="className">Fully qualified JUnit class name.</param>
    /// <param name="name">Exact JUnit case name. Missing or unfamiliar names must fail verification.</param>
    /// <param name="isWindows">True for the Windows lane, false for Linux or macOS.</param>
    internal static bool IsExpectedPlatformSkip(string? className, string? name, bool isWindows) =>
        (className, name) switch
        {
            ("ForgeTrust.AppSurface.Cli.Tests.EvidenceProducerIdentityTests",
                "GitFixtureCleanup_RetriesAWindowsSharingViolation") or
            ("ForgeTrust.AppSurface.Cli.Tests.EvidenceReceiptSettlementProcessTests",
                "WaitForJsonAsync_WaitsForExclusiveWindowsHandleToRelease") => !isWindows,
            ("ForgeTrust.AppSurface.Cli.Tests.EvidenceProducerIdentityTests",
                "BuildAsync_ShouldReadRepositoryPathsContainingEmbeddedNewlines") or
            ("ForgeTrust.AppSurface.Cli.Tests.CoverageFanInSolutionCoverageProducerTests",
                "CollectAsync_RejectsCanonicalReportThroughLinkedProjectDirectory" or
                "CollectAsync_RejectsLinkedCanonicalRawReport") => isWindows,
            _ => false,
        };

    private async Task<long> RunAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var environment = new Dictionary<string, string>(settings.CommandEnvironment)
        {
            ["MSBUILDDISABLENODEREUSE"] = "1",
        };
        if (candidate is not null) environment["APPSURFACE_TAMPER_TEST_PACKAGE"] = candidate.PackagePath;
        var request = new EvidenceCommandRequest(settings.DotnetPath, arguments, settings.RepositoryRoot, TimeSpan.FromSeconds(TimeoutSeconds))
        { Environment = environment };
        var result = await command(request, cancellationToken);
        if (result.ExitCode != 0)
        {
            ValidationConsole.Out.WriteLine($"{arguments[0]} {arguments[1]} failed ({result.ExitCode}).");
            throw new InvalidOperationException("Repository test command failed.");
        }
        return result.ElapsedMilliseconds;
    }

    private sealed record Result(Suite Suite, int Passed, int Skipped, long ElapsedMilliseconds, string ReportSha256);
}
