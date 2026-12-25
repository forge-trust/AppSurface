using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageRunTestHostsTests
{
    [Fact]
    public void ParseNames_KeepsDeclaredOrderAndIgnoresWhiteSpaceAndEmptyEntries()
    {
        Assert.Equal(["alpha", "b.c_d-9"], CoverageRunTestHosts.ParseNames(" alpha ;\n  b.c_d-9;; "));
        Assert.Equal(["CONfig", "com10", "Auxiliary", "db.io", "LPT9-test"],
            CoverageRunTestHosts.ParseNames("CONfig;com10;Auxiliary;db.io;LPT9-test"));
        Assert.Empty(CoverageRunTestHosts.ParseNames(null));
        Assert.Empty(CoverageRunTestHosts.ParseNames(" ; "));
    }

    [Fact]
    public void ParseNames_WithSplittingDisabledKeepsValidTargetsForResourceValidation()
    {
        Assert.Equal(["a", "b"], CoverageRunTestHosts.ParseNames(
            "a;default;A;_all;bad.;CON; b", ignoreInvalid: true));
    }

    [Theory]
    [InlineData("db;db.", "cannot be")]
    [InlineData("CON", "cannot be")]
    [InlineData("nUl.output", "cannot be")]
    [InlineData("Lpt1", "cannot be")]
    [InlineData("COM9.log", "cannot be")]
    [InlineData("aux", "cannot be")]
    [InlineData("PRN", "cannot be")]
    [InlineData("a;b/c", "TestHosts name 'b/c' must start with a letter or digit")]
    [InlineData("a;Default", "TestHosts must not list 'default'")]
    [InlineData("a;b;A", "TestHosts lists 'A' more than once")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "1 to 64")]
    [InlineData("a;.", "TestHosts name '.' must start with a letter or digit")]
    [InlineData("..", "TestHosts name '..' must start with a letter or digit")]
    [InlineData("-a", "TestHosts name '-a' must start with a letter or digit")]
    public void ParseNames_RejectsNamesAFilterCannotCarry(string value, string expected)
    {
        var exception = Assert.Throws<FormatException>(() => CoverageRunTestHosts.ParseNames(value));

        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The runner and <see cref="TestHostContract"/> each read a project's host list, in assemblies that cannot share
    /// code. This pins them together: the same names, and the same lists accepted and refused.
    /// </summary>
    [Theory]
    [InlineData(" alpha ; b.c_d-9 ;; ")]
    [InlineData("a b;c")]
    [InlineData("alpha;Alpha")]
    [InlineData("alpha;alpha")]
    [InlineData("Default")]
    [InlineData("default")]
    [InlineData("a/b")]
    [InlineData(".")]
    [InlineData(".db")]
    [InlineData("db.")]
    [InlineData("con")]
    [InlineData("PRN.txt")]
    [InlineData("COM1")]
    [InlineData("LPT9.tmp")]
    [InlineData("CONfig;com10;Auxiliary;db.io;LPT9-test")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("a;.")]
    [InlineData("..")]
    [InlineData("_a")]
    [InlineData("")]
    public void ParseNames_AcceptsExactlyTheListsTheHostContractAccepts(string value)
    {
        Assert.Equal(TestHostContract.TraitName, CoverageRunTestHosts.TraitName);
        Assert.Equal(TestHostContract.DefaultHost, CoverageRunTestHosts.DefaultHost);

        var declared = TestHostContract.ParseDeclaredHosts(value);
        var everyNameUsed = declared
            .Distinct(StringComparer.Ordinal)
            .Select(name => KeyValuePair.Create<string, IReadOnlyCollection<string>>($"Suite.{name}", [name]));
        var contractProblems = TestHostContract.FindProblems(declared, everyNameUsed);

        var runnerError = Record.Exception(() => CoverageRunTestHosts.ParseNames(value));
        if (runnerError is null)
        {
            Assert.Empty(contractProblems);
            Assert.Equal(CoverageRunTestHosts.ParseNames(value), declared);
        }
        else
        {
            Assert.IsType<FormatException>(runnerError);
            Assert.NotEmpty(contractProblems);
        }
    }

    [Fact]
    public void TryReadPlan_ReadsHostsAndOutputDirectory()
    {
        var target = TestPathUtils.PathUnder(Path.GetTempPath(), "bin", "Debug", "net10.0") + Path.DirectorySeparatorChar;

        var plan = CoverageRunTestHosts.TryReadPlan(Capabilities("a; b", target));

        Assert.NotNull(plan);
        Assert.Equal(["a", "b"], plan.Hosts);
        Assert.Equal(["default", "a", "b"], plan.AllHosts);
        Assert.Equal(target, plan.TargetDirectory);
    }

    [Fact]
    public void TryReadPlan_ReturnsNullWhenHostsDoNotApply()
    {
        var target = TestPathUtils.PathUnder(Path.GetTempPath(), "bin") + Path.DirectorySeparatorChar;

        Assert.Null(CoverageRunTestHosts.TryReadPlan(Capabilities(string.Empty, target)));
        Assert.Null(CoverageRunTestHosts.TryReadPlan(Capabilities("a", target, targetFrameworks: "net9.0;net10.0")));
        Assert.Null(CoverageRunTestHosts.TryReadPlan(Capabilities("a", string.Empty)));
        Assert.Null(CoverageRunTestHosts.TryReadPlan(Capabilities("a", "bin/Debug/")));
        Assert.Null(CoverageRunTestHosts.TryReadPlan("{\"Properties\":{\"TestHosts\":\"a\",\"TargetDir\":7}}"));
        Assert.Null(CoverageRunTestHosts.TryReadPlan("{\"Properties\":[]}"));
        Assert.Null(CoverageRunTestHosts.TryReadPlan("{}"));
        Assert.Null(CoverageRunTestHosts.TryReadPlan("not json"));
        Assert.Throws<FormatException>(() => CoverageRunTestHosts.TryReadPlan(Capabilities("default", target)));
    }

    [Fact]
    public void Filter_SelectsOneHostOrEverythingOutsideTheNamedHosts()
    {
        Assert.Equal("TestHost=a", CoverageRunTestHosts.Filter("a", ["a", "b"]));
        Assert.Equal("TestHost!=a&TestHost!=b", CoverageRunTestHosts.Filter("default", ["a", "b"]));
    }

    [Theory]
    [InlineData("--filter", true)]
    [InlineData("--filter:Category=Fast", true)]
    [InlineData("--FILTER=Category=Fast", true)]
    [InlineData("--list-tests", true)]
    [InlineData("-t", true)]
    [InlineData("-p:VSTestTestCaseFilter=Category=Fast", true)]
    [InlineData("RunConfiguration.TestCaseFilter=Category=Fast", true)]
    [InlineData("-p:OutDir=/elsewhere/", true)]
    [InlineData("--output", true)]
    [InlineData("-o", true)]
    [InlineData("-o:/elsewhere", true)]
    [InlineData("-o=/elsewhere", true)]
    [InlineData("-o:elsewhere", true)]
    [InlineData("-o=elsewhere", true)]
    [InlineData("--output=/elsewhere", true)]
    [InlineData("--OUTPUT:/elsewhere", true)]
    [InlineData("--logger:junit;LogFilePath=/results/junit.xml", true)]
    [InlineData("--logger:trx;LogFileName=results.trx", false)]
    [InlineData("--outputs", false)]
    [InlineData("--blame-crash", false)]
    public void CallerOwnsSelectionOrOutput_FindsArgumentsThatSelectListOrRelocateTests(string argument, bool expected)
    {
        Assert.Equal(expected, CoverageRunTestHosts.CallerOwnsSelectionOrOutput(["--nologo", argument]));
    }

    [Fact]
    public void CallerOwnsSelectionOrOutput_IsFalseWithoutArguments()
    {
        Assert.False(CoverageRunTestHosts.CallerOwnsSelectionOrOutput([]));
    }

    [Theory]
    [InlineData(3, 14, 3)]
    [InlineData(0, 14, 7)]
    [InlineData(0, 1, 1)]
    [InlineData(-2, 5, 2)]
    public void ResolveParallelism_UsesTheRequestOrHalfTheProcessors(int requested, int processors, int expected)
    {
        Assert.Equal(expected, CoverageRunTestHosts.ResolveParallelism(requested, processors));
    }

    [Fact]
    public void OutputCopyDirectory_KeepsDepthAndTheLastSegmentNames()
    {
        var project = TestPathUtils.PathUnder(Path.GetTempPath(), "proj");
        var target = TestPathUtils.PathUnder(project, "bin", "Debug", "net10.0");
        var elsewhere = TestPathUtils.PathUnder(Path.GetTempPath(), "artifacts", "bin", "proj", "debug");
        var root = Path.GetPathRoot(project)!;
        var shallow = TestPathUtils.PathUnder(root, "out");

        var under = CoverageRunTestHosts.OutputCopyDirectory(target + Path.DirectorySeparatorChar, project, "a", "0f");
        var flat = CoverageRunTestHosts.OutputCopyDirectory(TestPathUtils.PathUnder(project, "out"), project, "a", "0f");
        var outside = CoverageRunTestHosts.OutputCopyDirectory(elsewhere, project, "a", "0f");
        var same = CoverageRunTestHosts.OutputCopyDirectory(project, project, "a", "0f");
        var top = CoverageRunTestHosts.OutputCopyDirectory(shallow, project, "a", "0f");

        Assert.Equal(TestPathUtils.PathUnder(project, "bin.host-a-0f"), under.Root);
        Assert.Equal(TestPathUtils.PathUnder(project, "bin.host-a-0f", "Debug", "net10.0"), under.Directory);
        Assert.Equal(TestPathUtils.PathUnder(project, "out.host-a-0f"), flat.Root);
        Assert.Equal(flat.Root, flat.Directory);
        Assert.Equal(TestPathUtils.PathUnder(Path.GetTempPath(), "artifacts", "bin", "proj.host-a-0f"), outside.Root);
        Assert.Equal(TestPathUtils.PathUnder(outside.Root, "debug"), outside.Directory);
        Assert.Equal(Path.GetDirectoryName(project) + ".host-a-0f", same.Root);
        Assert.Equal(TestPathUtils.PathUnder(same.Root, "proj"), same.Directory);
        Assert.Equal(shallow + ".host-a-0f", top.Root);
        Assert.Equal(top.Root, top.Directory);
    }

    [CoverageUnixFact]
    public void CopyOutput_PreservesWhitespaceOnlyFileNames()
    {
        using var temp = TestDirectory.Create();
        var source = temp.CreateDirectory("source");
        temp.WriteFile("source/   ", "payload");
        var destination = TestPathUtils.PathUnder(temp.Path, "copy");

        CoverageRunTestHosts.CopyOutput(source, destination, CancellationToken.None);

        var copied = Assert.Single(Directory.EnumerateFiles(destination));
        Assert.Equal("   ", Path.GetFileName(copied));
        Assert.Equal("payload", File.ReadAllText(copied));
    }

    [Fact]
    public void CopyOutput_CopiesFilesAndDirectoriesAndRecreatesLinks()
    {
        using var temp = TestDirectory.Create();
        var source = TestPathUtils.PathUnder(temp.Path, "source");
        temp.WriteFile("source/app.dll", "app");
        temp.WriteFile("source/runtimes/unix/native.so", "native");
        var canLink = true;
        try
        {
            File.CreateSymbolicLink(TestPathUtils.PathUnder(source, "link.dll"), "app.dll");
            Directory.CreateSymbolicLink(TestPathUtils.PathUnder(source, "linked"), "runtimes");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            canLink = false;
        }

        var destination = TestPathUtils.PathUnder(temp.Path, "copy");
        CoverageRunTestHosts.CopyOutput(source, destination, CancellationToken.None);

        Assert.Equal("app", File.ReadAllText(TestPathUtils.PathUnder(destination, "app.dll")));
        Assert.Equal("native", File.ReadAllText(TestPathUtils.PathUnder(destination, "runtimes", "unix", "native.so")));
        if (canLink)
        {
            Assert.Equal("app.dll", new FileInfo(TestPathUtils.PathUnder(destination, "link.dll")).LinkTarget);
            Assert.Equal("runtimes", new DirectoryInfo(TestPathUtils.PathUnder(destination, "linked")).LinkTarget);
        }

        Assert.Throws<IOException>(() => CoverageRunTestHosts.CopyOutput(source, destination, CancellationToken.None));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(
            () => CoverageRunTestHosts.CopyOutput(source, TestPathUtils.PathUnder(temp.Path, "second"), cancelled.Token));
    }

    [Fact]
    public void ParseListing_ReadsNamesAfterTheMarker()
    {
        var output = "Build started\r\n    not a test\r\nThe following Tests are available:\r\n    Ns.A.One\r\n    Ns.A.Two(x: 1)\r\n\r\n     indented further\r\nfooter\r\n";

        Assert.Equal(["Ns.A.One", "Ns.A.Two(x: 1)"], CoverageRunTestHosts.ParseListing(output));
    }

    [Theory]
    [InlineData("No test matches the given testcase filter `TestHost=a`\n")]
    [InlineData("The following Tests are available:\n    A\nThe following Tests are available:\n    B\n")]
    public void ParseListing_ReturnsNullWithoutExactlyOneMarker(string output)
    {
        Assert.Null(CoverageRunTestHosts.ParseListing(output));
    }

    [Fact]
    public void PartitionFailure_AcceptsHostsThatTogetherListTheProjectOnce()
    {
        var hosts = new Dictionary<string, IReadOnlyList<string>>
        {
            ["default"] = ["A", "Row", "Row"],
            ["a"] = ["B"],
        };

        Assert.Null(CoverageRunTestHosts.PartitionFailure(["A", "B", "Row", "Row"], hosts));
    }

    [Fact]
    public void PartitionFailure_NamesATestListedTwiceOrNotAtAll()
    {
        var twice = new Dictionary<string, IReadOnlyList<string>> { ["default"] = ["A"], ["a"] = ["B"], ["b"] = ["B"] };
        var missing = new Dictionary<string, IReadOnlyList<string>> { ["default"] = ["A"] };
        var unknown = new Dictionary<string, IReadOnlyList<string>> { ["default"] = ["A", new string('x', 200)] };

        Assert.Equal(
            "host 'b' lists 'B' more often than the project does; a test may carry two listed TestHost traits",
            CoverageRunTestHosts.PartitionFailure(["A", "B"], twice));
        Assert.Equal("no host lists 'B'", CoverageRunTestHosts.PartitionFailure(["A", "B"], missing));
        Assert.Contains(new string('x', 160) + "...'", CoverageRunTestHosts.PartitionFailure(["A"], unknown), StringComparison.Ordinal);
    }

    [Fact]
    public void MergeJunit_KeepsEverySuiteUnderOneRoot()
    {
        using var temp = TestDirectory.Create();
        var single = temp.WriteFile("a.xml", "<testsuite name=\"a\" tests=\"1\"><testcase name=\"One\" /></testsuite>");
        var wrapped = temp.WriteFile("b.xml", "<testsuites><testsuite name=\"b\" /><testsuite name=\"c\" /></testsuites>");
        var destination = temp.WriteFile("junit.xml", "stale");

        CoverageRunTestHosts.MergeJunit([single, wrapped], destination);

        var root = XDocument.Load(destination).Root!;
        Assert.Equal("testsuites", root.Name.LocalName);
        Assert.Equal(["a", "b", "c"], root.Elements("testsuite").Select(suite => (string?)suite.Attribute("name")));
        Assert.Equal("One", (string?)root.Descendants("testcase").Single().Attribute("name"));
    }

    [Fact]
    public void MergeJunit_RejectsAFileThatIsNotJunit()
    {
        using var temp = TestDirectory.Create();
        var suite = temp.WriteFile("a.xml", "<testsuite name=\"a\" />");
        var other = temp.WriteFile("b.xml", "<TestRun />");

        var exception = Assert.Throws<System.Xml.XmlException>(
            () => CoverageRunTestHosts.MergeJunit([suite, other], TestPathUtils.PathUnder(temp.Path, "junit.xml")));

        Assert.Contains("'b.xml' has the root 'TestRun'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MergeTestResults_MergesJunitAndRefusesAFormatWithoutAMerge()
    {
        using var temp = TestDirectory.Create();
        var suite = temp.WriteFile("a.xml", "<testsuite name=\"a\" />");
        var destination = TestPathUtils.PathUnder(temp.Path, "junit.xml");

        CoverageRunTestHosts.MergeTestResults(CoverageRunTestResultFormat.Junit, [suite], destination);

        Assert.Equal("a", (string?)XDocument.Load(destination).Root!.Element("testsuite")!.Attribute("name"));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => CoverageRunTestHosts.MergeTestResults(CoverageRunTestResultFormat.None, [suite], destination));
    }

    private static string Capabilities(string hosts, string targetDirectory, string targetFrameworks = "") =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            Properties = new { TestHosts = hosts, TargetDir = targetDirectory, TargetFrameworks = targetFrameworks, TargetFramework = "net10.0" },
        });
}
