using System.Text.Json;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class NativeCoverageInventoryProgramTests
{
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 5)]
    public async Task InventoryCommandWritesSelectedClosedProducerSet(bool includeKeycloak, int expectedCount)
    {
        var args = new List<string> { "native-coverage-inventory" };
        if (includeKeycloak) args.AddRange(["--include-keycloak-native", "true"]);

        var invocation = await InvokeAsync(args.ToArray());

        Assert.Equal(0, invocation.ExitCode);
        Assert.Empty(invocation.StandardError);
        using var inventory = JsonDocument.Parse(invocation.StandardOutput);
        var root = inventory.RootElement;
        var producers = root.GetProperty("producers").EnumerateArray().ToArray();
        Assert.Equal(expectedCount, root.GetProperty("cardinality").GetInt32());
        Assert.Equal(expectedCount, producers.Length);
        Assert.Equal("appsurface-visual-baseline-png-v1", root.GetProperty("v3DiffPolicyId").GetString());
        var collector = root.GetProperty("collector");
        Assert.Equal(QualifiedCoverageCollectorPolicy.PackageId, collector.GetProperty("packageId").GetString());
        Assert.Equal(QualifiedCoverageCollectorPolicy.Version, collector.GetProperty("version").GetString());
        Assert.Equal(QualifiedCoverageCollectorPolicy.Version, QualifiedCoverageCollectorPolicy.RequiredVersionForContract(3));
        Assert.Null(QualifiedCoverageCollectorPolicy.RequiredVersionForContract(2));
        var accountingLimits = root.GetProperty("accountingLimits");
        Assert.Equal(4_000_000, accountingLimits.GetProperty("maximumAdmittedRecords").GetInt32());
        Assert.Equal(10_000, accountingLimits.GetProperty("maximumStagedFiles").GetInt32());
        var matrix = root.GetProperty("matrix").GetProperty("include").EnumerateArray().ToArray();
        Assert.Equal(expectedCount - 1, matrix.Length);
        Assert.Equal(
            includeKeycloak
                ? new[] { "linux", "windows", "darwin", "darwin-arm64-keycloak", "linux-arm64-keycloak" }
                : new[] { "linux", "windows", "darwin" },
            producers.Select(producer => producer.GetProperty("id").GetString()));
        var matrixById = matrix.ToDictionary(item => item.GetProperty("producerId").GetString()!, StringComparer.Ordinal);
        Assert.DoesNotContain("linux", matrixById.Keys);
        string[] sharedFields = ["runner", "nativePlatform", "osArchitecture", "processArchitecture", "testProjects", "filter", "keycloak"];
        Assert.All(producers, producer => Assert.Equal(
            sharedFields.Append("id").Order(StringComparer.Ordinal),
            producer.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)));
        Assert.All(matrix, entry => Assert.Equal(
            sharedFields.Append("producerId").Order(StringComparer.Ordinal),
            entry.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)));
        foreach (var producer in producers.Where(producer => producer.GetProperty("id").GetString() != "linux"))
        {
            var transported = matrixById[producer.GetProperty("id").GetString()!];
            foreach (var field in sharedFields)
                Assert.True(JsonElement.DeepEquals(producer.GetProperty(field), transported.GetProperty(field)),
                    $"The matrix entry for {producer.GetProperty("id").GetString()} must match the inventory's {field}.");
        }

        var workflowDirectory = TestPathUtils.PathUnder(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory), ".github", "workflows");
        var baselineProjects = File.ReadAllLines(TestPathUtils.PathUnder(workflowDirectory, "native-coverage-test-projects.txt"));
        var baselineFilter = string.Join('|', File.ReadAllLines(TestPathUtils.PathUnder(workflowDirectory, "native-coverage-test-selectors.txt"))
            .Select(line => line.Split('\t', 2))
            .Where(entry => entry[0] is "native" or "shared-cli")
            .Select(entry => entry[1]));
        Assert.All(producers.Take(3), producer =>
        {
            Assert.False(producer.GetProperty("keycloak").GetBoolean());
            Assert.Equal(baselineProjects, producer.GetProperty("testProjects").EnumerateArray().Select(project => project.GetString()));
            var id = producer.GetProperty("id").GetString();
            Assert.Equal(id == "linux" ? "solution" : baselineFilter, producer.GetProperty("filter").GetString());
        });

        if (includeKeycloak)
        {
            var armLanes = producers.Where(producer => producer.GetProperty("keycloak").GetBoolean()).ToArray();
            Assert.Equal(2, armLanes.Length);
            Assert.Equal(new[] { "darwin-arm64-keycloak", "linux-arm64-keycloak" },
                armLanes.Select(producer => producer.GetProperty("id").GetString()));
            Assert.All(armLanes, producer =>
            {
                Assert.Equal("Arm64", producer.GetProperty("osArchitecture").GetString());
                Assert.Equal("Arm64", producer.GetProperty("processArchitecture").GetString());
            });
            Assert.Equal("macos-15", armLanes[0].GetProperty("runner").GetString());
            Assert.Equal("Darwin", armLanes[0].GetProperty("nativePlatform").GetString());
            Assert.Equal(
                new[]
                {
                    "Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests.csproj",
                    "Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests/ForgeTrust.AppSurface.Auth.Keycloak.Tests.csproj"
                },
                armLanes[0].GetProperty("testProjects").EnumerateArray().Select(project => project.GetString()));
            Assert.Equal(
                "FullyQualifiedName~ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests|FullyQualifiedName~ForgeTrust.AppSurface.Auth.Keycloak.Tests",
                armLanes[0].GetProperty("filter").GetString());
            Assert.Equal("ubuntu-24.04-arm", armLanes[1].GetProperty("runner").GetString());
            Assert.Equal("Linux", armLanes[1].GetProperty("nativePlatform").GetString());
            Assert.Equal(
                new[]
                {
                    "Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests.csproj"
                },
                armLanes[1].GetProperty("testProjects").EnumerateArray().Select(project => project.GetString()));
            Assert.Equal("FullyQualifiedName~AppSurfaceKeycloakLinuxArm64WorkerTests",
                armLanes[1].GetProperty("filter").GetString());
        }
    }

    [Theory]
    [InlineData("bare-option")]
    [InlineData("false-value")]
    [InlineData("unknown-option")]
    [InlineData("duplicate-option")]
    public async Task InventoryCommandRejectsInvalidOrAmbiguousArguments(string scenario)
    {
        var args = new List<string> { "native-coverage-inventory" };
        switch (scenario)
        {
            case "bare-option":
                args.Add("--include-keycloak-native");
                break;
            case "false-value":
                args.AddRange(["--include-keycloak-native", "false"]);
                break;
            case "unknown-option":
                args.AddRange(["--unexpected-option", "value"]);
                break;
            case "duplicate-option":
                args.AddRange(["--include-keycloak-native", "true", "--include-keycloak-native", "true"]);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        var invocation = await InvokeAsync(args.ToArray());

        Assert.Equal(2, invocation.ExitCode);
        if (scenario is "unknown-option" or "duplicate-option")
            Assert.Contains("USAGE", invocation.StandardOutput, StringComparison.Ordinal);
        else
            Assert.Empty(invocation.StandardOutput);
        Assert.NotEmpty(invocation.StandardError);
    }

    private static async Task<InvocationResult> InvokeAsync(string[] args)
    {
        using var console = new FakeInMemoryConsole();
        var exitCode = await Program.RunAsync(args, console: console);
        return new InvocationResult(exitCode, console.ReadOutputString(), console.ReadErrorString());
    }

    private sealed record InvocationResult(int ExitCode, string StandardOutput, string StandardError);
}
