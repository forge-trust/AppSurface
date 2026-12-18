using System.Globalization;
using System.Text;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageHostReportMergeTests
{
    [Fact]
    public async Task MergeAsync_SumsLineHitsAndUnionsBranchArmsAcrossHosts()
    {
        using var repo = TempDirectory.Create("appsurface-host-merge-");
        var first = Write(repo, "default", new Sample { RunHits = [1, 1, 0], ArmHits = [1, 0], GoHits = 0 });
        var second = Write(repo, "extra", new Sample { RunHits = [0, 2, 0], ArmHits = [0, 3], GoHits = 4 });
        var destination = TestPathUtils.PathUnder(repo.Path, "merged.xml");

        await CoverageHostReportMerge.MergeAsync([first, second], destination, CancellationToken.None);

        var root = XDocument.Load(destination).Root!;
        Assert.Equal("3", (string?)root.Attribute("lines-covered"));
        Assert.Equal("4", (string?)root.Attribute("lines-valid"));
        Assert.Equal("3", (string?)root.Attribute("branches-covered"));
        Assert.Equal("3", (string?)root.Attribute("branches-valid"));
        Assert.Equal("0.75", (string?)root.Attribute("line-rate"));
        Assert.Equal("1", (string?)root.Attribute("branch-rate"));
        Assert.Equal("stamp", (string?)root.Attribute("timestamp"));

        var package = Assert.Single(root.Descendants("package"));
        Assert.Equal("0.75", (string?)package.Attribute("line-rate"));
        var classes = root.Descendants("class").ToArray();
        Assert.Equal("0.6666", (string?)classes[0].Attribute("line-rate"));
        Assert.Equal("1", (string?)classes[0].Attribute("branch-rate"));
        Assert.Equal("1", (string?)classes[1].Attribute("line-rate"));
        Assert.Equal("1", (string?)classes[1].Attribute("branch-rate"));

        var run = classes[0].Element("methods")!.Elements("method").Single();
        Assert.Equal("0.6666", (string?)run.Attribute("line-rate"));
        Assert.Equal("1", (string?)run.Attribute("branch-rate"));
        var methodLines = run.Element("lines")!.Elements("line").ToArray();
        var classLines = classes[0].Element("lines")!.Elements("line").ToArray();
        foreach (var lines in new[] { methodLines, classLines })
        {
            Assert.Equal(["1", "3", "0"], lines.Select(line => (string?)line.Attribute("hits")));
            Assert.Equal("100% (2/2)", (string?)lines[1].Attribute("condition-coverage"));
            Assert.Equal("100%", (string?)lines[1].Element("conditions")!.Element("condition")!.Attribute("coverage"));
        }

        Assert.Equal("4", (string?)classes[1].Descendants("line").First().Attribute("hits"));
    }

    [Fact]
    public async Task MergeAsync_OneHost_RecomputesTheSameReportWithCoverletRounding()
    {
        using var repo = TempDirectory.Create("appsurface-host-merge-");
        var only = Write(repo, "default", new Sample { RunHits = [5, 0, 0], ArmHits = [0, 0], GoHits = 0 });
        var destination = TestPathUtils.PathUnder(repo.Path, "merged.xml");

        await CoverageHostReportMerge.MergeAsync([only], destination, CancellationToken.None);

        var root = XDocument.Load(destination).Root!;
        Assert.Equal("0.25", (string?)root.Attribute("line-rate"));
        Assert.Equal("0.3333", (string?)root.Attribute("branch-rate"));
        var branchLine = root.Descendants("line").First(line => (string?)line.Attribute("branch") == "True");
        Assert.Equal("0% (0/2)", (string?)branchLine.Attribute("condition-coverage"));
        Assert.Equal("0%", (string?)branchLine.Element("conditions")!.Element("condition")!.Attribute("coverage"));
        var run = root.Descendants("method").Single(method => (string?)method.Attribute("name") == "Run");
        Assert.Equal("0.3333", (string?)run.Attribute("line-rate"));
    }

    [Fact]
    public async Task MergeAsync_SaturatesHitsAtTheCollectorMaximum()
    {
        using var repo = TempDirectory.Create("appsurface-host-merge-");
        var first = Write(repo, "default", new Sample { GoHits = int.MaxValue });
        var second = Write(repo, "extra", new Sample { GoHits = 7 });
        var destination = TestPathUtils.PathUnder(repo.Path, "merged.xml");

        await CoverageHostReportMerge.MergeAsync([first, second], destination, CancellationToken.None);

        var go = XDocument.Load(destination).Descendants("class").Last().Descendants("line").First();
        Assert.Equal(int.MaxValue.ToString(CultureInfo.InvariantCulture), (string?)go.Attribute("hits"));
    }

    [Fact]
    public async Task MergeAsync_RejectsNoHostsAndAnExistingDestination()
    {
        using var repo = TempDirectory.Create("appsurface-host-merge-");
        var only = Write(repo, "default", new Sample());
        var destination = repo.WriteFile("merged.xml", "<coverage />");

        var none = await Assert.ThrowsAsync<CoverageHostReportMergeException>(
            () => CoverageHostReportMerge.MergeAsync([], destination, CancellationToken.None));
        Assert.Equal("no host reports", none.Message);
        await Assert.ThrowsAsync<ArgumentNullException>(() => CoverageHostReportMerge.MergeAsync(null!, destination, CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(() => CoverageHostReportMerge.MergeAsync([only], destination, CancellationToken.None));
        Assert.Equal("<coverage />", File.ReadAllText(destination));
    }

    public static TheoryData<string, string> HostDisagreements => new()
    {
        { "missing-method", "hosts 'default' and 'extra' disagree: 4 and 3 methods" },
        { "extra-method", "is reported by only one of them" },
        { "line-count", "has a different number of lines or branch arms" },
        { "arm-count", "has a different number of lines or branch arms" },
        { "line-number", "reports different lines" },
        { "arm-line", "reports different branch arms" },
        { "arm-offset", "reports different branch arms" },
        { "arm-end", "reports different branch arms" },
        { "arm-path", "reports different branch arms" },
        { "arm-ordinal", "reports different branch arms" },
    };

    [Theory]
    [MemberData(nameof(HostDisagreements))]
    public async Task MergeAsync_RejectsHostsThatReportDifferentShapes(string change, string expected)
    {
        using var repo = TempDirectory.Create("appsurface-host-merge-");
        var first = Write(repo, "default", new Sample());
        var second = Write(repo, "extra", new Sample { JsonChange = change });

        var exception = await Assert.ThrowsAsync<CoverageHostReportMergeException>(
            () => CoverageHostReportMerge.MergeAsync([first, second], TestPathUtils.PathUnder(repo.Path, "merged.xml"), CancellationToken.None));

        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(TestPathUtils.PathUnder(repo.Path, "merged.xml")));
    }

    [Theory]
    [InlineData("not json", "JsonReaderException")]
    [InlineData("[]", "FormatException")]
    [InlineData("{\"m.dll\":[]}", "FormatException")]
    [InlineData("{\"m.dll\":{\"a.cs\":{\"C\":{\"M\":{\"Lines\":{\"x\":1}}}}}}", "FormatException")]
    [InlineData("{\"m.dll\":{\"a.cs\":{\"C\":{\"M\":{\"Lines\":{\"1\":\"one\"}}}}}}", "InvalidOperationException")]
    [InlineData("{\"m.dll\":{\"a.cs\":{\"C\":{\"M\":{\"Branches\":[{\"Line\":1}]}}}}}", "KeyNotFoundException")]
    [InlineData("{\"m.dll\":{\"a.cs\":{\"C\":{\"M\":{\"Lines\":{\"99999999999\":1}}}}}}", "OverflowException")]
    public async Task MergeAsync_RejectsMalformedJson(string json, string cause)
    {
        using var repo = TempDirectory.Create("appsurface-host-merge-");
        var host = Write(repo, "default", new Sample()) with { JsonPath = repo.WriteFile("bad.json", json) };

        var exception = await Assert.ThrowsAsync<CoverageHostReportMergeException>(
            () => CoverageHostReportMerge.MergeAsync([host], TestPathUtils.PathUnder(repo.Path, "merged.xml"), CancellationToken.None));

        Assert.Equal($"host 'default': malformed Coverlet JSON ({cause})", exception.Message);
    }

    [Fact]
    public async Task MergeAsync_RejectsDuplicateMethodsAndNegativeHits()
    {
        using var repo = TempDirectory.Create("appsurface-host-merge-");
        var duplicate = Write(repo, "default", new Sample()) with
        {
            JsonPath = repo.WriteFile("duplicate.json", "{\"m.dll\":{\"a.cs\":{\"C\":{\"M\":{},\"M\":{}}}}}"),
        };
        var first = Write(repo, "first", new Sample());
        var negative = Write(repo, "negative", new Sample { GoHits = -1 });
        var destination = TestPathUtils.PathUnder(repo.Path, "merged.xml");

        var duplicated = await Assert.ThrowsAsync<CoverageHostReportMergeException>(
            () => CoverageHostReportMerge.MergeAsync([duplicate], destination, CancellationToken.None));
        var negated = await Assert.ThrowsAsync<CoverageHostReportMergeException>(
            () => CoverageHostReportMerge.MergeAsync([first, negative], destination, CancellationToken.None));

        Assert.Equal("host 'default': duplicate method 'M'", duplicated.Message);
        Assert.Equal("negative hit count", negated.Message);
    }

    public static TheoryData<string, string> TemplateMismatches => new()
    {
        { "root", "the Cobertura root element is not coverage" },
        { "no-packages", "0 packages for 1 modules" },
        { "package-name", "package 'Other' does not match module 'Sample.dll'" },
        { "class-count", "has 1 classes for 2 reported" },
        { "class-name", "class 'Sample.Z' does not match 'Sample.A'" },
        { "method-count", "class 'Sample.A' has 0 methods for 1 reported" },
        { "method-lines", "has a different number of lines" },
        { "class-lines-short", "has a different number of lines" },
        { "class-lines-long", "class 'Sample.A' has lines outside its methods" },
        { "line-number", "reports different lines" },
        { "branch-flag", "line 11 disagrees on being a branch" },
        { "plain-flag", "line 10 disagrees on being a branch" },
        { "condition-count", "line 11 has a different number of conditions" },
        { "condition-number", "line 11 reports different conditions" },
    };

    [Theory]
    [MemberData(nameof(TemplateMismatches))]
    public async Task MergeAsync_RejectsACoberturaTemplateThatDoesNotMatchItsJson(string change, string expected)
    {
        using var repo = TempDirectory.Create("appsurface-host-merge-");
        var host = Write(repo, "default", new Sample { XmlChange = change });

        var exception = await Assert.ThrowsAsync<CoverageHostReportMergeException>(
            () => CoverageHostReportMerge.MergeAsync([host], TestPathUtils.PathUnder(repo.Path, "merged.xml"), CancellationToken.None));

        Assert.StartsWith("host 'default': ", exception.Message, StringComparison.Ordinal);
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MergeAsync_CountsBranchArmsOfMethodsWithoutLinesTowardTheClass()
    {
        using var repo = TempDirectory.Create("appsurface-host-merge-");
        var host = Write(repo, "default", new Sample { RunHits = [1, 1, 1], ArmHits = [1, 1], EmptyArmHits = 0 });
        var destination = TestPathUtils.PathUnder(repo.Path, "merged.xml");

        await CoverageHostReportMerge.MergeAsync([host], destination, CancellationToken.None);

        var root = XDocument.Load(destination).Root!;
        Assert.Equal("3", (string?)root.Attribute("branches-valid"));
        Assert.Equal("0.6666", (string?)root.Descendants("class").First().Attribute("branch-rate"));
    }

    private static CoverageHostReport Write(TempDirectory repo, string host, Sample sample) => new(
        host,
        repo.WriteFile($"{host}/coverage.json", sample.Json()),
        repo.WriteFile($"{host}/coverage.cobertura.xml", sample.Cobertura()));

    /// <summary>
    /// One module with class A (method Run: lines 10 to 12, a two-arm branch on line 11; method Empty: no lines and
    /// one branch arm) and class B (method Go: line 3), written as the Coverlet JSON and Cobertura pair.
    /// </summary>
    private sealed class Sample
    {
        public int[] RunHits { get; init; } = [0, 0, 0];

        public int[] ArmHits { get; init; } = [0, 0];

        public int EmptyArmHits { get; init; } = 1;

        public long GoHits { get; init; }

        public string? JsonChange { get; init; }

        public string? XmlChange { get; init; }

        public string Json()
        {
            var runLines = JsonChange switch
            {
                "line-count" => $"\"10\":{RunHits[0]},\"11\":{RunHits[1]}",
                "line-number" => $"\"10\":{RunHits[0]},\"11\":{RunHits[1]},\"13\":{RunHits[2]}",
                _ => $"\"10\":{RunHits[0]},\"11\":{RunHits[1]},\"12\":{RunHits[2]}",
            };
            var second = JsonChange switch
            {
                "arm-line" => Arm(12, 5, 9, 1, 1, ArmHits[1]),
                "arm-offset" => Arm(11, 6, 9, 1, 1, ArmHits[1]),
                "arm-end" => Arm(11, 5, 8, 1, 1, ArmHits[1]),
                "arm-path" => Arm(11, 5, 9, 2, 1, ArmHits[1]),
                "arm-ordinal" => Arm(11, 5, 9, 1, 2, ArmHits[1]),
                _ => Arm(11, 5, 9, 1, 1, ArmHits[1]),
            };
            var arms = JsonChange == "arm-count" ? Arm(11, 5, 7, 0, 0, ArmHits[0]) : $"{Arm(11, 5, 7, 0, 0, ArmHits[0])},{second}";
            var empty = JsonChange == "missing-method"
                ? string.Empty
                : $",\"System.Void Sample.A::Empty()\":{{\"Lines\":{{}},\"Branches\":[{Arm(20, 1, 2, 0, 0, EmptyArmHits)}]}}";
            var extra = JsonChange == "extra-method" ? ",\"System.Void Sample.A::Extra()\":{}" : string.Empty;
            return "{\"Sample.dll\":{"
                + "\"/src/A.cs\":{\"Sample.A\":{"
                + "\"System.Void Sample.A::Run()\":{\"Lines\":{" + runLines + "},\"Branches\":[" + arms + "]}" + empty + extra + ","
                + "\"System.Void Sample.A::Bare()\":{}"
                + "}},"
                + "\"/src/B.cs\":{\"Sample.B\":{\"System.Void Sample.B::Go()\":{\"Lines\":{\"3\":" + GoHits.ToString(CultureInfo.InvariantCulture) + "},\"Branches\":[]}}}"
                + "}}";
        }

        public string Cobertura()
        {
            var condition = XmlChange switch
            {
                "condition-count" => string.Empty,
                "condition-number" => "<condition number=\"6\" type=\"jump\" coverage=\"stale\" />",
                _ => "<condition number=\"5\" type=\"jump\" coverage=\"stale\" />",
            };
            var first = $"<line number=\"10\" hits=\"9\" branch=\"{(XmlChange == "plain-flag" ? "True" : "False")}\" />";
            var branch = XmlChange == "branch-flag"
                ? "<line number=\"11\" hits=\"9\" branch=\"False\" />"
                : $"<line number=\"11\" hits=\"9\" branch=\"True\" condition-coverage=\"stale\"><conditions>{condition}</conditions></line>";
            var last = $"<line number=\"{(XmlChange == "line-number" ? "13" : "12")}\" hits=\"9\" branch=\"False\" />";
            var methodLines = XmlChange == "method-lines" ? first + branch : first + branch + last;
            var classLines = XmlChange switch
            {
                "class-lines-short" => first + branch,
                "class-lines-long" => first + branch + last + last,
                _ => first + branch + last,
            };
            var methods = XmlChange == "method-count"
                ? string.Empty
                : $"<method name=\"Run\" signature=\"()\" line-rate=\"9\" branch-rate=\"9\"><lines>{methodLines}</lines></method>";
            var classA = $"<class name=\"{(XmlChange == "class-name" ? "Sample.Z" : "Sample.A")}\" filename=\"A.cs\" line-rate=\"9\" branch-rate=\"9\"><methods>{methods}</methods><lines>{classLines}</lines></class>";
            var classB = XmlChange == "class-count"
                ? string.Empty
                : "<class name=\"Sample.B\" filename=\"B.cs\" line-rate=\"9\" branch-rate=\"9\"><methods><method name=\"Go\" signature=\"()\" line-rate=\"9\" branch-rate=\"9\"><lines><line number=\"3\" hits=\"9\" branch=\"False\" /></lines></method></methods><lines><line number=\"3\" hits=\"9\" branch=\"False\" /></lines></class>";
            var packages = XmlChange == "no-packages"
                ? string.Empty
                : $"<packages><package name=\"{(XmlChange == "package-name" ? "Other" : "Sample")}\" line-rate=\"9\" branch-rate=\"9\"><classes>{classA}{classB}</classes></package></packages>";
            var rootName = XmlChange == "root" ? "report" : "coverage";
            return new StringBuilder()
                .Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>")
                .Append(CultureInfo.InvariantCulture, $"<{rootName} line-rate=\"9\" branch-rate=\"9\" version=\"1.9\" timestamp=\"stamp\" lines-covered=\"9\" lines-valid=\"9\" branches-covered=\"9\" branches-valid=\"9\">")
                .Append("<sources><source>/src/</source></sources>")
                .Append(packages)
                .Append(CultureInfo.InvariantCulture, $"</{rootName}>")
                .ToString();
        }

        private static string Arm(int line, int offset, int end, int path, int ordinal, int hits) =>
            $"{{\"Line\":{line},\"Offset\":{offset},\"EndOffset\":{end},\"Path\":{path},\"Ordinal\":{ordinal},\"Hits\":{hits}}}";
    }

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
