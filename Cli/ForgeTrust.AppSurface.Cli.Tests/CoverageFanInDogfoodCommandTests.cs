extern alias DogfoodAssembly;

using ForgeTrust.AppSurface.Testing;
using CoverageDogfoodCommand = DogfoodAssembly::CoverageDogfoodCommand;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageFanInDogfoodCommandTests
{
    [Fact]
    public async Task ChildExitControlsWhetherOutputCanBeConsumed()
    {
        using var root = TestDirectory.Create();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var dotnet = TestDotnetHost.ResolveExisting();
        var successful = await CoverageDogfoodCommand.RunAsync(root.Path, dotnet, ["--version"], deadline.Token);
        var failed = await CoverageDogfoodCommand.RunAsync(root.Path, dotnet,
            ["exec", TestPathUtils.PathUnder(root.Path, "missing.dll")], deadline.Token);

        Assert.Equal(0, successful.ExitCode);
        Assert.False(successful.OutputLimitExceeded);
        Assert.False(string.IsNullOrWhiteSpace(successful.RequireSuccessfulOutput()));
        Assert.NotEqual(0, failed.ExitCode);
        Assert.False(failed.OutputLimitExceeded);
        Assert.Throws<InvalidDataException>(() => failed.RequireSuccessfulOutput());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExcessOutputOnEitherStreamCannotBeConsumedEvenOnSuccessfulExit(bool standardError)
    {
        if (OperatingSystem.IsWindows()) return;
        using var root = TestDirectory.Create();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var shellCommand = standardError
            ? "printf '%*s' 1048577 '' >&2"
            : "printf '%*s' 1048577 ''";
        var result = await CoverageDogfoodCommand.RunAsync(root.Path, "/bin/sh", ["-c", shellCommand], deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.OutputLimitExceeded);
        Assert.Equal(standardError ? 0 : CoverageDogfoodCommand.MaximumOutputCharacters, result.StandardOutput.Length);
        var exception = Assert.Throws<InvalidDataException>(() => result.RequireSuccessfulOutput());
        Assert.Contains("exceeded its output limit", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellationCannotReturnSuccessfulOutputFromAStillRunningChild()
    {
        if (OperatingSystem.IsWindows()) return;
        using var root = TestDirectory.Create();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CoverageDogfoodCommand.RunAsync(root.Path, "/bin/sh", ["-c", "exec sleep 20"], deadline.Token));
    }
}
