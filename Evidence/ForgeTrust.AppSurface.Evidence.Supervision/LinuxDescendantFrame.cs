using System.Globalization;
using System.Text;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Reads the one N12 output-holder announcement from the existing stderr pump.</summary>
/// <remarks>
/// A complete frame supplies only a candidate PID. The supervisor still checks the live process,
/// its unit and identity, and the entire joined stderr stream. No second reader competes for bytes.
/// </remarks>
internal sealed class LinuxDescendantFrame
{
    private const string Prefix = "ASEVDOBS-CHILD:";
    private readonly byte[] _frame = new byte[Prefix.Length + 10 + 1];
    private readonly TaskCompletionSource<uint> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _length;

    /// <summary>Gets the announced PID or zero for an incomplete, malformed or failed read.</summary>
    internal Task<uint> Completion => _completion.Task;

    /// <summary>Returns the fixed ASCII line (including LF) emitted by the private holder.</summary>
    internal static byte[] Encode(uint pid) =>
        Encoding.ASCII.GetBytes(Prefix + pid.ToString(CultureInfo.InvariantCulture) + "\n");

    /// <summary>Preserves the original read count, failure and cancellation while observing only returned bytes.</summary>
    internal async ValueTask<int> ObserveReadAsync(ValueTask<int> read, ReadOnlyMemory<byte> buffer)
    {
        try
        {
            var count = await read.ConfigureAwait(false);
            if (!_completion.Task.IsCompleted) Observe(buffer.Span[..count]);
            return count;
        }
        catch
        {
            _completion.TrySetResult(0);
            throw;
        }
    }

    private void Observe(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length > _frame.Length - _length)
        {
            _completion.TrySetResult(0);
            return;
        }
        bytes.CopyTo(_frame.AsSpan(_length));
        _length += bytes.Length;
        var line = _frame.AsSpan(0, _length);
        if (!line.Contains((byte)'\n') && _length < _frame.Length) return;
        uint pid = 0;
        var valid = line.Length > Prefix.Length + 1
            && uint.TryParse(line[Prefix.Length..^1], NumberStyles.None, CultureInfo.InvariantCulture, out pid)
            && pid is > 0 and <= int.MaxValue && line.SequenceEqual(Encode(pid));
        _completion.TrySetResult(valid ? pid : 0);
    }
}
