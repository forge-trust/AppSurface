using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Verifies deadline rejection separately from retained owner-integrity failure latches.</summary>
/// <remarks>These tests exercise copied timing facts and the transition policy only; they create no native owner.</remarks>
public sealed class LinuxOwnerActivationDeadlineTests
{
    private const ulong AfterRuntime = 61_000_000;
    private static readonly TimeSpan JobRemainder = TimeSpan.FromSeconds(10);

    [Fact]
    public void WorkDeadlineRejectionLeavesCleanupAvailableInsideTheStopReserve()
    {
        var facts = Facts();
        var guard = new LinuxOwnerActivationFailureGuard();
        var workIdentityChecks = 0;

        Assert.Throws<EvidenceAdmissionException>(() => guard.RunRetainedRecheck(CancellationToken.None,
            duringCleanup: false, () => facts.RequireDeadline(AfterRuntime, JobRemainder),
            () => workIdentityChecks++));

        Assert.Equal(0, workIdentityChecks);
        Assert.False(guard.CleanupRejected);
        guard.RequireOpenForCleanup();

        var cleanupIdentityChecked = false;
        guard.RunRetainedRecheck(CancellationToken.None, duringCleanup: true,
            () => facts.RequireDeadline(AfterRuntime, JobRemainder, allowStopping: true),
            () => cleanupIdentityChecked = true);

        Assert.True(cleanupIdentityChecked);
        guard.RequireOpenForCleanup();
    }

    [Fact]
    public void DeadlineRejectionAfterIdentityChecksDoesNotLatchCleanupButIdentityFailureDoes()
    {
        var facts = Facts();
        var guard = new LinuxOwnerActivationFailureGuard();
        var deadlineChecks = 0;
        var identityChecks = 0;

        Assert.Throws<EvidenceAdmissionException>(() => guard.RunRetainedRecheck(CancellationToken.None,
            duringCleanup: false,
            () => facts.RequireDeadline(++deadlineChecks == 1 ? 56_000_000 : AfterRuntime, JobRemainder),
            () => identityChecks++));

        Assert.Equal(2, deadlineChecks);
        Assert.Equal(1, identityChecks);
        Assert.False(guard.CleanupRejected);
        guard.RequireOpenForCleanup();

        var failedGuard = new LinuxOwnerActivationFailureGuard();
        Assert.Throws<IOException>(() => failedGuard.RunRetainedRecheck(CancellationToken.None,
            duringCleanup: false, () => facts.RequireDeadline(56_000_000, JobRemainder),
            () => throw new IOException("Retained identity check failed.")));

        Assert.True(failedGuard.CleanupRejected);
        Assert.Throws<EvidenceAdmissionException>(failedGuard.RequireOpenForCleanup);
    }

    private static LinuxOwnerFacts Facts()
    {
        var runId = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var unitName = LinuxUnitName.Create(LinuxUnitRole.Owner, runId).Value;
        return new(new LinuxUnitProperties(unitName, "loaded", "active", "running", "/system.slice/" + unitName,
                123, 123, 0, 0, "0", "0", "exec", "control-group", false, 60_000_000, 5_000_000),
            "no", true, 9, 1_000_000, true, Array.Empty<LinuxOwnerCondition>(), LinuxOwnerFacts.BootstrapExecutable,
            Array.Empty<string>(), false, Array.Empty<string>(), Array.Empty<string>(), 0, 0);
    }
}
