using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

// testcard protects: the exact two-class delta and the complete 1.67.0 alignment at old classpath names.
// fails_when: old propagation code survives, unrelated payload changes, or bad inputs publish any output.
// no_claim: synthetic payloads prove archive selection, not JVM linkage or Alpine image verification.
public sealed class OpenTelemetryCompatibilityTests : IDisposable
{
    private const string Api = "io/opentelemetry/api/";
    private const string Config = Api + "internal/ConfigUtil.class";
    private const string Instrumentation = Api + "internal/InstrumentationUtil.class";
    private const string Propagator = Api + "trace/propagation/W3CTraceContextPropagator.class";
    private const string Manifest = "META-INF/MANIFEST.MF";
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private string Source => TestPathUtils.PathUnder(_root, "source.jar");
    private string Replacement => TestPathUtils.PathUnder(_root, "replacement.jar");
    private string Output => TestPathUtils.PathUnder(_root, "derived.jar");

    private static Dictionary<string, string> Original() => new()
    {
        [Manifest] = "Manifest-Version: 1.0\r\nImplementation-Version: 1.62.0\r\n\r\n",
        [Config] = "old-config",
        [Instrumentation] = "old-suppression",
        [Api + "internal/Other.class"] = "excluded",
        [Propagator] = "old-propagator"
    };

    private static Dictionary<string, string> Updated() => new()
    {
        [Manifest] = "Manifest-Version: 1.0\r\nImplementation-Version: 1.67.0\r\n\r\n",
        [Config] = "replaced",
        [Propagator] = "keep-updated",
        ["META-INF/"] = "",
        ["META-INF/versions/9/module-info.class"] = "updated-module",
        ["META-INF/LICENSE"] = "preserve",
        [Api + "internal/New.class"] = "preserve"
    };

    [Fact]
    public async Task RestoresExactlyTwoClassesAndKeepsThePristineApiPayload()
    {
        Write(Source, Original());
        Write(Replacement, Updated());
        var original = Hash(Source);
        var pristine = Hash(Replacement);
        var result = await RepairAsync();
        Assert.Equal(original, Hash(Source));
        Assert.Equal(pristine, Hash(Replacement));
        Assert.Equal(new OpenTelemetryApiRepair(original, pristine, Hash(Output)), result);
        Assert.NotEqual(pristine, result.DerivedSha256);
        var expected = Updated();
        expected[Config] = "old-config";
        expected[Instrumentation] = "old-suppression";
        using var jar = ZipFile.OpenRead(Output);
        Assert.Equal(0x41ed0010, jar.GetEntry("META-INF/")!.ExternalAttributes);
        Assert.Equal(expected.Keys.Order(), jar.Entries.Select(entry => entry.FullName).Order());
        foreach (var entry in jar.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            Assert.Equal(expected[entry.FullName], reader.ReadToEnd());
        }

        var second = TestPathUtils.PathUnder(_root, "repeat.jar");
        Assert.Equal(result, await ArchiveTransformer.RepairOpenTelemetryApiAsync(
            (Source, original), (Replacement, pristine), second, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => RepairAsync());
        Assert.Equal(result.DerivedSha256, Hash(Output));
        var unchanged = TestPathUtils.PathUnder(_root, "unchanged.jar");
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveTransformer.RepairOpenTelemetryApiAsync(
            (Source, original), (Output, result.DerivedSha256), unchanged, default));
        Assert.False(File.Exists(unchanged));
    }

