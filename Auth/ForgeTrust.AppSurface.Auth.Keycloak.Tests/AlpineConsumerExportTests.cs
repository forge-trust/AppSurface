using System.Text.Json;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

/// <summary>
/// Exports tiny signed marker fixtures for offline consumer tests. The ephemeral signer and synthetic packages do not
/// establish public Alpine provenance, an authenticated acquisition, protected acceptance, or a real image build.
/// </summary>
public sealed partial class AlpineResolutionTests
{
    [Theory]
    [InlineData("amd64")]
    [InlineData("arm64")]
    public void ExportsCanonicalOfflineConsumerInputs(string architecture)
    {
        using var fixture = new Candidate(repository, architecture);
        var configuredRoot = Environment.GetEnvironmentVariable("APPSURFACE_ALPINE_FIXTURES");
        var root = string.IsNullOrWhiteSpace(configuredRoot) ? fixture.Image.Root : configuredRoot;
        Assert.True(Path.IsPathFullyQualified(root), "APPSURFACE_ALPINE_FIXTURES must be an absolute path.");
        var destination = TestPathUtils.PathUnder(root, architecture);
        Assert.False(Path.Exists(destination));
        var receiptStates = WriteExport(fixture, destination);
        AssertExport(fixture, destination, architecture, receiptStates);
    }

    private static Dictionary<string, RuntimeUpdateState> WriteExport(Candidate fixture, string root)
    {
        Directory.CreateDirectory(root);
        var receiptStates = new Dictionary<string, RuntimeUpdateState>(StringComparer.Ordinal);
        var minimumUpdate = fixture.Update with
        {
            Packages = [.. fixture.Update.Packages.Select(package => package with { Mode = "MinimumVersion", Sha256 = null })]
        };

        File.WriteAllBytes(TestPathUtils.PathUnder(root, "seed.json"), KeycloakCanonicalJson.Write(fixture.Seed));
        File.WriteAllBytes(TestPathUtils.PathUnder(root, "trust.json"), KeycloakCanonicalJson.Write(fixture.Trust));
        File.WriteAllBytes(TestPathUtils.PathUnder(root, "update.json"), fixture.Update.Write());
        File.WriteAllBytes(TestPathUtils.PathUnder(root, "minimum-trust.json"),
            KeycloakCanonicalJson.Write(fixture.Approve(minimumUpdate)));
        File.WriteAllBytes(TestPathUtils.PathUnder(root, "minimum-update.json"), minimumUpdate.Write());

        WriteScenario(fixture, root, "r34", receiptStates);
        fixture.Replace("1.37.0-r35");
        WriteScenario(fixture, root, "r35", receiptStates);
        fixture.Replace("1.37.1-r0");
        WriteScenario(fixture, root, "upstream", receiptStates);
        var pins = receiptStates.Keys.ToDictionary(name => name, name => KeycloakSecurity.Hash(
            File.ReadAllBytes(TestPathUtils.PathUnder(root, name, "receipt.json"))));
        File.WriteAllBytes(TestPathUtils.PathUnder(root, "test-pins.json"), JsonSerializer.SerializeToUtf8Bytes(pins));
        return receiptStates;
    }

    private static void WriteScenario(Candidate fixture, string root, string scenario,
        Dictionary<string, RuntimeUpdateState> receiptStates)
    {
        var directory = TestPathUtils.PathUnder(root, scenario);
        Directory.CreateDirectory(directory);
        foreach (var input in fixture.Inputs.LocalInputs)
            File.WriteAllBytes(TestPathUtils.PathUnder(directory, input.MaterialId), File.ReadAllBytes(input.LocalPath));

        var state = fixture.State;
        receiptStates.Add(scenario, state);
        File.WriteAllBytes(TestPathUtils.PathUnder(directory, "receipt.json"), Acquisition(state));
    }

    private static void AssertExport(Candidate fixture, string root, string architecture,
        IReadOnlyDictionary<string, RuntimeUpdateState> receiptStates)
    {
        var seed = File.ReadAllBytes(TestPathUtils.PathUnder(root, "seed.json"));
        var trust = File.ReadAllBytes(TestPathUtils.PathUnder(root, "trust.json"));
        var update = File.ReadAllBytes(TestPathUtils.PathUnder(root, "update.json"));
        var minimumTrust = File.ReadAllBytes(TestPathUtils.PathUnder(root, "minimum-trust.json"));
        var minimumUpdate = File.ReadAllBytes(TestPathUtils.PathUnder(root, "minimum-update.json"));

        Assert.Equal(seed, KeycloakCanonicalJson.Write(KeycloakCanonicalJson.ReadRecipe(seed)));
        Assert.Equal(trust, KeycloakCanonicalJson.Write(KeycloakCanonicalJson.ReadPolicy(trust)));
        Assert.Equal(update, RuntimeUpdatePolicy.Read(update).Write());
        Assert.Equal(minimumTrust, KeycloakCanonicalJson.Write(KeycloakCanonicalJson.ReadPolicy(minimumTrust)));
        Assert.Equal(minimumUpdate, RuntimeUpdatePolicy.Read(minimumUpdate).Write());
        Assert.Equal("linux/" + architecture, fixture.Update.Platform);
        Assert.Equal("linux/" + architecture, KeycloakCanonicalJson.ReadRecipe(seed).SourceImage.Platform);

        var materialIds = fixture.Inputs.LocalInputs.Select(input => input.MaterialId).Order(StringComparer.Ordinal).ToArray();
        foreach (var scenario in new[] { "r34", "r35", "upstream" })
        {
            var directory = TestPathUtils.PathUnder(root, scenario);
            Assert.Equal(materialIds.Append("receipt.json").Order(StringComparer.Ordinal),
                Directory.GetFiles(directory).Select(Path.GetFileName).Order(StringComparer.Ordinal));
            using var receipt = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(directory, "receipt.json")));
            Assert.Equal(new[] { "indexUri", "snapshotDigest", "acquiredUtc" },
                receipt.RootElement.EnumerateObject().Select(property => property.Name));

            var state = receiptStates[scenario];
            Assert.Equal(state.IndexUri, receipt.RootElement.GetProperty("indexUri").GetString());
            var index = File.ReadAllBytes(TestPathUtils.PathUnder(directory, RuntimeUpdatePolicy.IndexMaterialId));
            var digest = KeycloakSecurity.Hash(index);
            Assert.Equal(state.SnapshotDigest, digest);
            Assert.Equal(digest, receipt.RootElement.GetProperty("snapshotDigest").GetString());
            Assert.Equal(state.AcquiredUtc, receipt.RootElement.GetProperty("acquiredUtc").GetDateTimeOffset());
        }

        var minimum = RuntimeUpdatePolicy.Read(minimumUpdate);
        Assert.All(minimum.Packages, package =>
        {
            Assert.Equal("MinimumVersion", package.Mode);
            Assert.Null(package.Sha256);
        });
        Assert.Equal("linux/" + architecture, minimum.Platform);
    }
}
