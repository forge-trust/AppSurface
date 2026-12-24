using System.Net;
using System.Security.Cryptography;
using ForgeTrust.AppSurface.Core.Embedded;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Streams one approved Alpine input into an absent file beneath a private caller-created directory.</summary>
/// <remarks>
/// The caller approves the canonical HTTPS URI and compares the returned hash with its approved digest. Since the
/// signature has no expected digest, this helper cannot classify a remote byte sequence as a digest mismatch.
/// Production uses platform TLS validation, no redirects, cookies, or decompression, and caller-bounded cancellation.
/// </remarks>
internal sealed class AlpineDownload : IDisposable
{
    private readonly HttpClient _client;

    /// <summary>Creates the fixed platform-TLS transport.</summary>
    internal AlpineDownload() : this(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None }) { }

    /// <summary>Creates a test transport and takes ownership of its handler.</summary>
    internal AlpineDownload(HttpMessageHandler handler)
    {
        _client = new HttpClient(handler ?? throw new ArgumentNullException(nameof(handler)), true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Fetches bounded bytes to an absent destination and returns their lowercase SHA-256.</summary>
    /// <param name="approvedUri">The caller-approved canonical HTTPS URI.</param>
    /// <param name="absentDestination">A file path beneath the caller-created private staging directory.</param>
    /// <param name="maxBytes">A positive maximum response size, capped by the temporary disk budget.</param>
    /// <param name="token">The caller's bounded cancellation token.</param>
    /// <remarks>Requires status 200, the exact final URI, no content encoding, nonempty content, and matching declared length when present. The caller compares the returned digest with its approved digest.</remarks>
    /// <exception cref="KeycloakSecurityException">Invalid URI/path, provenance change, unavailable response, or unsafe publication.</exception>
    /// <exception cref="OperationCanceledException">The supplied token was cancelled.</exception>
    internal async Task<string> FetchAsync(Uri approvedUri, string absentDestination, long maxBytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (maxBytes is <= 0 or > TemporaryDiskBudget.MaximumBytes) throw Failure(KeycloakFailureCode.Invalid);

        string? stage = null;
        using var budget = TemporaryDiskBudget.BeginInvocation();
        try
        {
            ArgumentNullException.ThrowIfNull(approvedUri);
            var exactUri = MaterialAcquisition.CanonicalExactUri(approvedUri);
            if (approvedUri.OriginalString != exactUri) throw Failure(KeycloakFailureCode.Invalid);
            var destination = Path.GetFullPath(absentDestination);
            var parent = Path.GetDirectoryName(destination) ?? throw Failure(KeycloakFailureCode.Invalid);
            if (!Directory.Exists(parent) || Path.GetFileName(destination).Length == 0 || File.Exists(destination) || Directory.Exists(destination)) throw Failure(KeycloakFailureCode.PublicationFailed);
            OciLayout.RequireNoLinks(destination);
            stage = PathUtils.PathUnder(parent, ".alpine-download-" + Guid.NewGuid().ToString("N") + ".tmp");
            using var request = new HttpRequestMessage(HttpMethod.Get, approvedUri);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri?.OriginalString != exactUri || (int)response.StatusCode is >= 300 and < 400) throw Failure(KeycloakFailureCode.ProvenanceRejected);
            if (response.StatusCode != HttpStatusCode.OK || response.Content is null || response.Content.Headers.ContentEncoding.Count != 0) throw Failure(KeycloakFailureCode.MaterialUnavailable);
            var declaredLength = response.Content.Headers.ContentLength;
            if (declaredLength is < 0 || declaredLength > maxBytes) throw Failure(KeycloakFailureCode.MaterialUnavailable);

            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            long length = 0;
            await using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (true)
                {
                    var read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
                    if (read == 0) break;
                    if (read > maxBytes - length) throw Failure(KeycloakFailureCode.MaterialUnavailable);
                    TemporaryDiskBudget.Account(read);
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    hash.AppendData(buffer, 0, read);
                    length += read;
                }
                if (length == 0 || declaredLength is long expected && expected != length) throw Failure(KeycloakFailureCode.MaterialUnavailable);
                output.Flush(flushToDisk: true);
            }

            token.ThrowIfCancellationRequested();
            OciLayout.RequireNoLinks(destination);
            if (File.Exists(destination) || Directory.Exists(destination)) throw Failure(KeycloakFailureCode.PublicationFailed);
            AtomicFilePublication.Publish(stage, destination);
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException or ArgumentException or MaterialAcquisitionException or InvalidDataException)
        {
            var code = error is MaterialAcquisitionException or ArgumentException or InvalidDataException ? KeycloakFailureCode.Invalid
                : error is UnauthorizedAccessException ? KeycloakFailureCode.PublicationFailed : KeycloakFailureCode.MaterialUnavailable;
            throw Failure(code);
        }
        finally
        {
            if (stage is not null) try { File.Delete(stage); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Disposes the HTTP client and owned handler.</summary>
    public void Dispose() => _client.Dispose();

    private static KeycloakSecurityException Failure(KeycloakFailureCode code) => KeycloakDiagnostics.Failure(code, KeycloakSafePhase.Acquisition,
        "alpine-download", KeycloakEffectState.None, "Check the canonical URI, response, byte ceiling, and absent private destination.");
}