    [Theory]
    [InlineData("source-digest")]
    [InlineData("replacement-digest")]
    [InlineData("source-version")]
    [InlineData("replacement-version")]
    [InlineData("config")]
    [InlineData("instrumentation")]
    [InlineData("empty")]
    [InlineData("directory")]
    [InlineData("signature")]
    [InlineData("duplicate")]
    [InlineData("shadow")]
    [InlineData("alias")]
    [InlineData("propagator")]
    public async Task RefusesAnUnreviewedDeltaWithoutPublishing(string fault)
    {
        var source = Original();
        var updated = Updated();
        switch (fault)
        {
            case "source-version": source[Manifest] = updated[Manifest]; break;
            case "replacement-version": updated[Manifest] = source[Manifest]; break;
            case "config": source.Remove(Config); break;
            case "instrumentation": source.Remove(Instrumentation); break;
            case "empty": source[Config] = ""; break;
            case "directory": updated["META-INF/"] = "payload"; break;
            case "signature": updated["META-INF/OLD.SF"] = "signed"; break;
            case "duplicate": source[Config.ToUpperInvariant()] = "conflict"; break;
            case "shadow": updated["META-INF/versions/21/" + Config] = "shadow"; break;
            case "alias": updated[Instrumentation.ToUpperInvariant()] = "alias"; break;
            case "propagator": updated.Remove(Propagator); break;
        }

        Write(Source, source);
        Write(Replacement, updated);
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveTransformer.RepairOpenTelemetryApiAsync(
            (Source, fault == "source-digest" ? Hash(Replacement) : Hash(Source)),
            (Replacement, fault == "replacement-digest" ? Hash(Source) : Hash(Replacement)), Output, default));
        Assert.Equal(2, Directory.GetFiles(_root).Length);
        Assert.False(File.Exists(Output));
    }

    [Fact]
    public async Task CancellationAndExhaustedDiskBudgetLeaveOnlyInputs()
    {
        Write(Source, Original());
        Write(Replacement, Updated());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RepairAsync(new CancellationToken(true)));
        using var budget = TemporaryDiskBudget.BeginInvocation(new FileInfo(Source).Length + new FileInfo(Replacement).Length);
        await Assert.ThrowsAsync<InvalidDataException>(() => RepairAsync());
        Assert.Equal(2, Directory.GetFiles(_root).Length);
    }

    [Fact]
    public void WholeJarOperationsRoundTripTheFivePinnedDestinationsAndRejectMissingAlignment()
    {
        static ArtifactReplacement Replace(string group, string artifact, string from, string to)
        {
            var path = $"/opt/keycloak/lib/lib/main/{group}.{artifact}-{from}.jar";
            return new(new(new(group, artifact, from, null, "jar"), new string('b', 64), "", path),
                new(new(group, artifact, to, null, "jar"), new string('c', 64), "", path));
        }

        static KeycloakOperation.ArtifactReplacementGroupOperation Group(string id, params ArtifactReplacement[] items) =>
            new(ArtifactReplacementGroup.Create(id, items, items.Select(item => item.Replacement.Coordinate)));

        var aligned = Group("opentelemetry",
            Replace("io.opentelemetry", "opentelemetry-api", "1.62.0", "1.67.0"),
            Replace("io.opentelemetry", "opentelemetry-common", "1.62.0", "1.67.0"),
            Replace("io.opentelemetry", "opentelemetry-context", "1.62.0", "1.67.0"));
        var guava = Group("guava", Replace("com.google.guava", "guava", "33.6.0-jre", "33.7.2-jre"));
        var maria = Group("mariadb", Replace("org.mariadb.jdbc", "mariadb-java-client", "3.5.10", "3.5.11"));
        // Exercise just the group contract inside the already supported schema-1 profile.
        var recipe = TestRecipes.Recipe(operations: [guava, maria, aligned, TestRecipes.Runtime()]);
        var bytes = KeycloakCanonicalJson.Write(recipe);
        var copy = KeycloakCanonicalJson.ReadRecipe(bytes);
        Assert.Equal(bytes, KeycloakCanonicalJson.Write(copy));
        var members = copy.Operations.OfType<KeycloakOperation.ArtifactReplacementGroupOperation>()
            .SelectMany(group => group.Group.Replacements).ToArray();
        Assert.Equal(5, members.Length);
        Assert.All(members, member => Assert.Equal(member.Original.Destination, member.Replacement.Destination));
        var incomplete = new KeycloakOperation.ArtifactReplacementGroupOperation(
            aligned.Group with { Replacements = aligned.Group.Replacements.RemoveAt(1) });
        Assert.Throws<KeycloakSecurityException>(() => KeycloakRecipeValidation.Validate(
            recipe with { Operations = recipe.Operations.Replace(aligned, incomplete) }));
    }

    private Task<OpenTelemetryApiRepair> RepairAsync(CancellationToken token = default) =>
        ArchiveTransformer.RepairOpenTelemetryApiAsync((Source, Hash(Source)), (Replacement, Hash(Replacement)), Output, token);

    private static void Write(string path, Dictionary<string, string> entries)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, value) in entries)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(Encoding.UTF8.GetBytes(value));
        }
    }

    private static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
