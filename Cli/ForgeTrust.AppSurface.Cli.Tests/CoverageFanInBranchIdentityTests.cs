using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Cli;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>
/// Pins how the package-owned ReportGenerator merge combines branch coverage from separate runs.
/// </summary>
/// <remarks>
/// The fixtures are real Coverlet collector 10.0.1 reports of <c>Fixtures/BranchIdentity/Arms.cs.txt</c>.
/// <c>true-arm</c> and <c>true-arm-repeat</c> are two runs that take only the true arm of every branch;
/// <c>false-arm</c> takes only the false arm. Each run exists as OpenCover and as Cobertura output from the
/// same collection. The class name starts with <c>CoverageFanIn</c> so the native Windows and macOS coverage
/// shards select it, which runs the merge on all three operating systems.
/// The fixture files end in <c>.fixture.xml</c> because the repository ignores <c>*.cobertura.xml</c> as generated output.
/// See <c>docs/designs/coverage-single-profile.md</c> for why this decides the fan-in merge input format.
/// </remarks>
public sealed class CoverageFanInBranchIdentityTests
{
    private const string SourceFileToken = "{{SOURCE_FILE}}";
    private const string SourceRootToken = "{{SOURCE_ROOT}}";

    /// <summary>Branch counts every same-arm merge produces, whatever the input format.</summary>
    private static readonly IReadOnlyDictionary<int, string> SameArmCounts = new Dictionary<int, string>
    {
        [5] = "1/2",
        [7] = "2/4",
        [11] = "2/2",
        [12] = "1/2",
    };

    /// <summary>Branch counts when complementary arms are merged with arm identity intact.</summary>
    private static readonly IReadOnlyDictionary<int, string> UnionCounts = new Dictionary<int, string>
    {
        [5] = "2/2",
        [7] = "4/4",
        [11] = "2/2",
        [12] = "2/2",
    };

    /// <summary>
    /// OpenCover keeps one branch point per arm, so ReportGenerator unions opposite arms to full coverage
    /// and keeps a repeated arm at half, in either input order. Async state-machine rows fold into the owner.
    /// </summary>
    [Theory]
    [InlineData("true-arm", "false-arm", true)]
    [InlineData("false-arm", "true-arm", true)]
    [InlineData("true-arm", "true-arm-repeat", false)]
    [InlineData("true-arm-repeat", "true-arm", false)]
    public async Task OpenCoverInputsMergeBranchesByArmIdentity(string first, string second, bool oppositeArms)
    {
        var merged = await MergeAsync("opencover", first, second);

        Assert.Equal(oppositeArms ? UnionCounts : SameArmCounts, merged.BranchCounts);
        Assert.Equal(["Fixture.Arms"], merged.ClassNames);
    }

    /// <summary>
    /// Cobertura records a branch site's coverage percentage but not which arm ran, so opposite-arm runs
    /// are indistinguishable from same-arm runs and merge to half coverage. This pins the format limit that
    /// rules Cobertura out as a fan-in merge input.
    /// </summary>
    [Theory]
    [InlineData("true-arm", "false-arm")]
    [InlineData("false-arm", "true-arm")]
    [InlineData("true-arm", "true-arm-repeat")]
    public async Task CoberturaInputsCannotUnionOppositeArms(string first, string second)
    {
        var merged = await MergeAsync("cobertura", first, second);

        Assert.Equal(SameArmCounts, merged.BranchCounts);
    }

    /// <summary>The Cobertura fixtures for opposite arms carry identical branch records, which is the cause.</summary>
    [Fact]
    public void CoberturaRecordsForOppositeArmsAreIdentical()
    {
        var fixtures = FixtureDirectory();
        var trueArm = ReadConditions(TestPathUtils.PathUnder(fixtures, "true-arm.cobertura.fixture.xml"));
        var falseArm = ReadConditions(TestPathUtils.PathUnder(fixtures, "false-arm.cobertura.fixture.xml"));

        Assert.NotEmpty(trueArm);
        Assert.Equal(trueArm, falseArm);
    }

