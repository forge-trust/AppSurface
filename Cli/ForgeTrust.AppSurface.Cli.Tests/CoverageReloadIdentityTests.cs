using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using static ForgeTrust.AppSurface.Cli.Tests.CoverageRunSettingsFixture;
using Source = ForgeTrust.AppSurface.Evidence.Coverage.TestConfigurationReload.Source;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Checks the shared evaluation-only probe used by coverage evidence reuse.</summary>
public sealed class CoverageReloadIdentityTests
{
    private const string Project = "tests/Probe.csproj";
    private const string DotNet = TestConfigurationReload.DotNetKey;
    private const string Web = TestConfigurationReload.AspNetCoreKey;
    private static readonly string[] Properties =
    [
        "Configuration", "TargetFramework", "TargetFrameworks", "VSTestSetting", "RunSettingsFilePath",
        "VSTestCLIRunSettings"
    ];

    [Fact]
    public void SolutionSelection_NormalizesSdkPathsAndRejectsAliasesAcrossPlatforms()
    {
        const string listing = "Project(s)\r\nLibrary.csproj\n sample\\Z.Tests.csproj \r\nsample/A.IntegrationTests.CSPROJ\n";
        var projects = CoverageReloadIdentity.ReadSolutionTestProjects(listing);
        Assert.NotNull(projects);
        Assert.Equal(["sample/A.IntegrationTests.CSPROJ", "sample/Z.Tests.csproj"], projects);
        Assert.Null(CoverageReloadIdentity.ReadSolutionTestProjects(listing + "SAMPLE/Z.Tests.csproj"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("net10.0")]
    public void QueryArguments_RequestOnlyEvaluationForTheSelectedConfiguration(string? framework)
    {
        using var fixture = new ProbeFixture();
        var project = TestPathUtils.PathUnder(fixture.Root, "tests with spaces", "Probe.csproj");
        var arguments = CoverageReloadIdentity.QueryArguments(project, framework, "Release");

        Assert.Equal("msbuild", arguments[0]);
        Assert.Contains(project, arguments);
        Assert.Contains("-property:Configuration=Release", arguments);
        Assert.Equal(framework is not null, arguments.Any(a => a.StartsWith("-property:TargetFramework=", StringComparison.Ordinal)));
        if (framework is not null) Assert.Contains("-property:TargetFramework=" + framework, arguments);
        var requested = arguments.Where(a => a.StartsWith("-getProperty:", StringComparison.Ordinal))
            .SelectMany(a => a["-getProperty:".Length..].Split(',')).ToArray();
        Assert.Equal(Properties.Order(StringComparer.Ordinal), requested.Order(StringComparer.Ordinal));
        Assert.All(arguments.Skip(1), a => Assert.True(a == project || a == "-nologo" || a == "-property:Configuration=Release"
            || a == "-property:TargetFramework=" + framework && framework is not null
            || a.StartsWith("-getProperty:", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("net9.0;net10.0")]
    [InlineData("net9.0;net10.0;")]
    public async Task Capture_MultiTargetUsesOnlyInnerSettingsAndFreezesCanonicalChoicesAndBytes(string frameworks)
    {
        using var fixture = new ProbeFixture();
        var first = Settings(DotNet, "true");
        var second = Settings(Web, "false");
        fixture.Write("tests/profiles/first.runsettings", first);
        fixture.Write("tests/profiles/second.runsettings", second);
        var calls = new ConcurrentQueue<(string Path, string? Framework)>();
        var projects = new[] { Project };
        Task<string?> Evaluate(string path, string? framework, CancellationToken token)
        {
            calls.Enqueue((path, framework));
            Assert.Equal(fixture.ProjectPath, path);
            return Task.FromResult<string?>(framework switch
            {
                null => Evaluation("Release", "", frameworks, "missing-outer.runsettings", "missing-default.runsettings"),
                "net9.0" => Evaluation("Release", framework, "net9.0;net10.0", "profiles/first.runsettings", "missing.runsettings"),
                "net10.0" => Evaluation("Release", framework, "net9.0;net10.0", "", "profiles/second.runsettings"),
                _ => throw new InvalidOperationException("Unexpected framework.")
            });
        }

        var result = await fixture.Capture(Evaluate, projects, "Release");
        Assert.NotNull(result);
        Assert.Equal([Project], projects);
        Assert.Equal(new string?[] { null, "net10.0", "net9.0" },
            calls.Select(c => c.Framework).Order(StringComparer.Ordinal));
        Assert.All(calls, c => Assert.Equal(fixture.ProjectPath, c.Path));
        var snapshot = Assert.Single(result!.Projects);
        Assert.Equal(Project, snapshot.Project);
        Assert.Equal(Source.Default, snapshot.Invocation.Origin);
        Assert.False(snapshot.Invocation.Enabled);
        Assert.Equal(["net10.0", "net9.0"], snapshot.Targets.Select(t => t.Framework));
        AssertTarget(snapshot, "net9.0", Source.DotNet, true, "tests/profiles/first.runsettings", first);
        AssertTarget(snapshot, "net10.0", Source.AspNetCore, false, "tests/profiles/second.runsettings", second);
        var expectedProjectDigest = ExpectedSnapshotDigest(Project, "Default", false,
            ("net10.0", "AspNetCore", false, "tests/profiles/second.runsettings", Hash(second)),
            ("net9.0", "DotNet", true, "tests/profiles/first.runsettings", Hash(first)));
        Assert.Equal(expectedProjectDigest, snapshot.ReuseDigest);
        Assert.Equal(Hash(JsonSerializer.Serialize(new { version = 1, projects = new[] { expectedProjectDigest } })), result.Digest);

        var repeated = await fixture.Capture(Evaluate, projects, "Release");
        Assert.Equal(result.Digest, repeated!.Digest);
    }

    [Theory]
    [InlineData(null, null, "Default", false)]
    [InlineData(null, "true", "AspNetCore", true)]
    [InlineData("false", "true", "DotNet", false)]
    [InlineData("true", "false", "DotNet", true)]
    public async Task Capture_SingleTargetUsesInheritedPrefixesWithoutChangingTheEnvironment(
        string? dotNet, string? web, string origin, bool enabled)
    {
        using var fixture = new ProbeFixture();
        var bytes = Settings("SIBLING", "kept");
        fixture.Write("tests/profile.runsettings", bytes);
        var environment = new Dictionary<string, string?> { [DotNet] = dotNet, [Web] = web };
        var queried = new ConcurrentBag<string>();
        string? ReadEnvironment(string name)
        {
            queried.Add(name);
            return environment.GetValueOrDefault(name);
        }

        var result = await fixture.Capture((_, framework, _) => Task.FromResult<string?>(
            Evaluation(framework: framework ?? "net10.0", settings: "profile.runsettings")), environment: ReadEnvironment);

        var snapshot = Assert.Single(result!.Projects);
        Assert.Equal(origin, snapshot.Invocation.Origin.ToString());
        Assert.Equal(enabled, snapshot.Invocation.Enabled);
        AssertTarget(snapshot, "net10.0", Enum.Parse<Source>(origin), enabled, "tests/profile.runsettings", bytes);
        Assert.Contains(DotNet, queried);
        Assert.Contains(Web, queried);
        Assert.Equal(dotNet, environment[DotNet]);
        Assert.Equal(web, environment[Web]);
        Assert.Equal(bytes, File.ReadAllText(TestPathUtils.PathUnder(fixture.Root, "tests", "profile.runsettings")));
    }

    [Theory]
    [InlineData("false", "true", DotNet, "true", "DotNet", true)]
    [InlineData("false", null, Web, "true", "DotNet", false)]
    [InlineData(null, "true", DotNet, "false", "DotNet", false)]
    [InlineData(null, "false", Web, "true", "AspNetCore", true)]
    public async Task Capture_ResolvesBothPrefixesBeforeApplyingPrecedence(
        string? dotNet, string? web, string key, string value, string origin, bool enabled)
    {
        using var fixture = new ProbeFixture();
        var bytes = Settings(key, value);
        fixture.Write("tests/profile.runsettings", bytes);
        var environment = new Dictionary<string, string?> { [DotNet] = dotNet, [Web] = web };
        var result = await fixture.Capture((_, framework, _) => Task.FromResult<string?>(
            Evaluation(framework: framework ?? "net10.0", settings: "profile.runsettings")), environment: environment.GetValueOrDefault);

        var snapshot = Assert.Single(result!.Projects);
        Assert.Equal(TestConfigurationReload.Resolve(null, dotNet, web), snapshot.Invocation);
        AssertTarget(snapshot, "net10.0", Enum.Parse<Source>(origin), enabled, "tests/profile.runsettings", bytes);
    }

    [Fact]
    public async Task Capture_ProfileOverridesAndByteDriftChangeIdentityEvenWhenChoiceStaysTheSame()
    {
        using var fixture = new ProbeFixture();
        var original = Settings(DotNet, "true");
        var edited = Settings(DotNet, "true", "<!-- revised -->");
        var disabled = Settings(DotNet, "false");
        fixture.Write("tests/profile.runsettings", original);
        fixture.Write("tests/alternate.runsettings", original);
        fixture.Write("tests/release.runsettings", disabled);
        string? selected = "profile.runsettings";
        var configuration = "Debug";
        Task<string?> Evaluate(string _, string? framework, CancellationToken __) => Task.FromResult<string?>(
            Evaluation(configuration: configuration,
                framework: framework ?? "net10.0", vstest: selected ?? "", settings: "missing.runsettings"));

        var first = await fixture.Capture(Evaluate);
        fixture.Write("tests/profile.runsettings", edited);
        var changed = await fixture.Capture(Evaluate);
        AssertTarget(Assert.Single(first!.Projects), "net10.0", Source.DotNet, true, "tests/profile.runsettings", original);
        AssertTarget(Assert.Single(changed!.Projects), "net10.0", Source.DotNet, true, "tests/profile.runsettings", edited);
        Assert.NotEqual(first.Digest, changed.Digest);

        fixture.Write("tests/profile.runsettings", disabled);
        var off = await fixture.Capture(Evaluate);
        AssertTarget(Assert.Single(off!.Projects), "net10.0", Source.DotNet, false, "tests/profile.runsettings", disabled);
        Assert.NotEqual(changed.Digest, off.Digest);
        fixture.Write("tests/profile.runsettings", original);
        var restored = await fixture.Capture(Evaluate);
        Assert.Equal(first.Digest, restored!.Digest);

        selected = "alternate.runsettings";
        var alternate = await fixture.Capture(Evaluate);
        AssertTarget(Assert.Single(alternate!.Projects), "net10.0", Source.DotNet, true, "tests/alternate.runsettings", original);
        Assert.NotEqual(first.Digest, alternate.Digest);

        selected = "release.runsettings";
        configuration = "Release";
        var release = await fixture.Capture(Evaluate, configuration: "Release");
        AssertTarget(Assert.Single(release!.Projects), "net10.0", Source.DotNet, false, "tests/release.runsettings", disabled);
        Assert.NotEqual(changed.Digest, release.Digest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Capture_RelativePropertiesHashTheProjectFileAndBindOnlyTheSameInput(bool vstest)
    {
        using var fixture = new ProbeFixture();
        var projectBytes = Settings(DotNet, "true");
        var invocationBytes = Settings(DotNet, "true", "<!-- invocation -->");
        fixture.Write("tests/profile.runsettings", projectBytes);
        fixture.Write("launch/profile.runsettings", invocationBytes);
        var workingDirectory = TestPathUtils.PathUnder(fixture.Root, "launch");
        var json = vstest ? Evaluation(vstest: "profile.runsettings") : Evaluation(settings: "profile.runsettings");

        Task<CoverageReloadIdentity?> Capture() => CoverageReloadIdentity.CaptureAsync(fixture.Root, workingDirectory, [Project], "Debug",
            fixture.Declared.Contains, (_, _, _) => Task.FromResult<string?>(json), CancellationToken.None, _ => null);
        var identity = Assert.IsType<CoverageReloadIdentity>(await Capture());
        AssertTarget(Assert.Single(identity.Projects), "net10.0", Source.DotNet, true, "tests/profile.runsettings", projectBytes);

        var project = new CoverageRunProject(Project, fixture.ProjectPath, "probe", false) { InvocationDirectory = workingDirectory };
        IReadOnlyDictionary<string, CoverageReloadPlan> Preflight(string[] arguments)
        {
            var target = CoverageReloadSettings.Resolve(project, "net10.0", json, "Debug", arguments, null, null);
            return new Dictionary<string, CoverageReloadPlan>
            {
                [project.FullPath] = new(new TestReloadSnapshot(Project, TestConfigurationReload.Resolve(null, null, null), [target]),
                    new CoverageReloadArguments(Project, arguments))
            };
        }

        Assert.True(identity.TryBind(Preflight([]), out _));
        Assert.False(identity.TryBind(Preflight(["--settings", "profile.runsettings"]), out _));
        fixture.Write("launch/profile.runsettings", invocationBytes + " ");
        Assert.Equal(identity.Digest, (await Capture())!.Digest);
        fixture.Write("tests/profile.runsettings", projectBytes + " ");
        Assert.NotEqual(identity.Digest, (await Capture())!.Digest);
        Assert.False(identity.TryBind(Preflight([]), out _));
        fixture.Write("tests/profile.runsettings", projectBytes);
        Assert.Equal(identity.Digest, (await Capture())!.Digest);
    }

    [Fact]
    public async Task Capture_ChangedFrameworkSelectionAndProjectOrderAreReflectedInTheSnapshot()
    {
        using var fixture = new ProbeFixture();
        fixture.Write("tests/Other.csproj", "<Project />");
        string frameworks = "net9.0;net10.0";
        Task<string?> Evaluate(string _, string? framework, CancellationToken __) => Task.FromResult<string?>(
            framework is null ? Evaluation(framework: "", frameworks: frameworks)
                : Evaluation(framework: framework, frameworks: frameworks));

        var projects = new[] { Project, "tests/Other.csproj" };
        var first = await fixture.Capture(Evaluate, projects);
        var reordered = await fixture.Capture(Evaluate, projects.Reverse().ToArray());
        Assert.Equal(first!.Digest, reordered!.Digest);
        Assert.Equal(["tests/Other.csproj", Project], first.Projects.Select(p => p.Project));
        Assert.All(first.Projects, p => Assert.Equal(["net10.0", "net9.0"], p.Targets.Select(t => t.Framework)));

        frameworks = "net10.0;net9.0";
        var reorderedFrameworks = await fixture.Capture(Evaluate, projects);
        Assert.Equal(first.Digest, reorderedFrameworks!.Digest);

        frameworks = "net10.0;net11.0";
        var changed = await fixture.Capture(Evaluate, projects);
        Assert.All(changed!.Projects, p => Assert.Equal(["net10.0", "net11.0"], p.Targets.Select(t => t.Framework)));
        Assert.NotEqual(first.Digest, changed.Digest);
        Assert.Equal([Project, "tests/Other.csproj"], projects);
    }

    [Fact]
    public async Task Capture_RequiresEveryPropertyToBeAStringAndRejectsUnresolvedEvaluations()
    {
        using var fixture = new ProbeFixture();
        foreach (var property in Properties)
        {
            var values = Values();
            values.Remove(property);
            Assert.Null(await fixture.Capture((_, _, _) => Task.FromResult<string?>(JsonSerializer.Serialize(new { Properties = values }))));
            values[property] = null;
            Assert.Null(await fixture.Capture((_, _, _) => Task.FromResult<string?>(JsonSerializer.Serialize(new { Properties = values }))));
            values[property] = 123;
            Assert.Null(await fixture.Capture((_, _, _) => Task.FromResult<string?>(JsonSerializer.Serialize(new { Properties = values }))));

            var inner = Values(framework: "net9.0", frameworks: "net9.0;net10.0");
            inner.Remove(property);
            Assert.Null(await fixture.Capture((_, framework, _) => Task.FromResult<string?>(framework switch
            {
                null => Evaluation(framework: "", frameworks: "net9.0;net10.0"),
                "net9.0" => JsonSerializer.Serialize(new { Properties = inner }),
                _ => Evaluation(framework: "net10.0", frameworks: "net9.0;net10.0")
            })));
        }

        foreach (var json in new string?[] { null, "", "{", "null", "[]", "{\"Properties\":null}",
                     Evaluation(configuration: "Release"), Evaluation(framework: ""), Evaluation(inline: "opaque") })
            Assert.Null(await fixture.Capture((_, _, _) => Task.FromResult(json)));
    }

    [Theory]
    [InlineData("net8.0", "Debug")]
    [InlineData("net10.0", "Release")]
    public async Task Capture_RejectsInnerFrameworkOrConfigurationMismatch(string evaluatedFramework, string configuration)
    {
        using var fixture = new ProbeFixture();
        var result = await fixture.Capture((_, framework, _) => Task.FromResult<string?>(framework is null
            ? Evaluation(framework: "", frameworks: "net9.0;net10.0")
            : Evaluation(configuration, evaluatedFramework, "net9.0;net10.0")));

        Assert.Null(result);
    }

    [Fact]
    public async Task Capture_OneFailedProjectMakesTheWholeIdentityIneligible()
    {
        using var fixture = new ProbeFixture();
        var other = fixture.Write("tests/Other.csproj", "<Project />");
        var result = await fixture.Capture((path, _, _) => Task.FromResult<string?>(
            path == other ? null : Evaluation()), [Project, "tests/Other.csproj"]);

        Assert.Null(result);
    }

    [Fact]
    public async Task Capture_BoundsConcurrentEvaluationsAcrossProjectsAndFrameworks()
    {
        using var fixture = new ProbeFixture();
        var projects = new List<string> { Project };
        for (var index = 0; index < 8; index++)
        {
            var project = $"tests/Other{index}.csproj";
            fixture.Write(project, "<Project />");
            projects.Add(project);
        }

        var sync = new object();
        var active = 0;
        var peak = 0;
        async Task<string?> Evaluate(string _, string? framework, CancellationToken token)
        {
            lock (sync) peak = Math.Max(peak, ++active);
            try
            {
                await Task.Delay(20, token);
                return Evaluation(framework: framework ?? "", frameworks: "net9.0;net10.0");
            }
            finally { lock (sync) active--; }
        }

        var result = await fixture.Capture(Evaluate, projects);
        Assert.Equal(projects.Count, result!.Projects.Count);
        Assert.InRange(peak, 1, 4);
        Assert.Equal(0, active);
    }

    [Theory]
    [InlineData("undeclared")]
    [InlineData("external")]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("dtd")]
    [InlineData("oversized")]
    public async Task Capture_RefusesUntrustedSettings(string kind)
    {
        using var fixture = new ProbeFixture();
        using var outside = TestDirectory.Create();
        var settings = kind switch
        {
            "external" => outside.WriteFile("outside.runsettings", Settings(DotNet, "true")),
            "missing" => "missing.runsettings",
            "malformed" => fixture.Write("profile.runsettings", "<RunSettings>"),
            "dtd" => fixture.Write("profile.runsettings", "<!DOCTYPE RunSettings [<!ENTITY value 'true'>]><RunSettings/>"),
            "oversized" => fixture.Write("profile.runsettings", Settings(DotNet, "true", new string(' ', 70_000))),
            _ => fixture.Write("profile.runsettings", Settings(DotNet, "true"), declared: false)
        };

        var result = await fixture.Capture((_, framework, _) => Task.FromResult<string?>(
            Evaluation(framework: framework ?? "net10.0", settings: settings)));
        Assert.Null(result);
    }

    [Theory]
    [InlineData("undeclared")]
    [InlineData("missing")]
    [InlineData("traversal")]
    [InlineData("absolute")]
    public async Task Capture_DoesNotEvaluateUntrustedProjects(string kind)
    {
        using var fixture = new ProbeFixture();
        using var outside = TestDirectory.Create();
        if (kind == "undeclared") fixture.Declared.Remove(Project);
        var project = kind switch
        {
            "missing" => "tests/Missing.csproj",
            "traversal" => "../outside.csproj",
            "absolute" => outside.WriteFile("outside.csproj", "<Project />"),
            _ => Project
        };
        if (kind != "undeclared") fixture.Declared.Add(project);
        var calls = 0;

        var result = await fixture.Capture((_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<string?>(Evaluation());
        }, [project]);

        Assert.Null(result);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("project-file")]
    [InlineData("project-directory")]
    [InlineData("settings-file")]
    [InlineData("settings-directory")]
    public async Task Capture_RejectsLinkedFilesAndAncestors(string kind)
    {
        using var fixture = new ProbeFixture();
        var target = fixture.Write("tests/profiles/actual.runsettings", Settings(DotNet, "true"));
        var project = Project;
        var settings = "profiles/actual.runsettings";
        switch (kind)
        {
            case "project-file":
                project = "tests/Link.csproj";
                TestFileSystem.CreateFileLinkOrSkip(TestPathUtils.PathUnder(fixture.Root, project), fixture.ProjectPath);
                break;
            case "project-directory":
                project = "alias/Probe.csproj";
                TestFileSystem.CreateDirectoryLinkOrSkip(TestPathUtils.PathUnder(fixture.Root, "alias"),
                    TestPathUtils.PathUnder(fixture.Root, "tests"));
                break;
            case "settings-file":
                settings = "link.runsettings";
                TestFileSystem.CreateFileLinkOrSkip(TestPathUtils.PathUnder(fixture.Root, "tests", settings), target);
                break;
            default:
                settings = "alias/actual.runsettings";
                TestFileSystem.CreateDirectoryLinkOrSkip(TestPathUtils.PathUnder(fixture.Root, "tests", "alias"),
                    TestPathUtils.PathUnder(fixture.Root, "tests", "profiles"));
                break;
        }
        fixture.Declared.Add(project);
        fixture.Declared.Add("tests/" + settings);
        var calls = 0;
        var result = await fixture.Capture((_, framework, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<string?>(Evaluation(framework: framework ?? "net10.0", settings: settings));
        }, [project]);

        Assert.Null(result);
        if (kind.StartsWith("project", StringComparison.Ordinal)) Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Capture_PropagatesCallerCancellationAndMissesOnEvaluationFailures()
    {
        using var fixture = new ProbeFixture();
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Capture((_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult<string?>(Evaluation());
        }, cancellationToken: canceled.Token));
        Assert.Equal(0, calls);

        using var during = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Capture((_, _, token) =>
        {
            during.Cancel();
            return Task.FromCanceled<string?>(token);
        }, cancellationToken: during.Token));

        foreach (var failure in new Exception[]
                 {
                     new InvalidOperationException("evaluation failed"), new IOException("evaluation failed"),
                     new TimeoutException("evaluation failed"), new OperationCanceledException("evaluation failed")
                 })
        {
            Assert.Null(await fixture.Capture((_, _, _) => Task.FromException<string?>(failure)));
        }
    }

    [Fact]
    public async Task Capture_RefusesUnboundedOrAmbiguousSelectionsBeforeStartingMsBuild()
    {
        using var fixture = new ProbeFixture();
        var calls = 0;
        Task<string?> Evaluate(string _, string? __, CancellationToken ___)
        {
            calls++;
            return Task.FromResult<string?>(Evaluation());
        }

        Assert.Null(await fixture.Capture(Evaluate, []));
        Assert.Null(await fixture.Capture(Evaluate, Enumerable.Repeat(Project, 1025).ToArray()));
        Assert.Null(await fixture.Capture(Evaluate, [Project, Project]));
        Assert.Null(await fixture.Capture(Evaluate, configuration: "Debug;TargetFramework=unexpected"));
        Assert.Null(await fixture.Capture(Evaluate, configuration: ""));
        Assert.Null(await fixture.Capture(Evaluate, configuration: new string('x', 257)));
        Assert.Null(await fixture.Capture(Evaluate, environment: key => key == DotNet ? "unknown" : null));
        Assert.Null(await CoverageReloadIdentity.CaptureAsync(".", fixture.Root, [Project], "Debug",
            fixture.Declared.Contains, Evaluate, CancellationToken.None));
        Assert.Null(await CoverageReloadIdentity.CaptureAsync(fixture.Root, ".", [Project], "Debug",
            fixture.Declared.Contains, Evaluate, CancellationToken.None));
        const string directory = "tests/Folder.csproj";
        Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.Root, directory));
        fixture.Declared.Add(directory);
        Assert.Null(await fixture.Capture(Evaluate, [directory]));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("net10.0;net10.0")]
    [InlineData("net9.0;net10.0,Other=1")]
    [InlineData("net9.0;net10.0%3Bfoo")]
    [InlineData("; ;")]
    public async Task Capture_DoesNotForwardMalformedInnerFrameworkProperties(string frameworks)
    {
        using var fixture = new ProbeFixture();
        var calls = 0;
        var result = await fixture.Capture((_, _, _) =>
        {
            calls++;
            return Task.FromResult<string?>(Evaluation(framework: "", frameworks: frameworks));
        });
        Assert.Null(result);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Capture_RejectsWhitespaceAroundASingleFramework()
    {
        using var fixture = new ProbeFixture();
        var result = await fixture.Capture((_, _, _) =>
            Task.FromResult<string?>(Evaluation(framework: " net10.0 ")));

        Assert.Null(result);
    }

    [Fact]
    public async Task Capture_PreservesLiteralConfigurationAndPlatformSpecificFramework()
    {
        using var fixture = new ProbeFixture();
        const string configuration = "Test_Release-x64";
        const string framework = "net10.0-windows10.0.19041.0";
        var result = await fixture.Capture((_, _, _) => Task.FromResult<string?>(Evaluation(configuration, framework)),
            configuration: configuration);
        Assert.Equal(framework, Assert.Single(Assert.Single(result!.Projects).Targets).Framework);
    }

    [Fact]
    public async Task AdmissionRequiresMatchingInspectedBytesAndKeepsDriftDisqualifying()
    {
        using var fixture = new ProbeFixture();
        const string file = "tests/profile.runsettings";
        var original = Settings(DotNet, "true");
        fixture.Write(file, original);
        var json = Evaluation(settings: "profile.runsettings");
        var identity = Assert.IsType<CoverageReloadIdentity>(
            await fixture.Capture((_, _, _) => Task.FromResult<string?>(json)));
        var admission = new CoverageReloadAdmission(identity);
        Assert.False(admission.Matched);
        var lookup = Assert.Single(identity.Projects);
        var project = new CoverageRunProject(Project, fixture.ProjectPath, "probe", false) { InvocationDirectory = fixture.Root };
        var inputs = new CoverageReloadArguments(Project, []);
        Dictionary<string, CoverageReloadPlan> Preflight(string? inherited = null)
        {
            var target = CoverageReloadSettings.Resolve(project, "net10.0", json, "Debug", [], inherited, null);
            return new()
            {
                [project.FullPath] = new(new TestReloadSnapshot(Project,
                TestConfigurationReload.Resolve(null, inherited), [target]), inputs)
            };
        }

        Assert.Same(lookup, admission.Bind(Preflight())[project.FullPath].Snapshot);
        Assert.True(admission.Matched);
        Assert.False(identity.TryBind(Preflight("true"), out _));
        Assert.False(identity.TryBind(new Dictionary<string, CoverageReloadPlan>(), out _));
        fixture.Write(file, original + " ");
        var changed = Preflight();
        Assert.Same(changed, admission.Bind(changed));
        Assert.False(admission.Matched);
        fixture.Write(file, original);
        admission.Bind(Preflight());
        Assert.False(admission.Matched);
    }

    private static Dictionary<string, object?> Values(string configuration = "Debug", string framework = "net10.0",
        string frameworks = "", string vstest = "", string settings = "", string inline = "") => new()
        {
            ["Configuration"] = configuration,
            ["TargetFramework"] = framework,
            ["TargetFrameworks"] = frameworks,
            ["VSTestSetting"] = vstest,
            ["RunSettingsFilePath"] = settings,
            ["VSTestCLIRunSettings"] = inline
        };

    private static string Evaluation(string configuration = "Debug", string framework = "net10.0", string frameworks = "",
        string vstest = "", string settings = "", string inline = "") =>
        JsonSerializer.Serialize(new { Properties = Values(configuration, framework, frameworks, vstest, settings, inline) });

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string ExpectedSnapshotDigest(string project, string invocation, bool enabled,
        params (string Framework, string Origin, bool Enabled, string Settings, string Sha256)[] targets) =>
        Hash(JsonSerializer.Serialize(new
        {
            version = 1,
            project,
            invocation,
            enabled,
            targets = targets.Select(t => new { framework = t.Framework, origin = t.Origin, enabled = t.Enabled, settings = t.Settings, sha256 = t.Sha256 })
        }));

    private static void AssertTarget(TestReloadSnapshot snapshot, string framework, Source origin, bool enabled,
        string path, string bytes)
    {
        var target = Assert.Single(snapshot.Targets, t => t.Framework == framework);
        Assert.Equal(origin, target.Effective!.Origin);
        Assert.Equal(enabled, target.Effective.Enabled);
        Assert.Equal(path, target.SettingsPath);
        Assert.Equal(Hash(bytes), target.DeclaredSha256);
    }

    private sealed class ProbeFixture : IDisposable
    {
        private readonly TestDirectory _directory = TestDirectory.Create();
        internal string Root => _directory.Path;
        internal string ProjectPath => TestPathUtils.PathUnder(Root, Project);
        internal HashSet<string> Declared { get; } = new(StringComparer.Ordinal);

        internal ProbeFixture()
        {
            Write(Project, "<Project />");
        }

        internal string Write(string path, string contents, bool declared = true)
        {
            if (declared) Declared.Add(path);
            return _directory.WriteFile(path, contents);
        }

        internal Task<CoverageReloadIdentity?> Capture(Func<string, string?, CancellationToken, Task<string?>> evaluate,
            IReadOnlyList<string>? projects = null, string configuration = "Debug", CancellationToken cancellationToken = default,
            Func<string, string?>? environment = null) => CoverageReloadIdentity.CaptureAsync(Root, Root, projects ?? [Project],
                configuration, Declared.Contains, evaluate, cancellationToken, environment ?? (_ => null));

        public void Dispose() => _directory.Dispose();
    }

}
