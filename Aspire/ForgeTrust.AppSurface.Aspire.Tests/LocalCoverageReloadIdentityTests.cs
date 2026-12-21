using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using static ForgeTrust.AppSurface.Aspire.Tests.LocalEvidenceTestRepository;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class LocalCoverageReloadIdentityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("local-coverage-reload-identity-").FullName;

    private Task<LocalEvidenceTestRepository> CreateFixtureAsync() =>
        LocalEvidenceTestRepository.CreateAsync(TestPathUtils.PathUnder(_root, Guid.NewGuid().ToString("N")));

    public void Dispose() => NativeEvidenceTestDirectory.Delete(_root);

    [Fact]
    public async Task CoverageIdentity_UsesScopedProjectsAndTheirConfigurationAndRejectsUnsafeInputs()
    {
        var fixture = await CreateFixtureAsync();
        var scope = new EvidenceCoverageScope(["Tests/Fixture.Tests.csproj"], [new("src/**", "Fixture")]);
        var producer = ScopedCoverageProducer.Declaration("scoped-fixture", scope) with
        {
            CoverageExecution = new("Release"),
        };
        var profile = new EvidenceProfile("scoped", EvidenceProfileScope.Targeted, [], [producer], []);
        var settlement = new RepositoryCommandSettlement();
        var calls = 0;
        var dotnet = DotnetHost.Resolve(null);
        var sdkBasePath = await GetSdkBasePathAsync(dotnet, fixture.Root);
        Task<EvidenceCommandResult> Evaluate(EvidenceCommandRequest request, CancellationToken token)
        {
            calls++;
            Assert.Contains("-property:Configuration=Release", request.Arguments);
            Assert.Contains(request.Arguments[1], new[]
            {
                TestPathUtils.PathUnder(fixture.Root, "Tests", "Fixture.Tests.csproj"),
                TestPathUtils.PathUnder(fixture.Root, "Tests", "Other.Tests.csproj"),
            });
            return Task.FromResult(fixture.Evaluate(request));
        }

        var original = await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement, Evaluate,
            CancellationToken.None, sdkBasePath);
        Assert.NotNull(original);
        Assert.True(calls > 0);
        var initialCalls = calls;

        // Scoped execution selects explicit projects even when they are outside the solution.
        var outsideSolution = profile with
        {
            Producers = [producer with { CoverageScope = scope with { Projects = ["Tests/Other.Tests.csproj"] } }],
        };
        Assert.NotNull(await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, outsideSolution, settlement, Evaluate,
            CancellationToken.None, sdkBasePath));
        Assert.Equal(initialCalls + 1, calls);

        var missingProject = profile with
        {
            Producers = [producer with { CoverageScope = scope with { Projects = ["Tests/Missing.Tests.csproj"] } }],
        };
        Assert.Null(await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, missingProject, settlement, Evaluate,
            CancellationToken.None, sdkBasePath));
        Assert.Equal(initialCalls + 1, calls);

        var external = TestPathUtils.PathUnder(_root, "external.runsettings");
        await File.WriteAllTextAsync(external, Settings("true"));
        var unsafeIdentity = await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement,
            (_, _) => Task.FromResult(EvaluationResult("Release", "net10.0", external)), CancellationToken.None, sdkBasePath);
        Assert.Null(unsafeIdentity);

        var undeclared = TestPathUtils.PathUnder(fixture.Root, ".git", "private.runsettings");
        await File.WriteAllTextAsync(undeclared, Settings("false"));
        Assert.Null(await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement,
            (_, _) => Task.FromResult(EvaluationResult("Release", "net10.0", undeclared)), CancellationToken.None, sdkBasePath));

        var missing = TestPathUtils.PathUnder(fixture.Root, "Tests", "missing.runsettings");
        Assert.Null(await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement,
            (_, _) => Task.FromResult(EvaluationResult("Release", "net10.0", missing)), CancellationToken.None, sdkBasePath));
    }

    [Fact]
    public async Task CoverageIdentity_BindsSettingsBytesConfigurationAndSolutionSelectionIndependently()
    {
        var fixture = await CreateFixtureAsync();
        await fixture.ChangeAsync("Tests/policy.runsettings", Settings("true"));
        var solution = new EvidenceProfile("solution", EvidenceProfileScope.Targeted, [],
            [EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.SolutionCoverageId)], []);
        var scope = new EvidenceCoverageScope(["Tests/Fixture.Tests.csproj"], [new("src/**", "Fixture")]);
        var scoped = new EvidenceProfile("scoped", EvidenceProfileScope.Targeted, [],
            [ScopedCoverageProducer.Declaration("scoped-fixture", scope)], []);
        var settlement = new RepositoryCommandSettlement();
        var dotnet = DotnetHost.Resolve(null);
        var sdkBasePath = await GetSdkBasePathAsync(dotnet, fixture.Root);
        Task<EvidenceCommandResult> Evaluate(EvidenceCommandRequest request, CancellationToken _) =>
            Task.FromResult(fixture.Evaluate(request));
        Task<string?> Capture(EvidenceProfile profile) =>
            LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement, Evaluate, CancellationToken.None, sdkBasePath);

        var initial = await Capture(solution);
        var scopedInitial = await Capture(scoped);
        Assert.NotNull(initial);
        Assert.NotNull(scopedInitial);
        Assert.NotEqual(initial, scopedInitial); // Release solution and default Debug scoped execution.
        Assert.Equal(initial, await Capture(solution));

        await fixture.ChangeAsync("Tests/policy.runsettings", Settings("false"));
        var changed = await Capture(solution);
        Assert.NotNull(changed);
        Assert.NotEqual(initial, changed);
        await fixture.ChangeAsync("Tests/policy.runsettings", Settings("true"));
        Assert.Equal(initial, await Capture(solution));

        await fixture.ChangeAsync("ForgeTrust.AppSurface.slnx",
            "<Solution><Project Path=\"Tests/Fixture.Tests.csproj\" /><Project Path=\"Tests/Other.Tests.csproj\" /></Solution>");
        Assert.NotEqual(initial, await Capture(solution));
        Assert.Equal(scopedInitial, await Capture(scoped));
    }

    [Fact]
    public void ProducerCatalog_OnlyKnownProducerShapesCanReuseALocalArchive()
    {
        var profile = new EvidenceProfile("coverage", EvidenceProfileScope.Targeted, [], [], []);
        foreach (var id in new[]
        {
            EvidenceProducerCatalog.SolutionCoverageId,
            EvidenceProducerCatalog.PackageChecksId,
            EvidenceProducerCatalog.PackedStorageId,
            EvidenceProducerCatalog.InstalledConsumerId,
        })
        {
            var producer = EvidenceProducerCatalog.Declaration(id);
            Assert.True(EvidenceProducerCatalog.AllowsLocalArchiveReuse(profile with { Producers = [producer] }));
            Assert.False(EvidenceProducerCatalog.AllowsLocalArchiveReuse(profile with
            {
                Producers = [producer with { Kind = "unknown" }],
            }));
        }

        var unknown = new EvidenceProducerDeclaration("custom", "repository-validation", "1", [], [], [], 60);
        Assert.False(EvidenceProducerCatalog.AllowsLocalArchiveReuse(profile with { Producers = [unknown] }));
    }

    [Fact]
    public void CoverageIdentity_SdkOverridesMustResolveToTheSelectedSdk()
    {
        var sdk = TestPathUtils.PathUnder(_root, "sdk");
        var msbuild = TestPathUtils.PathUnder(sdk, "MSBuild.dll");
        var sdks = TestPathUtils.PathUnder(sdk, "Sdks");
        Assert.True(LocalCoverageReloadIdentity.HasSafeSdkEnvironment(null, new Dictionary<string, string?>()));
        Assert.True(LocalCoverageReloadIdentity.HasSafeSdkEnvironment(sdk, new Dictionary<string, string?>
        {
            ["Path"] = "unrelated",
            ["msbuild_exe_path"] = msbuild,
            ["MSBuildSDKsPath"] = sdks,
        }));

        foreach (var name in new[] { "MSBUILDENABLEALLPROPERTYFUNCTIONS", "msbuildadditionalSdkresolversfolder" })
        {
            Assert.False(LocalCoverageReloadIdentity.HasSafeSdkEnvironment(sdk,
                new Dictionary<string, string?> { [name] = "" }));
        }

        foreach (var name in new[] { "MSBUILD_EXE_PATH", "MSBuildSDKsPath" })
        {
            var expected = name == "MSBUILD_EXE_PATH" ? msbuild : sdks;
            Assert.False(LocalCoverageReloadIdentity.HasSafeSdkEnvironment(null,
                new Dictionary<string, string?> { [name] = expected }));
            foreach (var value in new string?[] { null, "", "relative", TestPathUtils.PathUnder(_root, "other-sdk") })
            {
                Assert.False(LocalCoverageReloadIdentity.HasSafeSdkEnvironment(sdk,
                    new Dictionary<string, string?> { [name] = value }));
            }
        }
    }

    [Fact]
    public async Task CoverageIdentity_RejectsUnsupportedProfilesAndInvalidSelectionsBeforeProbing()
    {
        var fixture = await CreateFixtureAsync();
        var dotnet = DotnetHost.Resolve(null);
        var sdk = await GetSdkBasePathAsync(dotnet, fixture.Root);
        var settlement = new RepositoryCommandSettlement();
        var solution = EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.SolutionCoverageId);
        var scope = new EvidenceCoverageScope(["Tests/Fixture.Tests.csproj"], [new("src/**", "Fixture")]);
        var scoped = ScopedCoverageProducer.Declaration("scoped-fixture", scope);
        var profile = new EvidenceProfile("coverage", EvidenceProfileScope.Targeted, [], [solution], []);
        Task<EvidenceCommandResult> Unexpected(EvidenceCommandRequest _, CancellationToken __) =>
            throw new Xunit.Sdk.XunitException("An invalid selection must not probe.");
        Task<string?> Capture(EvidenceProfile selection, string? root = null, string? host = null) =>
            LocalCoverageReloadIdentity.CaptureAsync(root ?? fixture.Root, host ?? dotnet, selection, settlement,
                Unexpected, CancellationToken.None, sdk);

        Assert.Null(await Capture(profile, root: "relative"));
        Assert.Null(await Capture(profile, host: "dotnet"));
        Assert.Null(await Capture(profile, root: TestPathUtils.PathUnder(fixture.Root, "Tests")));
        Assert.Null(await Capture(profile with { Producers = [] }));
        Assert.Null(await Capture(profile with { Producers = [solution with { Kind = "unknown" }] }));
        Assert.Null(await Capture(profile with { Producers = [scoped with { CoverageScope = scope with { Projects = [] } }] }));
        Assert.Null(await Capture(profile with
        {
            Producers = [scoped with { CoverageScope = scope with { Projects = ["Tests/Fixture.Tests.csproj", "tests/fixture.tests.csproj"] } }],
        }));
        Assert.Null(await Capture(profile with
        {
            Producers = [scoped with { CoverageScope = scope with { Projects = ["../Fixture.Tests.csproj"] } }],
        }));
    }

    [Fact]
    public async Task CoverageIdentity_RejectsFailedAmbiguousAndChangingSolutionListings()
    {
        var fixture = await CreateFixtureAsync();
        var dotnet = DotnetHost.Resolve(null);
        var sdk = await GetSdkBasePathAsync(dotnet, fixture.Root);
        var profile = new EvidenceProfile("solution", EvidenceProfileScope.Targeted, [],
            [EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.SolutionCoverageId)], []);
        var settlement = new RepositoryCommandSettlement();
        var valid = fixture.Evaluate(new EvidenceCommandRequest(dotnet,
            ["sln", TestPathUtils.PathUnder(fixture.Root, "ForgeTrust.AppSurface.slnx"), "list"],
            fixture.Root, TimeSpan.FromSeconds(15)));
        var tooMany = string.Join('\n', Enumerable.Range(0, 1025).Select(i => $"Tests/P{i}.Tests.csproj"));
        foreach (var response in new[]
        {
            valid with { ExitCode = 1 },
            valid with { OutputTruncated = true },
            valid with { StandardError = "warning" },
            valid with { StandardOutput = "Project(s)\nTests/Library.csproj" },
            valid with { StandardOutput = "Tests/Fixture.Tests.csproj\nTests/fixture.Tests.csproj" },
            valid with { StandardOutput = "../Bad.Tests.csproj" },
            valid with { StandardOutput = tooMany },
        })
        {
            var calls = 0;
            var identity = await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement,
                (request, _) =>
                {
                    calls++;
                    Assert.Equal("sln", request.Arguments[0]);
                    return Task.FromResult(response);
                }, CancellationToken.None, sdk);
            Assert.Null(identity);
            Assert.Equal(1, calls);
        }

        var changed = await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement,
            async (request, _) =>
            {
                Assert.Equal("sln", request.Arguments[0]);
                await fixture.ChangeAsync("ForgeTrust.AppSurface.slnx", "<Solution />");
                return valid;
            }, CancellationToken.None, sdk);
        Assert.Null(changed);
    }

    [Fact]
    public async Task CoverageIdentity_FailedEvaluationsAndRecoverableExceptionsRequireAMiss()
    {
        var fixture = await CreateFixtureAsync();
        var dotnet = DotnetHost.Resolve(null);
        var sdk = await GetSdkBasePathAsync(dotnet, fixture.Root);
        var scope = new EvidenceCoverageScope(["Tests/Fixture.Tests.csproj"], [new("src/**", "Fixture")]);
        var profile = new EvidenceProfile("scoped", EvidenceProfileScope.Targeted, [],
            [ScopedCoverageProducer.Declaration("scoped-fixture", scope)], []);
        var valid = EvaluationResult("Debug", "net10.0");
        foreach (var response in new[]
        {
            valid with { ExitCode = 1 },
            valid with { OutputTruncated = true },
            valid with { StandardError = "warning" },
            valid with { StandardOutput = "" },
            valid with { StandardOutput = "{" },
            valid with { StandardOutput = "{}" },
            EvaluationResult("Release", "net10.0"),
        })
        {
            Assert.Null(await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile,
                new RepositoryCommandSettlement(), (request, _) =>
                {
                    Assert.Equal("msbuild", request.Arguments[0]);
                    Assert.Contains("-property:Configuration=Debug", request.Arguments);
                    return Task.FromResult(response);
                }, CancellationToken.None, sdk));
        }

        foreach (var failure in new Exception[]
        {
            new IOException("unavailable"),
            new UnauthorizedAccessException("unavailable"),
            new ArgumentException("unavailable"),
            new InvalidOperationException("unavailable"),
            new NotSupportedException("unavailable"),
            new EvidenceCommandException("start_failed", "unavailable"),
        })
        {
            Assert.Null(await LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile,
                new RepositoryCommandSettlement(), (_, _) => Task.FromException<EvidenceCommandResult>(failure),
                CancellationToken.None, sdk));
        }

        var unexpected = new FormatException("unexpected");
        var propagated = await Assert.ThrowsAsync<FormatException>(() =>
            LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, new RepositoryCommandSettlement(),
                (request, _) =>
                {
                    Assert.Equal(dotnet, request.FileName);
                    Assert.Equal(fixture.Root, request.WorkingDirectory);
                    Assert.Equal(TimeSpan.FromSeconds(15), request.Timeout);
                    Assert.Equal(32 * 1024, request.MaximumOutputBytes);
                    Assert.Equal(new[]
                    {
                        "msbuild", TestPathUtils.PathUnder(fixture.Root, "Tests", "Fixture.Tests.csproj"),
                        "-getProperty:Configuration,TargetFramework,TargetFrameworks,VSTestSetting,RunSettingsFilePath,VSTestCLIRunSettings",
                        "-property:Configuration=Debug", "-nologo",
                    }, request.Arguments);
                    return Task.FromException<EvidenceCommandResult>(unexpected);
                }, CancellationToken.None, sdk));
        Assert.Same(unexpected, propagated);
    }

    [Fact]
    public async Task CoverageIdentity_CancellationAndUnconfirmedCleanupPropagate()
    {
        var fixture = await CreateFixtureAsync();
        var dotnet = DotnetHost.Resolve(null);
        var sdk = await GetSdkBasePathAsync(dotnet, fixture.Root);
        var scope = new EvidenceCoverageScope(["Tests/Fixture.Tests.csproj"], [new("src/**", "Fixture")]);
        var profile = new EvidenceProfile("scoped", EvidenceProfileScope.Targeted, [],
            [ScopedCoverageProducer.Declaration("scoped-fixture", scope)], []);
        var settlement = new RepositoryCommandSettlement();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Task<EvidenceCommandResult> Unexpected(EvidenceCommandRequest _, CancellationToken __) =>
            throw new Xunit.Sdk.XunitException("A cancelled capture must not probe.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement, Unexpected, cancelled.Token, sdk));

        using var duringProbe = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement, (_, token) =>
            {
                duringProbe.Cancel();
                token.ThrowIfCancellationRequested();
                throw new Xunit.Sdk.XunitException("The probe must observe cancellation.");
            }, duringProbe.Token, sdk));

        var failure = new EvidenceCommandException(EvidenceCommandException.CleanupFailedCode, "cleanup unconfirmed");
        var actual = await Assert.ThrowsAsync<EvidenceCommandException>(() =>
            LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile, settlement,
                (_, _) => Task.FromException<EvidenceCommandResult>(failure), CancellationToken.None, sdk));
        Assert.Same(failure, actual);
        Assert.True(settlement.HasUnconfirmedCleanup);
    }

    [Fact]
    public async Task CoverageIdentity_RejectsLinkedSolutionAndProjectInputs()
    {
        var fixture = await CreateFixtureAsync();
        var dotnet = DotnetHost.Resolve(null);
        var sdk = await GetSdkBasePathAsync(dotnet, fixture.Root);
        var scope = new EvidenceCoverageScope(["Tests/Fixture.Tests.csproj"], [new("src/**", "Fixture")]);
        var profile = new EvidenceProfile("scoped", EvidenceProfileScope.Targeted, [],
            [ScopedCoverageProducer.Declaration("scoped-fixture", scope)], []);
        Task<EvidenceCommandResult> Unexpected(EvidenceCommandRequest _, CancellationToken __) =>
            throw new Xunit.Sdk.XunitException("Linked inputs must not be evaluated.");
        Task<string?> Capture() => LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile,
            new RepositoryCommandSettlement(), Unexpected, CancellationToken.None, sdk);

        var solution = TestPathUtils.PathUnder(fixture.Root, "ForgeTrust.AppSurface.slnx");
        var savedSolution = TestPathUtils.PathUnder(_root, "saved.slnx");
        File.Copy(solution, savedSolution);
        File.Delete(solution);
        try
        {
            File.CreateSymbolicLink(solution, savedSolution);
        }
        catch (Exception exception) when (OperatingSystem.IsWindows() && exception is IOException or UnauthorizedAccessException)
        {
            return; // Windows can deny creation of symbolic links to the test account.
        }
        Assert.Null(await Capture());

        File.Delete(solution);
        File.Copy(savedSolution, solution);
        var project = TestPathUtils.PathUnder(fixture.Root, "Tests", "Fixture.Tests.csproj");
        var other = TestPathUtils.PathUnder(fixture.Root, "Tests", "Other.Tests.csproj");
        File.Delete(project);
        File.CreateSymbolicLink(project, other);
        Assert.Null(await Capture());
    }

    [Fact]
    public async Task CoverageIdentity_RealSdkEvaluatesSelectedFrameworksWithoutBuilding()
    {
        var fixture = await CreateFixtureAsync();
        await fixture.ChangeAsync("Tests/Fixture.Tests.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>"
            + "<TargetFrameworks>net10.0;net9.0</TargetFrameworks>"
            + "<IsTestProject>true</IsTestProject>"
            + "<RunSettingsFilePath>$(MSBuildProjectDirectory)/policy.runsettings</RunSettingsFilePath>"
            + "</PropertyGroup></Project>");
        await fixture.ChangeAsync("Tests/policy.runsettings", Settings("true"));
        var dotnet = DotnetHost.Resolve(null);
        var sdk = await GetSdkBasePathAsync(dotnet, fixture.Root);
        var profile = new EvidenceProfile("solution", EvidenceProfileScope.Targeted, [],
            [EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.SolutionCoverageId)], []);
        Task<string?> Capture() => LocalCoverageReloadIdentity.CaptureAsync(fixture.Root, dotnet, profile,
            new RepositoryCommandSettlement(), null, CancellationToken.None, sdk);

        var original = await Capture();
        Assert.NotNull(original);
        Assert.Equal(original, await Capture());
        await fixture.ChangeAsync("Tests/policy.runsettings", Settings("false"));
        var changed = await Capture();
        Assert.NotNull(changed);
        Assert.NotEqual(original, changed);
        Assert.False(Directory.Exists(TestPathUtils.PathUnder(fixture.Root, "Tests", "obj")));
        Assert.False(Directory.Exists(TestPathUtils.PathUnder(fixture.Root, "Tests", "bin")));
    }
}