    private static async Task<MergedCoverage> MergeAsync(string format, string first, string second)
    {
        using var temp = TestDirectory.Create();
        var sourceRoot = temp.CreateDirectory("source");
        var sourceFile = TestPathUtils.PathUnder(sourceRoot, "src", "Fixture", "Arms.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceFile)!);
        File.Copy(TestPathUtils.PathUnder(FixtureDirectory(), "Arms.cs.txt"), sourceFile);

        var inputs = new[] { first, second }
            .Select((name, index) => WriteInput(temp, format, name, index, sourceRoot, sourceFile))
            .ToArray();
        var output = temp.CreateDirectory("merged");
        var locator = new ReportGeneratorPackageLocator();
        Assert.Contains(
            ReportGeneratorPackageLocator.Version,
            locator.ResolveReportGeneratorDll().Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var runner = new RecordingProcessRunner(new CliWrapCoverageRunProcessRunner());
        var result = await new CoverageRunReportGenerator(runner, locator)
            .MergeAsync(inputs, output, CancellationToken.None);

        Assert.True(
            result.ExitCode == 0,
            $"ReportGenerator exited with {result.ExitCode}.\nstdout:\n{runner.Result?.StandardOutput}\nstderr:\n{runner.Result?.StandardError}");
        return ReadMerged(result.CoberturaPath);
    }

    private static string WriteInput(
        TestDirectory temp, string format, string name, int index, string sourceRoot, string sourceFile)
    {
        var template = File.ReadAllText(TestPathUtils.PathUnder(FixtureDirectory(), $"{name}.{format}.fixture.xml"));
        var root = sourceRoot.EndsWith(Path.DirectorySeparatorChar) ? sourceRoot : sourceRoot + Path.DirectorySeparatorChar;
        var report = template.Replace(SourceFileToken, sourceFile, StringComparison.Ordinal)
            .Replace(SourceRootToken, root, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", report, StringComparison.Ordinal);
        return temp.WriteFile($"input-{index}/{name}.{format}.xml", report);
    }

    private static MergedCoverage ReadMerged(string path)
    {
        var document = Load(path);
        var classes = document.Descendants("class").ToArray();
        var counts = new SortedDictionary<int, string>();
        foreach (var line in classes.Elements("lines").Elements("line"))
        {
            var coverage = (string?)line.Attribute("condition-coverage");
            if (coverage is null) continue;
            var match = Regex.Match(coverage, @"\((\d+/\d+)\)");
            Assert.True(match.Success, $"Unexpected condition-coverage '{coverage}'.");
            var number = int.Parse((string)line.Attribute("number")!, System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(counts.TryAdd(number, match.Groups[1].Value), $"Line {number} appears in more than one class.");
        }

        var names = classes.Select(element => (string)element.Attribute("name")!).Distinct().Order(StringComparer.Ordinal).ToArray();
        return new MergedCoverage(counts, names);
    }

    private static string[] ReadConditions(string path)
        => Load(path).Descendants("class").Elements("lines").Elements("line")
            .Select(line => $"{line.Attribute("number")?.Value}:{line.Attribute("condition-coverage")?.Value}:"
                + string.Join(',', line.Descendants("condition").Select(c => $"{c.Attribute("number")?.Value}={c.Attribute("coverage")?.Value}")))
            .ToArray();

    private static XDocument Load(string path)
    {
        using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        return XDocument.Load(reader);
    }

    private static string FixtureDirectory()
        => TestPathUtils.PathUnder(
            GitRepositoryRootResolver.FindRepositoryRoot(AppContext.BaseDirectory),
            "Cli", "ForgeTrust.AppSurface.Cli.Tests", "Fixtures", "BranchIdentity");

    private sealed record MergedCoverage(IReadOnlyDictionary<int, string> BranchCounts, string[] ClassNames);

    /// <summary>Keeps the process result, which the merge result drops, so a failed merge can report its output.</summary>
    private sealed class RecordingProcessRunner(ICoverageRunProcessRunner inner) : ICoverageRunProcessRunner
    {
        public CoverageRunProcessResult? Result { get; private set; }

        public async Task<CoverageRunProcessResult> RunAsync(
            CoverageRunProcessRequest request, CancellationToken cancellationToken)
            => Result = await inner.RunAsync(request, cancellationToken);
    }
}
