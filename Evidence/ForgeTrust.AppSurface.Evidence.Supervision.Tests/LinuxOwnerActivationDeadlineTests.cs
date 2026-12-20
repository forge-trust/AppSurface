using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Verifies deadline rejection separately from retained owner-integrity failure latches.</summary>
/// <remarks>These tests exercise copied timing facts and the transition policy only; they create no native owner.</remarks>
public sealed class LinuxOwnerActivationDeadlineTests
{
    private static readonly TimeSpan JobRemainder = TimeSpan.FromSeconds(10);

    [Fact]
    public void WorkDeadlineRejectionLeavesCleanupAvailableInsideTheStopReserve()
    {
        var (facts, runtimeEnd, _) = LinuxOwnerDeadlineFixture.Create();
        var guard = new LinuxOwnerActivationFailureGuard();
        var workIdentityChecks = 0;

        Assert.Throws<EvidenceAdmissionException>(() => guard.RunRetainedRecheck(CancellationToken.None,
            duringCleanup: false, () => facts.RequireDeadline(runtimeEnd, JobRemainder),
            () => workIdentityChecks++));

        Assert.Equal(0, workIdentityChecks);
        Assert.False(guard.CleanupRejected);
        guard.RequireOpenForCleanup();

        var cleanupIdentityChecked = false;
        guard.RunRetainedRecheck(CancellationToken.None, duringCleanup: true,
            () => facts.RequireDeadline(runtimeEnd, JobRemainder, allowStopping: true),
            () => cleanupIdentityChecked = true);

        Assert.True(cleanupIdentityChecked);
        guard.RequireOpenForCleanup();
    }

    [Fact]
    public void CleanupCannotExtendTheOriginalOwnerLifetimeWhileIdentityChecksAreInFlight()
    {
        // N14: elapsed time includes the period when the owner cannot run.
        var (facts, runtimeEnd, stopEnd) = LinuxOwnerDeadlineFixture.Create(runtimeMicroseconds: 120_000_000);
        facts.RequireDeadline(runtimeEnd - 1, JobRemainder);
        Assert.Throws<EvidenceAdmissionException>(() => facts.RequireDeadline(runtimeEnd, JobRemainder));
        facts.RequireDeadline(runtimeEnd, JobRemainder, allowStopping: true);

        var now = stopEnd - 1;
        var guard = new LinuxOwnerActivationFailureGuard();
        Assert.Throws<EvidenceAdmissionException>(() => guard.RunRetainedRecheck(default, duringCleanup: true,
            () => facts.RequireDeadline(now, JobRemainder, allowStopping: true),
            () => now++));
        Assert.Equal(stopEnd, now);
        Assert.False(guard.CleanupRejected);
    }

    [Fact]
    public void DeadlineRejectionAfterIdentityChecksDoesNotLatchCleanupButIdentityFailureDoes()
    {
        var (facts, runtimeEnd, stopEnd) = LinuxOwnerDeadlineFixture.Create();
        var firstAllowed = stopEnd - (ulong)JobRemainder.TotalMicroseconds;
        var guard = new LinuxOwnerActivationFailureGuard();
        var deadlineChecks = 0;
        var identityChecks = 0;

        Assert.Throws<EvidenceAdmissionException>(() => guard.RunRetainedRecheck(CancellationToken.None,
            duringCleanup: false,
            () => facts.RequireDeadline(++deadlineChecks == 1 ? firstAllowed : runtimeEnd, JobRemainder),
            () => identityChecks++));

        Assert.Equal(2, deadlineChecks);
        Assert.Equal(1, identityChecks);
        Assert.False(guard.CleanupRejected);
        guard.RequireOpenForCleanup();

        var failedGuard = new LinuxOwnerActivationFailureGuard();
        Assert.Throws<IOException>(() => failedGuard.RunRetainedRecheck(CancellationToken.None,
            duringCleanup: false, () => facts.RequireDeadline(firstAllowed, JobRemainder),
            () => throw new IOException("Retained identity check failed.")));

        Assert.True(failedGuard.CleanupRejected);
        Assert.Throws<EvidenceAdmissionException>(failedGuard.RequireOpenForCleanup);
    }
}
