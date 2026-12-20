namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Checks stopped-unit job metadata before the group is inspected.</summary>
public sealed partial class LinuxWorkerUnitTests
{
    [Theory]
    [InlineData(42, "/org/freedesktop/systemd1/job/42")]
    [InlineData(0, "/org/freedesktop/systemd1/job/42")]
    [InlineData(0, null)]
    public async Task StoppedMainWithAnOutstandingOrInconsistentJobMustBeReadAgain(int jobId, string? jobPath)
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var stopped = StoppedWithNoPendingJob(recipe);
        var first = stopped with { JobId = checked((uint)jobId), JobPath = jobPath };

        await AssertGroupProbedOnlyAfterRetryAsync(recipe, first, stopped);
    }

    [Fact]
    public async Task StoppedMainWithoutTypedJobDataStillRequiresTheOriginalPidAndGroup()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var stopped = Stopped(Running(recipe));
        var wrongPid = stopped with { ExecMainPid = stopped.ExecMainPid + 1 };

        await AssertGroupProbedOnlyAfterRetryAsync(recipe, wrongPid, stopped);
    }

    private static async Task AssertGroupProbedOnlyAfterRetryAsync(
        LinuxWorkerUnit recipe, LinuxUnitProperties first, LinuxUnitProperties stopped)
    {
        var reads = 0;
        var groups = 0;

        await LinuxWorkerProcess.WaitForStoppedUnitAndGroupAsync(recipe, stopped.ExecMainPid, _ =>
        {
            reads++;
            return Task.FromResult(reads == 1 ? first : stopped);
        }, _ =>
        {
            Assert.Equal(2, reads);
            groups++;
            return AbsentGroup;
        }, default).WaitAsync(TestGuard);

        Assert.Equal(2, reads);
        Assert.Equal(1, groups);
    }
}
