extern alias DogfoodAssembly;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using NativeCoverageCaptureInputs = DogfoodAssembly::NativeCoverageCaptureInputs;

namespace ForgeTrust.AppSurface.Cli.Tests;

[Collection("CoverageGate process state")]
[Trait("TestHost", "coverage-state")]
public sealed class CoverageFanInNativeCollectionTests(CoverageFanInNativeCollectionTests.NativeInputs source)
    : IClassFixture<CoverageFanInNativeCollectionTests.NativeInputs>
{
    [Theory]
    [InlineData("none")]
    [InlineData("drop-method")]
    [InlineData("invent-hit")]
    [InlineData("invent-full-branch")]
    [InlineData("changed-owner")]
    [InlineData("wrong-root-total")]
    [InlineData("one-original")]
    [InlineData("empty-original")]
    [InlineData("null-originals")]
    [InlineData("no-originals")]
    [InlineData("malformed-point")]
    [InlineData("original-negative-covered")]
    public void NativeVerifierIndependentlyChecksEveryOriginalAgainstHandAuthoredConservativeGolden(string mutation)
    {
        const string root = "/consumer";
        var missed = XDocument.Parse("""
            <coverage lines-covered="0" lines-valid="1" branches-covered="0" branches-valid="2">
              <packages><package name="P"><classes><class name="C" filename="src/C.cs">
                <methods><method name="Run" signature="()"><lines><line number="1" hits="0" branch="false"/></lines></method></methods>
                <lines><line number="1" hits="0" branch="true" condition-coverage="0% (0/2)"/></lines>
              </class></classes></package></packages>
            </coverage>
            """);
        var partial = XDocument.Parse("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="2">
              <packages><package name="P"><classes><class name="C" filename="src/C.cs">
                <methods><method name="Run" signature="()"><lines><line number="1" hits="2" branch="false"/></lines></method></methods>
                <lines><line number="1" hits="2" branch="true" condition-coverage="50% (1/2)"/></lines>
              </class></classes></package></packages>
            </coverage>
            """);
        var golden = XDocument.Parse("""
            <coverage lines-covered="1" lines-valid="1" branches-covered="0" branches-valid="2">
              <packages><package name="P"><classes><class name="C" filename="src/C.cs">
                <methods><method name="Run" signature="()"><lines><line number="1" hits="2" branch="false"/></lines></method></methods>
                <lines><line number="1" hits="2" branch="true" condition-coverage="0% (0/2)"/></lines>
              </class></classes></package></packages>
            </coverage>
            """);
        IReadOnlyList<(XDocument Document, string SourceRoot)> originals = [(missed, root), (partial, root)];
        CoverageFanInIndependentVerifier.VerifyNativeCollection(originals, golden);
        if (mutation == "none") return;
        switch (mutation)
        {
            case "drop-method": golden.Descendants("method").Single().Remove(); break;
            case "invent-hit": golden.Descendants("class").Single().Element("lines")!.Element("line")!.SetAttributeValue("hits", "3"); break;
            case "invent-full-branch":
                golden.Descendants("class").Single().Element("lines")!.Element("line")!.SetAttributeValue("condition-coverage", "100% (2/2)");
                golden.Root!.SetAttributeValue("branches-covered", "2"); break;
            case "changed-owner": golden.Descendants("class").Single().SetAttributeValue("name", "Other"); break;
            case "wrong-root-total": golden.Root!.SetAttributeValue("lines-valid", "2"); break;
            case "one-original": originals = [(missed, root)]; break;
            case "empty-original": originals = [(missed, root), (XDocument.Parse("<coverage/>"), root)]; break;
            case "null-originals": originals = null!; break;
            case "no-originals": originals = []; break;
            case "malformed-point": partial.Descendants("method").Single().Element("lines")!.Element("line")!.SetAttributeValue("hits", "2147483648"); break;
            case "original-negative-covered": partial.Root!.SetAttributeValue("lines-covered", "-1"); break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        Assert.Throws<InvalidDataException>(() => CoverageFanInIndependentVerifier.VerifyNativeCollection(originals, golden));
    }

    [Theory]
    [InlineData("lines", 2, 3)]
    [InlineData("branches", 3, 4)]
    public void NativeVerifierAcceptsValidLargerOriginalSummariesButDerivesProjectionFromSerializedFacts(
        string dimension, int covered, int valid)
    {
        const string root = "/consumer";
        var original = XDocument.Parse(Fixture.Report);
        var otherOriginal = XDocument.Parse(Fixture.Report);
        var golden = XDocument.Parse(Fixture.Report);
        original.Root!.SetAttributeValue(dimension + "-covered", covered);
        original.Root.SetAttributeValue(dimension + "-valid", valid);
        var retainedSummary = original.ToString(SaveOptions.DisableFormatting);

        CoverageFanInIndependentVerifier.VerifyNativeCollection(
            [(original, root), (otherOriginal, root)], golden);

        Assert.Equal(retainedSummary, original.ToString(SaveOptions.DisableFormatting));
        Assert.Equal("1", golden.Root!.Attribute("lines-valid")!.Value);
        Assert.Equal("1", golden.Root.Attribute("lines-covered")!.Value);
        Assert.Equal("2", golden.Root.Attribute("branches-valid")!.Value);
        Assert.Equal("2", golden.Root.Attribute("branches-covered")!.Value);
        // Unknown summary-only points remain in original evidence, not in the serialized-point projection.
        golden.Root.SetAttributeValue(dimension + "-valid", valid);
        Assert.Throws<InvalidDataException>(() => CoverageFanInIndependentVerifier.VerifyNativeCollection(
            [(original, root), (otherOriginal, root)], golden));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("bad-shape")]
    [InlineData("traversal")]
    [InlineData("wrong-prefix")]
    [InlineData("missing-directory")]
    [InlineData("missing-report")]
    [InlineData("two-reports")]
    [InlineData("duplicate-project")]
    [InlineData("failed-project")]
    [InlineData("depth")]
    [InlineData("cancelled")]
    public void AttachmentDiscoveryBindsSuccessfulProjectInvocationsAndRejectsAmbiguity(string fault)
    {
        using var temp = TestDirectory.Create();
        var collection = temp.CreateDirectory("collection");
        var invocation = "projects/a/collector-results/invocation";
        var attachment = temp.WriteFile("collection/" + invocation + "/attachment/coverage.cobertura.xml", Fixture.Report);
        // This second canonical copy is not original collector evidence.
        temp.WriteFile("collection/projects/a/coverage.cobertura.xml", "<coverage/>");
        switch (fault)
        {
            case "valid": break;
            case "bad-shape": invocation = "projects/a/collector-results"; break;
            case "traversal": invocation = "projects/../collector-results/invocation"; break;
            case "wrong-prefix": invocation = "other/a/collector-results/invocation"; break;
            case "missing-directory": invocation = "projects/a/collector-results/missing"; break;
            case "missing-report": File.Delete(attachment); break;
            case "two-reports": temp.WriteFile("collection/" + invocation + "/second/coverage.cobertura.xml", Fixture.Report); break;
            case "depth":
                File.Delete(attachment);
                temp.WriteFile("collection/" + invocation + "/a/b/c/coverage.cobertura.xml", Fixture.Report); break;
        }
        var entries = new JsonArray
        {
            new JsonObject
            {
                ["project"] = Fixture.Projects[0], ["exitCode"] = fault == "failed-project" ? 1 : 0,
                ["executionStatus"] = "completed", ["coverageArtifactStatus"] = "produced",
                ["invocationDirectory"] = invocation
            }
        };
        if (fault == "duplicate-project") entries.Add(entries[0]!.DeepClone());
        WriteDiscoveryTimings(collection, entries);
        var expected = DiscoveryExpected(fault == "depth" ? 1 : 64);
        using var cancellation = new CancellationTokenSource();
        if (fault == "cancelled") cancellation.Cancel();
        var discover = () => CoverageFanInEngine.FindNativeReports(collection, [Fixture.Projects[0]], expected, cancellation.Token);
        if (fault == "valid") Assert.Equal(attachment, Assert.Single(discover().ReportPaths).Value);
        else if (fault == "cancelled") Assert.ThrowsAny<OperationCanceledException>(discover);
        else if (fault == "missing-directory") Assert.ThrowsAny<IOException>(discover);
        else Assert.Throws<InvalidDataException>(discover);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AttachmentDiscoveryRejectsLinkedInvocationAndAttachmentDirectories(bool linkInvocation)
    {
        using var temp = TestDirectory.Create();
        var collection = temp.CreateDirectory("collection");
        var outside = temp.CreateDirectory("outside");
        temp.WriteFile("outside/coverage.cobertura.xml", Fixture.Report);
        var parent = temp.CreateDirectory("collection/projects/a/collector-results");
        var invocation = Path.Join(parent, "invocation");
        if (linkInvocation) TestFileSystem.CreateDirectoryLinkOrSkip(invocation, outside);
        else
        {
            Directory.CreateDirectory(invocation);
            TestFileSystem.CreateDirectoryLinkOrSkip(Path.Join(invocation, "attachment"), outside);
        }
        WriteDiscoveryTimings(collection, new JsonArray(new JsonObject
        {
            ["project"] = Fixture.Projects[0],
            ["exitCode"] = 0,
            ["executionStatus"] = "completed",
            ["coverageArtifactStatus"] = "produced",
            ["invocationDirectory"] = "projects/a/collector-results/invocation"
        }));
        var before = File.ReadAllBytes(Path.Join(outside, "coverage.cobertura.xml"));

        Assert.ThrowsAny<IOException>(() => CoverageFanInEngine.FindNativeReports(
            collection, [Fixture.Projects[0]], DiscoveryExpected(), CancellationToken.None));
        Assert.Equal(before, File.ReadAllBytes(Path.Join(outside, "coverage.cobertura.xml")));
    }

    [Fact]
    public void AttachmentDiscoveryMapsOutOfOrderTimingEntriesToTheirOwnOriginals()
    {
        using var temp = TestDirectory.Create();
        var collection = temp.CreateDirectory("collection");
        var first = temp.WriteFile("collection/projects/a/collector-results/first/id/coverage.cobertura.xml", Fixture.Report);
        var second = temp.WriteFile("collection/projects/b/collector-results/second/id/coverage.cobertura.xml", Fixture.Report + "\n");
        temp.WriteFile("collection/coverage.cobertura.xml", "canonical is not evidence");
        var projects = new JsonArray();
        foreach (var index in new[] { 1, 0 })
            projects.Add(new JsonObject
            {
                ["project"] = Fixture.Projects[index],
                ["exitCode"] = 0,
                ["executionStatus"] = "completed",
                ["coverageArtifactStatus"] = "produced",
                ["invocationDirectory"] = index == 0 ? "projects/a/collector-results/first" : "projects/b/collector-results/second"
            });
        WriteDiscoveryTimings(collection, projects, 2);
        var expected = DiscoveryExpected();
        var timingsPath = TestPathUtils.PathUnder(collection, "timings.json");
        var timingsBytes = File.ReadAllBytes(timingsPath);
        var selection = CoverageFanInEngine.FindNativeReports(collection, Fixture.Projects, expected, CancellationToken.None);

        Assert.Equal(first, selection.NativeReports[Fixture.Projects[0]].Path);
        Assert.Equal(second, selection.NativeReports[Fixture.Projects[1]].Path);
        Assert.Equal(first, selection.ReportPaths[Fixture.Projects[0]]);
        Assert.Equal(second, selection.ReportPaths[Fixture.Projects[1]]);
        Assert.Equal(timingsPath, selection.TimingsPath);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(timingsBytes)), selection.TimingsHash);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(first))),
            selection.NativeReports[Fixture.Projects[0]].Sha256);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(second))),
            selection.NativeReports[Fixture.Projects[1]].Sha256);
        Assert.Equal(timingsBytes, File.ReadAllBytes(timingsPath));
    }

    [Fact]
    public void NativeReportSelectionSnapshotsProjectPathAndHashTogether()
    {
        const string project = "project";
        var mutableReports = new Dictionary<string, CoverageFanInEngine.NativeReportSelectionEntry>(StringComparer.Ordinal)
        {
            [project] = new("original-path", "original-sha256")
        };
        var selection = new CoverageFanInEngine.NativeReportSelection(mutableReports, "timings-path", "timings-sha256");

        mutableReports[project] = new("replacement-path", "replacement-sha256");

        Assert.Equal("original-path", selection.NativeReports[project].Path);
        Assert.Equal("original-sha256", selection.NativeReports[project].Sha256);
        Assert.Equal("original-path", selection.ReportPaths[project]);
    }

    [Fact]
    public void AttachmentDiscoveryRejectsTheSameSelectedPathForMultipleProjects()
    {
        using var temp = TestDirectory.Create();
        var collection = temp.CreateDirectory("collection");
        var attachmentDirectory = TestPathUtils.PathUnder(collection,
            "projects", "a", "collector-results", "invocation", "attachment");
        Directory.CreateDirectory(attachmentDirectory);
        File.WriteAllText(TestPathUtils.PathUnder(attachmentDirectory, "coverage.cobertura.xml"), Fixture.Report);
        const string invocation = "projects/a/collector-results/invocation";
        var projects = new JsonArray();
        foreach (var project in Fixture.Projects)
            projects.Add(new JsonObject
            {
                ["project"] = project,
                ["exitCode"] = 0,
                ["executionStatus"] = "completed",
                ["coverageArtifactStatus"] = "produced",
                ["invocationDirectory"] = invocation
            });
        WriteDiscoveryTimings(collection, projects, Fixture.Projects.Length);

        var error = Assert.Throws<InvalidDataException>(() => CoverageFanInEngine.FindNativeReports(
            collection, Fixture.Projects, DiscoveryExpected(), CancellationToken.None));
        Assert.Equal("Duplicate original collector attachment path.", error.Message);
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("same-length-mutation")]
    [InlineData("missing-selected")]
    [InlineData("same-length-timings-mutation")]
    public void NativeSelectionBindsTimingsAndReportsToTheRetainedCaptureRead(string change)
    {
        using var temp = TestDirectory.Create();
        var collection = temp.CreateDirectory("collection");
        var selected = temp.WriteFile("collection/projects/a/collector-results/invocation/attachment/coverage.cobertura.xml",
            Fixture.Report);
        WriteDiscoveryTimings(collection, new JsonArray(new JsonObject
        {
            ["project"] = Fixture.Projects[0],
            ["exitCode"] = 0,
            ["executionStatus"] = "completed",
            ["coverageArtifactStatus"] = "produced",
            ["invocationDirectory"] = "projects/a/collector-results/invocation"
        }));
        var timingsPath = TestPathUtils.PathUnder(collection, "timings.json");
        if (change == "same-length-timings-mutation") File.AppendAllText(timingsPath, "\n");
        var expected = DiscoveryExpected();
        var original = File.ReadAllBytes(selected);
        var originalTimings = File.ReadAllBytes(timingsPath);
        var budget = new CoverageFanInBudget(expected.Bounds.TotalBytes, expected.Bounds.TotalRecords);
        var selection = CoverageFanInEngine.FindNativeReports(collection, [Fixture.Projects[0]], expected,
            CancellationToken.None, budget);
        Assert.Equal(selected, selection.NativeReports[Fixture.Projects[0]].Path);
        Assert.Equal(selected, selection.ReportPaths[Fixture.Projects[0]]);
        Assert.Equal(timingsPath, selection.TimingsPath);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(originalTimings)), selection.TimingsHash);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(original)),
            selection.NativeReports[Fixture.Projects[0]].Sha256);

        if (change == "same-length-mutation")
        {
            var modified = Encoding.UTF8.GetBytes(Fixture.Report.Replace("hits=\"1\"", "hits=\"2\"", StringComparison.Ordinal));
            Assert.Equal(original.Length, modified.Length);
            Assert.NotEqual(original, modified);
            File.WriteAllBytes(selected, modified);
        }
        else if (change == "missing-selected") File.Delete(selected);
        else if (change == "same-length-timings-mutation")
        {
            var modified = originalTimings.ToArray();
            Assert.Equal((byte)'\n', modified[^1]);
            modified[^1] = (byte)' ';
            Assert.NotEqual(originalTimings, modified);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(originalTimings), JsonNode.Parse(modified)));
            File.WriteAllBytes(timingsPath, modified);
        }

        using var io = new CoverageFanInIO(expected.Bounds, CancellationToken.None, budget);
        io.Acquire([(collection, false), (Path.GetDirectoryName(selected)!, false)], requireCoordination: false);
        if (change == "same-length-mutation")
            Assert.Equal("Selected collector attachment changed before capture.",
                Assert.Throws<InvalidDataException>(() => selection.Verify(io)).Message);
        else if (change == "missing-selected")
            Assert.ThrowsAny<IOException>(() => selection.Verify(io));
        else if (change == "same-length-timings-mutation")
            Assert.Equal("Collected project-to-attachment timing binding changed before capture.",
                Assert.Throws<InvalidDataException>(() => selection.Verify(io)).Message);
        else
        {
            selection.Verify(io);
            Assert.Equal(original, io.Read(selected, xml: true));
            Assert.Equal(originalTimings, io.Read(timingsPath));
            io.VerifyBindings();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AttachmentDiscoveryRejectsSelectionsOutsideXmlOrTotalByteBudget(bool xmlLimit)
    {
        using var temp = TestDirectory.Create();
        var collection = temp.CreateDirectory("collection");
        var selected = temp.WriteFile("collection/projects/a/collector-results/invocation/attachment/coverage.cobertura.xml",
            Fixture.Report);
        WriteDiscoveryTimings(collection, new JsonArray(new JsonObject
        {
            ["project"] = Fixture.Projects[0],
            ["exitCode"] = 0,
            ["executionStatus"] = "completed",
            ["coverageArtifactStatus"] = "produced",
            ["invocationDirectory"] = "projects/a/collector-results/invocation"
        }));
        var reportBytes = File.ReadAllBytes(selected);
        var timingsBytes = File.ReadAllBytes(TestPathUtils.PathUnder(collection, "timings.json"));
        var expected = xmlLimit
            ? DiscoveryExpected(xmlBytes: reportBytes.LongLength - 1)
            : DiscoveryExpected(totalBytes: reportBytes.LongLength + timingsBytes.LongLength - 1);
        Assert.Throws<InvalidDataException>(() => CoverageFanInEngine.FindNativeReports(
            collection, [Fixture.Projects[0]], expected, CancellationToken.None));
        Assert.Equal(reportBytes, File.ReadAllBytes(selected));
    }

    [Fact]
    public void AttachmentDiscoveryEnforcesTheCumulativeEntryBudgetAcrossDirectoriesAndProjects()
    {
        using var temp = TestDirectory.Create();
        var collection = temp.CreateDirectory("collection");
        const string invocationA = "projects/a/collector-results/invocation";
        const string invocationB = "projects/b/collector-results/invocation";
        var first = temp.CreateDirectory(TestPathUtils.RelativePath("collection", invocationA, "first"));
        var second = temp.CreateDirectory(TestPathUtils.RelativePath("collection", invocationA, "second"));
        // Two directories, 9,998 diagnostics and one report exceed the real budget by one.
        for (var index = 0; index < 4999; index++)
        {
            File.WriteAllBytes(TestPathUtils.PathUnder(first, "diagnostic-" + index), []);
            File.WriteAllBytes(TestPathUtils.PathUnder(second, "diagnostic-" + index), []);
        }
        File.WriteAllText(TestPathUtils.PathUnder(first, "coverage.cobertura.xml"), Fixture.Report);
        WriteDiscoveryTimings(collection, new JsonArray(Project(0, invocationA)));
        AssertOverBudget([Fixture.Projects[0]]);

        // Move one intact subtree to a second project. Each invocation now has exactly
        // one report and fits individually, but their combined inventory still exceeds the cap.
        var other = temp.CreateDirectory(TestPathUtils.RelativePath("collection", invocationB));
        var moved = TestPathUtils.PathUnder(other, "second");
        Directory.Move(second, moved);
        File.WriteAllText(TestPathUtils.PathUnder(moved, "coverage.cobertura.xml"), Fixture.Report);
        WriteDiscoveryTimings(collection, new JsonArray(Project(0, invocationA), Project(1, invocationB)), 2);
        AssertOverBudget(Fixture.Projects);

        static JsonObject Project(int index, string invocation) => new()
        {
            ["project"] = Fixture.Projects[index],
            ["exitCode"] = 0,
            ["executionStatus"] = "completed",
            ["coverageArtifactStatus"] = "produced",
            ["invocationDirectory"] = invocation
        };

        void AssertOverBudget(string[] projects)
        {
            var error = Assert.Throws<InvalidDataException>(() => CoverageFanInEngine.FindNativeReports(
                collection, projects, DiscoveryExpected(), CancellationToken.None));
            Assert.Equal("Collector attachment discovery exceeds budget.", error.Message);
        }
    }

    private static void WriteDiscoveryTimings(string collection, JsonArray projects, int count = 1) =>
        File.WriteAllText(Path.Join(collection, "timings.json"), new JsonObject
        {
            ["configuration"] = "Release",
            ["coverageDriver"] = "collector",
            ["merge"] = new JsonObject { ["exitCode"] = 0 },
            ["artifacts"] = new JsonObject { ["coverageFiles"] = count },
            ["projects"] = projects
        }.ToJsonString());

    [Fact]
    public async Task SolutionCollectionSuppliesASelectedCaptureThroughIndependentVerification()
    {
        using var fixture = await source.CreateAsync();
        var policy = fixture.Policy with
        {
            Supplements = [fixture.Policy.Supplements[0] with
            { Filter = "solution", TestProjects = [Fixture.Projects[1]] }]
        };
        // Use the adapter layout: capture/ must not overlap the selected timings directory.
        var output = TestPathUtils.PathUnder(fixture.Temp.Path, "adapter");
        var native = TestPathUtils.PathUnder(output, "capture");
        var (inputs, timings) = NativeCoverageCaptureInputs.FromSolutionCollection(Path.GetDirectoryName(fixture.Timings)!,
            Fixture.Projects, [Fixture.Projects[1]], "Release", checked((int)new CoverageOperationLimits().JsonBytes), output);
        Directory.CreateDirectory(Path.GetDirectoryName(inputs.TimingsPath)!);
        await File.WriteAllBytesAsync(inputs.TimingsPath, timings);

        AssertSuccess(await CoverageFanIn.CaptureAsync(new(policy, fixture.Repository, fixture.Primary, "primary",
            fixture.RawPaths[Fixture.Projects[0]], fixture.Timings)));
        AssertSuccess(await CoverageFanIn.CaptureAsync(fixture.NativeRequest() with
        { Policy = policy, OutputDirectory = native, TimingsPath = inputs.TimingsPath, RawCoveragePaths = inputs.RawCoveragePaths }));
        Assert.Equal(File.ReadAllBytes(fixture.RawPaths[Fixture.Projects[1]]),
            File.ReadAllBytes(TestPathUtils.PathUnder(native, Fixture.Collector(0))));
        AssertSuccess(await CoverageFanIn.ComposeAsync(fixture.Compose() with
        { Policy = policy, SupplementaryCaptureDirectories = [native] }));
        var accepted = await CoverageFanIn.AcceptAsync(fixture.Accept() with
        { Policy = policy, SupplementaryCaptureDirectories = [native] });
        AssertSuccess(accepted);
        Assert.True(accepted.Accepted);
        AssertSuccess(await CoverageFanIn.VerifyAsync(fixture.Verify() with
        { Policy = policy, SupplementaryCaptureDirectories = [native] }));
    }

    private static CoverageFanInExpected DiscoveryExpected(int depth = 64, long xmlBytes = 536870912,
        long totalBytes = 4294967296)
    {
        var policy = CoveragePolicyEncoding.Freeze(new(
            new(new string('a', 40), new string('b', 40), "10.0.402", "Release"),
            new("local", "native-discovery", "run", 1), [Fixture.Projects[0]], [], new(CoverageGateMode.AggregateOnly),
            Limits: new(XmlBytes: xmlBytes, TotalBytes: totalBytes, Depth: depth)));
        return new(CoveragePolicyEncoding.ToElement(policy), CoveragePolicyEncoding.Digest(policy));
    }

    [Fact]
    public async Task IndexedOriginalsRetainBytesAndImportAcceptVerifyWithExplicitAndFallbackInventory()
    {
        using var fixture = await source.CreateAsync(includeFallback: true);
        await fixture.CapturePrimary();
        var inputs = NativeCoverageCaptureInputs.FromCollection(Path.GetDirectoryName(fixture.Timings)!,
            Fixture.Projects, checked((int)new CoverageOperationLimits().JsonBytes));
        Assert.Equal(Fixture.Projects, fixture.Policy.TestProjects);
        Assert.Collection(fixture.Policy.Supplements,
            supplement => Assert.Equal(Fixture.Projects, supplement.TestProjects),
            supplement => Assert.Null(supplement.TestProjects));

        var request = fixture.NativeRequest() with { TimingsPath = inputs.TimingsPath, RawCoveragePaths = inputs.RawCoveragePaths };
        var receivingDirectories = new List<string>();
        foreach (var supplement in fixture.Policy.Supplements)
        {
            var nativePath = TestPathUtils.PathUnder(fixture.Temp.Path, supplement.Id);
            var captured = await CoverageFanIn.CaptureAsync(request with
            {
                ProducerId = supplement.Id,
                OutputDirectory = nativePath
            });
            AssertSuccess(captured);
            Assert.Equal(CoverageObservation.TrustedProducer, captured.Observation);
            Assert.Equal(Fixture.PayloadNames.Append("generation.json").Order(StringComparer.Ordinal).ToArray(),
                captured.Artifacts.Select(item => item.Role).Order(StringComparer.Ordinal).ToArray());

            using var inventory = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(nativePath, "collector-inventory.json")));
            Assert.Equal(1, inventory.RootElement.GetProperty("schemaVersion").GetInt32());
            var reports = inventory.RootElement.GetProperty("reports").EnumerateArray().ToArray();
            Assert.Equal(Fixture.Projects, reports.Select(item => item.GetProperty("project").GetString()).ToArray());
            for (var index = 0; index < reports.Length; index++)
            {
                Assert.Equal(Fixture.Collector(index), reports[index].GetProperty("file").GetString());
                Assert.Equal(File.ReadAllBytes(fixture.RawPaths[Fixture.Projects[index]]),
                    File.ReadAllBytes(TestPathUtils.PathUnder(nativePath, Fixture.Collector(index))));
            }
            Assert.Equal(File.ReadAllBytes(fixture.Timings), File.ReadAllBytes(TestPathUtils.PathUnder(nativePath, "timings.json")));

            var transported = fixture.Transport(nativePath);
            var receivingPath = TestPathUtils.PathUnder(fixture.Temp.Path, "receiving-" + supplement.Id);
            var importRequest = fixture.Import(transported) with
            {
                ProducerId = supplement.Id,
                OutputDirectory = receivingPath
            };
            var imported = await CoverageFanIn.CaptureAsync(importRequest);
            AssertSuccess(imported);
            Assert.True(imported.Effects.Imported);
            Assert.Equal(CoverageObservation.TrustedProducer, imported.Observation);
            var replaced = await CoverageFanIn.CaptureAsync(importRequest with { OutputMode = CoverageOutputMode.ReplaceOwned });
            AssertSuccess(replaced);
            Assert.NotEqual(imported.Effects.Generation, replaced.Effects.Generation);
            Assert.False(replaced.Effects.OutputCreated);
            Assert.Equal(File.ReadAllBytes(TestPathUtils.PathUnder(transported, "manifest.json")),
                File.ReadAllBytes(TestPathUtils.PathUnder(receivingPath, "manifest.json")));
            receivingDirectories.Add(receivingPath);
        }

        var compose = fixture.Compose() with { SupplementaryCaptureDirectories = receivingDirectories };
        var accept = fixture.Accept() with { SupplementaryCaptureDirectories = receivingDirectories };
        var verify = fixture.Verify() with { SupplementaryCaptureDirectories = receivingDirectories };
        AssertSuccess(await CoverageFanIn.ComposeAsync(compose));
        var accepted = await CoverageFanIn.AcceptAsync(accept);
        AssertSuccess(accepted);
        Assert.True(accepted.Accepted);
        Assert.True(accepted.Verified);
        Assert.True(accepted.Effects.Imported);
        Assert.Equal("PatchAccepted", accepted.PatchOutcome);
        var verified = await CoverageFanIn.VerifyAsync(verify);
        AssertSuccess(verified);
        Assert.True(verified.Verified);

        foreach (var receivingPath in receivingDirectories)
        {
            var retainedCollector = TestPathUtils.PathUnder(receivingPath, Fixture.Collector(1));
            var original = File.ReadAllBytes(retainedCollector);
            File.AppendAllText(retainedCollector, "\n<!-- changed after acceptance -->");
            Assert.NotEqual(CoverageOperationOutcome.Succeeded, (await CoverageFanIn.VerifyAsync(verify)).Outcome);
            Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.Accepted, "acceptance.json")));
            File.WriteAllBytes(retainedCollector, original);
            Assert.Equal(original, File.ReadAllBytes(retainedCollector));
        }

        // Both producer mutations were rejected independently. One clean verification after both exact restores
        // proves the accepted composition remains valid without repeating the same full verification pass.
        AssertSuccess(await CoverageFanIn.VerifyAsync(verify));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndexedPayloadOverflowIsRejectedBeforeCaptureOrCollectionStarts(bool collect)
    {
        using var fixture = await source.CreateAsync();
        var projectCount = CoverageFanInPublication.MaximumPayloadFiles - 4 - 2 + 1;
        var projects = Enumerable.Range(0, projectCount)
            .Select(index => $"checks/limit-{index:D4}.csproj").ToArray();
        var policy = fixture.Policy with
        {
            Supplements = fixture.Policy.Supplements.Select(supplement => supplement with { TestProjects = projects }).ToArray(),
            ContractVersion = 3,
            ReportProfileId = CoverageFanInReportProfiles.CoverletCoberturaAsync
        };
        var assembly = TestPathUtils.PathUnder(fixture.Repository, "compiler-input/TestFixture.dll");
        var collection = TestPathUtils.PathUnder(Path.GetDirectoryName(fixture.Native)!, "collection");
        using var progress = new StringWriter();
        CoverageFanInResult result;
        if (collect)
        {
            var request = new CoverageCollectRequest(policy, fixture.Repository, fixture.Native, collection, "native", 180)
            {
                CompilerSymbolAssemblies = [assembly]
            };
            result = await CoverageFanIn.CollectAndCaptureAsync(request, progress: progress);
        }
        else
        {
            var rawPaths = projects.Select((project, index) => new KeyValuePair<string, string>(project,
                TestPathUtils.PathUnder(fixture.Repository, $"producer/limit-{index:D4}.xml")))
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
            result = await CoverageFanIn.CaptureAsync(fixture.NativeRequest() with
            {
                Policy = policy,
                RawCoveragePaths = rawPaths,
                CompilerSymbolAssemblies = [assembly]
            });
        }

        Assert.Equal(CoverageOperationOutcome.Rejected, result.Outcome);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("limit-exceeded", diagnostic.Cause);
        Assert.Equal("payload", diagnostic.Field);
        Assert.Empty(progress.ToString());
        Assert.False(Directory.Exists(collection));
        Assert.False(Directory.Exists(fixture.Native));
    }

    [Fact]
    public async Task Async_profile_retains_compiler_symbols_in_both_captures_and_rejects_tampered_transport()
    {
        using var fixture = await source.CreateAsync();
        var symbols = fixture.PrepareCompilerSymbols();
        await fixture.CapturePrimary(symbols);
        AssertSuccess(await CoverageFanIn.CaptureAsync(fixture.NativeRequest() with { CompilerSymbolAssemblies = symbols }));
        var transport = fixture.Transport();
        var retainedAssembly = TestPathUtils.PathUnder(transport, "compiler-0000.dll");
        var retainedPdb = TestPathUtils.PathUnder(transport, "compiler-0000.pdb");
        Assert.Equal(File.ReadAllBytes(symbols[0]), File.ReadAllBytes(retainedAssembly));
        var original = await File.ReadAllBytesAsync(retainedPdb);
        Assert.Equal(await File.ReadAllBytesAsync(Path.ChangeExtension(symbols[0], ".pdb")), original);

        await File.AppendAllTextAsync(retainedPdb, "altered");
        var rejected = await CoverageFanIn.CaptureAsync(fixture.Import(transport));
        Assert.NotEqual(CoverageOperationOutcome.Succeeded, rejected.Outcome);
        Assert.False(Directory.Exists(fixture.Receiving));

        await File.WriteAllBytesAsync(retainedPdb, original);
        AssertSuccess(await CoverageFanIn.CaptureAsync(fixture.Import(transport)));
        AssertSuccess(await CoverageFanIn.ComposeAsync(fixture.Compose()));
        Assert.Equal(original, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(fixture.Primary, "compiler-0000.pdb")));
        Assert.Equal(original, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(fixture.Receiving, "compiler-0000.pdb")));
    }

    [Fact]
    public async Task TwoPartialOriginalsCannotInventFullBranchCoverage()
    {
        using var fixture = await source.CreateAsync();
        foreach (var path in fixture.RawPaths.Values)
            File.WriteAllText(path, Fixture.Report.Replace("branches-covered=\"2\"", "branches-covered=\"1\"", StringComparison.Ordinal)
                .Replace("100% (2/2)", "50% (1/2)", StringComparison.Ordinal));

        AssertSuccess(await CoverageFanIn.CaptureAsync(fixture.NativeRequest()));

        var projected = XDocument.Load(Path.Join(fixture.Native, "coverage.cobertura.xml"));
        Assert.Equal("1", projected.Root!.Attribute("branches-covered")!.Value);
        Assert.Equal("2", projected.Root.Attribute("branches-valid")!.Value);
        Assert.Equal("50% (1/2)", projected.Descendants("class").Single().Element("lines")!.Element("line")!
            .Attribute("condition-coverage")!.Value);
        Assert.Equal(File.ReadAllBytes(fixture.RawPaths[Fixture.Projects[0]]), File.ReadAllBytes(Path.Join(fixture.Native, Fixture.Collector(0))));
    }

    [Theory]
    [InlineData("missing-project")]
    [InlineData("unknown-project")]
    [InlineData("same-path")]
    [InlineData("missing-timings")]
    [InlineData("failed-project")]
    [InlineData("legacy-single")]
    [InlineData("conflicting-normalized")]
    [InlineData("conflicting-single")]
    public async Task CaptureRejectsIncompleteOrAmbiguousOriginalInventoryBeforePublication(string fault)
    {
        using var fixture = await source.CreateAsync();
        var request = fixture.NativeRequest();
        var paths = fixture.RawPaths.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        switch (fault)
        {
            case "missing-project": paths.Remove(Fixture.Projects[1]); break;
            case "unknown-project": paths["checks/Other.csproj"] = paths[Fixture.Projects[1]]; paths.Remove(Fixture.Projects[1]); break;
            case "same-path": paths[Fixture.Projects[1]] = paths[Fixture.Projects[0]]; break;
            case "missing-timings": request = request with { TimingsPath = null }; break;
            case "failed-project":
                var timings = JsonNode.Parse(File.ReadAllBytes(fixture.Timings))!;
                timings["projects"]![1]!["exitCode"] = 1;
                File.WriteAllText(fixture.Timings, timings.ToJsonString());
                break;
            case "legacy-single":
                request = request with
                {
                    RawCoveragePaths = null,
                    TimingsPath = null,
                    CoveragePath = paths[Fixture.Projects[0]],
                    RawCoveragePath = paths[Fixture.Projects[0]]
                };
                break;
            case "conflicting-normalized": request = request with { CoveragePath = paths[Fixture.Projects[0]] }; break;
            case "conflicting-single": request = request with { RawCoveragePath = paths[Fixture.Projects[0]] }; break;
            default: throw new ArgumentOutOfRangeException(nameof(fault));
        }
        if (fault != "legacy-single") request = request with { RawCoveragePaths = paths };

        var result = await CoverageFanIn.CaptureAsync(request);

        Assert.NotEqual(CoverageOperationOutcome.Succeeded, result.Outcome);
        Assert.False(result.Effects.GenerationCommitted);
        Assert.False(Directory.Exists(fixture.Native));
    }

    [Theory]
    [InlineData("missing-project")]
    [InlineData("duplicate-project")]
    [InlineData("swapped-projects")]
    [InlineData("duplicate-file")]
    [InlineData("swapped-files")]
    [InlineData("outside-file")]
    [InlineData("wrong-schema")]
    [InlineData("reports-object")]
    [InlineData("extra-index-field")]
    [InlineData("duplicate-json-field")]
    [InlineData("malformed-index")]
    [InlineData("missing-raw")]
    [InlineData("changed-raw")]
    [InlineData("changed-projection")]
    [InlineData("unknown-file")]
    [InlineData("incomplete-timings")]
    [InlineData("duplicate-timings-project")]
    [InlineData("failed-timings-project")]
    [InlineData("legacy-single")]
    public async Task ImportRejectsSemanticTamperingEvenWithRefreshedPayloadHashes(string fault)
    {
        using var fixture = await source.CreateImportAsync();
        var transported = fixture.Transport();
        Mutate(transported, fault);
        RefreshHashes(transported);

        var result = await CoverageFanIn.CaptureAsync(fixture.Import(transported));

        Assert.NotEqual(CoverageOperationOutcome.Succeeded, result.Outcome);
        Assert.False(result.Effects.Imported && result.Effects.GenerationCommitted);
        Assert.False(Directory.Exists(fixture.Receiving));
    }

    [Fact]
    public async Task InvalidImportedReplacementsPreserveThePriorOwnedGeneration()
    {
        using var fixture = await source.CreateImportAsync();
        var clean = fixture.Transport();
        var imported = await CoverageFanIn.CaptureAsync(fixture.Import(clean));
        AssertSuccess(imported);
        Assert.True(imported.Effects.Imported);
        var before = Snapshot(fixture.Receiving);

        // Each attempt must leave exactly the same generation for the next one. Make a fresh
        // transport per fault so that the first rejection cannot mask a later corruption.
        foreach (var fault in new[] { "changed-raw", "changed-projection", "duplicate-project" })
        {
            var damaged = fixture.Transport();
            Mutate(damaged, fault);
            RefreshHashes(damaged);

            var result = await CoverageFanIn.CaptureAsync(fixture.Import(damaged) with { OutputMode = CoverageOutputMode.ReplaceOwned });

            Assert.True(result.Outcome != CoverageOperationOutcome.Succeeded, fault);
            Assert.False(result.Effects.GenerationCommitted, fault);
            Assert.Equal(before, Snapshot(fixture.Receiving));
        }

        // Check the receiver still admits a valid replacement, including its ownership marker.
        var replaced = await CoverageFanIn.CaptureAsync(fixture.Import(clean) with { OutputMode = CoverageOutputMode.ReplaceOwned });
        AssertSuccess(replaced);
        Assert.True(replaced.Effects.Imported);
        Assert.NotEqual(imported.Effects.Generation, replaced.Effects.Generation);
    }

    private static void Mutate(string directory, string fault)
    {
        var indexPath = Path.Join(directory, "collector-inventory.json");
        var index = JsonNode.Parse(File.ReadAllBytes(indexPath))!;
        var reports = index["reports"]!.AsArray();
        switch (fault)
        {
            case "missing-project": reports.RemoveAt(1); break;
            case "duplicate-project": reports[1]!["project"] = reports[0]!["project"]!.GetValue<string>(); break;
            case "swapped-projects":
                reports[0]!["project"] = Fixture.Projects[1]; reports[1]!["project"] = Fixture.Projects[0]; break;
            case "duplicate-file": reports[1]!["file"] = Fixture.Collector(0); break;
            case "swapped-files": reports[0]!["file"] = Fixture.Collector(1); reports[1]!["file"] = Fixture.Collector(0); break;
            case "outside-file": reports[0]!["file"] = "../collector-0000.cobertura.xml"; break;
            case "wrong-schema": index["schemaVersion"] = 2; break;
            case "reports-object": index["reports"] = new JsonObject(); break;
            case "extra-index-field": index["unexpected"] = true; break;
            case "duplicate-json-field": File.WriteAllText(indexPath, "{\"schemaVersion\":1,\"schemaVersion\":1,\"reports\":[]}"); return;
            case "malformed-index": File.WriteAllText(indexPath, "{"); return;
            case "missing-raw": File.Delete(Path.Join(directory, Fixture.Collector(1))); return;
            case "changed-raw":
                File.WriteAllText(Path.Join(directory, Fixture.Collector(1)), Fixture.Report.Replace("hits=\"1\"", "hits=\"2\"", StringComparison.Ordinal)); return;
            case "changed-projection":
                var projection = XDocument.Load(Path.Join(directory, "coverage.cobertura.xml"));
                projection.Descendants("class").Single().Element("lines")!.Element("line")!.SetAttributeValue("number", "2");
                projection.Save(Path.Join(directory, "coverage.cobertura.xml")); return;
            case "unknown-file": File.WriteAllText(Path.Join(directory, "unrecognized.txt"), "preserve"); return;
            case "incomplete-timings":
            case "duplicate-timings-project":
            case "failed-timings-project":
                var path = Path.Join(directory, "timings.json");
                var timings = JsonNode.Parse(File.ReadAllBytes(path))!;
                if (fault == "incomplete-timings") timings["projects"]!.AsArray().RemoveAt(1);
                else if (fault == "duplicate-timings-project") timings["projects"]![1]!["project"] = Fixture.Projects[0];
                else timings["projects"]![1]!["executionStatus"] = "skipped";
                File.WriteAllText(path, timings.ToJsonString()); return;
            case "legacy-single":
                File.Copy(Path.Join(directory, Fixture.Collector(0)), Path.Join(directory, "collector.cobertura.xml"));
                foreach (var name in new[] { "collector-inventory.json", "timings.json", Fixture.Collector(0), Fixture.Collector(1) })
                    File.Delete(Path.Join(directory, name));
                return;
            default: throw new ArgumentOutOfRangeException(nameof(fault));
        }
        File.WriteAllText(indexPath, index.ToJsonString());
    }

    private static void RefreshHashes(string directory)
    {
        var path = Path.Join(directory, "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllBytes(path))!;
        var files = new JsonObject();
        foreach (var item in Directory.EnumerateFiles(directory).Where(item => Path.GetFileName(item) != "manifest.json"))
            files[Path.GetFileName(item)] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(item)));
        manifest["files"] = files;
        File.WriteAllText(path, manifest.ToJsonString());
    }

    private static string[] Snapshot(string directory) => Directory.EnumerateFiles(directory)
        .Order(StringComparer.Ordinal).Select(path => Path.GetFileName(path) + ":" +
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();

    private static void AssertSuccess(CoverageFanInResult result) =>
        Assert.True(result.Outcome == CoverageOperationOutcome.Succeeded, JsonSerializer.Serialize(result));

    /// <summary>Owns the read-only two-commit checkout and the original native payload for import fault cases.</summary>
    /// <remarks>Only import tests need a prior capture. Each gets its own transport, receiving directory
    /// and artifact store. Tests that exercise capture itself always create new producer files and run IDs.</remarks>
    public sealed class NativeInputs : CoverageFanInTestRepository
    {
        private readonly Lazy<Task<Fixture>> _captured;

        /// <summary>Defers Git and capture work until a case actually needs it.</summary>
        public NativeInputs() : base(
            [(Fixture.Projects[0], "<Project Sdk=\"Microsoft.NET.Sdk\"/>"),
             (Fixture.Projects[1], "<Project Sdk=\"Microsoft.NET.Sdk\"/>"),
             ("src/Decision.cs", "class Decision { int Run() => 1; }\n")],
            ("src/Decision.cs", "class Decision { int Run() => 2; }\n"))
        {
            _captured = new(CaptureAsync);
        }

        /// <summary>Creates private producer inputs against the same unmodified source history.</summary>
        /// <param name="includeFallback">Add a second producer that inherits the primary project inventory.</param>
        internal Task<Fixture> CreateAsync(bool includeFallback = false) => Fixture.CreateProducerAsync(this, includeFallback);

        private async Task<Fixture> CaptureAsync() =>
            await CoverageFanInFixture.PrepareAsync(await CreateAsync(), async producer =>
            {
                AssertSuccess(await CoverageFanIn.CaptureAsync(producer.NativeRequest()));
                producer.ReleaseArtifactHome();
            });

        /// <summary>Uses the exact captured policy and source while isolating all imported generations.</summary>
        internal async Task<Fixture> CreateImportAsync() => Fixture.CreateImporter(await _captured.Value);

        /// <inheritdoc />
        public override void Dispose()
        {
            try
            {
                if (_captured.IsValueCreated && _captured.Value.IsCompletedSuccessfully) _captured.Value.Result.Dispose();
            }
            finally { base.Dispose(); }
        }
    }

    /// <summary>Owns the mutable directories of a single producer or importer.</summary>
    internal sealed class Fixture : CoverageFanInFixture
    {
        private readonly string? _original;

        private Fixture(string repository, string? original = null) : base(repository)
        {
            _original = original;
        }

        internal static readonly string[] Projects = ["checks/A.csproj", "checks/B.csproj"];
        internal static readonly string[] PayloadNames =
            ["collector-0000.cobertura.xml", "collector-0001.cobertura.xml", "collector-inventory.json", "coverage.cobertura.xml", "manifest.json", "timings.json"];
        internal const string Report = """
            <coverage lines-covered="1" lines-valid="1" branches-covered="2" branches-valid="2">
              <packages><package name="Consumer"><classes><class name="Decision" filename="src/Decision.cs">
                <methods><method name="Run" signature="()"><lines><line number="1" hits="1" branch="false"/></lines></method></methods>
                <lines><line number="1" hits="1" branch="true" condition-coverage="100% (2/2)"/></lines>
              </class></classes></package></packages>
            </coverage>
            """;
        internal string Native => TestPathUtils.PathUnder(Temp.Path, "native");
        internal string Primary => TestPathUtils.PathUnder(Temp.Path, "primary");
        internal string Receiving => TestPathUtils.PathUnder(Temp.Path, "receiving");
        internal string Composed => TestPathUtils.PathUnder(Temp.Path, "composed");
        internal string Accepted => TestPathUtils.PathUnder(Temp.Path, "accepted");
        internal string Timings => TestPathUtils.PathUnder(Temp.Path, "producer", "timings.json");
        internal CoverageFanInPolicy Policy { get; private set; } = null!;
        internal Dictionary<string, string> RawPaths { get; } = new(StringComparer.Ordinal);
        internal static string Collector(int index) => "collector-" + index.ToString("D4", System.Globalization.CultureInfo.InvariantCulture) + ".cobertura.xml";

        /// <summary>Shares the source identity but never the capture request or producer output.</summary>
        /// <remarks>With <paramref name="includeFallback"/>, two producers on this host use the same
        /// raw inputs and primary capture. Each has its own native, transport and receiving directories.</remarks>
        internal static async Task<Fixture> CreateProducerAsync(NativeInputs inputs, bool includeFallback)
        {
            var identity = await inputs.IdentityAsync();
            var explicitInventory = new CoverageSupplement("native", CurrentPlatform, "FullyQualifiedName~Consumer.", Projects);
            return await PrepareAsync(new Fixture(inputs.Repository), row =>
            {
                row.Policy = new(identity,
                    new("local", "native-collection-tests", Guid.NewGuid().ToString("N"), 1), Projects,
                    includeFallback
                        ? [explicitInventory, explicitInventory with { Id = "native-fallback", TestProjects = null }]
                        : [explicitInventory],
                    new(CoverageGateMode.AggregateAndPatch, DiffBase: inputs.BaseCommit));
                row.WriteInputs();
                return Task.CompletedTask;
            });
        }

        /// <summary>Imports private copies of a healthy bundle without rebuilding the producer.</summary>
        internal static Fixture CreateImporter(Fixture producer) =>
            new(producer.Repository, producer.Native) { Policy = producer.Policy };

        private void WriteInputs()
        {
            for (var index = 0; index < Projects.Length; index++)
                RawPaths.Add(Projects[index], Temp.WriteFile(TestPathUtils.RelativePath("producer", $"raw-{index}.xml"), Report));
            Temp.WriteFile("producer/timings.json", JsonSerializer.Serialize(new
            {
                configuration = "Release",
                coverageDriver = "collector",
                merge = new { exitCode = 0 },
                artifacts = new { coverageFiles = 2 },
                projects = Projects.Select((project, index) => new
                {
                    project,
                    exitCode = 0,
                    executionStatus = "completed",
                    coverageArtifactStatus = "produced",
                    coverageFile = $"raw-{index}.xml",
                    invocationDirectory = $"projects/project-{index}/collector-results/invocation"
                })
            }));
        }

        internal CoverageCaptureRequest NativeRequest() => new(Policy, Repository, Native, "native",
            TimingsPath: Timings, RawCoveragePaths: RawPaths);
        internal string[] PrepareCompilerSymbols()
        {
            Policy = Policy with
            {
                ContractVersion = 3,
                ReportProfileId = CoverageFanInReportProfiles.CoverletCoberturaAsync
            };
            const string source = "using System.Threading.Tasks; public class TestFixture { public async Task RunAsync() { await Task.Yield(); } }";
            var compiled = CoverageFanInAsyncMethodMetadataTests.Compile("TestFixture", source, "/_/src/SymbolFixture.cs");
            var directory = Temp.CreateDirectory("compiler-input");
            var assembly = TestPathUtils.PathUnder(directory, "TestFixture.dll");
            File.WriteAllBytes(assembly, compiled.Assembly);
            File.WriteAllBytes(Path.ChangeExtension(assembly, ".pdb"), compiled.Pdb);
            return [assembly];
        }
        internal async Task CapturePrimary(IReadOnlyList<string>? symbols = null) => AssertSuccess(await CoverageFanIn.CaptureAsync(
            new(Policy, Repository, Primary, "primary", RawPaths[Projects[0]], Timings) { CompilerSymbolAssemblies = symbols }));
        internal CoverageCaptureRequest Import(string transport) => new(Policy, Repository, Receiving, "native",
            ImportDirectory: transport, OriginalSourceRoot: CoverageRunOutputLease.NormalizePlatformPath(Repository));
        internal CoverageComposeRequest Compose() => new(Policy, Repository, Primary, [Receiving], Composed);
        internal CoverageAcceptRequest Accept() => new(Policy, Repository, Primary, [Receiving], Composed, Accepted);
        internal CoverageVerifyRequest Verify() => new(Policy, Repository, Primary, [Receiving], Composed, Accepted);
        /// <summary>Copies a native bundle into a new private portable-input directory.</summary>
        /// <param name="sourceDirectory">The bundle to copy, or null to use this fixture's native capture.</param>
        /// <returns>The private transport directory containing a byte-for-byte bundle copy.</returns>
        internal string Transport(string? sourceDirectory = null)
        {
            var path = Temp.CreateDirectory("transport-" + Guid.NewGuid().ToString("N"));
            foreach (var item in Directory.EnumerateFiles(sourceDirectory ?? _original ?? Native).Where(item =>
                !Path.GetFileName(item).StartsWith('.') && Path.GetFileName(item) != "generation.json"))
                File.Copy(item, TestPathUtils.PathUnder(path, Path.GetFileName(item)));
            return path;
        }
    }
}
