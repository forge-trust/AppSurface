extern alias DogfoodAssembly;

using ForgeTrust.AppSurface.Testing;
using CoverageDogfood = DogfoodAssembly::CoverageDogfood;

namespace ForgeTrust.AppSurface.Cli.Tests;

// The adapter writes directly to process console streams; serialize these assertions with other entrypoint tests.
[Collection(ProgramEntryPointCollection.Name)]
public sealed class CoverageFanInDogfoodOptionTests
{
    [Fact]
    public async Task HelpDescribesTheKeycloakAndVersionedInputs()
    {
        var original = System.Console.Out;
        using var output = new StringWriter();
        try
        {
            System.Console.SetOut(output);
            Assert.Equal(0, await CoverageDogfood.RunAsync(["--help"]));
        }
        finally
        {
            System.Console.SetOut(original);
        }

        Assert.Contains("--contract-version 2|3", output.ToString());
        Assert.Contains("--native-producer", output.ToString());
        Assert.Contains("--primary-compiler-symbols", output.ToString());
    }

    public static TheoryData<string[], string> InvalidOptions => new()
    {
        { ["--operation", "native", "--contract-version", "2", "--include-keycloak-native", "true"], "ArgumentException" },
        { ["--operation", "native", "--contract-version", "3", "--include-keycloak-native", "false"], "ArgumentException" },
        { ["--operation", "native", "--contract-version", "3", "--diff-policy-id", "private-selector"], "unsupported-diff-policy-id" },
        { ["--operation", "native", "--contract-version", "2", "--diff-policy-id", "appsurface-visual-baseline-png-v1"], "diff-policy-version" },
        { ["--operation", "fanin", "--contract-version", "3", "--include-keycloak-native", "true"], "ArgumentException" },
        { ["--operation", "fanin", "--primary-compiler-symbols", "symbols"], "ArgumentException" },
        { ["--operation", "fanin", "--collection", "collection"], "ArgumentException" },
        { ["--operation", "native", "--native-producer", "producer", "--collection-root", "collection"], "ArgumentException" },
        { ["--operation", "native", "--native-producer", "producer", "--raw-index", "index"], "ArgumentException" },
        { ["--operation", "native", "--native-producer", "producer", "--solution-collection-root", "solution"], "ArgumentException" },
        { ["--operation", "native", "--native-producer", "producer", "--timings", "timings"], "ArgumentException" },
        { ["--operation", "native", "--native-producer", "producer", "--primary", "primary"], "ArgumentException" },
        { ["--operation", "native", "--native-producer", "producer", "--native-inputs", "native"], "ArgumentException" },
        { ["--operation", "native", "--native-platform", "Linux", "--collection-root", "windows-collection"], "ArgumentException" },
        { ["--operation", "native", "--native-platform", "Windows", "--solution-collection-root", "linux-collection"], "ArgumentException" },
        { ["--operation", "native", "--native-platform", "Darwin", "--raw-index", "index"], "ArgumentException" },
        { ["--operation", "native", "--native-platform", "Darwin", "--native-producer", "producer"], "ArgumentException" },
        { ["--operation", "native", "--native-platform", "unknown"], "ArgumentException" },
        { ["--operation", "wrong"], "ArgumentException" },
        { ["--operation", "native", "--operation", "fanin"], "ArgumentException" }
    };

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public async Task InvalidOptionsFailBeforeReadingTheRepositoryOrWritingOutput(string[] operationOptions, string reason)
    {
        using var root = TestDirectory.Create();
        var missingSource = TestPathUtils.PathUnder(root.Path, "missing-source");
        var output = TestPathUtils.PathUnder(root.Path, "output");
        string[] arguments =
        [
            "--repository", missingSource, "--cli", TestPathUtils.PathUnder(root.Path, "cli"),
            "--output", output, "--configuration", "Release", .. operationOptions
        ];
        var original = System.Console.Error;
        using var error = new StringWriter();
        try
        {
            System.Console.SetError(error);
            Assert.Equal(1, await CoverageDogfood.RunAsync(arguments));
        }
        finally
        {
            System.Console.SetError(original);
        }

        Assert.Contains($"ASCOV311 Dogfood failed at options ({reason}).", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("private-selector", error.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }
}
