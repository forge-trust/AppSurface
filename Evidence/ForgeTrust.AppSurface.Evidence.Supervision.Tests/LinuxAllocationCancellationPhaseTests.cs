using System.Text;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Detached frame checks without signal or process authority.</summary>
public sealed class LinuxAllocationCancellationPhaseTests
{
    [Theory]
    [InlineData("N08", "BeforeAllocation")]
    [InlineData("N09", "BeforeActivation")]
    public void PhaseFrameReturnsTheExactFirstLineIncludingLf(string caseId, string phase)
    {
        var expected = Encoding.ASCII.GetBytes(
            "{\"schema\":\"issue779-cancellation-phase-v1\",\"case\":\"" + caseId
            + "\",\"phase\":\"" + phase + "\",\"native_authority\":false}\n");

        Assert.Equal(expected, LinuxAllocationCancellation.PhaseFrame(caseId));
    }

    [Fact]
    public async Task MatcherAcceptsTheExactFrameAcrossReadBoundaries()
    {
        var expected = LinuxAllocationCancellation.PhaseFrame("N08");
        var matcher = new LinuxCancellationPhaseMatcher(expected);
        Assert.Equal(11, await matcher.ObserveReadAsync(ValueTask.FromResult(11), expected));

        Assert.False(matcher.Completion.IsCompleted);

        await matcher.ObserveReadAsync(ValueTask.FromResult(expected.Length - 11), expected.AsMemory(11));
        await AssertSettledAsync(matcher, matched: true);
        Assert.Equal(0, await matcher.ObserveReadAsync(ValueTask.FromResult(0), expected));

        await AssertSettledAsync(matcher, matched: true);
    }

    [Fact]
    public async Task MatcherRejectsMalformedFirstFrameAndIgnoresLaterBytes()
    {
        var expected = LinuxAllocationCancellation.PhaseFrame("N09");
        var matcher = new LinuxCancellationPhaseMatcher(expected);
        var malformed = expected.ToArray();
        malformed[10] ^= 1;
        await matcher.ObserveReadAsync(ValueTask.FromResult(malformed.Length), malformed);
        await AssertSettledAsync(matcher, matched: false);
        await matcher.ObserveReadAsync(ValueTask.FromResult(expected.Length), expected);

        await AssertSettledAsync(matcher, matched: false);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(13)]
    public async Task MatcherRejectsEofBeforeTheCompleteFrame(int prefixLength)
    {
        var expected = LinuxAllocationCancellation.PhaseFrame("N08");
        var matcher = new LinuxCancellationPhaseMatcher(expected);
        await matcher.ObserveReadAsync(ValueTask.FromResult(prefixLength), expected);
        Assert.Equal(0, await matcher.ObserveReadAsync(ValueTask.FromResult(0), expected));

        await AssertSettledAsync(matcher, matched: false);
    }

    [Fact]
    public async Task MatcherRequiresTheFrameLfBeforeReportingSuccess()
    {
        var expected = LinuxAllocationCancellation.PhaseFrame("N09");
        var matcher = new LinuxCancellationPhaseMatcher(expected);
        await matcher.ObserveReadAsync(ValueTask.FromResult(expected.Length - 1), expected);

        Assert.False(matcher.Completion.IsCompleted);
        Assert.Equal(0, await matcher.ObserveReadAsync(ValueTask.FromResult(0), expected));

        await AssertSettledAsync(matcher, matched: false);
    }

    [Fact]
    public async Task ReadFailureIsPreservedAndRejectsAnIncompleteFrame()
    {
        var expected = LinuxAllocationCancellation.PhaseFrame("N08");
        var matcher = new LinuxCancellationPhaseMatcher(expected);
        var failure = new IOException("Read failed.");

        var error = await Assert.ThrowsAsync<IOException>(() =>
            matcher.ObserveReadAsync(ValueTask.FromException<int>(failure), expected).AsTask());

        Assert.Same(failure, error);
        await AssertSettledAsync(matcher, matched: false);
    }

    [Fact]
    public async Task CancelledReadRejectsAnIncompleteFrameWithoutSynthesizingEof()
    {
        var expected = LinuxAllocationCancellation.PhaseFrame("N09");
        var matcher = new LinuxCancellationPhaseMatcher(expected);
        var token = new CancellationToken(canceled: true);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            matcher.ObserveReadAsync(ValueTask.FromCanceled<int>(token), expected).AsTask());

        Assert.Equal(token, error.CancellationToken);
        await AssertSettledAsync(matcher, matched: false);
    }

    [Fact]
    public void MatcherRequiresANonemptyFrame() =>
        Assert.Throws<ArgumentException>(() => new LinuxCancellationPhaseMatcher([]));

    [Fact]
    public void PhaseFrameRejectsUnknownCases()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => LinuxAllocationCancellation.PhaseFrame("N07"));
        Assert.Throws<ArgumentNullException>(() => LinuxAllocationCancellation.PhaseFrame(null!));
    }

    private static async Task AssertSettledAsync(LinuxCancellationPhaseMatcher matcher, bool matched)
    {
        Assert.True(matcher.Completion.IsCompletedSuccessfully);
        Assert.Equal(matched, await matcher.Completion);
    }
}
