using Microsoft.Extensions.Internal;

namespace ForgeTrust.AppSurface.Docs.Tests;

/// <summary>
/// Keeps Memo and MemoryCache on the same manually advanced UTC clock during cache tests.
/// </summary>
/// <param name="initialTime">The starting instant for both clock interfaces.</param>
internal sealed class DocsTestCacheClock(DateTimeOffset initialTime) : TimeProvider, ISystemClock
{
    private long _ticks = initialTime.UtcTicks;

    /// <inheritdoc />
    public DateTimeOffset UtcNow => GetUtcNow();

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    /// <summary>Moves both clock interfaces forward by the specified duration.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The duration is negative.</exception>
    internal void Advance(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration));
        }

        Interlocked.Add(ref _ticks, duration.Ticks);
    }
}
