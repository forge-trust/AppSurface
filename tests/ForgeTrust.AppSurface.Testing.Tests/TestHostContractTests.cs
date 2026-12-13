using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Testing.Tests;

public sealed class TestHostContractTests : IDisposable
{
    private readonly string _tempRoot = TestPathUtils.PathUnder(Path.GetTempPath(), "appsurface-test-host-contract", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void FindProblems_ShouldAcceptOneListedShardPerTest()
    {
        var problems = TestHostContract.FindProblems(
            ["alpha", "beta"],
            [Test("Suite.First", "alpha"), Test("Suite.Second", "beta")]);

        Assert.Empty(problems);
    }

    [Fact]
    public void FindProblems_ShouldReportEveryMismatchInAStableOrder()
    {
        var problems = TestHostContract.FindProblems(
            ["alpha", "default", "alpha", "unused"],
            [Test("Suite.Unlisted", "gamma"), Test("Suite.Double", "beta", "alpha")]);

        Assert.Equal(
            [
                "TestHosts lists the reserved host 'default'.",
                "TestHosts lists 'alpha' more than once.",
                "Suite.Double carries 2 host names (alpha, beta) and would run once per host.",
                "Suite.Double uses host 'beta', which TestHosts does not list.",
                "Suite.Unlisted uses host 'gamma', which TestHosts does not list.",
                "TestHosts lists 'unused', but no test carries that trait.",
            ],
            problems);
    }

    [Fact]
    public void FindProblems_ShouldRejectNullInputs()
    {
        Assert.Throws<ArgumentNullException>(() => TestHostContract.FindProblems(null!, []));
        Assert.Throws<ArgumentNullException>(() => TestHostContract.FindProblems([], null!));
        Assert.Throws<ArgumentNullException>(() => TestHostContract.FindProblems(null!, "project.csproj"));
        Assert.Throws<ArgumentNullException>(() => TestHostContract.ReadTestHosts(null!));
    }

    [Fact]
    public void ReadDeclaredHosts_ShouldTrimEntriesAndIgnoreEmptyOnes()
    {
        var project = WriteProject("<TestHosts>\n      alpha; beta ;;\n    </TestHosts>");

        Assert.Equal(["alpha", "beta"], TestHostContract.ReadDeclaredHosts(project));
    }

    [Fact]
    public void ReadDeclaredHosts_ShouldReturnEmptyWhenThePropertyIsAbsent()
    {
        var project = WriteProject("<IsPackable>false</IsPackable>");

        Assert.Empty(TestHostContract.ReadDeclaredHosts(project));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void ReadDeclaredHosts_ShouldRejectABlankPath(string path)
    {
        Assert.Throws<ArgumentException>(() => TestHostContract.ReadDeclaredHosts(path));
    }

    [Fact]
    public void ReadTestHosts_ShouldCombineClassBaseAndMethodTraitsForTestMethodsOnly()
    {
        var prefix = typeof(TestHostSampleTests).FullName + ".";

        var samples = TestHostContract.ReadTestHosts(typeof(TestHostSampleTests).Assembly)
            .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key[prefix.Length..], pair => pair.Value.ToArray());

        Assert.Equal(["FromBase", "FromMethod"], samples.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["sample-base"], samples["FromBase"]);
        Assert.Equal(["sample-base", "sample-method"], samples["FromMethod"]);
    }

    [Fact]
    public void ReadTestHosts_ShouldSkipTestsWithoutAShardTrait()
    {
        var tests = TestHostContract.ReadTestHosts(typeof(TestHostContractTests).Assembly);

        Assert.DoesNotContain(tests, pair => pair.Key.StartsWith(typeof(TestHostContractTests).FullName!, StringComparison.Ordinal));
        Assert.DoesNotContain(tests, pair => pair.Value.Contains("sample-helper"));
        Assert.Equal(1, TestHostSampleHelper.Value());
    }

    [Fact]
    public void FindProblems_ShouldCompareAnAssemblyWithItsProjectFile()
    {
        var project = WriteProject("<TestHosts>sample-base</TestHosts>");

        var problems = TestHostContract.FindProblems(typeof(TestHostSampleTests).Assembly, project);

        var prefix = typeof(TestHostSampleTests).FullName;
        Assert.Equal(
            [
                $"{prefix}.FromMethod carries 2 host names (sample-base, sample-method) and would run once per host.",
                $"{prefix}.FromMethod uses host 'sample-method', which TestHosts does not list.",
            ],
            problems);
    }

    private static KeyValuePair<string, IReadOnlyCollection<string>> Test(string name, params string[] hosts) =>
        KeyValuePair.Create<string, IReadOnlyCollection<string>>(name, hosts);

    private string WriteProject(string property)
    {
        Directory.CreateDirectory(_tempRoot);
        var path = TestPathUtils.PathUnder(_tempRoot, "Sample.Tests.csproj");
        File.WriteAllText(path, $"<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    {property}\n  </PropertyGroup>\n</Project>\n");
        return path;
    }
}

/// <summary>Carries a class-level host trait that derived sample tests inherit.</summary>
[Trait(TestHostContract.TraitName, "sample-base")]
public abstract class TestHostSampleBase
{
}

/// <summary>
/// Sample tests read by <see cref="TestHostContractTests" />. This project declares no hosts, so they run in its
/// single test host.
/// </summary>
public sealed class TestHostSampleTests : TestHostSampleBase
{
    [Fact]
    public void FromBase() => Assert.True(true);

    [Theory]
    [InlineData(1)]
    [Trait(TestHostContract.TraitName, "sample-method")]
    [Trait("Category", "sample")]
    public void FromMethod(int value) => Assert.Equal(1, value);

}

/// <summary>Carries a host trait without any test method, so the reader must ignore it.</summary>
[Trait(TestHostContract.TraitName, "sample-helper")]
public static class TestHostSampleHelper
{
    public static int Value() => 1;
}
