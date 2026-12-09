using System.Diagnostics;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Runs a Dogfood child command with bounded output and optional peak-memory telemetry.</summary>
internal static class CoverageDogfoodCommand
{
    /// <summary>Maximum decoded characters each stream may produce for the command to succeed.</summary>
    internal const int MaximumOutputCharacters = 1024 * 1024;

    /// <summary>Observes the actual exit and drains both pipes under the caller's deadline.</summary>
    internal static async Task<Result> RunAsync(string workingDirectory, string executable,
        IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new(executable)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        foreach (var argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);

        process.Start();
        var output = new StringBuilder();
        var stdout = DrainAsync(process.StandardOutput, output, cancellationToken);
        var stderr = DrainAsync(process.StandardError, null, cancellationToken);
        long? peakWorkingSet = null;
        try
        {
            var exit = process.WaitForExitAsync(cancellationToken);
            while (!exit.IsCompleted)
            {
                // A reaped child may no longer have queryable resource telemetry.
                if (CoverageProcessTelemetry.TryGetPeakWorkingSet(process) is { } observed)
                    peakWorkingSet = Math.Max(peakWorkingSet ?? 0, observed);
                await Task.WhenAny(exit, Task.Delay(25, cancellationToken));
            }
            await exit;
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            throw;
        }

        var exceededLimits = await Task.WhenAll(stdout, stderr);
        return new Result(process.ExitCode, peakWorkingSet, output.ToString(), exceededLimits[0] || exceededLimits[1]);
    }

    private static async Task<bool> DrainAsync(StreamReader reader, StringBuilder? output, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var remaining = MaximumOutputCharacters;
        var exceededLimit = false;
        int count;
        // Keep draining after overflow so the child can exit and both pipes can settle.
        while ((count = await reader.ReadAsync(buffer, cancellationToken)) > 0)
        {
            var admitted = Math.Min(count, remaining);
            output?.Append(buffer, 0, admitted);
            remaining -= admitted;
            exceededLimit |= admitted != count;
        }
        return exceededLimit;
    }

    /// <summary>Records the child's real exit, optional telemetry, and bounded standard output.</summary>
    internal sealed record Result(int ExitCode, long? PeakWorkingSetBytes, string StandardOutput, bool OutputLimitExceeded)
    {
        /// <summary>Returns the trimmed output only after a successful exit within both stream limits.</summary>
        internal string RequireSuccessfulOutput()
        {
            if (OutputLimitExceeded)
                throw new InvalidDataException("The Dogfood command exceeded its output limit.");
            if (ExitCode != 0)
                throw new InvalidDataException();
            return StandardOutput.Trim();
        }
    }
}
