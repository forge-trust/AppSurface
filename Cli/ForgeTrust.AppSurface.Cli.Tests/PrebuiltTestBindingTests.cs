using System.Text.Json;
using System.Text.Json.Nodes;
using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;
using static ForgeTrust.AppSurface.Cli.Tests.TestProducerPolicyFixtures;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Exercises the controller's binding and job custody without trusting an adjacent result.</summary>
public sealed class PrebuiltTestBindingTests
{
    private static readonly EvidenceTestProject Project = new(ProjectPath) { Prebuilt = true };
    private static readonly EvidencePlan Draft = Resolve(CreateProducer(Project));
    private static readonly string Digest = new('a', 64);
    private static readonly TestBuildIdentity Identity = new("owner/repo", "123", "1", new string('1', 40),
        "mcr.microsoft.com/dotnet/sdk@sha256:" + Digest);
    private static readonly TestBuildRecord Record = new(
        Version: 1,
        Identity: Identity,
        Tree: new string('2', 40),
        PolicySha256: Draft.PolicyDigest,
        Producer: Draft.Profile.Producers[0].Id,
        SelectionSha256: TestBuildRecordReader.Selection(Draft),
        Configuration: "Release",
        Platform: "linux-arm64",
        Locked: false,
        EnvironmentSha256: Digest,
        SourceSha256: Digest,
        FeedSha256: Digest,
        PackagesSha256: Digest,
        IntermediatesSha256: Digest,
        Graph: [new(ProjectPath, "net10.0", "bin/Release/net10.0/test.dll", "obj/Release/net10.0", "10.0.405", [])],
        RuntimeSha256: Digest,
        NativeSha256: Digest,
        Outputs: [new("test.dll", 10, Digest)],
        RestoreMilliseconds: 1,
        BuildMilliseconds: 2,
        InventoryMilliseconds: 3);

    [Fact]
    public void ReaderBindsCanonicalRecordOnceAndRequiresAnIndependentPin()
    {
        var bytes = EvidenceCanonicalJson.Serialize(Record);
        var pin = EvidenceDigest.Sha256(bytes);
        var validated = TestBuildRecordReader.Read(bytes, pin, Identity, Draft);
        var bound = TestBuildRecordReader.Bind(Draft, validated, pin);
        Assert.Equal(pin, bound.TestBuild!.RecordSha256);
        Assert.Equal(EvidenceDigest.CanonicalSha256(Record.Outputs), bound.TestBuild.InventorySha256);
        Assert.Same(bound, TestBuildRecordReader.Bind(bound, validated, pin));
        Assert.True(TestBuildRecordReader.MatchesRecordedSelection(new EvidencePlanner(), bound));
        Assert.Throws<EvidenceCliException>(() => TestBuildRecordReader.Bind(bound, validated, Digest));
        Assert.Throws<EvidenceCliException>(() => TestBuildRecordReader.Read(bytes, Digest, Identity, Draft));
        Assert.Throws<EvidenceCliException>(() => TestBuildRecordReader.Read(bytes, "short", Identity, Draft));

        foreach (var change in new[]
        {
            Identity with { Attempt = "2" }, Identity with { Run = "456" }, Identity with { Repository = "elsewhere/repo" },
            Identity with { Revision = new string('2', 40) }, Identity with { Image = "another" },
        })
            Assert.Throws<EvidenceCliException>(() => TestBuildRecordReader.Read(bytes, pin, change, Draft));
        foreach (var changedPlan in new[]
        {
            Resolve(CreateProducer(Project with { Filter = "Name=x" })),
            new EvidencePlanner().ResolveProfile(CreatePolicy(CreateProducer(Project)), "tests"),
            Draft with { PatchSha256 = Digest }, Draft with { ChangedPaths = [] },
        })
            Assert.Throws<EvidenceCliException>(() => TestBuildRecordReader.Read(bytes, pin, Identity, changedPlan));

        foreach (var changed in new[]
        {
            Record with { Version = 0 }, Record with { Configuration = "Debug" }, Record with { Platform = "linux-x64" },
            Record with { PolicySha256 = Digest }, Record with { Producer = "different" }, Record with { Outputs = [] },
            Record with { Graph = [] }, Record with { Graph = [Record.Graph[0] with { Project = "other.csproj" }] },
            Record with { RestoreMilliseconds = -1 }, Record with { BuildMilliseconds = -1 }, Record with { InventoryMilliseconds = -1 },
        }.Select(EvidenceCanonicalJson.Serialize))
        {
            Assert.Throws<EvidenceCliException>(() => TestBuildRecordReader.Read(changed, EvidenceDigest.Sha256(changed), Identity, Draft));
        }
        byte[] padded = [.. bytes, 32];
        Assert.Throws<EvidenceCliException>(() => TestBuildRecordReader.Read(padded, EvidenceDigest.Sha256(padded), Identity, Draft));
        Assert.Throws<EvidenceCliException>(() => TestBuildRecordReader.Project(Resolve(CreateProducer())));
    }

