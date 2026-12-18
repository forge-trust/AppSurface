using System.Text;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Validation;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class ObservationCoberturaReaderBoundaryTests
{
    [Theory]
    [InlineData("baseline untracked", 2)]
    [InlineData("baseline no methods", 2)]
    [InlineData("baseline one method", 2)]
    [InlineData("replay untracked", 2)]
    [InlineData("replay no methods", 1)]
    [InlineData("replay two methods", 3)]
    [InlineData("different denominator", 2)]
    [InlineData("extra baseline method", 2)]
    public void ProjectReplay_KeepsRawHitsWhenMirrorShapeIsIneligible(string shape, int expected)
    {
        var first = new ObservationCoberturaReader.MethodIdentity("Class", "Open", "()");
        var second = first with { Name = "Walk" };
        var baseline = ObservationCoberturaReader.LineCoverage.FirstRow(false, 0, 2, shape != "baseline untracked");
        if (shape != "baseline no methods") baseline = baseline.Include(false, 0, 2, first);
        if (shape is not ("baseline untracked" or "baseline no methods" or "baseline one method"))
            baseline = baseline.Include(false, 0, 2, second);
        if (shape == "extra baseline method")
            baseline = baseline.Include(false, 0, 2, first with { Name = "Other" });

        var valid = shape == "different denominator" ? 3 : 2;
        var replay = ObservationCoberturaReader.LineCoverage.FirstRow(true, 1, valid, shape != "replay untracked");
        var measured = shape == "extra baseline method" ? first with { Name = "<Open>g__Walk|0" } : first;
        if (shape != "replay no methods") replay = replay.Include(true, 1, valid, measured);
        if (shape == "replay two methods") replay = replay.Include(true, 1, valid, second);

        var (covered, methods) = baseline.ProjectReplay(replay);

        Assert.Equal(expected, covered);
        Assert.Null(methods);
    }

    [Theory]
    [InlineData("direct line")]
    [InlineData("wrong parent")]
    [InlineData("method outside methods")]
    [InlineData("methods outside class")]
    public void Read_RejectsLinesOutsideTheClassOrItsMethods(string placement)
    {
        using var fixture = new ObservationCoverageSupplementTests.Fixture(syntheticRepositoryRoot: true);
        var report = XDocument.Load(fixture.InputReport);
        var coverageClass = fixture.SupervisionPackage(report).Elements("classes").Elements("class").Single();
        var line = new XElement("line", new XAttribute("number", 1), new XAttribute("hits", 1));
        switch (placement)
        {
            case "direct line": coverageClass.Add(line); break;
            case "wrong parent": coverageClass.Add(new XElement("other", new XElement("lines", line))); break;
            case "method outside methods": coverageClass.Add(new XElement("method", new XElement("lines", line))); break;
            case "methods outside class":
                coverageClass.Add(new XElement("other", new XElement("methods",
                    new XElement("method", new XElement("lines", line)))));
                break;
        }

        var error = Assert.Throws<InvalidDataException>(() => ObservationCoberturaReader.Read(
            Encoding.UTF8.GetBytes(report.ToString(SaveOptions.DisableFormatting)), fixture.RepositoryRoot,
            ObservationCoberturaReader.ReportOrigin.NativeReplay));
        Assert.Contains("line outside the class or method lines", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("authenticated", true)]
    [InlineData("missing outer", false)]
    [InlineData("missing lambda", false)]
    [InlineData("local", true)]
    [InlineData("local missing outer", false)]
    public void ProjectReplay_RequiresTheMatchingBaselineMethods(string scenario, bool projects)
    {
        const string qualification = "ForgeTrust.AppSurface.Evidence.Observation.Qualification.EvidenceObservationWorkerExecution";
        var outer = new ObservationCoberturaReader.MethodIdentity(qualification, "RunAuthenticatedAsync", "()");
        var lambda = outer with { Name = "<RunAuthenticatedAsync" };
        var local = new ObservationCoberturaReader.MethodIdentity("Class", "Walk", "()");
        var localOuter = local with { Name = "Open" };
        var first = scenario switch
        {
            "missing outer" => outer with { Name = "Other" },
            "local missing outer" => localOuter with { Name = "Other" },
            "local" => localOuter,
            _ => outer,
        };
        var second = scenario switch
        {
            "missing lambda" => lambda with { Name = "Other" },
            "local" or "local missing outer" => local,
            _ => lambda,
        };
        ObservationCoberturaReader.MethodIdentity measured = scenario switch
        {
            "exact" => outer,
            "local" or "local missing outer" => new("Class", "<Open>g__Walk|0", "()"),
            _ => new(qualification + "/<>c__DisplayClass0_0/<<RunAuthenticatedAsync>b__2>d", "MoveNext", "()"),
        };
        var baseline = ObservationCoberturaReader.LineCoverage.FirstRow(false, 0, 2, true)
            .Include(false, 0, 2, first).Include(false, 0, 2, second);
        var replay = ObservationCoberturaReader.LineCoverage.FirstRow(true, 1, 2, true)
            .Include(true, 1, 2, measured);

        var (covered, methods) = baseline.ProjectReplay(replay);

        // Projection credits all three baseline rows. The unprojected replay has a class and one method.
        Assert.Equal(projects ? 3 : 2, covered);
        if (projects) Assert.True(methods!.SetEquals([first, second]));
        else Assert.Null(methods);
    }
}
