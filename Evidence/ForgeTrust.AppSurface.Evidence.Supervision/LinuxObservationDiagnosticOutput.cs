namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Writes byte-oriented Observation diagnostics to an already owned output stream.</summary>
internal static class LinuxObservationDiagnosticOutput
{
    /// <summary>Appends one LF to the supplied record, leaving flushing and stream ownership to the caller.</summary>
    internal static async ValueTask WriteLineAsync(Stream output, ReadOnlyMemory<byte> record, CancellationToken token)
    {
        await output.WriteAsync(record, token).ConfigureAwait(false);
        await output.WriteAsync(new byte[] { (byte)'\n' }.AsMemory(), token).ConfigureAwait(false);
    }

    /// <summary>Writes and flushes one record with the original operation token. The caller still owns the stream.</summary>
    internal static async ValueTask WriteLineAndFlushAsync(Stream output, ReadOnlyMemory<byte> record, CancellationToken token)
    {
        await WriteLineAsync(output, record, token).ConfigureAwait(false);
        await output.FlushAsync(token).ConfigureAwait(false);
    }
}