    [Theory]
    [InlineData("GITHUB_REPOSITORY", "invalid")]
    [InlineData("GITHUB_RUN_ID", "x")]
    [InlineData("GITHUB_RUN_ATTEMPT", "1\n2")]
    [InlineData("GITHUB_RUN_ATTEMPT", "-1")]
    [InlineData("APPSURFACE_TEST_REVISION", "HEAD")]
    [InlineData("APPSURFACE_TEST_IMAGE", "sdk:latest")]
    [InlineData("APPSURFACE_TEST_IMAGE", "sdk@sha256:short")]
    [InlineData("APPSURFACE_TEST_IMAGE", "")]
    [InlineData("GITHUB_RUN_ID", null)]
    public void InvalidContextCannotBeSuppliedByTheReceipt(string name, string? value)
    {
        Assert.Equal(Identity, TestBuildIdentity.Read(Setting));
        Assert.Throws<InvalidDataException>(() => TestBuildIdentity.Read(key => key == name ? value : Setting(key)));
    }

    [Fact]
    public async Task CommandAdmissionRequiresExplicitPairsAndASelectedPrebuiltProject()
    {
        using var directory = TestDirectory.Create();
        using var console = new FakeInMemoryConsole();
        var policy = TestPathUtils.PathUnder(directory.Path, "policy.json");
        var output = TestPathUtils.PathUnder(directory.Path, "output");
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner());
        File.WriteAllBytes(policy, EvidenceCanonicalJson.Serialize(CreatePolicy(CreateProducer(Project))));
        foreach (var command in new EvidenceNamedPlanningCommandBase[]
        {
            new EvidenceExplainCommand(workflow) { OutputDirectory = output },
            new EvidenceRunCommand(workflow, CoverageEvidenceProducerTests.CreateUnusedProducer()) { OutputDirectory = output },
        })
        {
            command.PolicyPath = policy;
            command.ProfileId = "tests";
            var error = await Assert.ThrowsAsync<CommandException>(() => command.ExecuteAsync(console).AsTask());
            Assert.Contains("ASEVD223", error.Message);
            Assert.False(Directory.Exists(output));
        }
        File.WriteAllBytes(policy, EvidenceCanonicalJson.Serialize(CreatePolicy(CreateProducer())));
        var prepare = new EvidencePrepareTestsCommand(workflow) { PolicyPath = policy, ProfileId = "tests", OutputDirectory = output };
        var rejection = await Assert.ThrowsAsync<CommandException>(() => prepare.ExecuteAsync(console).AsTask());
        Assert.Contains("ASEVD223", rejection.Message);
        Assert.False(Directory.Exists(output));
        Assert.Contains("ASEVD222", EvidenceProfileArgumentAdmission.Inspect(
            ["evidence", "prepare-tests", "--profile", "tests", "--path", "a"]));
        Assert.Contains("ASEVD221", EvidenceProfileArgumentAdmission.Inspect(
            ["evidence prepare-tests", "--profile", "tests", "--profile", "tests"]));
    }

    [Fact]
    public async Task VerificationWithoutProtectedStateRefusesBeforeReadingTheManifest()
    {
        using var directory = TestDirectory.Create();
        var plan = TestBuildRecordReader.Bind(Draft, Record, Digest);
        var planPath = TestPathUtils.PathUnder(directory.Path, "plan.json");
        File.WriteAllBytes(planPath, EvidenceCanonicalJson.Serialize(plan));
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner());
        foreach (var gate in new[] { true, false })
        {
            var error = await Assert.ThrowsAsync<EvidenceCliException>(() => workflow.VerifyAsync(planPath,
                TestPathUtils.PathUnder(directory.Path, "absent.json"), CancellationToken.None, gate));
            Assert.Equal("ASEVD223", error.Code);
        }
    }

    [Fact]
    public async Task ControllerRequiresCurrentExclusivePinsAndAnUnmodifiedResultSet()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var temp = new PrivateRoot();
        var state = TestPathUtils.PathUnder(temp.Path, "state");
        var checkout = Directory.CreateDirectory(TestPathUtils.PathUnder(temp.Path, "checkout")).FullName;
        var feed = Directory.CreateDirectory(TestPathUtils.PathUnder(temp.Path, "feed")).FullName;
        string? Get(string key) => key switch
        {
            "APPSURFACE_TEST_STATE" => state,
            "APPSURFACE_TEST_FEED" => feed,
            _ => Setting(key),
        };

        var runner = new JobRunner();
        var result = Directory.CreateDirectory(TestPathUtils.PathUnder(temp.Path, "result")).FullName;
        var manifest = TestPathUtils.PathUnder(result, "evidence-manifest.json");
        File.WriteAllText(manifest, "original");
        using (var job = new ProtectedTestJob(checkout, ProtectedTestOperation.Prepare, Get, runner))
        {
            Assert.Equal(new string('2', 40), await job.CheckRevisionAsync(default));
            job.PinBuild(Digest);
            job.CheckBuildPin(Digest);
            Assert.Throws<EvidenceCliException>(() => job.CheckBuildPin(new string('b', 64)));
            Assert.Throws<IOException>(() => new ProtectedTestJob(checkout, ProtectedTestOperation.Read, Get, runner));
            Assert.Throws<IOException>(() => new ProtectedTestJob(checkout, ProtectedTestOperation.Prepare, Get, runner));
            Assert.Throws<InvalidDataException>(() => job.CheckExternal(job.Source));
            await job.PublishAsync(result, Digest, default);
        }

        using var next = new ProtectedTestJob(checkout, ProtectedTestOperation.Read, Get, runner);
        await next.CheckResultAsync(manifest, Digest, default);
        await Assert.ThrowsAsync<EvidenceCliException>(() => next.CheckResultAsync(manifest, "other", default));
        await Assert.ThrowsAsync<EvidenceCliException>(() => next.CheckResultAsync(TestPathUtils.PathUnder(result, "wrong"), Digest, default));
        var added = TestPathUtils.PathUnder(result, "extra");
        File.WriteAllText(added, "extra");
        await Assert.ThrowsAsync<EvidenceCliException>(() => next.CheckResultAsync(manifest, Digest, default));
        File.Delete(added);
        File.WriteAllText(manifest, "rehashed replacement");
        await Assert.ThrowsAsync<EvidenceCliException>(() => next.CheckResultAsync(manifest, Digest, default));
        next.BeginRun();
        await Assert.ThrowsAsync<FileNotFoundException>(() => next.CheckResultAsync(manifest, Digest, default));
        runner.Dirty = true;
        await Assert.ThrowsAsync<EvidenceCliException>(() => next.CheckRevisionAsync(default));
        runner.Fail = true;
        await Assert.ThrowsAsync<EvidenceCliException>(() => next.CheckRevisionAsync(default));
    }

    [Fact]
    public async Task InventoryCoversOnlyRegularFilesAndSeparatesDeclaredMounts()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var temp = new PrivateRoot();
        var root = Directory.CreateDirectory(TestPathUtils.PathUnder(temp.Path, "checkout")).FullName;
        var source = TestPathUtils.PathUnder(temp.Path, "snapshot");
        TestBuildInventory.Claim(source);
        Directory.CreateDirectory(TestPathUtils.PathUnder(root, ".git"));
        Directory.CreateDirectory(TestPathUtils.PathUnder(root, "project"));
        var project = TestPathUtils.PathUnder(root, "project", "tests.csproj");
        File.WriteAllText(project, "fixture");
        var runner = new BoundedChildProcessRunner();
        await TestBuildInventory.CheckTreeAsync(root, runner, default);
        var files = await TestBuildInventory.CaptureAsync(root, default, checkout: true);
        Assert.Equal("project/tests.csproj", Assert.Single(files).Path);
        Assert.Equal(["project"], TestBuildGraph.Directories(files, files[0].Path));
        Assert.Throws<InvalidDataException>(() => TestBuildGraph.Directories(files, "wrong.csproj"));
        Assert.Throws<InvalidDataException>(() => TestBuildGraph.Directories([.. files, .. files], files[0].Path));
        TestBuildInventory.Snapshot(root, source, files, default);
        var mounts = TestBuildGraph.Mounts(["project"]);
        Assert.Equal(["project/bin", "project/obj"], mounts.Order(StringComparer.Ordinal));
        foreach (var path in mounts)
            Directory.CreateDirectory(TestPathUtils.PathUnder(source, path));
        File.WriteAllText(TestPathUtils.PathUnder(source, "project", "obj", "generated"), "unrelated");
        Assert.Equal(files, await TestBuildInventory.CaptureAsync(source, default, mounts));
        await Assert.ThrowsAsync<InvalidDataException>(() => TestBuildInventory.CaptureAsync(source, default, checkout: true));
        Assert.Throws<InvalidDataException>(() => TestBuildInventory.Read(project, 4));
        Assert.Equal("fixture"u8.ToArray(), TestBuildInventory.Read(project));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TestBuildInventory.CaptureAsync(root, cancellation.Token));
        var link = TestPathUtils.PathUnder(root, "symlink");
        File.CreateSymbolicLink(link, project);
        await Assert.ThrowsAsync<InvalidDataException>(() => TestBuildInventory.CheckTreeAsync(root, runner, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => TestBuildInventory.CaptureAsync(root, default));
        Directory.CreateSymbolicLink(TestPathUtils.PathUnder(root, "linked-directory"), source);
        Assert.Throws<InvalidDataException>(() => TestBuildInventory.CheckAncestors(
            TestPathUtils.PathUnder(root, "linked-directory", "new")));
    }

    [Fact]
    public async Task GraphUsesActualReleasePropertiesAndTransitiveReferences()
    {
        if (OperatingSystem.IsWindows())
            return;
        var graph = await TestBuildGraph.EvaluateAsync("x.csproj", [".", "lib"], true, (dir, args) =>
        {
            Assert.Contains("-p:Configuration=Release", args);
            return Task.FromResult(new ChildProcessResult(true, 0,
                dir == "." ? Evaluation("x.csproj", reference: "/src/lib/y.csproj") : Evaluation("lib/y.csproj"), ""));
        });
        Assert.Equal(2, graph.Length);
        Assert.Equal("bin/Release/net10.0/x.dll", graph[0].Assembly);
        Assert.Equal("lib/obj/Release/net10.0", graph[1].Intermediate);
        await Assert.ThrowsAsync<InvalidDataException>(() => TestBuildGraph.EvaluateAsync("x.csproj", ["."], true,
            (_, _) => Task.FromResult(new ChildProcessResult(true, 0, Evaluation("x.csproj", reference: "/src/lib/y.csproj"), ""))));
        await Assert.ThrowsAsync<InvalidDataException>(() => TestBuildGraph.EvaluateAsync("x.csproj", ["."], false,
            (_, _) => Task.FromResult(new ChildProcessResult(false, -1, "", ""))));
    }

    [Theory]
    [InlineData("TargetFrameworks", "net10.0;net8.0")]
    [InlineData("TargetFramework", "unknown")]
    [InlineData("TargetFramework", "net")]
    [InlineData("NETCoreSdkVersion", "unknown")]
    [InlineData("Configuration", "Debug")]
    [InlineData("MSBuildSDKsPath", "/tmp/Sdks")]
    [InlineData("TargetPath", "/tmp/other.dll")]
    [InlineData("BaseOutputPath", "elsewhere")]
    [InlineData("OutputPath", "bin/Debug")]
    [InlineData("BaseIntermediateOutputPath", "other")]
    [InlineData("MSBuildProjectExtensionsPath", "/tmp")]
    [InlineData("IntermediateOutputPath", "obj/Debug")]
    [InlineData("RunSettingsFilePath", "test.runsettings")]
    [InlineData("VSTestTaskAssemblyFile", "Custom.dll")]
    [InlineData("VSTestConsolePath", "/tmp/tool")]
    [InlineData("IsTestProject", "false")]
    [InlineData("TestingPlatformDotnetTestSupport", "true")]
    [InlineData("VSTestTestAdapterPath", "/tmp")]
    public void GraphRejectsUnsupportedProperties(string key, string value)
    {
        if (!OperatingSystem.IsWindows())
            Assert.Throws<InvalidDataException>(() => TestBuildGraph.Parse(Evaluation("x.csproj", key, value), "x.csproj", true));
    }

    [Fact]
    public void GraphDirectoriesRequireOneProjectPerBuildDirectoryWithinTheLimit()
    {
        var projects = Enumerable.Range(0, 257)
            .Select(index => new TestBuildFile(TestPathUtils.RelativePath($"project{index}", "tests.csproj"), 0, Digest))
            .ToArray();
        Assert.Equal(256, TestBuildGraph.Directories(projects[..256], projects[0].Path).Length);
        Assert.Throws<InvalidDataException>(() => TestBuildGraph.Directories(projects, projects[0].Path));
        Assert.Throws<InvalidDataException>(() => TestBuildGraph.Directories(projects[..1], "missing.csproj"));
        var alias = new TestBuildFile(TestPathUtils.RelativePath("PROJECT0", "other.fsproj"), 0, Digest);
        Assert.Throws<InvalidDataException>(() => TestBuildGraph.Directories([projects[0], alias], projects[0].Path));
        Assert.Equal(".", TestBuildGraph.DirectoryOf("root.vbproj"));
        Assert.Equal(".", TestBuildGraph.DirectoryOf(Path.GetPathRoot(Path.GetFullPath("."))!));
        var rootProject = new TestBuildFile("root.vbproj", 0, Digest);
        Assert.Equal(["."], TestBuildGraph.Directories([rootProject], rootProject.Path));
        Assert.Contains("bin", TestBuildGraph.Mounts(["."]));
    }

    [Fact]
    public async Task SharedUnrelatedProjectsStayReadOnlyAndCannotEnterTheSelectedGraph()
    {
        if (OperatingSystem.IsWindows())
            return;
        const string selected = "suite/Tests.csproj";
        const string referenced = "runtimes/arm64.csproj";
        var roots = TestBuildGraph.Directories([
            new TestBuildFile(selected, 0, Digest),
            new TestBuildFile(referenced, 0, Digest),
            new TestBuildFile("runtimes/x64.csproj", 0, Digest),
        ], selected);
        Assert.Equal(["suite"], roots);
        Assert.Equal(2, TestBuildGraph.Mounts(roots).Count);

        var graph = await TestBuildGraph.EvaluateAsync(selected, roots, true,
            (_, _) => Task.FromResult(new ChildProcessResult(true, 0, Evaluation(selected), "")));
        Assert.Equal(selected, Assert.Single(graph).Project);

        await Assert.ThrowsAsync<InvalidDataException>(() => TestBuildGraph.EvaluateAsync(selected, roots, true,
            (directory, _) =>
            {
                Assert.Equal("suite", directory);
                return Task.FromResult(new ChildProcessResult(true, 0,
                    Evaluation(selected, reference: TestPathUtils.PathUnder("/src", referenced)), ""));
            }));
    }

    [Fact]
    public async Task GraphRejectsIncompleteEvaluationsAndNoncanonicalReferences()
    {
        if (OperatingSystem.IsWindows())
            return;

        foreach (var response in new[]
        {
            new ChildProcessResult(false, 0, "", ""),
            new ChildProcessResult(true, 1, "", ""),
            new ChildProcessResult(true, 0, "", "", OutputLimitExceeded: true),
            new ChildProcessResult(true, 0, "", "", OutputDrainTimedOut: true),
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => TestBuildGraph.EvaluateAsync("x.csproj", ["."], false,
                (_, _) => Task.FromResult(response)));

        var lib = TestPathUtils.PathUnder("/src", "lib");
        Assert.Throws<InvalidDataException>(() => TestBuildGraph.Parse(
            Evaluation("x.csproj", "MSBuildProjectFullPath", TestPathUtils.PathUnder("/src", "other.csproj")), "x.csproj", true));
        // Preserve the dot component to represent a noncanonical path returned by MSBuild.
        var alias = $"{lib}/./y.csproj";
        Assert.Throws<InvalidDataException>(() => TestBuildGraph.Parse(Evaluation("x.csproj", reference: alias), "x.csproj", true));
        var outside = TestPathUtils.PathUnder("/", "outside", "y.csproj");
        Assert.Throws<ArgumentException>(() => TestBuildGraph.Parse(Evaluation("x.csproj", reference: outside), "x.csproj", true));

        var missingReference = JsonNode.Parse(Evaluation("x.csproj", reference: TestPathUtils.PathUnder(lib, "y.csproj")))!;
        missingReference["Items"]!["ProjectReference"]![0]!["FullPath"] = null;
        Assert.Throws<InvalidDataException>(() => TestBuildGraph.Parse(missingReference.ToJsonString(), "x.csproj", true));
        Assert.Throws<InvalidDataException>(() => TestBuildGraph.Parse(Evaluation("x.csproj", "TargetFramework"), "x.csproj", true));

        var self = TestPathUtils.PathUnder("/src", "x.csproj");
        var graph = await TestBuildGraph.EvaluateAsync("x.csproj", ["."], true,
            (_, _) => Task.FromResult(new ChildProcessResult(true, 0, Evaluation("x.csproj", reference: self), "")));
        Assert.Equal(["x.csproj"], Assert.Single(graph).References);
        var library = TestBuildGraph.Parse(Evaluation("x.csproj", "IsTestProject", "false"), "x.csproj", false);
        Assert.Empty(library.References);
        Assert.Throws<InvalidDataException>(() => TestBuildGraph.Parse(
            Evaluation("x.csproj", "IsTestProject", "false"), "x.csproj", true));
        Assert.Equal("x.csproj", TestBuildGraph.Parse(Evaluation("x.csproj", "VSTestConsolePath", ""), "x.csproj", true).Project);
    }

    [Fact]
    public async Task InventoryRejectsAliasesUndeclaredOutputsAndInvalidNames()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var temp = new PrivateRoot();
        var root = TestPathUtils.PathUnder(temp.Path, "checkout");
        var sibling = TestPathUtils.PathUnder(temp.Path, "checkout-copy");
        TestBuildInventory.RequireDisjoint(root, sibling);
        Assert.Throws<InvalidDataException>(() => TestBuildInventory.RequireDisjoint(root, root.ToUpperInvariant()));
        var child = TestPathUtils.PathUnder(root, "child");
        Assert.Throws<InvalidDataException>(() => TestBuildInventory.RequireDisjoint(root, child));
        Assert.Throws<InvalidDataException>(() => TestBuildInventory.RequireDisjoint(child, root));
        Assert.Throws<InvalidDataException>(() => TestBuildInventory.Claim(TestPathUtils.PathUnder(root, "missing")));
        Assert.Throws<InvalidDataException>(() => TestBuildInventory.Claim(Path.GetPathRoot(temp.Path)!));

        Directory.CreateDirectory(root);
        var output = TestPathUtils.PathUnder(root, "Bin");
        Directory.CreateDirectory(output);
        await Assert.ThrowsAsync<InvalidDataException>(() => TestBuildInventory.CaptureAsync(root, default, checkout: true));
        await Assert.ThrowsAsync<InvalidDataException>(() => TestBuildInventory.CaptureAsync(root, default, new HashSet<string>()));
        Assert.Empty(await TestBuildInventory.CaptureAsync(root, default));
        Directory.Delete(output);

        // These names are deliberately invalid for the protected inventory.
        foreach (var invalid in new[] { "line\nbreak", "back\\slash" }.Select(name => TestPathUtils.PathUnder(root, name)))
        {
            File.WriteAllText(invalid, "x");
            await Assert.ThrowsAsync<InvalidDataException>(() => TestBuildInventory.CaptureAsync(root, default));
            File.Delete(invalid);
        }
        var empty = TestPathUtils.PathUnder(root, "empty");
        File.WriteAllText(empty, "");
        Assert.Throws<InvalidDataException>(() => TestBuildInventory.Read(empty));
        File.WriteAllText(empty, "1234");
        Assert.Equal("1234"u8.ToArray(), TestBuildInventory.Read(empty, 4));
        Assert.Throws<InvalidDataException>(() => TestBuildInventory.Read(empty, 3));
    }

    [Fact]
    public async Task InventoryRejectsExcessiveDepthAndSparseFileSizeBeforeReading()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var temp = new PrivateRoot();
        var deep = TestPathUtils.PathUnder(temp.Path, "deep");
        Directory.CreateDirectory(deep);
        var current = deep;
        for (var depth = 0; depth < 65; depth++)
        {
            current = TestPathUtils.PathUnder(current, "d");
            Directory.CreateDirectory(current);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => TestBuildInventory.CaptureAsync(deep, default));

        var large = TestPathUtils.PathUnder(temp.Path, "large");
        Directory.CreateDirectory(large);
        var sparse = TestPathUtils.PathUnder(large, "sparse");
        using (var stream = File.Create(sparse))
            stream.SetLength(TestBuildInventory.MaximumBytes + 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => TestBuildInventory.CaptureAsync(large, default));
    }

    [Fact]
    public void ProtectedIdentityRejectsAmbiguousAndOversizedSettings()
    {
        foreach (var (key, value) in new (string, string)[]
        {
            ("GITHUB_REPOSITORY", "/repo"), ("GITHUB_REPOSITORY", "owner/"),
            ("GITHUB_REPOSITORY", "owner/repo/extra"), ("GITHUB_RUN_ID", new string('1', 1025)),
            ("APPSURFACE_TEST_REVISION", new string('A', 40)),
            ("APPSURFACE_TEST_IMAGE", "@sha256:" + Digest),
            ("APPSURFACE_TEST_IMAGE", "-sdk@sha256:" + Digest),
            ("APPSURFACE_TEST_IMAGE", "sdk@sha256:" + Digest + "@sha256:" + Digest),
        })
            Assert.Throws<InvalidDataException>(() => TestBuildIdentity.Read(name => name == key ? value : Setting(name)));
        Assert.False(TestBuildIdentity.IsDigest(null));
        Assert.False(TestBuildIdentity.IsDigest(new string('A', 64)));
    }

    [Fact]
    public void RecordReaderClassifiesInputErrorsAndRejectsIncompleteRecords()
    {
        foreach (var error in new Exception[]
        {
            new InvalidDataException(), new IOException(), new UnauthorizedAccessException(), new JsonException(),
            new NotSupportedException(), new ArgumentException(), new FormatException(), new OverflowException(),
            new KeyNotFoundException(), new InvalidOperationException(),
        })
            Assert.True(TestBuildRecordReader.IsInputError(error));
        Assert.False(TestBuildRecordReader.IsInputError(new OperationCanceledException()));
        Assert.False(TestBuildRecordReader.IsInputError(TestBuildRecordReader.Failure("test")));

        foreach (var changed in new[]
        {
            Record with { Graph = [null!] },
            Record with { SelectionSha256 = "wrong" }, Record with { Identity = Identity with { Attempt = "2" } },
        })
        {
            var bytes = EvidenceCanonicalJson.Serialize(changed);
            Assert.Throws<EvidenceCliException>(() => TestBuildRecordReader.Read(bytes, EvidenceDigest.Sha256(bytes), Identity, Draft));
        }
        foreach (var changed in new[] { Record with { Graph = null! }, Record with { Outputs = null! } })
        {
            var bytes = EvidenceCanonicalJson.Serialize(changed);
            Assert.Throws<JsonException>(() => TestBuildRecordReader.Read(bytes, EvidenceDigest.Sha256(bytes), Identity, Draft));
        }
    }

    [Fact]
    public void RecordReaderRequiresExactlyOnePrebuiltTestProject()
    {
        var producer = Draft.Profile.Producers[0];
        Assert.True(TestBuildRecordReader.Selected(Draft));
        Assert.False(TestBuildRecordReader.Selected(Resolve(CreateProducer())));
        foreach (var producers in new IReadOnlyList<EvidenceProducerDeclaration>[]
        {
            [],
            [producer with { Kind = "coverage" }],
            [producer with { Test = null }],
            [producer with { Test = new EvidenceTestDeclaration([]) }],
            [producer with { Test = new EvidenceTestDeclaration([Project with { Prebuilt = false }]) }],
            [producer with { Test = new EvidenceTestDeclaration([Project, Project with { Path = "other.csproj" }]) }],
            [producer, producer with { Id = "other", ArtifactSlots = [] }],
        })
        {
            var plan = Draft with { Profile = Draft.Profile with { Producers = producers } };
            Assert.Throws<EvidenceCliException>(() => TestBuildRecordReader.Project(plan));
        }
    }

    [Fact]
    public async Task JobRejectsRelativeWorkspaceAndMalformedTreeIdentity()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var temp = new PrivateRoot();
        var checkout = TestPathUtils.PathUnder(temp.Path, "checkout");
        var state = TestPathUtils.PathUnder(temp.Path, "state");
        var feed = TestPathUtils.PathUnder(temp.Path, "feed");
        Directory.CreateDirectory(checkout);
        Directory.CreateDirectory(feed);
        string? Get(string key) => key switch
        {
            "APPSURFACE_TEST_STATE" => state,
            "APPSURFACE_TEST_FEED" => feed,
            _ => Setting(key),
        };
        var runner = new JobRunner { Tree = "not-a-tree" };
        var error = Assert.Throws<EvidenceCliException>(() => new ProtectedTestJob(checkout, ProtectedTestOperation.Prepare,
            key => key == "APPSURFACE_TEST_STATE" ? "relative-state" : Get(key), runner));
        Assert.Equal("ASEVD223", error.Code);
        using var job = new ProtectedTestJob(checkout, ProtectedTestOperation.Prepare, Get, runner);
        var treeError = await Assert.ThrowsAsync<EvidenceCliException>(() => job.CheckRevisionAsync(default));
        Assert.Contains("protected tree", treeError.Message);
    }

    internal static string Evaluation(string path, string? key = null, string? value = null, string? reference = null)
    {
        var project = TestPathUtils.PathUnder("/src", path);
        var root = Path.GetDirectoryName(project)!;
        var properties = new Dictionary<string, string>
        {
            ["Configuration"] = "Release",
            ["MSBuildProjectFullPath"] = project,
            ["TargetFramework"] = "net10.0",
            ["TargetFrameworks"] = "",
            ["TargetPath"] = TestPathUtils.PathUnder(root, "bin", "Release", "net10.0", Path.GetFileNameWithoutExtension(path) + ".dll"),
            ["BaseOutputPath"] = "bin\\",
            ["BaseIntermediateOutputPath"] = "obj\\",
            ["OutputPath"] = "bin\\Release/net10.0/",
            ["IntermediateOutputPath"] = "obj\\Release/net10.0/",
            ["MSBuildProjectExtensionsPath"] = TestPathUtils.PathUnder(root, "obj"),
            ["NETCoreSdkVersion"] = "10.0.405",
            ["MSBuildSDKsPath"] = "/usr/share/dotnet/sdk/10.0.405/Sdks",
            ["IsTestProject"] = "true",
            ["TestingPlatformDotnetTestSupport"] = "false",
            ["VSTestTaskAssemblyFile"] = "Microsoft.TestPlatform.Build.dll",
            ["VSTestConsolePath"] = "/usr/share/dotnet/sdk/10.0.405/vstest.console.dll",
            ["VSTestSetting"] = "",
            ["VSTestCLIRunSettings"] = "",
            ["VSTestTestAdapterPath"] = "",
            ["RunSettingsFilePath"] = "",
            ["VSTestTestCaseFilter"] = "",
            ["RunSettingsFile"] = "",
            ["RuntimeIdentifier"] = "",
            ["TargetPlatformIdentifier"] = "",
        };
        if (key is not null)
            properties[key] = value!;
        object[] references = reference is null ? [] : [new { FullPath = reference }];
        return JsonSerializer.Serialize(new { Properties = properties, Items = new { ProjectReference = references } });
    }

    private static string? Setting(string key) => key switch
    {
        "GITHUB_REPOSITORY" => Identity.Repository,
        "GITHUB_RUN_ID" => Identity.Run,
        "GITHUB_RUN_ATTEMPT" => Identity.Attempt,
        "APPSURFACE_TEST_REVISION" => Identity.Revision,
        "APPSURFACE_TEST_IMAGE" => Identity.Image,
        _ => null,
    };

    private sealed class JobRunner : IChildProcessRunner
    {
        public bool Dirty { get; set; }
        public bool Fail { get; set; }
        public string Tree { get; set; } = new('2', 40);

        public Task<ChildProcessResult> RunAsync(ChildProcessRequest request, CancellationToken cancellationToken)
        {
            var stdout = request.FileName == "git" ? request.Arguments[^1] switch
            {
                "HEAD" => Identity.Revision,
                "HEAD^{tree}" => Tree,
                _ => Dirty ? "?? unknown" : "",
            } : "";
            return Task.FromResult(new ChildProcessResult(true, Fail ? 1 : 0, stdout, ""));
        }
    }

    internal sealed class PrivateRoot : IDisposable
    {
        public string Path { get; } = Directory.CreateDirectory(TestPathUtils.PathUnder(
            OperatingSystem.IsMacOS() ? "/private/tmp" : "/tmp", "binding-" + Guid.NewGuid().ToString("N"))).FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
