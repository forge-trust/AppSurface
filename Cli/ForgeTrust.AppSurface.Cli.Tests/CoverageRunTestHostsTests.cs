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
        Assert.Empty(CoverageRunTestHosts.ParseNames(null));
        Assert.Empty(CoverageRunTestHosts.ParseNames(" ; "));
    }

    [Theory]
    [InlineData("a;b/c", "TestHosts name 'b/c' must be")]
    [InlineData("a;Default", "TestHosts must not list 'default'")]
    [InlineData("a;b;A", "TestHosts lists 'A' more than once")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "must be 1 to 64")]
    public void ParseNames_RejectsNamesAFilterCannotCarry(string value, string expected)
    {
        var exception = Assert.Throws<FormatException>(() => CoverageRunTestHosts.ParseNames(value));

        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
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
    [InlineData("--blame-crash", false)]
    public void HasCallerSelection_FindsArgumentsThatSelectListOrRelocateTests(string argument, bool expected)
    {
        Assert.Equal(expected, CoverageRunTestHosts.HasCallerSelection(["--nologo", argument]));
    }

    [Fact]
    public void HasCallerSelection_IsFalseWithoutArguments()
    {
        Assert.False(CoverageRunTestHosts.HasCallerSelection([]));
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

    [Fact]
    public void CopyOutput_CopiesFilesAndDirectoriesAndRecreatesLinks()
    {
        using var temp = TempDirectory.Create("appsurface-test-hosts-");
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
        using var temp = TempDirectory.Create("appsurface-test-hosts-");
        var single = temp.WriteFile("a.xml", "<testsuite name=\"a\" tests=\"1\"><testcase name=\"One\" /></testsuite>");
        var wrapped = temp.WriteFile("b.xml", "<testsuites><testsuite name=\"b\" /><testsuite name=\"c\" /></testsuites>");
        var destination = temp.WriteFile("junit.xml", "stale");

        CoverageRunTestHosts.MergeJunit([single, wrapped], destination);

        var root = XDocument.Load(destination).Root!;
        Assert.Equal("testsuites", root.Name.LocalName);
        Assert.Equal(["a", "b", "c"], root.Elements("testsuite").Select(suite => (string?)suite.Attribute("name")));
        Assert.Equal("One", (string?)root.Descendants("testcase").Single().Attribute("name"));
    }

    private static string Capabilities(string hosts, string targetDirectory, string targetFrameworks = "") =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            Properties = new { TestHosts = hosts, TargetDir = targetDirectory, TargetFrameworks = targetFrameworks, TargetFramework = "net10.0" },
        });

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory(string path)
        {
            Path = path;
        }

        public string Path { get; }

        public static TempDirectory Create(string prefix)
        {
            var path = TestPathUtils.PathUnder(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return new TempDirectory(path);
        }

        public string WriteFile(string relativePath, string contents)
        {
            var path = TestPathUtils.PathUnder(Path, relativePath);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
            return path;
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
