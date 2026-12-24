using System.Runtime.InteropServices;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Contracts;
using Microsoft.Win32.SafeHandles;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Exact N08/N09 cancellation phase data and private pidfd SIGINT delivery.</summary>
internal static partial class LinuxAllocationCancellation
{
    /// <summary>Linux SIGINT, recorded only after a successful pidfd signal.</summary>
    internal const int SigInt = 2;

    /// <summary>Returns the expected callback state, or null for cases without cancellation.</summary>
    internal static (EvidenceAllocationPhase Phase, EvidenceLinuxArtifactAllocationOperation Operation)?
        Checkpoint(string caseId) => caseId switch
        {
            "N08" => (EvidenceAllocationPhase.BeforeAllocation, EvidenceLinuxArtifactAllocationOperation.None),
            "N09" => (EvidenceAllocationPhase.BeforeActivation, EvidenceLinuxArtifactAllocationOperation.Completed),
            _ => null,
        };

    /// <summary>Returns the exact first line written by the worker, including the LF terminator.</summary>
    internal static string PhaseFrameText(string caseId)
    {
        ArgumentNullException.ThrowIfNull(caseId);
        var checkpoint = Checkpoint(caseId) ?? throw new ArgumentOutOfRangeException(nameof(caseId));
        return $$"""{"schema":"issue779-cancellation-phase-v1","case":"{{caseId}}","phase":"{{checkpoint.Phase}}","native_authority":false}""" + "\n";
    }

    /// <summary>Gets the original phase bytes expected in the live and joined stderr streams.</summary>
    internal static byte[] PhaseFrame(string caseId) => Encoding.ASCII.GetBytes(PhaseFrameText(caseId));

    /// <summary>Identifies settled cancellation after the worker has disposed its retained output.</summary>
    internal static string ClosedMarker(string caseId) => $"ASEVDOBS-CLOSED:{caseId}";

#if EVIDENCE_PRIVATE_N08 || EVIDENCE_PRIVATE_N09
    /// <summary>Sends SIGINT to the same live worker only after the original worker and owner checks.</summary>
    /// <remarks>Opens a pidfd after a live identity check, repeats worker/owner checks, and never falls back to kill(pid).</remarks>
    /// <returns>The signal number after the original kernel operation succeeded.</returns>
    internal static int Send(LinuxWorkerProcess worker, LinuxProcessIdentity identity,
        LinuxOwnerActivation owner, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(owner);
        token.ThrowIfCancellationRequested();

        var selected = worker.RequireWorker(token);
        RequireSameWorker(selected, identity, owner);
        owner.RequireActive(token);
        identity.Recheck(token);

        const int pidfdOpen = 434, pidfdSendSignal = 424; // Linux x64
        var descriptor = OpenPidFd(pidfdOpen, identity.Pid, 0);
        if (descriptor < 0) throw LinuxSystemdBackend.InvalidControl();
        using var pidfd = new SafeFileHandle((nint)descriptor, ownsHandle: true);

        token.ThrowIfCancellationRequested();
        owner.RequireActive(token);
        selected = worker.RequireWorker(token);
        RequireSameWorker(selected, identity, owner);
        identity.Recheck(token);
        token.ThrowIfCancellationRequested();

        if (SendPidFdSignal(pidfdSendSignal, pidfd, SigInt, 0, 0) != 0)
            throw LinuxSystemdBackend.InvalidControl();
        owner.RequireControlIdentity(token);
        return SigInt;
    }

    private static void RequireSameWorker(LinuxProcessIdentity selected, LinuxProcessIdentity identity,
        LinuxOwnerActivation owner)
    {
        if (!ReferenceEquals(selected, identity) || identity.Role != LinuxProcessSamplingRole.Worker
            || identity.Unit.Role != LinuxUnitRole.Worker || identity.Unit.RunId != owner.RunId)
            throw LinuxSystemdBackend.InvalidControl();
    }

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial long OpenPidFd(long number, long pid, long flags);

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial long SendPidFdSignal(long number, SafeFileHandle pidfd, long signal, nint info, long flags);
#endif
}

/// <summary>Matches one exact first frame from detached bytes observed by an existing output read.</summary>
/// <remarks>The original collector remains the only reader and owns the buffer until the read returns.</remarks>
internal sealed class LinuxCancellationPhaseMatcher
{
    private readonly byte[] _expected;
    private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _offset;

    /// <summary>Creates a matcher for one nonempty exact frame, including its terminator.</summary>
    internal LinuxCancellationPhaseMatcher(ReadOnlySpan<byte> expected)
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
