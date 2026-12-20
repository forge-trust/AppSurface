using System.Text;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Reads Keycloak HTTP response bodies within a caller-supplied byte budget.</summary>
internal static class KeycloakResponseBody
{
    /// <summary>Maximum bytes used to inspect an authorization challenge.</summary>
    internal const int AuthorizationChallengeLimit = 16 * 1024;

    /// <summary>Reads UTF-8 evidence without buffering the entire HTTP response.</summary>
    /// <param name="content">The content of a response requested with header-only completion.</param>
    /// <param name="maxBytes">The maximum number of bytes to retain.</param>
    /// <param name="requireComplete">
    /// Use true for complete evidence such as JSON or login-form proof. Use false when the caller
    /// only inspects a prefix and must stop at the limit without probing for another byte.
    /// </param>
    /// <param name="cancellationToken">Cancellation for opening and reading the response stream.</param>
    /// <returns>
    /// The decoded body or prefix, or null if a complete read exceeds the budget, including by declared length.
    /// </returns>
    internal static async Task<string?> ReadAsync(HttpContent content, int maxBytes, bool requireComplete,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadBytesAsync(content, maxBytes, requireComplete, cancellationToken).ConfigureAwait(false);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes.Value.Span);
    }

    /// <summary>Reads bounded response bytes for callers that must validate the original encoding.</summary>
    /// <param name="content">The content of a response requested with header-only completion.</param>
    /// <param name="maxBytes">The maximum number of bytes to retain.</param>
    /// <param name="requireComplete">Whether to reject overflow instead of returning a prefix.</param>
    /// <param name="cancellationToken">Cancellation for opening and reading the response stream.</param>
    /// <returns>The bytes or prefix, or null if a complete read exceeds the budget.</returns>
    internal static async Task<ReadOnlyMemory<byte>?> ReadBytesAsync(HttpContent content, int maxBytes, bool requireComplete,
        CancellationToken cancellationToken)
    {
        if (requireComplete && content.Headers.ContentLength > maxBytes)
            return null;

        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var body = new MemoryStream();
        var buffer = new byte[4096];
        var readBudget = (long)maxBytes + (requireComplete ? 1 : 0);
        while (body.Length < readBudget)
        {
            var count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, readBudget - body.Length)),
                cancellationToken).ConfigureAwait(false);
            if (count == 0)
                break;
            if (count > maxBytes - body.Length)
                return null;

            body.Write(buffer, 0, count);
        }

        return body.GetBuffer().AsMemory(0, (int)body.Length);
    }
}
