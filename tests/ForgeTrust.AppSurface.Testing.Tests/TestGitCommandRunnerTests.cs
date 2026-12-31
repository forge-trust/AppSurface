using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Testing.Tests;

public sealed class TestGitCommandRunnerTests
{
    [Fact]
    public void CopyFixtureRepository_PreservesEmptyDirectoriesAndIsolatesTheIndexAndWorkingTree()
    {
        var root = Directory.CreateTempSubdirectory("fixture-copy-");
        try
        {
            var source = TestPathUtils.PathUnder(root.FullName, "source");
            var target = TestPathUtils.PathUnder(root.FullName, "target");
            Assert.Throws<InvalidOperationException>(() => TestGitCommandRunner.CopyFixtureRepository(source, target));
            Directory.CreateDirectory(TestPathUtils.PathUnder(source, ".git", "hooks"));
            var index = TestPathUtils.PathUnder(source, ".git", "index");
            var file = TestPathUtils.PathUnder(source, "source.cs");
            File.WriteAllText(index, "original index");
            File.WriteAllText(file, "original source");

            var copyTo = TestGitCommandRunner.PrepareFixtureCopy(source);
            copyTo(target);
            Assert.True(Directory.Exists(TestPathUtils.PathUnder(target, ".git", "hooks")));
            var copy = TestPathUtils.PathUnder(target, ".git", "index");
            Assert.Equal("original index", File.ReadAllText(copy));
            File.WriteAllText(copy, "updated index");
            File.WriteAllText(TestPathUtils.PathUnder(target, "source.cs"), "updated source");
            Assert.Equal("original index", File.ReadAllText(index));
            Assert.Equal("original source", File.ReadAllText(file));
            Assert.Throws<InvalidOperationException>(() => copyTo(target));
            Assert.Equal("updated index", File.ReadAllText(copy));

            var second = TestPathUtils.PathUnder(root.FullName, "second");
            copyTo(second);
            Assert.True(Directory.Exists(TestPathUtils.PathUnder(second, ".git", "hooks")));
            Assert.Equal("original index", File.ReadAllText(TestPathUtils.PathUnder(second, ".git", "index")));
            Assert.Equal("original source", File.ReadAllText(TestPathUtils.PathUnder(second, "source.cs")));
            File.WriteAllText(TestPathUtils.PathUnder(second, ".git", "index"), "second index");
            Assert.Equal("updated index", File.ReadAllText(copy));
            Assert.Equal("original index", File.ReadAllText(index));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(0, 1, "timeout")]
    [InlineData(1, 0, "cleanupTimeout")]
    public async Task RunAsync_RejectsAnInvalidDeadline(int seconds, int cleanupSeconds, string parameter)
    {
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => TestGitCommandRunner.RunAsync(
            Path.GetTempPath(), ["--version"], TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(cleanupSeconds)));

        Assert.Equal(parameter, exception.ParamName);
    }

    [Fact]
    public async Task RunAsync_ConfirmsCleanupWhenGitIsStillRunningAtTheDeadline()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;

        var root = Directory.CreateTempSubdirectory("appsurface-git-timeout-");
        try
        {
            var exception = await Assert.ThrowsAsync<TimeoutException>(() => TestGitCommandRunner.RunAsync(
                root.FullName, ["-c", "alias.wait-for-timeout=!exec sleep 30", "wait-for-timeout"],
                TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), isolateSystemAndGlobalConfig: true));

            Assert.IsType<TimeoutException>(exception.InnerException);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_ClosesInheritedOutputPipesAfterTimeout()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;

        var root = Directory.CreateTempSubdirectory("appsurface-git-pipes-");
        var release = TestPathUtils.PathUnder(root.FullName, "release");
        var result = TestPathUtils.PathUnder(root.FullName, "result");

        // Wait until RunAsync returns before writing to each inherited pipe.
        const string script = """
            attempts=0
            until [ -f release ]; do
                attempts=$((attempts + 1))
                [ "$attempts" -lt 200 ] || exit 1
                sleep 0.05
            done
            stdout=closed
            stderr=closed
            if (printf 'stdout\n') 2>/dev/null; then stdout=open; fi
            if (printf 'stderr\n' >&3) 3>&2 2>/dev/null; then stderr=open; fi
            printf '%s %s\n' "$stdout" "$stderr" > result.pending
            mv result.pending result
            """;

        try
        {
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(root.FullName, "hold-pipes.sh"), script);
            var error = await Record.ExceptionAsync(() => TestGitCommandRunner.RunAsync(
                root.FullName, ["-c", "alias.hold-pipes=!sh ./hold-pipes.sh &", "hold-pipes"],
                TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(500), isolateSystemAndGlobalConfig: true));

            await File.WriteAllTextAsync(release, string.Empty);
            var timeout = Assert.IsType<TimeoutException>(error);
            Assert.Contains("cleanup could not be confirmed", timeout.Message, StringComparison.Ordinal);

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!File.Exists(result))
                await Task.Delay(25, deadline.Token);

            Assert.Equal("closed closed", (await File.ReadAllTextAsync(result, deadline.Token)).Trim());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
