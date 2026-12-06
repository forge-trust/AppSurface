using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;

namespace ForgeTrust.AppSurface.Docs.Tests;

/// <summary>
/// Holds a harvest until the test releases it, even after cancellation has been observed.
/// </summary>
/// <param name="createDocuments">Creates the result after release. If omitted, the harvest returns no documents.</param>
internal sealed class HeldDocsHarvester(Func<IReadOnlyList<DocNode>>? createDocuments = null) : IDocHarvester
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _cancellationObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _callCount;

    /// <summary>Signals that the harvest has registered for cancellation and reached the hold point.</summary>
    internal Task Entered => _entered.Task;

    /// <summary>Signals cancellation independently of release and exit.</summary>
    internal Task CancellationObserved => _cancellationObserved.Task;

    /// <summary>Signals that the released harvest has reached the end of its held work.</summary>
    internal Task Exited => _exited.Task;

    /// <summary>Counts every invocation, including any unexpected extra harvest.</summary>
    internal int CallCount => Volatile.Read(ref _callCount);

    /// <summary>Allows the held harvest to observe cancellation or return its result.</summary>
    internal void Release() => _release.TrySetResult();

    /// <inheritdoc />
    public Task<IReadOnlyList<DocNode>> HarvestAsync(string rootPath, CancellationToken cancellationToken = default) =>
        HarvestAsync(cancellationToken);

    /// <summary>Runs the held part of a harvest when a test supplies its own call sequencing.</summary>
    internal async Task<IReadOnlyList<DocNode>> HarvestAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _callCount);
        using var registration = cancellationToken.Register(() => _cancellationObserved.TrySetResult());
        _entered.TrySetResult();
        try
        {
            await _release.Task;
            cancellationToken.ThrowIfCancellationRequested();
            return createDocuments?.Invoke() ?? [];
        }
        finally
        {
            _exited.TrySetResult();
        }
    }
}
