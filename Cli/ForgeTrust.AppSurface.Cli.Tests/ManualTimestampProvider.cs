namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Controls elapsed-time measurements while wall time and timer callbacks use the system clock.</summary>
internal sealed class ManualTimestampProvider : TimeProvider
{
    private long _timestamp;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

    /// <summary>Moves the timestamp forward by the elapsed time supplied by the test.</summary>
    public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _timestamp, elapsed.Ticks);
}
