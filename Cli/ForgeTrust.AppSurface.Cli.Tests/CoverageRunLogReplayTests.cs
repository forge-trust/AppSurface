using System.Text;
using Replay = ForgeTrust.AppSurface.Evidence.Coverage.CoverageRunLogReplay;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Verifies that replayed test logs stay bounded and keep failed tests visible.</summary>
public sealed class CoverageRunLogReplayTests
{
    private const string NoFailuresMarker = "[no failed test results recognized in the omitted text]";

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    [InlineData(Replay.MaximumCharacters)]
    public async Task ReadAsync_ReturnsLogUnchangedUpToTheLimit(int length)
    {
        var log = Failure("Sample.Broken", "boom").PadRight(length, 'x')[..length];

        Assert.Equal(log, await ReadAsync(log));
    }

    [Fact]
    public async Task ReadAsync_ShowsFailureFromTheOmittedMiddleBetweenHeadAndTail()
    {
        var log = "run started\n" + Passed(60_000) + Failure("Sample.Broken", "boom") + Passed(60_000) + "Test Run Failed.\n";

        var replay = await ReadAsync(log);

        Assert.StartsWith(log[..Replay.HeadCharacters] + Environment.NewLine + Replay.TruncationMarker, replay, StringComparison.Ordinal);
        Assert.EndsWith(log[^Replay.TailCharacters..] + Environment.NewLine, replay, StringComparison.Ordinal);
        Assert.Contains($"[omitted {log.Length - 40_000} of {log.Length} characters between the first 10000 and last 30000]", replay, StringComparison.Ordinal);
        Assert.Contains(
            Lines("[failed test results from the omitted text: 1]", "  Failed Sample.Broken [12 ms]", "  Error Message:", "   boom", "  Stack Trace:", "     at Sample.Broken()", "[last 30000 characters of the log]"),
            replay,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_DoesNotRepeatFailureAlreadyShownInHeadOrTail(bool atStart)
    {
        var failure = Failure("Sample.Broken", "boom");
        var log = atStart ? failure + Passed(100_000) : Passed(100_000) + failure + "Test Run Failed.\n";

        var replay = await ReadAsync(log);

        Assert.Equal(1, Occurrences(replay, "Failed Sample.Broken"));
        Assert.Contains("   boom", replay, StringComparison.Ordinal);
        Assert.Contains(NoFailuresMarker, replay, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadAsync_ShowsWholeFailureCutByHeadOrTailBoundary(bool atHead)
    {
        var failure = Failure("Sample.Broken", "boom");
        // The boundary falls inside the result block in both layouts.
        var log = atHead
            ? new string('x', Replay.HeadCharacters - 11) + "\n" + failure + Passed(100_000)
            : Passed(100_000) + failure + new string('x', Replay.TailCharacters - 20);

        Assert.Contains(
            Lines("[failed test results from the omitted text: 1]", "  Failed Sample.Broken [12 ms]", "  Error Message:", "   boom"),
            await ReadAsync(log),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAsync_StatesWhenNoFailureIsRecognized()
    {
        var log = new string('x', 100_000) + "Test host process crashed";

        var replay = await ReadAsync(log);

        Assert.Contains(Replay.TruncationMarker, replay, StringComparison.Ordinal);
        Assert.Contains(NoFailuresMarker, replay, StringComparison.Ordinal);
        Assert.Contains("Test host process crashed", replay, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAsync_KeepsResultLikeMessageTextAndSeparatesAdjacentFailures()
    {
        var log = Passed(50_000)
            + Failure("Sample.First", "boom\r\n  Failed to connect").ReplaceLineEndings("\r\n")
            + "  Failed Sample.Untimed\n  Error Message:\n   first\n  Failed Sample.Untimed\n  Error Message:\n   second\n"
            + "  Skipped Sample.Skipped [1 ms]\n  Error Message:\n   not a failure\n"
            + Failure("Sample.Last", "last", "1 m 2 s")
            + "Total tests: 5\nafter the results\n" + Passed(50_000);

        var replay = await ReadAsync(log);

        Assert.Contains("[failed test results from the omitted text: 4]", replay, StringComparison.Ordinal);
        Assert.Contains(Lines("   boom", "  Failed to connect", "  Stack Trace:", "     at Sample.First()"), replay, StringComparison.Ordinal);
        Assert.Contains(Lines("  Failed Sample.Untimed", "  Error Message:", "   first"), replay, StringComparison.Ordinal);
        Assert.Contains(Lines("  Failed Sample.Untimed", "  Error Message:", "   second"), replay, StringComparison.Ordinal);
        Assert.Contains("  Failed Sample.Last [1 m 2 s]", replay, StringComparison.Ordinal);
        Assert.DoesNotContain("not a failure", replay, StringComparison.Ordinal);
        Assert.DoesNotContain("after the results", replay, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAsync_LimitsOneLargeFailureWithoutHidingTheNext()
    {
        var log = Passed(50_000)
            + Failure("Sample.Large(" + new string('a', 5_000) + ")", "message-start" + new string('m', 5_000) + "\n" + string.Concat(Enumerable.Repeat("more detail\n", 1_000)))
            + new string('\r', 2_000) + "\n"
            + Failure("Sample.Next", "boom") + Passed(50_000);

        var replay = await ReadAsync(log);

        Assert.Contains("[failed test results from the omitted text: 2]", replay, StringComparison.Ordinal);
        Assert.Contains("a [line truncated]" + Environment.NewLine + "  Error Message:" + Environment.NewLine + "   message-start", replay, StringComparison.Ordinal);
        Assert.Contains("  [failure detail truncated; see full log on disk]", replay, StringComparison.Ordinal);
        Assert.Contains(Lines("  Failed Sample.Next [12 ms]", "  Error Message:", "   boom"), replay, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAsync_StaysBoundedAndReportsFailuresBeyondTheBudgets()
    {
        var log = Passed(50_000)
            + string.Concat(Enumerable.Range(0, 1_000).Select(index => Failure($"Sample.Broken{index:D4}", new string('m', 900))))
            + Passed(50_000);

        var replay = await ReadAsync(log);

        Assert.Contains("[failed test results from the omitted text: 1000]", replay, StringComparison.Ordinal);
        Assert.Contains("[failed test results without detail because the replay limit was reached: ", replay, StringComparison.Ordinal);
        Assert.Contains("[additional failed test results not listed: ", replay, StringComparison.Ordinal);
        Assert.Contains("Sample.Broken0000", replay, StringComparison.Ordinal);
        Assert.DoesNotContain("Sample.Broken0999", replay, StringComparison.Ordinal);
        Assert.InRange(replay.Length, Replay.MaximumCharacters - 2_000, Replay.MaximumCharacters + 1_000);
    }

    private static async Task<string> ReadAsync(string log)
    {
        using var root = TestDirectory.Create();
        return await Replay.ReadAsync(root.WriteFile("dotnet-test.log", log), CancellationToken.None);
    }

    private static string Passed(int minimumCharacters)
    {
        var text = new StringBuilder();
        for (var index = 0; text.Length < minimumCharacters; index++)
        {
            text.Append("  Passed Sample.Passing").Append(index).Append(" [< 1 ms]\n");
        }

        return text.ToString();
    }

    private static string Failure(string name, string message, string duration = "12 ms") =>
        $"  Failed {name} [{duration}]\n  Error Message:\n   {message}\n  Stack Trace:\n     at {name}()\n\n";

    private static string Lines(params string[] lines) => string.Join(Environment.NewLine, lines);

    private static int Occurrences(string text, string value) => text.Split(value).Length - 1;
}
