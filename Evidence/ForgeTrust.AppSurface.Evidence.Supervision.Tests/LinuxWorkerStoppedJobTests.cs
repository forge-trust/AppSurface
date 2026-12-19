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
        var stopped = Stopped(Running(recipe)) with { JobId = 0, JobPath = "/" };
        var reads = 0;
        var groupReads = 0;

        await LinuxWorkerProcess.WaitForStoppedUnitAndGroupAsync(recipe, stopped.ExecMainPid, _ =>
        {
            reads++;
            return Task.FromResult(reads == 1 ? stopped with { JobId = checked((uint)jobId), JobPath = jobPath } : stopped);
        }, _ =>
        {
            Assert.Equal(2, reads);
            groupReads++;
            return new(false, null, null, null, null, null);
        }, default).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, reads);
        Assert.Equal(1, groupReads);
    }

    [Fact]
    public async Task StoppedMainWithoutTypedJobDataStillRequiresTheOriginalPidAndGroup()
    {
        using var output = BorrowedOutput();
        using var error = BorrowedError();
        var recipe = Create(output, error);
        var stopped = Stopped(Running(recipe));
        var reads = 0;
        var groups = 0;

        await LinuxWorkerProcess.WaitForStoppedUnitAndGroupAsync(recipe, stopped.ExecMainPid, _ =>
        {
            reads++;
            return Task.FromResult(reads == 1 ? stopped with { ExecMainPid = stopped.ExecMainPid + 1 } : stopped);
        }, _ =>
        {
            Assert.Equal(2, reads);
            groups++;
            return new(false, null, null, null, null, null);
        }, default).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, reads);
        Assert.Equal(1, groups);
    }
}
