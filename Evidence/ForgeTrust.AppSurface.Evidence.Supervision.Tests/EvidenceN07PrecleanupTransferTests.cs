using System.IO.Pipes;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Observation.Qualification;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Exercises the closed precleanup frame transfer through an owned pipe and the root's original parser.</summary>
public sealed class EvidenceN07PrecleanupTransferTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task OriginalCollectorReceivesOneCompleteFrameAndEof()
    {
        var fault = CaptureAllocationFault();
        var expected = Assert.IsType<byte[]>(fault.Bytes);
        var observation = new SupervisionN07PrecleanupObservation();
        var collector = new SupervisionOutputCollector();
        collector.ObserveN07(observation);
        using var stdout = new MemoryStream();
        using var stderr = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        using var writer = new AnonymousPipeClientStream(PipeDirection.Out, stderr.ClientSafePipeHandle);
        using var deadline = new CancellationTokenSource(Guard);
        var collect = collector.CollectAsync(stdout, stderr, deadline.Token);
        var opens = 0;
        Stream OpenError()
        {
            opens++;
            return writer;
        }

        try
        {
            await fault.WriteBeforeRethrowAsync(OpenError, deadline.Token).WaitAsync(Guard);
            Assert.Equal(expected, await observation.Task.WaitAsync(Guard));
            await Assert.ThrowsAsync<InvalidOperationException>(() => fault.WriteBeforeRethrowAsync(OpenError, deadline.Token));
        }
        finally
        {
            writer.Dispose();
            await collect.WaitAsync(Guard);
        }

        var receipt = await collect;
        Assert.Equal(1, opens);
        Assert.True(receipt.Successful);
        Assert.True(receipt.Stderr.EndOfStream);
        Assert.Equal(expected.Length + 1, receipt.Stderr.ReceivedBytes);
        Assert.Equal((byte)'\n', receipt.Stderr.Prefix[^1]);
        Assert.False(observation.Failed);
    }

    [Fact]
    public async Task PartialWriteConsumesTheOnlyTransferClaim()
    {
        var fault = CaptureAllocationFault();
        using var stream = new InterruptedFrame();
        var opens = 0;
        Stream OpenError()
        {
            opens++;
            return stream;
        }

        await Assert.ThrowsAsync<IOException>(() => fault.WriteBeforeRethrowAsync(OpenError, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fault.WriteBeforeRethrowAsync(OpenError, default));
        Assert.Equal(1, opens);
        Assert.Equal(fault.Bytes, stream.ToArray()); // The interruption committed the prefix without the final line break.
    }

    private static EvidenceN07PrecleanupFault CaptureAllocationFault()
    {
        var fault = new EvidenceN07PrecleanupFault();
        fault.Capture(EvidenceLinuxArtifactAllocationOperation.CheckParentIdentity, new IOException("private allocation detail"));
        return fault;
    }

    private sealed class InterruptedFrame : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
        {
            await base.WriteAsync(bytes[..^1], token);
            throw new IOException("writer interrupted before the line break");
        }
    }
}
