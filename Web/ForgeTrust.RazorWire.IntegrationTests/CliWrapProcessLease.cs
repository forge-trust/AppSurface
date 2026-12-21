using CliWrap;
using CliCommandResult = CliWrap.CommandResult;

namespace ForgeTrust.RazorWire.IntegrationTests;

/// <summary>Owns a CliWrap child process for the lifetime of an integration-test fixture.</summary>
/// <remarks>Disposal cancels the command and waits up to ten seconds for process-tree termination.</remarks>
internal sealed class CliWrapProcessLease : IAsyncDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly CommandTask<CliCommandResult> _commandTask;

    private CliWrapProcessLease(CliWrap.Command command)
    {
        _commandTask = command.ExecuteAsync(_cancellation.Token);
    }

    /// <summary>Gets the command result when the child process exits.</summary>
    public Task<CliCommandResult> Completion => _commandTask.Task;

    /// <summary>Gets whether disposal has requested cancellation of the child process.</summary>
    public bool IsCancellationRequested => _cancellation.IsCancellationRequested;

    /// <summary>Starts a command and returns its asynchronous lifetime lease.</summary>
    /// <param name="command">The configured command, including any output pipes and validation policy.</param>
    /// <returns>A lease that the caller must dispose after using the child process.</returns>
    public static CliWrapProcessLease Start(CliWrap.Command command)
    {
        return new CliWrapProcessLease(command);
    }

    /// <summary>Requests cancellation and waits for the child process to terminate.</summary>
    public async ValueTask DisposeAsync()
    {
        using var cancellation = _cancellation;
        using var commandTask = _commandTask;

        await cancellation.CancelAsync();

        try
        {
            await commandTask.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // CliWrap converts cancellation into process-tree termination for this test child process.
        }
        catch (TimeoutException)
        {
            // Best-effort fixture cleanup should not hide the original test failure.
        }
    }
}
