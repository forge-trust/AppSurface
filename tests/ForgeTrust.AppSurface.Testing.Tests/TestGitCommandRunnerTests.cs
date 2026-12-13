using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Testing.Tests;

public sealed class TestGitCommandRunnerTests
{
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
