namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Owns the fixed 30-second budget for one supervised shutdown or recovery attempt.</summary>
/// <remarks>Reuse this instance across stop, verification, and cleanup to keep them on the original deadline.</remarks>
internal sealed class SupervisedKeycloakStopDeadline : IDisposable
{
    private static readonly TimeSpan StopBound = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _timeProvider;
    private readonly long _startedAt;
    private readonly CancellationTokenSource _timer;
    private readonly CancellationTokenSource? _linkedCancellation;

    /// <summary>Starts measuring elapsed time and schedules cancellation against that same start time.</summary>
    /// <param name="cancellationToken">An optional recovery caller's cancellation token.</param>
    /// <param name="timeProvider">The clock and timer source. The system provider is used by default.</param>
    internal SupervisedKeycloakStopDeadline(CancellationToken cancellationToken = default, TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _startedAt = _timeProvider.GetTimestamp();
        var remaining = StopBound - Elapsed;
        _timer = new CancellationTokenSource(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, _timeProvider);
        if (cancellationToken.CanBeCanceled)
            _linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _timer.Token);
    }

    /// <summary>Cancels asynchronous work at the deadline or when the linked recovery caller cancels.</summary>
    internal CancellationToken Token => (_linkedCancellation ?? _timer).Token;

    /// <summary>Returns monotonic elapsed time since this attempt began.</summary>
    internal TimeSpan Elapsed => _timeProvider.GetElapsedTime(_startedAt);

    /// <summary>Rejects cancellation or elapsed expiry, including when a timer callback is delayed.</summary>
    internal void ThrowIfExpired()
    {
        Token.ThrowIfCancellationRequested();
        if (Elapsed >= StopBound) throw new TimeoutException();
    }

    /// <summary>Releases the stop timer and any recovery caller registration.</summary>
    public void Dispose()
    {
        _linkedCancellation?.Dispose();
        _timer.Dispose();
    }
}
