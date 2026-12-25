using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Coverage;
using Launch = ForgeTrust.AppSurface.Evidence.Coverage.TestReloadSnapshot.LaunchKind;
using Target = ForgeTrust.AppSurface.Evidence.Coverage.TestReloadSnapshot.Target;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Checks launch selection and evidence identity against the same frozen framework mapping.</summary>
public sealed class TestReloadSnapshotTests
{
    private const string Project = "test.csproj";
    private const string Settings = "selected.runsettings";
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly TestConfigurationReload Unset = TestConfigurationReload.Resolve(null, null);
    private static readonly TestConfigurationReload On = TestConfigurationReload.Resolve(null, "true");
    private static readonly TestConfigurationReload Off = TestConfigurationReload.Resolve(null, "false");
    private static readonly TestConfigurationReload Web = TestConfigurationReload.Resolve(null, null, "true");

    [Fact]
    public void Launch_ChoosesTheLeastIntrusiveDefaultForTheWholeProject()
    {
        Assert.Equal(Launch.InlineDefault, Pair(Unset, Unset).Launch);
        Assert.Equal(Launch.Preserve, Pair(On, Off).Launch);
        Assert.Equal(Launch.Preserve, Pair(Web, On).Launch);
        Assert.Equal(Launch.Preserve, Pair(Web, Web).Launch);
        Assert.Equal(Launch.TestProcessDefault, Pair(On, Unset).Launch);
        Assert.Equal(Launch.TestProcessDefault, Pair(Unset, Off).Launch);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void Launch_NeverShadowsWebOnlyChoiceWhenAnotherFrameworkIsUnset(string value)
    {
        var web = TestConfigurationReload.Resolve(null, null, value);
        var snapshot = Pair(web, Unset);

        Assert.Equal(Launch.ConflictingWebDefault, snapshot.Launch);
        Assert.Null(snapshot.ReuseDigest);
    }

    [Fact]
    public void Launch_RefusesUncertainSelectionsInsteadOfInjectingFalse()
    {
        var host = TestConfigurationReload.Resolve("true", null);
        AssertUnknown(new(Project, Unset, []));
        AssertUnknown(new(Project, Unset, [new(" ", On)]));
        AssertUnknown(new(Project, Unset, [new(" net10.0", On)]));
        AssertUnknown(new(Project, Unset, [new("net9.0;net10.0", On)]));
        AssertUnknown(new(Project, Unset, [new("net10.0\uD800", On)]));
        AssertUnknown(new(Project, Unset, [new("net10.0", On), new("NET10.0", Off)]));
        AssertUnknown(new(Project, host, [new("net10.0", On)]));
        AssertUnknown(Pair(On, host));
        AssertUnknown(Pair(null, Unset));
        AssertUnknown(Pair(Web, null));
        AssertUnknown(new(Project, On, [new("net10.0", Web)]));
        AssertUnknown(new(Project, Web, [new("net10.0", Unset)]));
    }

    [Fact]
    public void Launch_PreservesAnExplicitMalformedValueButNeverReusesIt()
    {
        var invalid = TestConfigurationReload.Resolve(null, "private-value");
        var snapshot = Pair(invalid, Web);

        Assert.Equal(Launch.Preserve, snapshot.Launch);
        Assert.Null(snapshot.ReuseDigest);
        Assert.Null(new TestReloadSnapshot(Project, invalid, [new("net10.0", On)]).ReuseDigest);
    }

    [Fact]
    public void Capture_EnumeratesOnceAndIsIndependentOfSubsequentEdits()
    {
        var input = new List<Target> { new("net9.0", On), new("net10.0", Unset) };
        var enumerations = 0;
        IEnumerable<Target> Read()
        {
            enumerations++;
            foreach (var target in input) yield return target;
        }

        var snapshot = new TestReloadSnapshot(Project, Unset, Read());
        var equivalent = new TestReloadSnapshot(Project, Unset, input.AsEnumerable().Reverse());
        input.Clear();

        Assert.Equal(1, enumerations);
        Assert.Equal(["net10.0", "net9.0"], snapshot.Targets.Select(target => target.Framework));
        Assert.Equal(Launch.TestProcessDefault, snapshot.Launch);
        Assert.NotNull(snapshot.ReuseDigest);
        Assert.Equal(equivalent.ReuseDigest, snapshot.ReuseDigest);
    }

    [Fact]
    public void ReuseDigest_BindsTheCanonicalVersionedMappingAndExactInspectedFileDigest()
    {
        var snapshot = new TestReloadSnapshot(Project, Off,
            [new("net9.0", On, Settings, Digest), new("net10.0", Off)]);
        const string expected = """
            {"version":1,"project":"test.csproj","invocation":"DotNet","enabled":false,"targets":[{"framework":"net10.0","origin":"DotNet","enabled":false,"settings":null,"sha256":null},{"framework":"net9.0","origin":"DotNet","enabled":true,"settings":"selected.runsettings","sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}]}
            """;

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(expected))), snapshot.ReuseDigest);
    }

    [Fact]
    public void ReuseDigest_DistinguishesEachInputEvenWhenTheLaunchStrategyMatches()
    {
        var target = new Target("net10.0", On, Settings, Digest);
        var baseline = new TestReloadSnapshot(Project, Unset, [target]);
        TestReloadSnapshot[] variants =
        [
            baseline,
            new("other.csproj", Unset, [target]),
            new(Project, Off, [target]),
            new(Project, On, [target]),
            new(Project, Web, [target]),
            new(Project, Unset, [target with { Framework = "net9.0" }]),
            new(Project, Unset, [target with { Effective = Off }]),
            new(Project, Unset, [target with { Effective = Web }]),
            new(Project, Unset, [target with { SettingsPath = "other.runsettings" }]),
            new(Project, Unset, [target with { DeclaredSha256 = new string('a', 64) }])
        ];

        Assert.All(variants, snapshot =>
        {
            Assert.Equal(Launch.Preserve, snapshot.Launch);
            Assert.NotNull(snapshot.ReuseDigest);
        });
        Assert.Distinct(variants.Select(snapshot => snapshot.ReuseDigest));
        Assert.NotEqual(Pair(On, Off).ReuseDigest, Pair(Off, On).ReuseDigest);
    }

    [Theory]
    [InlineData(Settings, null)]
    [InlineData(null, Digest)]
    [InlineData(Settings, "broken")]
    [InlineData(Settings, "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")]
    [InlineData("../outside.runsettings", Digest)]
    public void ReuseDigest_RequiresVerifiableDeclaredBytesForEverySelectedFile(string? path, string? digest)
    {
        var snapshot = new TestReloadSnapshot(Project, Unset,
            [new("net9.0", On), new("net10.0", On, path, digest)]);

        Assert.Equal(Launch.Preserve, snapshot.Launch);
        Assert.Null(snapshot.ReuseDigest);
    }

    [Fact]
    public void ReuseDigest_RejectsAnExternalProject()
    {
        var snapshot = new TestReloadSnapshot("../outside.csproj", Unset, [new("net10.0", On)]);

        Assert.Null(snapshot.ReuseDigest);
    }

    [Fact]
    public void ReuseDigest_NeverAliasesMalformedTextToTheUnicodeReplacementCharacter()
    {
        var invalid = new Target("net10.0", On, "private\uD800.runsettings", Digest);
        var valid = invalid with { SettingsPath = "private\uFFFD.runsettings" };

        Assert.Null(new TestReloadSnapshot(Project, Unset, [invalid]).ReuseDigest);
        Assert.NotNull(new TestReloadSnapshot(Project, Unset, [valid]).ReuseDigest);
        Assert.Equal("net10.0", invalid.ToString());
    }

    private static TestReloadSnapshot Pair(TestConfigurationReload? first, TestConfigurationReload? second) =>
        new(Project, Unset, [new("net9.0", first), new("net10.0", second)]);

    private static void AssertUnknown(TestReloadSnapshot snapshot)
    {
        Assert.Equal(Launch.Unknown, snapshot.Launch);
        Assert.Null(snapshot.ReuseDigest);
    }
}
