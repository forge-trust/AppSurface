namespace ForgeTrust.RazorWire.Cli.Tests;

public sealed class ResolvedExportSourceTests
{
    [Fact]
    public async Task WaitForExitAsync_Should_Complete_When_Owned_Process_Exits()
    {
        var process = new FakeTargetAppProcess();
        var source = new ResolvedExportSource("http://127.0.0.1:51234", process);

        var wait = source.WaitForExitAsync();
        process.TriggerExit();

        await wait.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task WaitForExitAsync_Should_Observe_Cancellation_Without_Disposing_Process()
    {
        var process = new FakeTargetAppProcess();
        var source = new ResolvedExportSource("http://127.0.0.1:51234", process);
        using var cancellation = new CancellationTokenSource();

        var wait = source.WaitForExitAsync(cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.False(process.Disposed);
    }

    [Fact]
    public async Task WaitForExitAsync_Should_Complete_For_An_AlreadyExited_Process()
    {
        var process = new FakeTargetAppProcess();
        process.TriggerExit();
        var source = new ResolvedExportSource("http://127.0.0.1:51234", process);

        Assert.True(source.HasExited);
        await source.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task WaitForExitAsync_Should_Reject_An_Existing_Url_With_No_Owned_Process()
    {
        var source = new ResolvedExportSource("http://127.0.0.1:51234", null);

        Assert.True(source.HasExited);
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.WaitForExitAsync());
    }
}
