namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Provides copied timing data for deadline and recovery tests without activating an owner.</summary>
internal static class LinuxOwnerDeadlineFixture
{
    /// <summary>Creates an owner with a five-second stop reserve after its runtime allowance.</summary>
    /// <param name="runtimeMicroseconds">The running allowance, one minute by default.</param>
    /// <returns>The owner facts and the exclusive work and cleanup deadlines in monotonic microseconds.</returns>
    internal static (LinuxOwnerFacts Facts, ulong RuntimeEnd, ulong StopEnd) Create(ulong runtimeMicroseconds = 60_000_000)
    {
        var runId = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var unitName = LinuxUnitName.Create(LinuxUnitRole.Owner, runId).Value;
        var unit = new LinuxUnitProperties(unitName, "loaded", "active", "running", "/system.slice/" + unitName,
            123, 123, 0, 0, "0", "0", "exec", "control-group", false, runtimeMicroseconds, 5_000_000);
        var facts = new LinuxOwnerFacts(unit, "no", true, 9, 1_000_000, true, Array.Empty<LinuxOwnerCondition>(),
            LinuxOwnerFacts.BootstrapExecutable, Array.Empty<string>(), false, Array.Empty<string>(), Array.Empty<string>(), 0, 0);
        var runtimeEnd = facts.ActiveSinceMicroseconds + unit.RuntimeMaxMicroseconds;
        return (facts, runtimeEnd, runtimeEnd + unit.TimeoutStopMicroseconds);
    }
}
