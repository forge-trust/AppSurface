using System.Net.Sockets;

namespace ForgeTrust.AppSurface.Evidence.Supervision;

/// <summary>Transfers fixed frames on the original checkpoint connection.</summary>
/// <remarks>The owner retains the socket and supplies its original endpoint and peer checks. A matched
/// frame alone grants no authority, completes no checkpoint, and establishes no worker settlement.</remarks>
internal static class LinuxCheckpointFrames
{
    /// <summary>Sends the complete notification, checking the connection before each socket operation.</summary>
    /// <param name="peer">The caller's original connected socket.</param>
    /// <param name="notification">The fixed notification bytes for this stage.</param>
    /// <param name="check">The owner's existing endpoint and peer validation.</param>
    /// <param name="token">The original exchange cancellation token.</param>
    /// <returns>Whether the entire notification was sent.</returns>
    internal static async ValueTask<bool> TrySendAsync(Socket peer, ReadOnlyMemory<byte> notification,
        Action check, CancellationToken token)
    {
        while (!notification.IsEmpty)
        {
            check();
            var count = await peer.SendAsync(notification, SocketFlags.None, token).ConfigureAwait(false);
            if (count <= 0) return false;
            notification = notification[count..];
        }
        return true;
    }

    /// <summary>Reads exactly one fixed reply and compares it byte for byte.</summary>
    /// <param name="peer">The caller's original connected socket.</param>
    /// <param name="expected">The exact reply bytes for this stage, including its terminator.</param>
    /// <param name="check">The owner's existing endpoint and peer validation.</param>
    /// <param name="token">The original exchange cancellation token.</param>
    /// <returns>Whether the complete reply matched.</returns>
    /// <remarks>Read one byte per checked operation. Leave any following bytes for their original stage.</remarks>
    internal static async ValueTask<bool> MatchesReplyAsync(Socket peer, ReadOnlyMemory<byte> expected,
        Action check, CancellationToken token)
    {
        var received = new byte[expected.Length];
        for (var offset = 0; offset < received.Length; offset++)
        {
            check();
            if (await peer.ReceiveAsync(received.AsMemory(offset, 1), SocketFlags.None, token).ConfigureAwait(false) != 1)
                return false;
        }
        return received.AsSpan().SequenceEqual(expected.Span);
    }
}
