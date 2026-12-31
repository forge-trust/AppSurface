namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Matches one exact first frame from detached bytes observed by an existing output read.</summary>
/// <remarks>The original collector remains the only reader and owns the buffer until the read returns.</remarks>
internal sealed class LinuxWorkerPhaseMatcher
{
    private readonly byte[] _expected;
    private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _offset;

    /// <summary>Creates a matcher for one nonempty exact frame, including its terminator.</summary>
    internal LinuxWorkerPhaseMatcher(ReadOnlySpan<byte> expected)
    {
        if (expected.IsEmpty) throw new ArgumentException("A phase frame is required.", nameof(expected));
        _expected = expected.ToArray();
    }

    /// <summary>Gets true only after the complete expected frame has been observed byte for byte.</summary>
    internal Task<bool> Completion => _completion.Task;

    /// <summary>Observes only the bytes returned by the original read and propagates its count or failure.</summary>
    /// <remarks>EOF, cancellation and read errors reject any incomplete frame. No additional read is started.</remarks>
    internal async ValueTask<int> ObserveReadAsync(ValueTask<int> read, ReadOnlyMemory<byte> buffer)
    {
        try
        {
            var count = await read.ConfigureAwait(false);
            if (count == 0) _completion.TrySetResult(false);
            else Observe(buffer.Span[..count]);
            return count;
        }
        catch
        {
            _completion.TrySetResult(false);
            throw;
        }
    }

    private void Observe(ReadOnlySpan<byte> bytes)
    {
        if (_completion.Task.IsCompleted) return;
        foreach (var value in bytes)
        {
            if (value != _expected[_offset])
            {
                _completion.TrySetResult(false);
                return;
            }
            if (++_offset == _expected.Length)
            {
                _completion.TrySetResult(true);
                return;
            }
        }
    }
}
