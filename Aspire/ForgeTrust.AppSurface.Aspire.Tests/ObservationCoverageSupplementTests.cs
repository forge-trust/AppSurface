using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class ObservationCoverageSupplementTests
{
    private const string ReportGeneratorDoctype = "<!DOCTYPE coverage SYSTEM \"http://cobertura.sourceforge.net/xml/coverage-04.dtd\">";

    [Theory]
    [InlineData("before open", "opened")]
    [InlineData("truncated", "read")]
    [InlineData("appended", "read")]
    [InlineData("shortened after read", "read")]
    public async Task ReadStableLengthAsync_RejectsReplayChangesBeforeReturningBytes(string change, string phase)
    {
        using var stream = new MemoryStream();
        stream.SetLength(change == "before open" ? 1 : 2);
        var started = false;
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            ObservationCoverageSupplement.ReadStableLengthAsync(stream, 2, "Replay", async (input, length, token) =>
            {
                started = true;
                if (change == "truncated") input.SetLength(1);
                var bytes = new byte[length];
                await input.ReadExactlyAsync(bytes, token);
                if (change == "appended") input.SetLength(3);
                if (change == "shortened after read") input.SetLength(1);
                return bytes;
            }, CancellationToken.None));

        Assert.Equal(change != "before open", started);
        Assert.Equal($"Replay changed while it was {phase}.", error.Message);
        if (change == "truncated") Assert.IsType<EndOfStreamException>(error.InnerException);
    }

    [Fact]
    public void CoveragePaths_DistinguishDirectoryBoundariesFromSharedPrefixes()
    {
        var root = Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()))!;
        var parent = TestPathUtils.PathUnder(root, "coverage");
        var child = TestPathUtils.PathUnder(parent, "projects");
        var sibling = TestPathUtils.PathUnder(root, "coverage-original");
        var terminated = parent + Path.DirectorySeparatorChar;

        Assert.True(CoveragePaths.IsSameOrDescendant(root, root));
        Assert.False(CoveragePaths.IsDescendant(root, root));
        Assert.True(CoveragePaths.IsDescendant(root, child));
        Assert.True(CoveragePaths.IsSameOrDescendant(terminated, parent));
        Assert.False(CoveragePaths.IsDescendant(parent, terminated));
        Assert.True(CoveragePaths.IsDescendant(terminated, child));
        Assert.False(CoveragePaths.IsSameOrDescendant(child, parent));
        Assert.False(CoveragePaths.Overlap(terminated, sibling, StringComparison.Ordinal));
    }

    [Fact]
    public void CoberturaReader_RejectsEmptyAndOversizedInputBeforeParsing()
    {
        var emptyError = Assert.Throws<InvalidDataException>(() => ObservationCoberturaReader.Read(
            [], ".", ObservationCoberturaReader.ReportOrigin.ReportGenerator));
        Assert.Equal("Observation coverage input file is empty or exceeds its size bound.", emptyError.Message);

        var oversized = GC.AllocateUninitializedArray<byte>(ObservationCoberturaReader.MaximumReportBytes + 1);
        var oversizedError = Assert.Throws<InvalidDataException>(() => ObservationCoberturaReader.Read(
            oversized, ".", ObservationCoberturaReader.ReportOrigin.ReportGenerator));
        Assert.Equal("Observation coverage input file is empty or exceeds its size bound.", oversizedError.Message);
    }

    [Fact]
    public void CoberturaReader_RejectsUnknownReportOrigin()
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => ObservationCoberturaReader.Read(
            [0], ".", (ObservationCoberturaReader.ReportOrigin)int.MaxValue));

        Assert.Equal("origin", error.ParamName);
    }

    [Theory]
    [InlineData("unexpected source entry")]
    [InlineData("nested source")]
    [InlineData("duplicate sources")]
    [InlineData("source attributes")]
    [InlineData("source container text")]
    public void CoberturaReader_RejectsMalformedSourceDeclarations(string defect)
    {
        using var fixture = new Fixture(syntheticRepositoryRoot: true);
        var report = XDocument.Load(fixture.InputReport);
        var sources = report.Root!.Element("sources")!;
        switch (defect)
        {
            case "unexpected source entry": sources.Add(new XElement("unexpected")); break;
            case "nested source": sources.Element("source")!.Add(new XElement("part", "path")); break;
            case "duplicate sources": report.Root.Add(new XElement("sources")); break;
            case "source attributes": sources.Element("source")!.SetAttributeValue("other", "value"); break;
            case "source container text": sources.Add("unexpected"); break;
        }

        var error = Assert.Throws<InvalidDataException>(() => ObservationCoberturaReader.Read(
            Encoding.UTF8.GetBytes(report.ToString(SaveOptions.DisableFormatting)), fixture.RepositoryRoot,
            ObservationCoberturaReader.ReportOrigin.NativeReplay));
        Assert.Contains("source declarations are malformed", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("class")]
    [InlineData("method")]
    public void CoberturaReader_RejectsLinesOutsideScoredPaths(string location)
    {
        using var fixture = new Fixture(syntheticRepositoryRoot: true);
        var report = XDocument.Load(fixture.InputReport);
        var coverageClass = fixture.SupervisionPackage(report).Elements("classes").Elements("class").Single();
        var parent = location == "class" ? coverageClass : new XElement("method");
        if (location == "method") coverageClass.Element("methods")!.Add(parent);
        parent.Add(new XElement("wrapper", new XElement("lines", new XElement("line",
            new XAttribute("number", 1), new XAttribute("hits", 1)))));

        var error = Assert.Throws<InvalidDataException>(() => ObservationCoberturaReader.Read(
            Encoding.UTF8.GetBytes(report.ToString(SaveOptions.DisableFormatting)), fixture.RepositoryRoot,
            ObservationCoberturaReader.ReportOrigin.NativeReplay));
        Assert.Contains("line outside the class or method lines", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CoberturaReader_RejectsUnixSiblingWithLiteralBackslashInSupervisionName()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture(syntheticRepositoryRoot: true);
        var sibling = TestPathUtils.PathUnder(fixture.RepositoryRoot, "Evidence", Fixture.SupervisionModule + "\\Sample.cs");
        File.WriteAllText(sibling, "test-owned sibling");
        var report = XDocument.Load(fixture.InputReport);
        fixture.SupervisionPackage(report).Elements("classes").Elements("class").Single().SetAttributeValue("filename", sibling);

        var error = Assert.Throws<InvalidDataException>(() => ObservationCoberturaReader.Read(
            Encoding.UTF8.GetBytes(report.ToString(SaveOptions.DisableFormatting)), fixture.RepositoryRoot,
            ObservationCoberturaReader.ReportOrigin.NativeReplay));
        Assert.Contains("one existing Supervision candidate source file", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Other.Module", false)]
    [InlineData(Fixture.SupervisionModule, true)]
    [InlineData(Fixture.QualificationModule, true)]
    public void CoberturaReader_TracksMethodMirrorsOnlyForOwnedReportGeneratorPackages(string? packageName, bool tracked)
    {
        var root = TestPathUtils.PathUnder(Path.GetFullPath(Path.GetTempPath()), "observation-coverage");
        var source = TestPathUtils.PathUnder(root, "LinuxWorkerProcess.cs");
        var report = Fixture.BuildReport(root, source, [new(1, true, 1, 2)]);
        var package = Assert.Single(report.Root!.Elements("packages").Elements("package"));
        package.SetAttributeValue("name", packageName);
        AddMethodLine(package, number: 1, hits: 1, branchesCovered: 1, branchesValid: 2, methodName: "Open");

        var result = ObservationCoberturaReader.Read(Encoding.UTF8.GetBytes(report.ToString(SaveOptions.DisableFormatting)),
            root, ObservationCoberturaReader.ReportOrigin.ReportGenerator);
        var point = result.GatePoints[new ObservationCoberturaReader.SourceLine(source, 1)];

        Assert.True(point.Hit);
        Assert.Equal(2, point.BranchesCovered);
        Assert.Equal(4, point.BranchesValid);
        if (tracked)
            Assert.Equal("Open", Assert.Single(point.MirroredMethods!).Name);
        else
            Assert.Null(point.MirroredMethods);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("missing method")]
    [InlineData("missing class")]
    [InlineData("empty class")]
    [InlineData("missing name")]
    [InlineData("empty name")]
    [InlineData("missing signature")]
    [InlineData("empty signature")]
    [InlineData("different hit")]
    [InlineData("different covered count")]
    [InlineData("different denominator")]
    public void CoberturaReader_DisqualifiesMismatchedMethodMirrorsWithoutChangingEarlierSnapshots(string mismatch)
    {
        var first = new ObservationCoberturaReader.MethodIdentity("Class", "Open", "()");
        var second = new ObservationCoberturaReader.MethodIdentity("Class", "Walk", "()");
        var before = ObservationCoberturaReader.LineCoverage.FirstRow(true, 1, 2, trackMirrors: true)
            .Include(true, 1, 2, first);
        (bool Hit, int Covered, int Valid, ObservationCoberturaReader.MethodIdentity? Method) row = mismatch switch
        {
            "duplicate" => (true, 1, 2, first),
            "missing method" => (true, 1, 2, null),
            "missing class" => (true, 1, 2, second with { ClassName = null }),
            "empty class" => (true, 1, 2, second with { ClassName = "" }),
            "missing name" => (true, 1, 2, second with { Name = null }),
            "empty name" => (true, 1, 2, second with { Name = "" }),
            "missing signature" => (true, 1, 2, second with { Signature = null }),
            "empty signature" => (true, 1, 2, second with { Signature = "" }),
            "different hit" => (false, 1, 2, second),
            "different covered count" => (true, 0, 2, second),
            "different denominator" => (true, 1, 3, second),
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch)),
        };

        var after = before.Include(row.Hit, row.Covered, row.Valid, row.Method);

        Assert.Equal(first, Assert.Single(before.MirroredMethods!));
        Assert.Null(after.MirroredMethods);
        Assert.True(after.Hit);
        Assert.Equal(2 + row.Covered, after.BranchesCovered);
        Assert.Equal(4 + row.Valid, after.BranchesValid);
    }

    [Theory]
    [InlineData("untracked", 1, false)]
    [InlineData("no method", 1, false)]
    [InlineData("two methods", 3, false)]
    [InlineData("different denominator", 2, false)]
    [InlineData("unrelated method", 2, false)]
    [InlineData("one method", 3, true)]
    public void CoberturaReader_ProjectsOnlyOneMatchingReplayMethodOntoBaselineMirrors(
        string replayShape, int expectedCovered, bool projected)
    {
        var first = new ObservationCoberturaReader.MethodIdentity("Class", "Open", "()");
        var second = new ObservationCoberturaReader.MethodIdentity("Class", "Walk", "()");
        var baseline = ObservationCoberturaReader.LineCoverage.FirstRow(false, 0, 2, trackMirrors: true)
            .Include(false, 0, 2, first).Include(false, 0, 2, second);
        var replay = replayShape switch
        {
            "untracked" => ObservationCoberturaReader.LineCoverage.FirstRow(true, 1, 2, trackMirrors: false),
            "no method" => ObservationCoberturaReader.LineCoverage.FirstRow(true, 1, 2, trackMirrors: true),
            "two methods" => ObservationCoberturaReader.LineCoverage.FirstRow(true, 1, 2, trackMirrors: true)
                .Include(true, 1, 2, first).Include(true, 1, 2, second),
            "different denominator" => ObservationCoberturaReader.LineCoverage.FirstRow(true, 1, 3, trackMirrors: true)
                .Include(true, 1, 3, first),
            "unrelated method" => ObservationCoberturaReader.LineCoverage.FirstRow(true, 1, 2, trackMirrors: true)
                .Include(true, 1, 2, first with { Name = "Close" }),
            "one method" => ObservationCoberturaReader.LineCoverage.FirstRow(true, 1, 2, trackMirrors: true)
                .Include(true, 1, 2, first),
            _ => throw new ArgumentOutOfRangeException(nameof(replayShape)),
        };

        var (covered, methods) = baseline.ProjectReplay(replay);

        Assert.Equal(expectedCovered, covered);
        if (projected)
            Assert.True(methods!.SetEquals([first, second]));
        else
            Assert.Null(methods);
    }

    [Theory]
    [InlineData("", "<Open>g__Walk|12_0", true)]
    [InlineData("/<>c__DisplayClass54_0", "<Open>g__Walk|0", true)]
    [InlineData("/<>c__DisplayClass11_0/<<Open>g__Walk|0>d", "MoveNext", true)]
    [InlineData("/<>c__DisplayClass11_0/<<Close>g__Walk|0>d", "MoveNext", false)]
    [InlineData("/<>c__DisplayClass11_0/<<Open>g__Close|0>d", "MoveNext", false)]
    [InlineData("/Other", "<Open>g__Walk|0", false)]
    [InlineData("/Other/<<Open>g__Walk|0>d", "MoveNext", false)]
    [InlineData("/<>c__DisplayClass11_0/<<Open>g__Walk|0>d", "Close", false)]
    public void CoberturaReader_RequiresBothGeneratedLocalFunctionMirrors(string suffix, string name, bool matches)
    {
        var outer = new ObservationCoberturaReader.MethodIdentity("Class", "Open", "(System.String)");
        var local = new ObservationCoberturaReader.MethodIdentity("Class", "Walk", "()");
        var measured = new ObservationCoberturaReader.MethodIdentity("Class" + suffix, name, "()");
        AssertProjection(outer, local, measured, matches);
    }

    [Theory]
    [InlineData("RunAuthenticatedAsync", true)]
    [InlineData("RunOtherAsync", false)]
    public void CoberturaReader_MatchesOnlyTheAuthenticatedQualificationLambda(string method, bool matches)
    {
        const string type = Fixture.QualificationExecutionClass;
        var outer = new ObservationCoberturaReader.MethodIdentity(type, "RunAuthenticatedAsync", "()");
        var lambda = outer with { Name = "<RunAuthenticatedAsync" };
        var measured = new ObservationCoberturaReader.MethodIdentity(
            $"{type}/<>c__DisplayClass0_0/<<{method}>b__2>d", "MoveNext", "()");
        AssertProjection(outer, lambda, measured, matches);
    }

    private static void AssertProjection(ObservationCoberturaReader.MethodIdentity first,
        ObservationCoberturaReader.MethodIdentity second, ObservationCoberturaReader.MethodIdentity measured, bool matches)
    {
        var baseline = ObservationCoberturaReader.LineCoverage.FirstRow(false, 0, 2, true)
            .Include(false, 0, 2, first).Include(false, 0, 2, second);
        var replay = ObservationCoberturaReader.LineCoverage.FirstRow(true, 1, 2, true).Include(true, 1, 2, measured);
        var (covered, methods) = baseline.ProjectReplay(replay);
        Assert.Equal(matches ? 3 : 2, covered);
        if (matches) Assert.True(methods!.SetEquals([first, second]));
        else Assert.Null(methods);
    }

    [Fact]
    public async Task ComposeAsync_MergesCanonicalRawShardsAndTheN01N03BaselineReport()
    {
        using var fixture = new Fixture(projectCount: 62);
        var baseline = Encoding.UTF8.GetBytes(ReportGeneratorDoctype + "\n" + fixture.BaselineReport);
        await File.WriteAllBytesAsync(fixture.PrimaryReport, baseline);
        var timings = await File.ReadAllBytesAsync(fixture.Timings);
        var output = fixture.ReportGeneratorOutput(includeKnownDoctype: true);
        await fixture.ComposeAsync(fixture.MergeCallback(output));

        Assert.Equal(baseline, await File.ReadAllBytesAsync(fixture.OriginalReport));
        Assert.Equal(timings, await File.ReadAllBytesAsync(fixture.Timings));
        Assert.Equal(Encoding.UTF8.GetBytes(output.Replace(ReportGeneratorDoctype, "", StringComparison.Ordinal)),
            await File.ReadAllBytesAsync(fixture.PrimaryReport));
        Assert.False(File.Exists(fixture.CompositionDiagnostic));
        Assert.True(File.Exists(fixture.OriginalReport));
        Assert.Single(Directory.EnumerateDirectories(fixture.RetainedSupplement));
        Assert.True(File.Exists(fixture.RetainedFile(ObservationCoverageSupplement.ReportFileName)));
        Assert.True(File.Exists(fixture.RetainedFile(ObservationCoverageSupplement.ReceiptFileName)));
        Assert.True(File.Exists(fixture.RetainedFile(ObservationCoverageSupplement.ResultFileName)));
        var retainedNone = XDocument.Load(fixture.RetainedFile(ObservationCoverageSupplement.ReportFileName));
        var nonePackages = retainedNone.Root!.Elements("packages").Elements("package").ToArray();
        Assert.Equal(new[]
        {
            "ForgeTrust.AppSurface.Evidence.Observation.Qualification",
            "ForgeTrust.AppSurface.Evidence.Supervision",
        }, nonePackages.Select(package => package.Attribute("name")?.Value).Order(StringComparer.Ordinal));
        var qualificationPackage = Assert.Single(nonePackages, package =>
            package.Attribute("name")?.Value == "ForgeTrust.AppSurface.Evidence.Observation.Qualification");
        Assert.Contains(qualificationPackage.Elements("classes").Elements("class"), coverageClass =>
            coverageClass.Attribute("name")?.Value.StartsWith(
                Fixture.QualificationExecutionClass + "/<RunAuthenticatedAsync>d__", StringComparison.Ordinal) == true);
        Assert.NotNull(fixture.ScratchRoot);
        Assert.False(Directory.Exists(fixture.ScratchRoot));
    }

    [Fact]
    public async Task ComposeAsync_AcceptsRepositoryRootWithTrailingSeparator()
    {
        using var fixture = new Fixture(syntheticRepositoryRoot: true);
        var repositoryRootWithTrailingSeparator = Path.TrimEndingDirectorySeparator(fixture.RepositoryRoot)
            + Path.DirectorySeparatorChar;

        await fixture.ComposeAsync(fixture.MergeCallback(fixture.ReportGeneratorOutput()),
            repositoryRoot: repositoryRootWithTrailingSeparator);

        Assert.Equal(fixture.ReportGeneratorOutput(), await File.ReadAllTextAsync(fixture.PrimaryReport));
    }

    [Theory]
    [InlineData("GITHUB_RUN_ID", "222")]
    [InlineData("GITHUB_RUN_ATTEMPT", "3")]
    public async Task ComposeAsync_RejectsSelectorDirectoriesFromADifferentWorkflowGeneration(string key, string value)
    {
        using var fixture = new Fixture(runId: "111");
        var run = key == "GITHUB_RUN_ID"
            ? fixture.RunWith(value)
            : fixture.RunWith("111", value);

        await fixture.AssertInputRejectedAsync("exactly the None selector directory",
            run: run);
    }

    [Theory]
    [InlineData("absolute class filenames")]
    [InlineData("relative source root")]
    [InlineData("implicit checkout source root")]
    public async Task ComposeAsync_AcceptsSupportedReplaySourcePathShapes(string shape)
    {
        using var fixture = new Fixture();
        var report = XDocument.Load(fixture.InputReport);
        var root = report.Root!;
        switch (shape)
        {
            case "absolute class filenames":
                foreach (var filename in root.Elements("packages").Elements("package")
                    .Elements("classes").Elements("class").Select(coverageClass => coverageClass.Attribute("filename")!))
                {
                    filename.Value = TestPathUtils.PathUnder(fixture.RepositoryRoot, filename.Value);
                }
                break;
            case "relative source root":
                root.Element("sources")!.Elements("source").Single().Value = ".";
                break;
            case "implicit checkout source root":
                root.Element("sources")!.Remove();
                break;
        }

        await fixture.WriteBoundReportAsync(report);
        await fixture.ComposeAsync(fixture.MergeCallback(fixture.ReportGeneratorOutput()));

        Assert.Equal(await File.ReadAllBytesAsync(fixture.InputReport),
            await File.ReadAllBytesAsync(fixture.RetainedFile(ObservationCoverageSupplement.ReportFileName)));
    }

    [Fact]
    public async Task ComposeAsync_RetainsWorkerContractsHitsFromTheSupervisionAssembly()
    {
        using var fixture = new Fixture();
        const string workerClass = "ForgeTrust.AppSurface.Evidence.Contracts.EvidenceLinuxWorkerSupervisor";
        var workerSource = TestPathUtils.PathUnder(fixture.RepositoryRoot, "Evidence",
            "ForgeTrust.AppSurface.Evidence.Supervision", "Worker", "EvidenceLinuxWorkerSupervisor.Handshake.cs");
        var workerObservation = new XElement("class",
            new XAttribute("name", workerClass),
            new XAttribute("filename", Path.GetRelativePath(fixture.RepositoryRoot, workerSource).Replace('\\', '/')),
            new XElement("methods"),
            new XElement("lines", new XElement("line", new XAttribute("number", 49), new XAttribute("hits", 1))));
        var replay = XDocument.Load(fixture.InputReport);
        var merged = fixture.MergedReport();
        foreach (var report in new[] { replay, merged })
        {
            fixture.SupervisionPackage(report).Element("classes")!.Add(new XElement(workerObservation));
            var coverage = report.Root!;
            coverage.SetAttributeValue("lines-covered", (int)coverage.Attribute("lines-covered")! + 1);
            coverage.SetAttributeValue("lines-valid", (int)coverage.Attribute("lines-valid")! + 1);
        }

        await fixture.WriteBoundReportAsync(replay);
        await fixture.ComposeAsync(fixture.MergeCallback(merged.ToString(SaveOptions.DisableFormatting)));

        Assert.Equal(await File.ReadAllBytesAsync(fixture.InputReport),
            await File.ReadAllBytesAsync(fixture.RetainedFile(ObservationCoverageSupplement.ReportFileName)));
        var promoted = XDocument.Load(fixture.PrimaryReport);
        Assert.Contains(fixture.SupervisionPackage(promoted).Descendants("class"),
            sourceClass => (string?)sourceClass.Attribute("name") == workerClass);
    }

    [Theory]
    [InlineData(ObservationCoverageSupplement.ReceiptFileName)]
    [InlineData(ObservationCoverageSupplement.ResultFileName)]
    public async Task ComposeAsync_RejectsMissingSelectorReceiptOrResult(string fileName)
    {
        using var fixture = new Fixture();
        File.Delete(fixture.InputFile(fileName));

        await fixture.AssertInputRejectedAsync("exactly its receipt, replay result and report");
    }

    [Theory]
    [InlineData(ObservationCoverageSupplement.ReceiptFileName)]
    [InlineData(ObservationCoverageSupplement.ResultFileName)]
    [InlineData(ObservationCoverageSupplement.ReportFileName)]
    public async Task ComposeAsync_RejectsEmptySelectorFiles(string fileName)
    {
        using var fixture = new Fixture();
        var path = fixture.InputFile(fileName);
        await File.WriteAllBytesAsync(path, []);
        if (fileName == ObservationCoverageSupplement.ReportFileName)
            fixture.WriteReceipt();

        await fixture.AssertInputRejectedAsync("input file is empty or exceeds its size bound");
    }

    [Fact]
    public async Task ComposeAsync_RejectsReceiptExceedingTheInputBound()
    {
        using var fixture = new Fixture();
        await File.WriteAllBytesAsync(fixture.InputFile(ObservationCoverageSupplement.ReceiptFileName),
            new byte[4097]);

        await fixture.AssertInputRejectedAsync("input file is empty or exceeds its size bound");
    }

    [Fact]
    public async Task ComposeAsync_HonorsCancellationBeforeReadingSelectorFiles()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var mergeCalled = false;

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ObservationCoverageSupplement.ComposeAsync(
            fixture.ReplayRequest, fixture.RawReports,
            merge: (_, _, _) => { mergeCalled = true; return Task.CompletedTask; },
            cancellationToken: cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.False(mergeCalled);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.False(File.Exists(fixture.OriginalReport));
        Assert.False(Directory.Exists(fixture.RetainedSupplement));
    }

    [Fact]
    public async Task ComposeAsync_RejectsPrimaryReportPathOccupiedByDirectory()
    {
        using var fixture = new Fixture();
        File.Delete(fixture.PrimaryReport);
        Directory.CreateDirectory(fixture.PrimaryReport);
        var mergeCalled = false;

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(
            (_, _, _) => { mergeCalled = true; return Task.CompletedTask; }));

        Assert.Contains("regular unlinked file", error.Message, StringComparison.Ordinal);
        Assert.False(mergeCalled);
        Assert.True(Directory.Exists(fixture.PrimaryReport));
        Assert.False(File.Exists(fixture.OriginalReport));
    }

    [Theory]
    [InlineData("original report")]
    [InlineData("retained supplement directory")]
    [InlineData("composed temporary report")]
    public async Task ComposeAsync_RequiresFreshSupplementStagingPaths(string occupiedPath)
    {
        using var fixture = new Fixture();
        var path = occupiedPath switch
        {
            "original report" => fixture.OriginalReport,
            "retained supplement directory" => fixture.RetainedSupplement,
            "composed temporary report" => TestPathUtils.PathUnder(fixture.CoverageDirectory, "coverage-composed.tmp"),
            _ => throw new ArgumentOutOfRangeException(nameof(occupiedPath)),
        };
        if (occupiedPath == "retained supplement directory")
            Directory.CreateDirectory(path);
        else
            await File.WriteAllTextAsync(path, "existing staging data");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(
            (_, _, _) => throw new Xunit.Sdk.XunitException("Pre-existing staging paths must reject before merge.")));

        Assert.Contains("requires fresh supplement staging paths", error.Message, StringComparison.Ordinal);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.True(File.Exists(path) || Directory.Exists(path));
    }

    [Theory]
    [InlineData("malformed XML", "not safe Cobertura XML")]
    [InlineData("wrong root", "root must be Cobertura coverage")]
    [InlineData("missing summary attribute", "summary contains invalid counts")]
    public async Task ComposeAsync_RejectsMalformedCoberturaDocuments(string defect, string diagnostic)
    {
        using var fixture = new Fixture();
        string document;
        if (defect == "malformed XML")
            document = "<coverage><packages></coverage>";
        else if (defect == "wrong root")
            document = "<report />";
        else
        {
            var report = XDocument.Load(fixture.InputReport);
            report.Root!.Attribute("lines-covered")!.Remove();
            document = report.ToString(SaveOptions.DisableFormatting);
        }
        await File.WriteAllTextAsync(fixture.InputReport, document);
        fixture.WriteReceipt();

        await fixture.AssertInputRejectedAsync(diagnostic);
    }

    [Fact]
    public async Task ComposeAsync_RejectsProcessingInstructionsInReplayReports()
    {
        using var fixture = new Fixture();
        var report = XDocument.Load(fixture.InputReport);
        report.Root!.AddFirst(new XProcessingInstruction("coverage", "export"));
        await fixture.WriteBoundReportAsync(report);

        await fixture.AssertInputRejectedAsync("cannot contain a DTD or processing instruction");
    }

    [Theory]
    [InlineData("include element", "cannot include external XML resources")]
    [InlineData("include namespace", "cannot include external XML resources")]
    [InlineData("metadata URI", "cannot reference external resources")]
    [InlineData("metadata file URI", "cannot reference external resources")]
    [InlineData("metadata network path", "cannot reference external resources")]
    [InlineData("relative href attribute", "cannot reference external resources")]
    [InlineData("relative schemaLocation attribute", "cannot reference external resources")]
    [InlineData("relative noNamespaceSchemaLocation attribute", "cannot reference external resources")]
    [InlineData("source URI", "source paths cannot be external URIs")]
    public async Task ComposeAsync_RejectsExternalReferencesInReplayReports(string reference, string diagnostic)
    {
        using var fixture = new Fixture();
        var report = XDocument.Load(fixture.InputReport);
        var root = report.Root!;
        const string externalUri = "https://example.invalid/coverage";
        switch (reference)
        {
            case "include element":
                root.Add(new XElement("include"));
                break;
            case "include namespace":
                root.Add(new XElement(XNamespace.Get("urn:xinclude") + "report"));
                break;
            case "metadata URI":
                root.SetAttributeValue("metadata", externalUri);
                break;
            case "metadata file URI":
                root.SetAttributeValue("metadata", "file:///coverage.xml");
                break;
            case "metadata network path":
                root.SetAttributeValue("metadata", "//example.invalid/coverage");
                break;
            case "relative href attribute":
                root.SetAttributeValue(XName.Get("href", "urn:coverage-test"), "coverage.xml");
                break;
            case "relative schemaLocation attribute":
                root.SetAttributeValue(XName.Get("schemaLocation", "urn:coverage-test"), "coverage.xsd");
                break;
            case "relative noNamespaceSchemaLocation attribute":
                root.SetAttributeValue(XName.Get("noNamespaceSchemaLocation", "urn:coverage-test"), "coverage.xsd");
                break;
            case "source URI":
                root.Descendants("source").Single().Value = externalUri;
                break;
        }

        await fixture.WriteBoundReportAsync(report);
        await fixture.AssertInputRejectedAsync(diagnostic);
    }

    [Theory]
    [InlineData("unsupported SDK", "Observation coverage requires the pinned " + ObservationCoverageSupplement.RequiredSdk + " SDK.")]
    [InlineData("invalid identity", "Coverage collection identity is invalid.")]
    [InlineData("non-Linux runner", "Observation coverage intake requires a GitHub Linux workflow runner.")]
    [InlineData("disabled Actions context", "Observation coverage intake requires a GitHub Linux workflow runner.")]
    [InlineData("different workspace", "current GITHUB_WORKSPACE checkout")]
    public async Task ComposeAsync_RejectsWorkflowContextThatDoesNotMatchTheCurrentCheckout(string defect, string diagnostic)
    {
        using var fixture = new Fixture();
        var identity = fixture.Identity;
        var replayContext = fixture.ReplayContext;
        switch (defect)
        {
            case "unsupported SDK":
                identity = identity with { Sdk = "10.0.401" };
                break;
            case "invalid identity":
                identity = identity with { Commit = "invalid" };
                break;
            case "non-Linux runner":
                replayContext = replayContext with { RunnerOs = "Windows" };
                break;
            case "disabled Actions context":
                replayContext = replayContext with { GitHubActions = "false" };
                break;
            case "different workspace":
                replayContext = replayContext with { Workspace = fixture.Root };
                break;
        }

        var mergeCalled = false;
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ObservationCoverageSupplement.ComposeAsync(
            fixture.ReplayRequest with { Identity = identity, ReplayContext = replayContext }, fixture.RawReports,
            merge: (_, _, _) => { mergeCalled = true; return Task.CompletedTask; },
            cancellationToken: CancellationToken.None));

        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        Assert.False(mergeCalled);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.False(File.Exists(fixture.OriginalReport));
    }

    [Theory]
    [InlineData("relative checkout", "must be absolute")]
    [InlineData("missing workspace", "must be absolute")]
    [InlineData("relative workspace", "must be absolute")]
    [InlineData("relative input", "must be absolute")]
    [InlineData("input is a regular file", "input directory is missing")]
    [InlineData("relative output", "must be absolute")]
    [InlineData("missing output directory", "Observation coverage input path is missing.")]
    [InlineData("relative CLI", "must be absolute")]
    [InlineData("missing CLI", "must be absolute")]
    [InlineData("same directory", "must be disjoint")]
    [InlineData("same directory with trailing separator", "must be disjoint")]
    [InlineData("output inside input", "must be disjoint")]
    [InlineData("output inside terminated input", "must be disjoint")]
    [InlineData("input inside output", "must be disjoint")]
    [InlineData("input inside terminated output", "must be disjoint")]
    public async Task ComposeAsync_RejectsInvalidPathsBeforeCreatingStaging(string defect, string diagnostic)
    {
        using var fixture = new Fixture();
        var repository = fixture.RepositoryRoot;
        string? workspace = repository;
        var input = fixture.InputDirectory;
        var output = fixture.CoverageDirectory;
        var cli = fixture.CandidateCli;
        switch (defect)
        {
            case "relative checkout": repository = "checkout"; break;
            case "missing workspace": workspace = null; break;
            case "relative workspace": workspace = "checkout"; break;
            case "relative input": input = "inputs"; break;
            case "input is a regular file": input = fixture.CandidateCli; break;
            case "relative output": output = "coverage"; break;
            case "missing output directory": output = TestPathUtils.PathUnder(fixture.Root, "missing-coverage"); break;
            case "relative CLI": cli = "appsurface"; break;
            case "missing CLI": cli = TestPathUtils.PathUnder(fixture.Root, "missing-appsurface"); break;
            case "same directory": output = input; break;
            case "same directory with trailing separator": output = input + Path.DirectorySeparatorChar; break;
            case "output inside input": output = TestPathUtils.PathUnder(input, "coverage"); break;
            case "output inside terminated input":
                output = TestPathUtils.PathUnder(input, "coverage");
                input += Path.DirectorySeparatorChar;
                break;
            case "input inside output": output = fixture.Root; break;
            case "input inside terminated output": output = fixture.Root + Path.DirectorySeparatorChar; break;
            default: throw new ArgumentOutOfRangeException(nameof(defect));
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ObservationCoverageSupplement.ComposeAsync(
            fixture.ReplayRequest with
            {
                InputDirectory = input,
                RepositoryRoot = repository,
                CoverageDirectory = output,
                ReplayContext = fixture.ReplayContext with { Workspace = workspace },
                CoverageCliPath = cli,
            }, fixture.RawReports,
            merge: (_, _, _) => throw new Xunit.Sdk.XunitException("Invalid paths must reject before merge."),
            cancellationToken: CancellationToken.None));

        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.False(File.Exists(fixture.OriginalReport));
        Assert.False(Directory.Exists(fixture.RetainedSupplement));
        if (Path.IsPathFullyQualified(output) && output != fixture.CoverageDirectory)
        {
            Assert.False(File.Exists(TestPathUtils.PathUnder(output, "coverage-original.cobertura.xml")));
            Assert.False(Directory.Exists(TestPathUtils.PathUnder(output, "observation-coverage-supplement")));
        }
    }

    [Fact]
    public async Task ComposeAsync_RejectsMissingInputDirectory()
    {
        using var fixture = new Fixture();
        Directory.Move(fixture.InputDirectory, TestPathUtils.PathUnder(fixture.Root, "moved-input"));

        await fixture.AssertInputRejectedAsync("input path is missing");
        Assert.False(File.Exists(fixture.OriginalReport));
    }

    [UnixDirectoryLinkFact]
    public async Task ComposeAsync_RejectsLinkedInputDirectory()
    {
        using var fixture = new Fixture();
        var movedInput = TestPathUtils.PathUnder(fixture.Root, "moved-input");
        Directory.Move(fixture.InputDirectory, movedInput);
        Directory.CreateSymbolicLink(fixture.InputDirectory, movedInput);

        await fixture.AssertInputRejectedAsync("paths cannot contain symbolic links or reparse points");
        Assert.False(File.Exists(fixture.OriginalReport));
    }

    [Fact]
    public async Task ComposeAsync_RequiresCompleteAndPositiveAsciiWorkflowRunIdentity()
    {
        using var fixture = new Fixture();
        Dictionary<string, string?> CopyRun() => fixture.Run.ToDictionary(pair => pair.Key, pair => pair.Value,
            StringComparer.Ordinal);

        var missing = CopyRun();
        missing.Remove("GITHUB_RUN_ATTEMPT");
        var extra = CopyRun();
        extra["GITHUB_JOB"] = "coverage";
        var blankRepository = CopyRun();
        blankRepository["GITHUB_REPOSITORY"] = " ";
        var oversizedRepository = CopyRun();
        oversizedRepository["GITHUB_REPOSITORY"] = new string('r', 129);
        var zeroRun = CopyRun();
        zeroRun["GITHUB_RUN_ID"] = "0";
        var zeroPaddedAttempt = CopyRun();
        zeroPaddedAttempt["GITHUB_RUN_ATTEMPT"] = "02";
        var signedRun = CopyRun();
        signedRun["GITHUB_RUN_ID"] = "+1";
        var nonAsciiAttempt = CopyRun();
        nonAsciiAttempt["GITHUB_RUN_ATTEMPT"] = "٢";

        foreach (var (run, diagnostic) in new[]
        {
            (missing, "complete workflow repository, run and attempt identity"),
            (extra, "complete workflow repository, run and attempt identity"),
            (blankRepository, "complete workflow repository, run and attempt identity"),
            (oversizedRepository, "complete workflow repository, run and attempt identity"),
            (zeroRun, "positive ASCII decimal values"),
            (zeroPaddedAttempt, "positive ASCII decimal values"),
            (signedRun, "positive ASCII decimal values"),
            (nonAsciiAttempt, "positive ASCII decimal values"),
        })
            await fixture.AssertInputRejectedAsync(diagnostic, run);
    }

    [Fact]
    public async Task ComposeAsync_RejectsAlteredSupplementBytesBeforeCallingMerge()
    {
        using var fixture = new Fixture();
        var request = fixture.ReplayRequest;
        await ObservationCoverageSupplement.ValidateReplayInputsAsync(request, CancellationToken.None);
        await File.AppendAllTextAsync(fixture.InputReport, " ");
        var mergeCalled = false;

        await Assert.ThrowsAsync<InvalidDataException>(() => ObservationCoverageSupplement.ComposeAsync(
            request, fixture.RawReports, (_, _, _) => { mergeCalled = true; return Task.CompletedTask; },
            CancellationToken.None));

        Assert.False(mergeCalled);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("mixed")]
    public async Task ComposeAsync_RejectsMissingOrMixedSelectorInventory(string inventory)
    {
        using var fixture = new Fixture();
        var missing = fixture.SelectorDirectory();
        if (inventory == "mixed")
            Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.InputDirectory, "unexpected-selector"));
        else
            Directory.Delete(missing, recursive: true);

        await fixture.AssertInputRejectedAsync("exactly the None selector directory");
    }

    [Fact]
    public async Task ComposeAsync_RejectsAFileWithTheExactSelectorDirectoryName()
    {
        using var fixture = new Fixture();
        var selector = fixture.SelectorDirectory();
        Directory.Move(selector, TestPathUtils.PathUnder(fixture.Root, "moved-selector"));
        await File.WriteAllTextAsync(selector, "regular file with the expected selector name");

        await fixture.AssertInputRejectedAsync("selector input must be an unlinked directory");

        Assert.False(File.Exists(fixture.OriginalReport));
        Assert.False(Directory.Exists(fixture.RetainedSupplement));
    }

    [Theory]
    [InlineData("input")]
    [InlineData("selector")]
    public async Task ComposeAsync_RejectsUnexpectedEntriesInInputInventories(string inventory)
    {
        using var fixture = new Fixture();
        if (inventory == "input")
        {
            File.WriteAllText(TestPathUtils.PathUnder(fixture.InputDirectory, "unexpected.txt"), "extra input entry");
            await fixture.AssertInputRejectedAsync("exactly the None selector directory");
            return;
        }

        File.WriteAllText(TestPathUtils.PathUnder(fixture.SelectorDirectory(), "unexpected.json"), "extra selector entry");
        await fixture.AssertInputRejectedAsync("exactly its receipt, replay result and report");
    }

    [Fact]
    public async Task ComposeAsync_RejectsReceiptForTheWrongSelector()
    {
        using var fixture = new Fixture();
        fixture.WriteReceipt(receiptSelector: "N01");

        await fixture.AssertInputRejectedAsync("receipt is stale or does not match");
    }

    [Fact]
    public async Task ComposeAsync_RejectsMissingBaselineReport()
    {
        using var fixture = new Fixture();
        fixture.RemoveReport();

        await fixture.AssertInputRejectedAsync("exactly its receipt, replay result and report");
    }

    [Fact]
    public async Task ComposeAsync_RejectsNullReportHashWhenReportIsPresent()
    {
        using var fixture = new Fixture();
        fixture.WriteReceipt(reportSha256: null, reportHashFromFile: false);

        await fixture.AssertInputRejectedAsync("receipt is stale or does not match");
    }

    [Fact]
    public async Task ComposeAsync_RejectsAlteredReplayResultBeforeCallingMerge()
    {
        using var fixture = new Fixture();
        await File.AppendAllTextAsync(fixture.InputFile(ObservationCoverageSupplement.ResultFileName), " ");

        await fixture.AssertInputRejectedAsync("replay result does not match its receipt hash");
    }

    [Theory]
    [InlineData("source")]
    [InlineData("source_capture_sha256")]
    [InlineData("selector")]
    [InlineData("exit")]
    [InlineData("skipped")]
    [InlineData("native_acceptance")]
    public async Task ComposeAsync_RejectsReplayResultWithMismatchedMeasurementIdentity(string field)
    {
        using var fixture = new Fixture();
        var resultPath = fixture.InputFile(ObservationCoverageSupplement.ResultFileName);
        var result = JsonNode.Parse(await File.ReadAllBytesAsync(resultPath))!.AsObject();
        object value = field switch
        {
            "source" => new string('f', 40),
            "source_capture_sha256" => new string('f', 64),
            "selector" => "N05",
            "exit" => 1,
            "skipped" => 1,
            _ => true,
        };
        result[field] = JsonSerializer.SerializeToNode(value);
        await File.WriteAllTextAsync(resultPath, result.ToJsonString());
        fixture.WriteReceipt();

        await fixture.AssertInputRejectedAsync("successful selector-bound measurement");
    }

    [Fact]
    public async Task ComposeAsync_RequiresClosedReceiptAndReplayResultMetadata()
    {
        using var fixture = new Fixture();
        var receiptPath = fixture.InputFile(ObservationCoverageSupplement.ReceiptFileName);

        async Task RejectReceiptAsync(Action<JsonObject> mutate, string diagnostic)
        {
            var receipt = JsonNode.Parse(await File.ReadAllBytesAsync(receiptPath))!.AsObject();
            mutate(receipt);
            await File.WriteAllTextAsync(receiptPath, receipt.ToJsonString());
            await fixture.AssertInputRejectedAsync(diagnostic);
            fixture.WriteReceipt();
        }

        await RejectReceiptAsync(receipt => receipt["unexpected"] = "value", "unknown or missing property");
        await RejectReceiptAsync(receipt => receipt.Remove("selector"), "unknown or missing property");
        await RejectReceiptAsync(receipt => receipt["schemaVersion"] = 3, "schema version is unsupported");

        var resultPath = fixture.InputFile(ObservationCoverageSupplement.ResultFileName);
        var originalResult = await File.ReadAllBytesAsync(resultPath);
        async Task RejectResultAsync(Action<JsonObject> mutate, string diagnostic)
        {
            var result = JsonNode.Parse(originalResult)!.AsObject();
            mutate(result);
            await File.WriteAllTextAsync(resultPath, result.ToJsonString());
            fixture.WriteReceipt();
            await fixture.AssertInputRejectedAsync(diagnostic);
        }

        await RejectResultAsync(result => result["unexpected"] = "value", "unknown or missing property");
        await RejectResultAsync(result => result.Remove("plan_sha256"), "unknown or missing property");
        await RejectResultAsync(result => result["schema"] = "future-result-v2", "successful selector-bound measurement");
        await RejectResultAsync(result => result["cases"]!.AsArray()[0]!.AsObject()["unexpected"] = true,
            "unknown or missing case field");
        await RejectResultAsync(result => result["cases"]!.AsArray()[0]!.AsObject().Remove("evidence_sha256"),
            "unknown or missing case field");
    }

    [Theory]
    [InlineData("cases", "[]", "invalid selector case set")]
    [InlineData("cases", "{}", "invalid selector case set")]
    [InlineData("cases", "[null,{},{}]", "invalid case record")]
    [InlineData("build_receipt_sha256", "\"bad digest\"", "successful selector-bound measurement")]
    [InlineData("plan_sha256", "42", "invalid string field")]
    public async Task ComposeAsync_RejectsIllTypedReplayResultFields(string field, string json, string diagnostic)
    {
        using var fixture = new Fixture();
        var path = fixture.InputFile(ObservationCoverageSupplement.ResultFileName);
        var result = JsonNode.Parse(await File.ReadAllBytesAsync(path))!.AsObject();
        result[field] = JsonNode.Parse(json);
        await File.WriteAllTextAsync(path, result.ToJsonString());
        fixture.WriteReceipt();

        await fixture.AssertInputRejectedAsync(diagnostic);
    }

    [Theory]
    [InlineData(false, "duplicate property")]
    [InlineData(true, "duplicate case property")]
    public async Task ComposeAsync_RejectsDuplicateReplayFieldsEvenWhenTheValuesAgree(
        bool duplicateCaseProperty, string diagnostic)
    {
        using var fixture = new Fixture();
        var path = fixture.InputFile(ObservationCoverageSupplement.ResultFileName);
        var result = await File.ReadAllTextAsync(path);
        using var parsed = JsonDocument.Parse(result);
        var section = duplicateCaseProperty
            ? parsed.RootElement.GetProperty("cases")[0]
            : parsed.RootElement;
        var rawSection = section.GetRawText();
        var duplicate = duplicateCaseProperty ? ",\"passed\":true" : ",\"exit\":0";
        var changedSection = rawSection.Insert(rawSection.Length - 1, duplicate);
        await File.WriteAllTextAsync(path, result.Replace(rawSection, changedSection, StringComparison.Ordinal));
        fixture.WriteReceipt();

        await fixture.AssertInputRejectedAsync(diagnostic);
    }

    [Theory]
    [InlineData("case", "\"N05\"")]
    [InlineData("case", "null")]
    [InlineData("case", "42")]
    [InlineData("passed", "false")]
    [InlineData("passed", "1")]
    [InlineData("skipped", "true")]
    [InlineData("skipped", "0")]
    [InlineData("procedure_sha256", "null")]
    [InlineData("procedure_sha256", "\"bad digest\"")]
    [InlineData("procedure_sha256", "42")]
    [InlineData("evidence_sha256", "null")]
    [InlineData("evidence_sha256", "\"bad digest\"")]
    [InlineData("evidence_sha256", "42")]
    public async Task ComposeAsync_RejectsAnUnsuccessfulOrUnboundReplayCase(string field, string json)
    {
        using var fixture = new Fixture();
        var path = fixture.InputFile(ObservationCoverageSupplement.ResultFileName);
        var result = JsonNode.Parse(await File.ReadAllBytesAsync(path))!.AsObject();
        result["cases"]!.AsArray()[0]!.AsObject()[field] = JsonNode.Parse(json);
        await File.WriteAllTextAsync(path, result.ToJsonString());
        fixture.WriteReceipt();

        await fixture.AssertInputRejectedAsync("unsuccessful or unbound case record");
    }

    [Fact]
    public async Task ComposeAsync_RejectsDuplicateAndIllTypedReceiptMetadata()
    {
        using var fixture = new Fixture();
        var receiptPath = fixture.InputFile(ObservationCoverageSupplement.ReceiptFileName);
        var receiptText = await File.ReadAllTextAsync(receiptPath);
        var objectEnd = receiptText.LastIndexOf('}');
        await File.WriteAllTextAsync(receiptPath, receiptText.Insert(objectEnd, ",\"sdk\":\"10.0.402\""));
        await fixture.AssertInputRejectedAsync("duplicate property");
        fixture.WriteReceipt();

        var receipt = JsonNode.Parse(await File.ReadAllBytesAsync(receiptPath))!.AsObject();
        receipt["sdk"] = 10;
        await File.WriteAllTextAsync(receiptPath, receipt.ToJsonString());
        await fixture.AssertInputRejectedAsync("invalid string field");
        fixture.WriteReceipt();

        receipt = JsonNode.Parse(await File.ReadAllBytesAsync(receiptPath))!.AsObject();
        receipt["reportSha256"] = 10;
        await File.WriteAllTextAsync(receiptPath, receipt.ToJsonString());
        await fixture.AssertInputRejectedAsync("invalid report hash");
    }

    [Theory]
    [InlineData(ObservationCoverageSupplement.ReceiptFileName)]
    [InlineData(ObservationCoverageSupplement.ResultFileName)]
    public async Task ComposeAsync_RejectsNonObjectReplayMetadata(string fileName)
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.InputFile(fileName), "[]");
        if (fileName == ObservationCoverageSupplement.ResultFileName)
            fixture.WriteReceipt();

        await fixture.AssertInputRejectedAsync("must be an object");
    }

    [Theory]
    [InlineData("selector", "\" \"", "invalid string field")]
    [InlineData("sourceCaptureSha256", "\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"", "lowercase SHA-256")]
    [InlineData("replayResultSha256", "\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"", "lowercase SHA-256")]
    [InlineData("reportSha256", "\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"", "lowercase SHA-256")]
    public async Task ComposeAsync_RejectsBlankReceiptStringsAndNoncanonicalHashes(
        string field, string json, string diagnostic)
    {
        using var fixture = new Fixture();
        var receipt = JsonNode.Parse(await File.ReadAllBytesAsync(fixture.InputReceipt))!.AsObject();
        receipt[field] = JsonNode.Parse(json);
        await File.WriteAllTextAsync(fixture.InputReceipt, receipt.ToJsonString());

        await fixture.AssertInputRejectedAsync(diagnostic);
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("tree")]
    [InlineData("sdk")]
    [InlineData("repository")]
    [InlineData("runId")]
    [InlineData("runAttempt")]
    public async Task ComposeAsync_RejectsMismatchedReceiptIdentity(string field)
    {
        using var fixture = new Fixture();
        var receipt = JsonNode.Parse(File.ReadAllBytes(fixture.InputReceipt))!.AsObject();
        receipt[field] = "unexpected";
        await File.WriteAllTextAsync(fixture.InputReceipt, receipt.ToJsonString());

        await fixture.AssertInputRejectedAsync("stale or does not match");
    }

    [Theory]
    [InlineData("unrecognized module", "exact module package inventory")]
    [InlineData("missing module name", "exact module package inventory")]
    [InlineData("class outside the package inventory", "no class observations")]
    [InlineData("method-only hits", "no observed source lines")]
    [InlineData("Supervision zero hits", "module with no observed source lines")]
    [InlineData("negative class hit count", "invalid line observation")]
    [InlineData("non-numeric class hit count", "invalid line observation")]
    [InlineData("foreign Supervision class", "outside its native replay module scope")]
    [InlineData("missing Supervision class name", "outside its native replay module scope")]
    [InlineData("Qualification zero hits", "module with no observed source lines")]
    [InlineData("missing branch count", "invalid branch observation")]
    [InlineData("more covered than valid branches", "invalid branch observation")]
    [InlineData("invalid method line", "invalid line observation")]
    [InlineData("missing class line number", "invalid line observation")]
    [InlineData("non-numeric class line number", "invalid line observation")]
    [InlineData("missing filename", "missing its source filename")]
    public async Task ComposeAsync_RequiresUsableClassObservations(string invalidReport, string diagnostic)
    {
        using var fixture = new Fixture();
        var report = XDocument.Load(fixture.InputReport);
        var root = report.Root!;
        var package = fixture.SupervisionPackage(report);
        var coverageClass = package.Descendants("class").Single();
        var classLines = coverageClass.Element("lines")!.Elements("line").ToArray();
        switch (invalidReport)
        {
            case "unrecognized module":
                package.SetAttributeValue("name", "Other.Module");
                break;
            case "missing module name":
                package.SetAttributeValue("name", null);
                break;
            case "class outside the package inventory":
                foreach (var sourceClass in root.Elements("packages").Elements("package")
                    .Elements("classes").Elements("class").ToArray())
                {
                    sourceClass.Remove();
                    root.Add(new XElement("unrecognized", sourceClass));
                }
                break;
            case "method-only hits":
            case "Supervision zero hits":
                if (invalidReport == "method-only hits")
                    coverageClass.Element("methods")!.Add(new XElement("method",
                        new XElement("lines", classLines.Select(line => new XElement(line)))));
                foreach (var line in classLines) line.SetAttributeValue("hits", 0);
                break;
            case "negative class hit count":
                classLines[0].SetAttributeValue("hits", -1);
                break;
            case "non-numeric class hit count":
                classLines[0].SetAttributeValue("hits", "many");
                break;
            case "foreign Supervision class":
                coverageClass.SetAttributeValue("name", Fixture.QualificationExecutionClass);
                break;
            case "missing Supervision class name":
                coverageClass.SetAttributeValue("name", null);
                break;
            case "Qualification zero hits":
                foreach (var line in root.Elements("packages").Elements("package")
                    .Single(candidate => candidate.Attribute("name")?.Value == "ForgeTrust.AppSurface.Evidence.Observation.Qualification")
                    .Elements("classes").Elements("class").Elements("lines").Elements("line"))
                    line.SetAttributeValue("hits", 0);
                break;
            case "missing branch count":
                classLines[0].Attribute("condition-coverage")!.Remove();
                break;
            case "more covered than valid branches":
                classLines[0].SetAttributeValue("condition-coverage", "150% (3/2)");
                break;
            case "invalid method line":
                var methodLine = new XElement(classLines[0]);
                methodLine.SetAttributeValue("number", 0);
                coverageClass.Element("methods")!.Add(new XElement("method", new XElement("lines", methodLine)));
                break;
            case "missing class line number":
                classLines[0].SetAttributeValue("number", null);
                break;
            case "non-numeric class line number":
                classLines[0].SetAttributeValue("number", "first");
                break;
            case "missing filename":
                coverageClass.Attribute("filename")!.Remove();
                break;
        }
        await fixture.WriteBoundReportAsync(report);

        await fixture.AssertInputRejectedAsync(diagnostic);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/<WriteAndVerifyAsync>d__3")]
    [InlineData("/<RunAuthenticatedAsync>d__")]
    [InlineData("/<RunAuthenticatedAsync>d__-1")]
    [InlineData("/<RunAuthenticatedAsync>d__3x")]
    public async Task ComposeAsync_RequiresHitsFromTheAuthenticatedQualificationStateMachine(string classSuffix)
    {
        using var fixture = new Fixture();
        var report = XDocument.Load(fixture.InputReport);
        var qualification = report.Descendants("package").Single(package =>
            (string?)package.Attribute("name") == "ForgeTrust.AppSurface.Evidence.Observation.Qualification");
        qualification.Descendants("class").Single()
            .SetAttributeValue("name", Fixture.QualificationExecutionClass + classSuffix);
        await fixture.WriteBoundReportAsync(report);

        await fixture.AssertInputRejectedAsync("authenticated worker execution");
    }

    [Fact]
    public async Task ComposeAsync_AcceptsTheQualificationExecutionTypeAlongsideItsAuthenticatedStateMachine()
    {
        using var fixture = new Fixture();
        var report = XDocument.Load(fixture.InputReport);
        var qualification = report.Descendants("package").Single(package =>
            (string?)package.Attribute("name") == "ForgeTrust.AppSurface.Evidence.Observation.Qualification");
        var stateMachine = qualification.Descendants("class").Single();
        qualification.Element("classes")!.Add(new XElement("class",
            new XAttribute("name", Fixture.QualificationExecutionClass),
            new XAttribute("filename", (string)stateMachine.Attribute("filename")!),
            new XElement("methods"),
            new XElement("lines")));
        await fixture.WriteBoundReportAsync(report);

        await fixture.ComposeAsync(fixture.MergeCallback(fixture.ReportGeneratorOutput()));

        var retained = XDocument.Load(fixture.RetainedFile(ObservationCoverageSupplement.ReportFileName));
        Assert.Contains(retained.Descendants("package").Single(package =>
            (string?)package.Attribute("name") == "ForgeTrust.AppSurface.Evidence.Observation.Qualification")
            .Descendants("class"), coverageClass =>
            coverageClass.Attribute("name")?.Value == Fixture.QualificationExecutionClass);
    }

    [Theory]
    [InlineData("missing qualification", "exact module package inventory")]
    [InlineData("duplicate package", "exact module package inventory")]
    [InlineData("foreign package", "exact module package inventory")]
    [InlineData("mismatched qualification source", "exact Qualification candidate source file")]
    [InlineData("Supervision source outside module", "existing Supervision candidate source file")]
    [InlineData("foreign qualification class", "outside its native replay module scope")]
    [InlineData("missing qualification class name", "outside its native replay module scope")]
    public async Task ComposeAsync_EnforcesSelectorPackageAndSourceScope(
        string defect, string diagnostic)
    {
        using var fixture = new Fixture();
        var report = XDocument.Load(fixture.InputReport);
        var packages = report.Root!.Element("packages")!;
        var supervision = packages.Elements("package").Single(package =>
            package.Attribute("name")?.Value == "ForgeTrust.AppSurface.Evidence.Supervision");
        var qualification = packages.Elements("package").SingleOrDefault(package =>
            package.Attribute("name")?.Value == "ForgeTrust.AppSurface.Evidence.Observation.Qualification");

        switch (defect)
        {
            case "missing qualification":
                qualification!.Remove();
                break;
            case "duplicate package":
                packages.Add(new XElement(supervision));
                break;
            case "foreign package":
                qualification!.SetAttributeValue("name", "ForgeTrust.AppSurface.Evidence.Other");
                break;
            case "mismatched qualification source":
                qualification!.Descendants("class").Single()
                    .SetAttributeValue("filename", "EvidenceObservationWorkerExecution.Entry.cs");
                break;
            case "Supervision source outside module":
                var qualificationSource = TestPathUtils.PathUnder(fixture.RepositoryRoot, "tools",
                    "ForgeTrust.AppSurface.Evidence.Observation.Qualification", "EvidenceObservationWorkerExecution.cs");
                supervision.Descendants("class").Single().SetAttributeValue("filename",
                    Path.GetRelativePath(fixture.RepositoryRoot, qualificationSource).Replace('\\', '/'));
                break;
            case "foreign qualification class":
                qualification!.Descendants("class").Single()
                    .SetAttributeValue("name", "ForgeTrust.AppSurface.Evidence.Observation.Qualification.EvidenceObservationWorkerInputs");
                break;
            case "missing qualification class name":
                qualification!.Descendants("class").Single().SetAttributeValue("name", null);
                break;
        }

        await fixture.WriteBoundReportAsync(report);
        await fixture.AssertInputRejectedAsync(diagnostic);
    }

    [Fact]
    public async Task ComposeAsync_RejectsMissingQualificationCandidateSource()
    {
        using var fixture = new Fixture(syntheticRepositoryRoot: true);
        File.Delete(fixture.QualificationSourcePath);

        await fixture.AssertInputRejectedAsync("existing Qualification candidate source file");
    }

    [UnixDirectoryLinkFact]
    public async Task ComposeAsync_RejectsLinkedQualificationCandidateSource()
    {
        using var fixture = new Fixture(syntheticRepositoryRoot: true);
        var target = TestPathUtils.PathUnder(fixture.Root, "qualification-source-target.cs");
        await File.WriteAllTextAsync(target, "test-owned source target");
        File.Delete(fixture.QualificationSourcePath);
        File.CreateSymbolicLink(fixture.QualificationSourcePath, target);

        await fixture.AssertInputRejectedAsync("paths cannot contain symbolic links or reparse points");
    }

    [UnixDirectoryLinkFact]
    public async Task ComposeAsync_RejectsLinkedSupervisionCandidateSource()
    {
        using var fixture = new Fixture(syntheticRepositoryRoot: true);
        var source = TestPathUtils.PathUnder(fixture.SupervisionSourceRoot, "LinuxWorkerProcess.cs");
        var target = TestPathUtils.PathUnder(fixture.Root, "supervision-source-target.cs");
        await File.WriteAllTextAsync(target, "test-owned source target");
        File.Delete(source);
        File.CreateSymbolicLink(source, target);

        await fixture.AssertInputRejectedAsync("paths cannot contain symbolic links or reparse points");
    }

    [UnixDirectoryLinkFact]
    public async Task ComposeAsync_RejectsLinkedSupervisionSourceDirectory()
    {
        using var fixture = new Fixture(syntheticRepositoryRoot: true);
        var target = TestPathUtils.PathUnder(fixture.Root, "supervision-source-directory-target");
        Directory.Move(fixture.SupervisionSourceRoot, target);
        Directory.CreateSymbolicLink(fixture.SupervisionSourceRoot, target);

        await fixture.AssertInputRejectedAsync("paths cannot contain symbolic links or reparse points");
    }

    [Fact]
    public async Task ComposeAsync_RejectsAmbiguousSupervisionCandidateSource()
    {
        using var fixture = new Fixture(syntheticRepositoryRoot: true);
        var alternateSourceRoot = TestPathUtils.PathUnder(fixture.SupervisionSourceRoot, "alternate");
        Directory.CreateDirectory(alternateSourceRoot);
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(alternateSourceRoot, "LinuxWorkerProcess.cs"),
            "second test-owned candidate source");

        var report = XDocument.Load(fixture.InputReport);
        var root = report.Root!;
        root.Element("sources")!.ReplaceNodes(
            new XElement("source", Path.GetRelativePath(fixture.RepositoryRoot, fixture.SupervisionSourceRoot).Replace('\\', '/')),
            new XElement("source", Path.GetRelativePath(fixture.RepositoryRoot, alternateSourceRoot).Replace('\\', '/')));
        fixture.SupervisionPackage(report).Descendants("class").Single().SetAttributeValue("filename", "LinuxWorkerProcess.cs");
        await fixture.WriteBoundReportAsync(report);

        await fixture.AssertInputRejectedAsync("one existing Supervision candidate source file per class");
    }

    [Theory]
    [InlineData(false, "existing Supervision candidate source file per class")]
    [InlineData(true, "source roots must remain in the current checkout")]
    public async Task ComposeAsync_RejectsReplayPathsOutsideTheRepository(bool changeSourceRoot, string diagnostic)
    {
        using var fixture = new Fixture();
        var report = XDocument.Load(fixture.InputReport);
        if (changeSourceRoot)
            report.Descendants("source").Single().Value = fixture.Root;
        else
            fixture.SupervisionPackage(report).Descendants("class").Single()
                .SetAttributeValue("filename", fixture.CandidateCli);

        await fixture.WriteBoundReportAsync(report);
        await fixture.AssertInputRejectedAsync(diagnostic);
    }

    [Fact]
    public async Task ComposeAsync_RejectsSourceRootExactlyOneDirectoryAboveTheCheckout()
    {
        using var fixture = new Fixture(syntheticRepositoryRoot: true);
        var report = XDocument.Load(fixture.InputReport);
        report.Descendants("source").Single().Value = Path.GetDirectoryName(fixture.RepositoryRoot)!;
        await fixture.WriteBoundReportAsync(report);

        await fixture.AssertInputRejectedAsync("source roots must remain in the current checkout");
    }

    [Fact]
    public async Task ComposeAsync_RejectsPrimaryReportWithOnlyMethodLevelHits()
    {
        using var fixture = new Fixture();
        var report = XDocument.Load(fixture.PrimaryReport);
        var coverageClass = report.Root!.Elements("packages").Elements("package")
            .Elements("classes").Elements("class").Single();
        var classLines = coverageClass.Element("lines")!.Elements("line").ToArray();
        coverageClass.Element("methods")!.Add(new XElement("method",
            new XElement("lines", classLines.Select(line => new XElement(line)))));
        foreach (var line in classLines) line.SetAttributeValue("hits", 0);
        await File.WriteAllTextAsync(fixture.PrimaryReport, report.ToString(SaveOptions.DisableFormatting));
        var rejectedReport = await File.ReadAllBytesAsync(fixture.PrimaryReport);
        var mergeCalled = false;

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(
            (_, _, _) => { mergeCalled = true; return Task.CompletedTask; }));

        Assert.Equal("Observation coverage report contains no observed source lines.", error.Message);
        Assert.False(mergeCalled);
        Assert.False(File.Exists(fixture.OriginalReport));
        Assert.Equal(rejectedReport, await File.ReadAllBytesAsync(fixture.PrimaryReport));
    }

    [Theory]
    [InlineData("missing count", "invalid counts")]
    [InlineData("zero denominator", "counts are inconsistent")]
    [InlineData("line totals", "counts are inconsistent")]
    [InlineData("branch totals", "counts are inconsistent")]
    public async Task ComposeAsync_RejectsInvalidReplaySummaryDuringPreflight(string invalidSummary, string diagnostic)
    {
        using var fixture = new Fixture();
        var report = XDocument.Load(fixture.InputReport);
        var root = report.Root!;
        switch (invalidSummary)
        {
            case "missing count":
                root.Attribute("lines-valid")!.Remove();
                break;
            case "zero denominator":
                root.SetAttributeValue("lines-valid", 0);
                break;
            case "line totals":
                root.SetAttributeValue("lines-covered", 5);
                break;
            case "branch totals":
                root.SetAttributeValue("branches-covered", 3);
                break;
        }
        await fixture.WriteBoundReportAsync(report);

        await fixture.AssertInputRejectedAsync(diagnostic);

        Assert.False(File.Exists(fixture.OriginalReport));
    }

    [Fact]
    public async Task ComposeAsync_PreservesHitAndUnhitPointsFromTheSelectorBuild()
    {
        using var fixture = new Fixture();
        var extendedBranch = new ReportLine(1, true, BranchesCovered: 2, BranchesValid: 3);
        var covered = new ReportLine(4, true);
        var uncovered = new ReportLine(5, false, BranchesValid: 2);
        await fixture.WriteBoundReportAsync(fixture.ReplayReport([extendedBranch, new(2, true), covered, uncovered]));
        var composed = fixture.MergedReport([extendedBranch, new(2, true), new(3, true), covered, uncovered])
            .ToString(SaveOptions.DisableFormatting);

        await fixture.ComposeAsync(fixture.MergeCallback(composed));

        Assert.Equal(composed, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
    }

    [Fact]
    public async Task ComposeAsync_MergesDuplicateClassObservationsForTheSameSourceLines()
    {
        using var fixture = new Fixture();
        var report = XDocument.Load(fixture.InputReport);
        var supervision = fixture.SupervisionPackage(report);
        var originalClass = supervision.Elements("classes").Elements("class").Single();
        var duplicateClass = new XElement(originalClass);
        duplicateClass.SetAttributeValue("name", "ForgeTrust.AppSurface.Evidence.Supervision.Duplicate");
        foreach (var line in duplicateClass.Elements("lines").Elements("line"))
        {
            line.SetAttributeValue("hits", 0);
            line.Attribute("branch")?.Remove();
            line.Attribute("condition-coverage")?.Remove();
        }
        supervision.Element("classes")!.Add(duplicateClass);
        await fixture.WriteBoundReportAsync(report);
        var composed = fixture.ReportGeneratorOutput();

        await fixture.ComposeAsync(fixture.MergeCallback(composed));

        Assert.Equal(composed, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
    }

    [Fact]
    public async Task ComposeAsync_UsesClassAndMethodRowsForGateScoreWhileAllowingMatchingBranchRates()
    {
        using var fixture = new Fixture();
        var baseline = XDocument.Load(fixture.PrimaryReport);
        AddMethodLine(fixture.SupervisionPackage(baseline), number: 1, hits: 1, branchesCovered: 4, branchesValid: 4);
        var baselineText = baseline.ToString(SaveOptions.DisableFormatting);
        await File.WriteAllTextAsync(fixture.PrimaryReport, baselineText);
        foreach (var rawReport in fixture.RawReports) await File.WriteAllTextAsync(rawReport, baselineText);

        var replay = XDocument.Load(fixture.InputReport);
        AddMethodLine(fixture.SupervisionPackage(replay), number: 1, hits: 1, branchesCovered: 4, branchesValid: 4);
        await fixture.WriteBoundReportAsync(replay);

        var composed = fixture.MergedReport();
        AddMethodLine(fixture.SupervisionPackage(composed), number: 1, hits: 1, branchesCovered: 4, branchesValid: 4);
        var output = composed.ToString(SaveOptions.DisableFormatting);

        await fixture.ComposeAsync(fixture.MergeCallback(output));

        Assert.Equal(output, await File.ReadAllTextAsync(fixture.PrimaryReport));
    }

    [Fact]
    public async Task ComposeAsync_RejectsMethodRowsThatChangeTheInstalledGateBranchScore()
    {
        using var fixture = new Fixture();
        var composed = fixture.MergedReport();
        AddMethodLine(fixture.SupervisionPackage(composed), number: 1, hits: 1, branchesCovered: 0, branchesValid: 1);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(composed.ToString(SaveOptions.DisableFormatting))));

        await fixture.AssertCompositionDiagnosticAsync("gate-branch-denominator", expected: 2, actual: 3, line: 1);
    }

    [Theory]
    [InlineData("matching", 1)]
    [InlineData("matching", 2)]
    [InlineData("three-methods", 1)]
    [InlineData("different-denominator", 1)]
    [InlineData("extra-hit", 1)]
    [InlineData("substitution", 1)]
    [InlineData("duplicate", 1)]
    [InlineData("missing", 1)]
    [InlineData("different-replay", 1)]
    [InlineData("unrelated-method", 1)]
    public async Task ComposeAsync_RequiresExactLocalFunctionBranchProjection(string scenario, int covered)
    {
        using var fixture = new Fixture();
        var baseline = XDocument.Load(fixture.PrimaryReport);
        var package = fixture.SupervisionPackage(baseline);
        var first = package.Descendants("line").First();
        first.SetAttributeValue("hits", 0);
        first.SetAttributeValue("condition-coverage", "0% (0/2)");
        baseline.Root!.SetAttributeValue("lines-covered", 1);
        baseline.Root.SetAttributeValue("branches-covered", 0);
        AddMethodLine(package, 1, 0, 0, 2, "Open");
        AddMethodLine(package, 1, 0, 0, 2, "Walk");
        if (scenario == "three-methods") AddMethodLine(package, 1, 0, 0, 2, "Inspect");
        var baselineText = baseline.ToString(SaveOptions.DisableFormatting);
        await File.WriteAllTextAsync(fixture.PrimaryReport, baselineText);
        foreach (var rawReport in fixture.RawReports) await File.WriteAllTextAsync(rawReport, baselineText);

        var replayValid = scenario == "different-denominator" ? 1 : 2;
        var replay = fixture.ReplayReport([new(1, true, covered, replayValid), new(2, true)]);
        AddMethodLine(fixture.SupervisionPackage(replay), 1, 1, scenario == "different-replay" ? 0 : covered,
            replayValid, scenario == "unrelated-method" ? "Close" : "Open");
        await fixture.WriteBoundReportAsync(replay);

        var composed = fixture.MergedReport([new(1, true, covered, 2), new(2, true), new(3, true)]);
        package = fixture.SupervisionPackage(composed);
        AddMethodLine(package, 1, 1, covered, 2, "Open");
        if (scenario != "missing")
            AddMethodLine(package, 1, 1, scenario == "extra-hit" ? 2 : covered, 2,
                scenario switch { "substitution" => "Other", "duplicate" => "Open", _ => "Walk" });
        if (scenario == "three-methods") AddMethodLine(package, 1, 1, covered, 2, "Inspect");
        var output = composed.ToString(SaveOptions.DisableFormatting);
        if (scenario is "matching" or "three-methods")
        {
            await fixture.ComposeAsync(fixture.MergeCallback(output));
            Assert.Equal(output, await File.ReadAllTextAsync(fixture.PrimaryReport));
            return;
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(fixture.MergeCallback(output)));
        var (check, expected, actual) = scenario switch
        {
            "missing" => ("gate-branch-denominator", 6, 4),
            "different-replay" => ("gate-branch-hits-out-of-range", 1, 3),
            "different-denominator" => ("gate-branch-hits-out-of-range", 2, 3),
            "unrelated-method" => ("gate-branch-hits-out-of-range", 2, 3),
            "substitution" => ("gate-method-projection", 2, 1),
            _ => ("gate-method-projection", 2, 0),
        };
        await fixture.AssertCompositionDiagnosticAsync(check, expected, actual, 1,
            maximum: check == "gate-branch-hits-out-of-range" ? expected : null, expectedPrimary: baselineText);
    }

    [Fact]
    public async Task ComposeAsync_PreservesBaselineAndReplayBranchHitsOnLocalFunctionMirrors()
    {
        using var fixture = new Fixture();
        var baseline = XDocument.Load(fixture.PrimaryReport);
        var package = fixture.SupervisionPackage(baseline);
        AddMethodLine(package, 1, 1, 1, 2, "Open");
        AddMethodLine(package, 1, 1, 1, 2, "Walk");
        var baselineText = baseline.ToString(SaveOptions.DisableFormatting);
        await File.WriteAllTextAsync(fixture.PrimaryReport, baselineText);
        foreach (var rawReport in fixture.RawReports) await File.WriteAllTextAsync(rawReport, baselineText);

        var replay = fixture.ReplayReport([new(1, true, 1, 2), new(2, true)]);
        AddMethodLine(fixture.SupervisionPackage(replay), 1, 1, 1, 2, "Open");
        await fixture.WriteBoundReportAsync(replay);

        var composed = fixture.MergedReport();
        package = fixture.SupervisionPackage(composed);
        AddMethodLine(package, 1, 1, 2, 2, "Open");
        AddMethodLine(package, 1, 1, 2, 2, "Walk");
        var output = composed.ToString(SaveOptions.DisableFormatting);
        await fixture.ComposeAsync(fixture.MergeCallback(output));

        var read = ObservationCoberturaReader.Read(Encoding.UTF8.GetBytes(await File.ReadAllTextAsync(fixture.PrimaryReport)),
            fixture.RepositoryRoot, ObservationCoberturaReader.ReportOrigin.ReportGenerator);
        var sourceLine = Assert.Single(read.GatePoints, point => point.Key.Number == 1
            && point.Value.MirroredMethods?.Count == 2);
        Assert.Equal(6, sourceLine.Value.BranchesCovered);
        Assert.Equal(6, sourceLine.Value.BranchesValid);
    }

    [Fact]
    public async Task ComposeAsync_WritesDiagnosticForMalformedMergedReport()
    {
        using var fixture = new Fixture();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback("<coverage><packages></coverage>")));

        Assert.Contains("merged-report-malformed", error.Message, StringComparison.Ordinal);
        await fixture.AssertCompositionDiagnosticAsync("merged-report-malformed", 1, 0);
    }

    [Fact]
    public async Task ComposeAsync_RejectsMethodOnlyHitsThatChangeTheInstalledGateLineScore()
    {
        using var fixture = new Fixture();
        var baseline = XDocument.Load(fixture.PrimaryReport);
        var baselineClass = fixture.SupervisionPackage(baseline).Elements("classes").Elements("class").Single();
        baselineClass.Element("lines")!.Add(new XElement("line", new XAttribute("number", 4), new XAttribute("hits", 0)));
        baseline.Root!.SetAttributeValue("lines-valid", 4);
        var baselineText = baseline.ToString(SaveOptions.DisableFormatting);
        await File.WriteAllTextAsync(fixture.PrimaryReport, baselineText);
        foreach (var rawReport in fixture.RawReports) await File.WriteAllTextAsync(rawReport, baselineText);

        var composed = fixture.MergedReport([new(1, true, 2, 2), new(2, true), new(3, true), new(4, false)]);
        AddMethodLine(fixture.SupervisionPackage(composed), number: 4, hits: 1);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(composed.ToString(SaveOptions.DisableFormatting))));

        await fixture.AssertCompositionDiagnosticAsync("gate-source-line-hit", expected: 0, actual: 1, line: 4,
            expectedPrimary: baselineText);
    }

    [Fact]
    public async Task ComposeAsync_RecordsAnInconsistentComposedSummaryBeforeRejectingIt()
    {
        using var fixture = new Fixture();
        var report = fixture.MergedReport();
        report.Root!.SetAttributeValue("branches-covered", 2);
        report.Root.SetAttributeValue("branches-valid", 1);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(report.ToString(SaveOptions.DisableFormatting))));

        await fixture.AssertCompositionDiagnosticAsync("summary-branches-covered", expected: 1, actual: 2);
    }

    [Fact]
    public async Task ComposeAsync_RecordsTheSourcePointCountWhenCompositionLosesALine()
    {
        using var fixture = new Fixture();
        var report = fixture.MergedReport([new(1, true, 2, 2), new(2, true)]);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(report.ToString(SaveOptions.DisableFormatting))));

        await fixture.AssertCompositionDiagnosticAsync("source-point-count", expected: 4, actual: 3);
    }

    [Theory]
    [InlineData("source line", "missing-source-point", 1, 0, 3)]
    [InlineData("branch count", "branch-denominator", 2, 3, 1)]
    [InlineData("reported hit", "source-line-hit", 1, 0, 2)]
    public async Task ComposeAsync_RejectsChangedPointsEvenWhenAggregateCountsMatch(
        string point, string check, long expected, long actual, int line)
    {
        using var fixture = new Fixture();
        var report = fixture.MergedReport();
        var lines = fixture.SupervisionPackage(report).Descendants("class").Single()
            .Element("lines")!.Elements("line").ToArray();
        switch (point)
        {
            case "source line":
                lines[2].SetAttributeValue("number", 4);
                break;
            case "branch count":
                lines[0].SetAttributeValue("condition-coverage", "67% (2/3)");
                break;
            case "reported hit":
                lines[1].SetAttributeValue("hits", 0);
                break;
        }

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(report.ToString(SaveOptions.DisableFormatting))));

        await fixture.AssertCompositionDiagnosticAsync(check, expected, actual, line);
    }

    [Fact]
    public async Task ComposeAsync_RejectsBranchHitsAbsentFromTheInputs()
    {
        using var fixture = new Fixture(replayBranchesCovered: 0);
        var inflated = fixture.ReportGeneratorOutput();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(inflated)));

        await fixture.AssertCompositionDiagnosticAsync("branch-hits-out-of-range", expected: 1, actual: 2, line: 1, maximum: 1);
    }

    [Theory]
    [InlineData("lines-valid", 5, 4)]
    [InlineData("branches-valid", 3, 2)]
    [InlineData("lines-covered", 1, 4)]
    [InlineData("branches-covered", 1, 2)]
    public async Task ComposeAsync_RejectsDenominatorDriftOrCoveredCountRegression(string attribute, int value, int expected)
    {
        using var fixture = new Fixture();
        var output = fixture.MergedReport();
        output.Root!.SetAttributeValue(attribute, value);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(output.ToString(SaveOptions.DisableFormatting))));

        await fixture.AssertCompositionDiagnosticAsync("summary-" + attribute, expected, value);
        Assert.True(File.Exists(fixture.RetainedFile(ObservationCoverageSupplement.ReceiptFileName)));
    }

    [Fact]
    public async Task ComposeAsync_PreservesTheRejectionWhenTheDiagnosticCannotBeWritten()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.CompositionDiagnostic, "existing diagnostic");
        var report = fixture.MergedReport([new(1, true, 2, 2), new(2, true)]);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(report.ToString(SaveOptions.DisableFormatting))));

        Assert.Contains("source-point-count", error.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<IOException>(error.InnerException);
        Assert.Equal("existing diagnostic", await File.ReadAllTextAsync(fixture.CompositionDiagnostic));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
    }

    [Fact]
    public async Task ComposeAsync_PreservesPrimaryWhenCandidateMergeFails()
    {
        using var fixture = new Fixture();
        var baselineHash = SHA256.HashData(await File.ReadAllBytesAsync(fixture.PrimaryReport));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(report: "", fail: true)));

        Assert.Equal(baselineHash, SHA256.HashData(await File.ReadAllBytesAsync(fixture.PrimaryReport)));
        Assert.True(File.Exists(fixture.OriginalReport));
        Assert.True(File.Exists(fixture.RetainedFile(ObservationCoverageSupplement.ReportFileName)));
        Assert.NotNull(fixture.ScratchRoot);
        Assert.False(Directory.Exists(fixture.ScratchRoot));
    }

    [Theory]
    [InlineData("<!DOCTYPE coverage>", "unrecognized DTD declaration")]
    [InlineData(ReportGeneratorDoctype + "\n" + ReportGeneratorDoctype, "unexpected DTD declaration")]
    [InlineData("<!DOCTYPE coverage", "unrecognized DTD declaration")]
    public async Task ComposeAsync_RejectsOtherMergeOutputDoctypes(string declaration, string diagnostic)
    {
        using var fixture = new Fixture();
        var report = declaration.EndsWith('>') ? declaration + "\n" + fixture.ReportGeneratorOutput() : declaration;

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(fixture.MergeCallback(report)));

        Assert.Contains("merged-report-malformed", error.Message, StringComparison.Ordinal);
        Assert.Contains(diagnostic, Assert.IsType<InvalidDataException>(error.InnerException).Message, StringComparison.Ordinal);
        await fixture.AssertCompositionDiagnosticAsync("merged-report-malformed", 1, 0);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
        Assert.NotNull(fixture.ScratchRoot);
        Assert.False(Directory.Exists(fixture.ScratchRoot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComposeAsync_RejectsRawShardsThatDoNotMatchTheCollectorInventory(bool duplicatePath)
    {
        using var fixture = new Fixture();
        var attested = fixture.RawReports.Skip(1).ToList();
        if (duplicatePath) attested.Add(attested[0]);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(
            (_, _, _) => throw new Xunit.Sdk.XunitException("An invalid shard inventory must not start merge."),
            rawReports: attested));

        var diagnostic = duplicatePath ? "unique canonical project shards" : "exactly the timings-attested raw reports";
        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
    }

    [Theory]
    [InlineData("empty", "exact timings-attested project reports")]
    [InlineData("empty report", "Canonical raw coverage report is empty")]
    [InlineData("projects path is a file", "Canonical solution coverage project shards are missing")]
    [InlineData("relative", "must be absolute after resolution")]
    [InlineData("extra artifact", "does not contain exactly the timings-attested raw reports")]
    [InlineData("unsafe project slug", "unique canonical project shards")]
    [InlineData("overlong project slug", "unique canonical project shards")]
    public async Task ComposeAsync_RequiresCanonicalAttestedProjectArtifacts(string defect, string diagnostic)
    {
        using var fixture = new Fixture();
        IReadOnlyList<string> reports = fixture.RawReports;
        if (defect == "empty")
            reports = Array.Empty<string>();
        else if (defect == "empty report")
            await File.WriteAllBytesAsync(fixture.RawReports[0], []);
        else if (defect == "projects path is a file")
        {
            Directory.Move(fixture.ProjectRoot, TestPathUtils.PathUnder(fixture.Root, "moved-projects"));
            await File.WriteAllTextAsync(fixture.ProjectRoot, "regular file at the shard directory path");
        }
        else if (defect == "relative")
            reports = ["relative/coverage.cobertura.xml"];
        else if (defect == "extra artifact")
        {
            var directory = TestPathUtils.PathUnder(fixture.ProjectRoot, "UnattestedProject-00000000");
            Directory.CreateDirectory(directory);
            File.WriteAllText(TestPathUtils.PathUnder(directory, ObservationCoverageSupplement.ReportFileName),
                fixture.BaselineReport);
        }
        else if (defect is "unsafe project slug" or "overlong project slug")
        {
            var originalDirectory = Path.GetDirectoryName(fixture.RawReports[0])!;
            var slug = defect == "unsafe project slug" ? "Project with spaces" : new string('a', 129);
            var rejectedDirectory = TestPathUtils.PathUnder(fixture.ProjectRoot, slug);
            Directory.Move(originalDirectory, rejectedDirectory);
            reports = fixture.RawReports.Skip(1)
                .Append(TestPathUtils.PathUnder(rejectedDirectory, ObservationCoverageSupplement.ReportFileName)).ToArray();
        }

        var mergeCalled = false;
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(
            (_, _, _) => { mergeCalled = true; return Task.CompletedTask; }, rawReports: reports));

        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        Assert.False(mergeCalled);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
        Assert.True(File.Exists(fixture.RetainedFile(ObservationCoverageSupplement.ReceiptFileName)));
    }

    [Fact]
    public async Task ComposeAsync_RejectsNullCanonicalProjectReportInventory()
    {
        using var fixture = new Fixture();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ObservationCoverageSupplement.ComposeAsync(
            fixture.ReplayRequest, canonicalCoverageReports: null!,
            merge: (_, _, _) => throw new Xunit.Sdk.XunitException("A null shard inventory must not start merge."),
            cancellationToken: CancellationToken.None));

        Assert.Contains("exact timings-attested project reports", error.Message, StringComparison.Ordinal);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
        Assert.True(File.Exists(fixture.RetainedFile(ObservationCoverageSupplement.ReceiptFileName)));
    }

    [Fact]
    public async Task ComposeAsync_RejectsProjectReportNestedBelowItsCanonicalShardDirectory()
    {
        using var fixture = new Fixture();
        var originalReport = fixture.RawReports[0];
        var nestedDirectory = TestPathUtils.PathUnder(Path.GetDirectoryName(originalReport)!, "nested-shard");
        Directory.CreateDirectory(nestedDirectory);
        var nestedReport = TestPathUtils.PathUnder(nestedDirectory, ObservationCoverageSupplement.ReportFileName);
        File.Move(originalReport, nestedReport);
        var reports = fixture.RawReports.Skip(1).Append(nestedReport).ToArray();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(
            (_, _, _) => throw new Xunit.Sdk.XunitException("A nested shard path must not start merge."),
            rawReports: reports));

        Assert.Contains("unique canonical project shards", error.Message, StringComparison.Ordinal);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
        Assert.True(File.Exists(fixture.RetainedFile(ObservationCoverageSupplement.ReceiptFileName)));
    }

    [Fact]
    public async Task ComposeAsync_RejectsCanonicalReportOutsideTheProjectShardTree()
    {
        using var fixture = new Fixture();
        var reports = fixture.RawReports.Skip(1).Append(fixture.PrimaryReport).ToArray();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(
            (_, _, _) => throw new Xunit.Sdk.XunitException("A noncanonical report path must not start merge."),
            rawReports: reports));

        Assert.Contains("unique canonical project shards", error.Message, StringComparison.Ordinal);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
        Assert.True(File.Exists(fixture.RetainedFile(ObservationCoverageSupplement.ReceiptFileName)));
    }

    [Theory]
    [InlineData("input replay")]
    [InlineData("retained replay")]
    [InlineData("raw project shard")]
    public async Task ComposeAsync_RejectsInputBytesChangedDuringMergeAndPreservesOriginalReport(string changedArtifact)
    {
        using var fixture = new Fixture();
        var originalReport = await File.ReadAllBytesAsync(fixture.PrimaryReport);
        var artifact = changedArtifact switch
        {
            "input replay" => fixture.InputFile(ObservationCoverageSupplement.ResultFileName),
            "retained replay" => fixture.RetainedFile(ObservationCoverageSupplement.ResultFileName),
            "raw project shard" => fixture.RawReports[0],
            _ => throw new ArgumentOutOfRangeException(nameof(changedArtifact)),
        };
        var merge = fixture.MergeCallback(fixture.ReportGeneratorOutput());

        async Task MutateInputDuringMerge(string executable, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            await merge(executable, arguments, cancellationToken);
            await File.AppendAllTextAsync(artifact, " ", cancellationToken);
        }

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            fixture.ComposeAsync(MutateInputDuringMerge));

        Assert.Equal("Observation coverage staging bytes changed during merge.", exception.Message);
        Assert.Equal(originalReport, await File.ReadAllBytesAsync(fixture.PrimaryReport));
        Assert.Equal(originalReport, await File.ReadAllBytesAsync(fixture.OriginalReport));
        Assert.NotNull(fixture.ScratchRoot);
        Assert.False(Directory.Exists(fixture.ScratchRoot));
    }

    [Theory]
    [InlineData(ObservationCoverageSupplement.ReceiptFileName, "Observation coverage receipt")]
    [InlineData(ObservationCoverageSupplement.ResultFileName, "Observation replay result")]
    [InlineData(ObservationCoverageSupplement.ReportFileName, "Observation replay coverage report")]
    public async Task ComposeAsync_IdentifiesEmptyRetainedArtifactWithoutDisclosingItsPath(string fileName, string label)
    {
        using var fixture = new Fixture();
        var merge = fixture.MergeCallback(fixture.ReportGeneratorOutput());
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(async (executable, arguments, token) =>
        {
            await merge(executable, arguments, token);
            await File.WriteAllBytesAsync(fixture.RetainedFile(fileName), [], token);
        }));

        Assert.Equal($"{label} is empty or exceeds its size bound.", error.Message);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
    }

    [Fact]
    public async Task ComposeAsync_RejectsSameLengthChangeInLastChunkOfRawProjectShard()
    {
        using var fixture = new Fixture();
        var shard = fixture.RawReports[0];
        await File.AppendAllTextAsync(shard, new string(' ', 64 * 1024));
        var merge = fixture.MergeCallback(fixture.ReportGeneratorOutput());

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(async (executable, arguments, token) =>
        {
            await merge(executable, arguments, token);
            await using var stream = File.OpenWrite(shard);
            stream.Seek(-1, SeekOrigin.End);
            stream.WriteByte((byte)'\n');
        }));

        Assert.Equal("Observation coverage staging bytes changed during merge.", error.Message);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
    }

    [Fact]
    public async Task ComposeAsync_RejectsRawProjectShardGrowingBeyondReportBoundDuringMerge()
    {
        using var fixture = new Fixture();
        var originalReport = await File.ReadAllBytesAsync(fixture.PrimaryReport);
        var merge = fixture.MergeCallback(fixture.ReportGeneratorOutput());

        async Task GrowRawReportBeyondBound(string executable, IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            await merge(executable, arguments, cancellationToken);
            await using var stream = new FileStream(fixture.RawReports[0], FileMode.Open, FileAccess.Write, FileShare.None);
            stream.SetLength(64L * 1024 * 1024 + 1);
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(GrowRawReportBeyondBound));

        Assert.Equal("Canonical raw coverage report is empty or exceeds its size bound.", error.Message);
        Assert.Equal(originalReport, await File.ReadAllBytesAsync(fixture.PrimaryReport));
        Assert.Equal(originalReport, await File.ReadAllBytesAsync(fixture.OriginalReport));
        Assert.NotNull(fixture.ScratchRoot);
        Assert.False(Directory.Exists(fixture.ScratchRoot));
    }

    [UnixDirectoryLinkFact]
    public Task ComposeAsync_RejectsReplacedScratchDirectoryAndPreservesTheMergeInputs() =>
        AssertScratchReplacementRejectedAsync(null);

    [UnixDirectoryLinkFact]
    public Task ComposeAsync_RetainsCancellationWhenScratchCleanupAlsoFails() =>
        AssertScratchReplacementRejectedAsync(new OperationCanceledException(new CancellationToken(canceled: true)));

    [Fact]
    public async Task ComposeAsync_RejectsMissingStagedReportsWhenScratchWasRemoved()
    {
        using var fixture = new Fixture();
        var merge = fixture.MergeCallback(fixture.ReportGeneratorOutput());

        async Task RemoveScratchAfterMerge(string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            await merge(executable, arguments, token);
            Directory.Delete(Assert.IsType<string>(fixture.ScratchRoot), recursive: true);
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(RemoveScratchAfterMerge));

        Assert.Contains("input path is missing", error.Message, StringComparison.Ordinal);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
        Assert.True(File.Exists(fixture.RetainedFile(ObservationCoverageSupplement.ReportFileName)));
        Assert.False(Directory.Exists(fixture.ScratchRoot));
    }

    private static async Task AssertScratchReplacementRejectedAsync(OperationCanceledException? cancellation)
    {
        using var fixture = new Fixture();
        var movedScratch = TestPathUtils.PathUnder(fixture.Root, "moved-scratch");
        var stagedReport = TestPathUtils.PathUnder(movedScratch, "input", "project-000",
            ObservationCoverageSupplement.ReportFileName);
        var merge = fixture.MergeCallback(fixture.ReportGeneratorOutput());
        FileSystemInfo? scratchLink = null;

        async Task ReplaceScratchAfterMerge(string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            await merge(executable, arguments, token);
            var scratch = Assert.IsType<string>(fixture.ScratchRoot);
            Directory.Move(scratch, movedScratch);
            scratchLink = Directory.CreateSymbolicLink(scratch, movedScratch);
            if (cancellation is not null) throw cancellation;
        }

        try
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(ReplaceScratchAfterMerge));

            Assert.Equal("Observation merge scratch changed into a symbolic link or reparse point.", error.Message);
            var failures = Assert.IsType<AggregateException>(error.InnerException).InnerExceptions;
            Assert.Equal(2, failures.Count);
            Assert.Equal(error.Message, Assert.IsType<InvalidDataException>(failures[0]).Message);
            if (cancellation is not null)
                Assert.Same(cancellation, failures[1]);
            else
                Assert.Equal("Observation coverage paths cannot contain symbolic links or reparse points.",
                    Assert.IsType<InvalidDataException>(failures[1]).Message);
            Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
            Assert.True(File.Exists(stagedReport));
        }
        finally
        {
            if (scratchLink?.LinkTarget is not null)
                scratchLink.Delete();
        }
    }

    [Fact]
    public async Task ComposeAsync_RejectsBaselineReportRemovedDuringMerge()
    {
        const string reportName = ObservationCoverageSupplement.ReportFileName;
        using var fixture = new Fixture();
        var selectorReport = fixture.InputReport;
        var merge = fixture.MergeCallback(fixture.ReportGeneratorOutput());

        async Task ChangeReportPresenceAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            await merge(executable, arguments, token);
            File.Delete(selectorReport);
        }

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ComposeAsync(ChangeReportPresenceAsync));

        Assert.Equal("Observation selector report presence changed during merge.", error.Message);
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.PrimaryReport));
        Assert.Equal(fixture.BaselineReport, await File.ReadAllTextAsync(fixture.OriginalReport));
        Assert.True(File.Exists(fixture.RetainedFile(reportName)));
        Assert.NotNull(fixture.ScratchRoot);
        Assert.False(Directory.Exists(fixture.ScratchRoot));
    }

    private sealed class UnixDirectoryLinkFactAttribute : FactAttribute
    {
        public UnixDirectoryLinkFactAttribute()
        {
            if (OperatingSystem.IsWindows())
                Skip = "Requires a Unix directory symbolic link.";
        }
    }

    internal readonly record struct ReportLine(int Number, bool Hit, int BranchesCovered = 0, int BranchesValid = 0);

    internal sealed class Fixture : IDisposable
    {
        private static readonly string Commit = new('a', 40);
        private static readonly string Tree = new('b', 40);
        private const string Repository = "forge-trust/AppSurface";
        private const string RunId = "123456789";
        private const string Attempt = "2";
        internal const string SupervisionModule = "ForgeTrust.AppSurface.Evidence.Supervision";
        internal const string QualificationModule = "ForgeTrust.AppSurface.Evidence.Observation.Qualification";
        private const string QualificationSourceFile = "EvidenceObservationWorkerExecution.cs";
        internal const string QualificationExecutionClass = QualificationModule + ".EvidenceObservationWorkerExecution";
        private const string SourceFilename = "LinuxWorkerProcess.cs";
        private const string Selector = "None";
        private static readonly string SourceCaptureSha256 = new('c', 64);
        private readonly string _parent;
        private readonly string _inputRunId;
        private readonly string _supervisionRoot;
        private readonly string _sourceRelativePath;
        private readonly string _qualificationSourceRelativePath;

        // Two projects distinguish missing and duplicate shards. Only the full inventory case needs more.
        internal Fixture(string runId = RunId, int replayBranchesCovered = 2, bool syntheticRepositoryRoot = false,
            int projectCount = 2)
        {
            _parent = CreatePhysicalTempDirectory();
            _inputRunId = runId;
            RepositoryRoot = syntheticRepositoryRoot
                ? TestPathUtils.PathUnder(_parent, "repository")
                : TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
            _supervisionRoot = TestPathUtils.PathUnder(RepositoryRoot, "Evidence", SupervisionModule);
            var sourceFile = TestPathUtils.PathUnder(_supervisionRoot, SourceFilename);
            _sourceRelativePath = Path.GetRelativePath(RepositoryRoot, sourceFile).Replace('\\', '/');
            var qualificationSourceFile = QualificationSourcePath;
            _qualificationSourceRelativePath = Path.GetRelativePath(RepositoryRoot, qualificationSourceFile).Replace('\\', '/');
            Root = _parent;
            CoverageDirectory = TestPathUtils.PathUnder(_parent, "coverage");
            ProjectRoot = TestPathUtils.PathUnder(CoverageDirectory, "projects");
            InputDirectory = TestPathUtils.PathUnder(_parent, "observation-input");
            RetainedSupplement = TestPathUtils.PathUnder(CoverageDirectory, "observation-coverage-supplement");
            PrimaryReport = TestPathUtils.PathUnder(CoverageDirectory, ObservationCoverageSupplement.ReportFileName);
            OriginalReport = TestPathUtils.PathUnder(CoverageDirectory, "coverage-original.cobertura.xml");
            Timings = TestPathUtils.PathUnder(CoverageDirectory, "timings.json");
            CandidateCli = TestPathUtils.PathUnder(_parent, "appsurface");
            Identity = new SolutionCoverageIdentity(Commit, Tree, ObservationCoverageSupplement.RequiredSdk);
            Run = RunWith(runId);

            if (syntheticRepositoryRoot)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(sourceFile)!);
                File.WriteAllText(sourceFile, "test-owned Supervision source");
                Directory.CreateDirectory(Path.GetDirectoryName(qualificationSourceFile)!);
                File.WriteAllText(qualificationSourceFile, "test-owned Qualification source");
            }
            Directory.CreateDirectory(ProjectRoot);
            Directory.CreateDirectory(InputDirectory);
            BaselineReport = BuildReport(RepositoryRoot, _sourceRelativePath, [new(1, true, 1, 2), new(2, false), new(3, true)])
                .ToString(SaveOptions.DisableFormatting);
            File.WriteAllText(PrimaryReport, BaselineReport, new UTF8Encoding(false));
            File.WriteAllText(Timings, "collector timings remain unchanged", new UTF8Encoding(false));
            File.WriteAllText(CandidateCli, "candidate cli fixture", new UTF8Encoding(false));
            RawReports = Enumerable.Range(0, projectCount).Select(index =>
            {
                var slug = "Project" + index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + "-abc12345";
                var directory = TestPathUtils.PathUnder(ProjectRoot, slug);
                Directory.CreateDirectory(directory);
                var path = TestPathUtils.PathUnder(directory, ObservationCoverageSupplement.ReportFileName);
                File.WriteAllText(path, $"<!-- {slug} -->\n" + BaselineReport, new UTF8Encoding(false));
                return path;
            }).Order(StringComparer.Ordinal).ToArray();
            var replayLines = new[] { new ReportLine(1, true, replayBranchesCovered, 2), new ReportLine(2, true) };
            var replayReport = ReplayReport(replayLines)
                .ToString(SaveOptions.DisableFormatting);
            Directory.CreateDirectory(SelectorDirectory());
            InputReport = InputFile(ObservationCoverageSupplement.ReportFileName);
            InputReceipt = InputFile(ObservationCoverageSupplement.ReceiptFileName);
            File.WriteAllText(InputReport, "<!-- Selector None -->\n" + replayReport, new UTF8Encoding(false));
            WriteResult(SourceCaptureSha256);
            WriteReceipt();
        }

        internal string Root { get; }
        internal string RepositoryRoot { get; }
        internal string SupervisionSourceRoot => _supervisionRoot;
        internal string QualificationSourcePath => TestPathUtils.PathUnder(RepositoryRoot, "tools", QualificationModule,
            QualificationSourceFile);
        internal string CoverageDirectory { get; }
        internal string ProjectRoot { get; }
        internal string InputDirectory { get; }
        internal string RetainedSupplement { get; }
        internal string PrimaryReport { get; }
        internal string OriginalReport { get; }
        internal string CompositionDiagnostic => TestPathUtils.PathUnder(CoverageDirectory, "observation-composition-diagnostic.json");
        internal string Timings { get; }
        internal string InputReport { get; }
        internal string InputReceipt { get; }
        internal string CandidateCli { get; }
        internal string BaselineReport { get; }
        internal IReadOnlyList<string> RawReports { get; }
        internal SolutionCoverageIdentity Identity { get; }
        internal IReadOnlyDictionary<string, string?> Run { get; }
        internal ObservationCoverageSupplement.ReplayContext ReplayContext => new(Run, RepositoryRoot, "Linux", "true");
        internal ObservationReplayRequest ReplayRequest => new(InputDirectory: InputDirectory, RepositoryRoot: RepositoryRoot,
            CoverageDirectory: CoverageDirectory, Identity: Identity, ReplayContext: ReplayContext, CoverageCliPath: CandidateCli);
        internal string? ScratchRoot { get; private set; }

        internal IReadOnlyDictionary<string, string?> RunWith(string runId, string runAttempt = Attempt) => new Dictionary<string, string?>
        {
            ["GITHUB_REPOSITORY"] = Repository,
            ["GITHUB_RUN_ID"] = runId,
            ["GITHUB_RUN_ATTEMPT"] = runAttempt,
        };

        internal string SelectorDirectory()
            => TestPathUtils.PathUnder(InputDirectory, "observation-coverage-" + Selector + "-" + _inputRunId + "-" + Attempt);

        internal string InputFile(string fileName)
            => TestPathUtils.PathUnder(SelectorDirectory(), fileName);

        internal string RetainedFile(string fileName)
            => TestPathUtils.PathUnder(RetainedSupplement, Selector, fileName);

        internal void RemoveReport()
            => File.Delete(InputFile(ObservationCoverageSupplement.ReportFileName));

        internal void WriteReceipt(string? receiptSelector = null, string? reportSha256 = null,
            bool reportHashFromFile = true, string? sourceCaptureSha256 = null)
        {
            var resultBytes = File.ReadAllBytes(InputFile(ObservationCoverageSupplement.ResultFileName));
            var reportPath = InputFile(ObservationCoverageSupplement.ReportFileName);
            var selectedReportHash = reportHashFromFile && File.Exists(reportPath)
                ? Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(reportPath)))
                : reportSha256;
            var receipt = new
            {
                schemaVersion = 2,
                selector = receiptSelector ?? Selector,
                commit = Commit,
                tree = Tree,
                sdk = ObservationCoverageSupplement.RequiredSdk,
                repository = Repository,
                runId = _inputRunId,
                runAttempt = Attempt,
                sourceCaptureSha256 = sourceCaptureSha256 ?? SourceCaptureSha256,
                replayResultSha256 = Convert.ToHexStringLower(SHA256.HashData(resultBytes)),
                reportSha256 = selectedReportHash,
            };
            File.WriteAllText(InputFile(ObservationCoverageSupplement.ReceiptFileName),
                JsonSerializer.Serialize(receipt), new UTF8Encoding(false));
        }

        private void WriteResult(string sourceCaptureSha256)
        {
            string[] caseNames = ["N01", "N02", "N03"];
            var cases = caseNames.Select(name => new
            {
                @case = name,
                passed = true,
                skipped = false,
                procedure_sha256 = new string('d', 64),
                evidence_sha256 = new string('e', 64),
            }).ToArray();
            var result = new
            {
                schema = "issue779-checkpoint1-result-v1",
                source = Commit,
                source_capture_sha256 = sourceCaptureSha256,
                selector = Selector,
                build_receipt_sha256 = new string('a', 64),
                plan_sha256 = new string('b', 64),
                exit = 0,
                skipped = 0,
                cases,
                native_acceptance = false,
            };
            File.WriteAllText(InputFile(ObservationCoverageSupplement.ResultFileName),
                JsonSerializer.Serialize(result), new UTF8Encoding(false));
        }

        internal async Task WriteBoundReportAsync(XDocument report)
        {
            var bytes = Encoding.UTF8.GetBytes(report.ToString(SaveOptions.DisableFormatting));
            await File.WriteAllBytesAsync(InputReport, bytes);
            WriteReceipt();
        }

        internal Task ComposeAsync(Func<string, IReadOnlyList<string>, CancellationToken, Task> merge,
            IReadOnlyDictionary<string, string?>? run = null, IReadOnlyList<string>? rawReports = null,
            string? repositoryRoot = null) =>
            ObservationCoverageSupplement.ComposeAsync(ReplayRequest with
            {
                RepositoryRoot = repositoryRoot ?? RepositoryRoot,
                ReplayContext = ReplayContext with { CurrentRun = run ?? Run },
            }, rawReports ?? RawReports, merge, CancellationToken.None);

        internal async Task AssertInputRejectedAsync(string diagnostic, IReadOnlyDictionary<string, string?>? run = null)
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                ComposeAsync((_, _, _) => throw new Xunit.Sdk.XunitException("Invalid input must not start merge."), run: run));

            Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
            Assert.Equal(BaselineReport, await File.ReadAllTextAsync(PrimaryReport));
            Assert.False(Directory.Exists(RetainedSupplement));
        }

        internal async Task AssertCompositionDiagnosticAsync(string check, long expected, long actual,
            int? line = null, long? maximum = null, string? expectedPrimary = null)
        {
            var bytes = await File.ReadAllBytesAsync(CompositionDiagnostic);
            Assert.InRange(bytes.Length, 1, 512);
            using var document = JsonDocument.Parse(bytes);
            var diagnostic = document.RootElement;
            Assert.Equal(check, diagnostic.GetProperty("check").GetString());
            Assert.Equal(expected, diagnostic.GetProperty("expected").GetInt64());
            Assert.Equal(actual, diagnostic.GetProperty("actual").GetInt64());
            Assert.Equal(line, diagnostic.GetProperty("line").Deserialize<int?>());
            Assert.Equal(maximum, diagnostic.GetProperty("maximum").Deserialize<long?>());
            Assert.Equal(expectedPrimary ?? BaselineReport, await File.ReadAllTextAsync(PrimaryReport));
            Assert.Equal(expectedPrimary ?? BaselineReport, await File.ReadAllTextAsync(OriginalReport));
            Assert.True(File.Exists(RetainedFile(ObservationCoverageSupplement.ReceiptFileName)));
            Assert.NotNull(ScratchRoot);
            Assert.False(Directory.Exists(ScratchRoot));
            Assert.False(File.Exists(TestPathUtils.PathUnder(CoverageDirectory, "coverage-composed.tmp")));
        }

        internal Func<string, IReadOnlyList<string>, CancellationToken, Task> MergeCallback(string report, bool fail = false)
            => async (executable, arguments, cancellationToken) =>
            {
                Assert.Equal(CandidateCli, executable);
                var argumentArray = arguments.ToArray();
                var source = argumentArray[Array.IndexOf(argumentArray, "--source") + 1];
                var output = argumentArray[Array.IndexOf(argumentArray, "--output") + 1];
                Assert.Equal(new[] { "coverage", "merge", "--source", source, "--output", output,
                    "--artifact-retention", "full" }, argumentArray);
                ScratchRoot = Path.GetDirectoryName(source);
                Assert.NotEqual(ProjectRoot, source);
                Assert.NotEqual(CoverageDirectory, source);
                Assert.NotNull(ScratchRoot);
                Assert.Equal(TestPathUtils.PathUnder(ScratchRoot!, "input"), source);
                Assert.Equal(TestPathUtils.PathUnder(ScratchRoot!, "output"), output);
                var expectedDirectories = Enumerable.Range(0, RawReports.Count)
                    .Select(index => "project-" + index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture))
                    .Append("observation-" + Selector)
                    .Order(StringComparer.Ordinal).ToArray();
                var stagedDirectories = Directory.EnumerateDirectories(source)
                    .Select(directory => Path.GetFileName(directory)!)
                    .Order(StringComparer.Ordinal).ToArray();
                Assert.Equal(expectedDirectories, stagedDirectories);
                var stagedReports = Directory.EnumerateFiles(source, ObservationCoverageSupplement.ReportFileName, SearchOption.AllDirectories);
                Assert.Equal(ReportHashes(RawReports.Append(InputReport)), ReportHashes(stagedReports));
                if (fail) throw new InvalidOperationException("candidate merge failed");
                Directory.CreateDirectory(output);
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(output, ObservationCoverageSupplement.ReportFileName), report,
                    cancellationToken).ConfigureAwait(false);
            };

        private static string[] ReportHashes(IEnumerable<string> paths) =>
            paths.Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))
                .Order(StringComparer.Ordinal).ToArray();

        internal XDocument MergedReport(IReadOnlyList<ReportLine>? lines = null) =>
            BuildReport(RepositoryRoot, _sourceRelativePath, lines ?? [new(1, true, 2, 2), new(2, true), new(3, true)],
                _qualificationSourceRelativePath);

        internal XDocument ReplayReport(IReadOnlyList<ReportLine> lines) =>
            BuildReport(RepositoryRoot, _sourceRelativePath, lines, _qualificationSourceRelativePath);

        internal XElement SupervisionPackage(XDocument report) => report.Root!.Element("packages")!.Elements("package")
            .Single(package => package.Attribute("name")?.Value == SupervisionModule);

        internal string ReportGeneratorOutput(bool includeKnownDoctype = false)
        {
            var report = MergedReport().ToString(SaveOptions.DisableFormatting);
            return includeKnownDoctype
                ? ReportGeneratorDoctype + "\n" + report
                : report;
        }

        internal static XDocument BuildReport(string sourceRoot, string filename, IReadOnlyList<ReportLine> lines,
            string? qualificationFilename = null)
        {
            var coverageClass = new XElement("class",
                new XAttribute("name", SupervisionModule + ".LinuxWorkerProcess"),
                new XAttribute("filename", filename),
                new XElement("methods"),
                new XElement("lines", lines.Select(BuildLine)));
            var package = new XElement("package", new XAttribute("name", SupervisionModule),
                new XElement("classes", coverageClass));
            var packages = new List<XElement> { package };
            var summaryLines = lines;
            if (qualificationFilename is not null)
            {
                var qualificationLine = new ReportLine(1, true);
                var qualificationClass = new XElement("class",
                    new XAttribute("name", QualificationExecutionClass + "/<RunAuthenticatedAsync>d__0"),
                    new XAttribute("filename", qualificationFilename),
                    new XElement("methods"),
                    new XElement("lines", BuildLine(qualificationLine)));
                packages.Add(new XElement("package", new XAttribute("name", QualificationModule),
                    new XElement("classes", qualificationClass)));
                summaryLines = [.. lines, qualificationLine];
            }
            return new XDocument(new XElement("coverage",
                new XAttribute("lines-covered", summaryLines.Count(line => line.Hit)),
                new XAttribute("lines-valid", summaryLines.Count),
                new XAttribute("branches-covered", summaryLines.Sum(line => line.BranchesCovered)),
                new XAttribute("branches-valid", summaryLines.Sum(line => line.BranchesValid)),
                new XElement("sources", new XElement("source", sourceRoot)),
                new XElement("packages", packages)));
        }

        private static XElement BuildLine(ReportLine line)
        {
            var element = new XElement("line", new XAttribute("number", line.Number), new XAttribute("hits", line.Hit ? 1 : 0));
            if (line.BranchesValid > 0)
            {
                var percent = line.BranchesCovered * 100m / line.BranchesValid;
                element.SetAttributeValue("branch", "true");
                element.SetAttributeValue("condition-coverage",
                    FormattableString.Invariant($"{percent:F0}% ({line.BranchesCovered}/{line.BranchesValid})"));
            }
            return element;
        }

        private static string CreatePhysicalTempDirectory()
        {
            var root = Path.GetFullPath(Path.GetTempPath());
            if (OperatingSystem.IsMacOS() && (root.StartsWith("/var/", StringComparison.Ordinal)
                || root.StartsWith("/tmp/", StringComparison.Ordinal))) root = "/private" + root;
            var path = TestPathUtils.PathUnder(root, "observation-coverage-supplement-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            if (Directory.Exists(_parent)) Directory.Delete(_parent, recursive: true);
        }
    }

    private static void AddMethodLine(XElement package, int number, int hits,
        int branchesCovered = 0, int branchesValid = 0, string? methodName = null)
    {
        var line = new XElement("line", new XAttribute("number", number), new XAttribute("hits", hits));
        if (branchesValid > 0)
        {
            line.SetAttributeValue("branch", "true");
            line.SetAttributeValue("condition-coverage",
                FormattableString.Invariant($"{branchesCovered * 100 / branchesValid}% ({branchesCovered}/{branchesValid})"));
        }
        var coverageClass = package.Elements("classes").Elements("class").Single();
        var method = new XElement("method", new XElement("lines", line));
        if (methodName is not null)
        {
            method.SetAttributeValue("name", methodName);
            method.SetAttributeValue("signature", "()");
        }
        coverageClass.Element("methods")!.Add(method);
    }
}
