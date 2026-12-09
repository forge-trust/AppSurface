using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Creates direct Keycloak HTTP clients with optional exact leaf-certificate pinning.</summary>
internal static class KeycloakPinnedCertificate
{
    /// <summary>Creates a client that bypasses proxies and leaves redirects for the caller to inspect.</summary>
    /// <param name="pemPath">The expected leaf certificate PEM. Null or empty uses platform certificate validation.</param>
    /// <param name="timeout">The caller's per-request timeout.</param>
    /// <param name="useCookies">Whether the handler maintains cookies between requests.</param>
    /// <returns>A caller-owned client that disposes its handler.</returns>
    internal static HttpClient CreateHttpClient(string? pemPath, TimeSpan timeout, bool useCookies)
    {
        var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = useCookies };
        try
        {
            if (!string.IsNullOrEmpty(pemPath))
                Configure(handler, pemPath);

            return new HttpClient(handler) { Timeout = timeout };
        }
        catch
        {
            handler.Dispose();
            throw;
        }
    }

    /// <summary>Checks the hostname, inclusive UTC validity window, and exact SHA-256 leaf hash.</summary>
    private static void Configure(HttpClientHandler handler, string pemPath)
    {
        using var expected = X509Certificate2.CreateFromPem(File.ReadAllText(pemPath));
        var expectedHash = expected.GetCertHash(HashAlgorithmName.SHA256);
        handler.ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
            certificate is not null && (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0
            && DateTime.UtcNow >= certificate.NotBefore.ToUniversalTime() && DateTime.UtcNow <= certificate.NotAfter.ToUniversalTime()
            && CryptographicOperations.FixedTimeEquals(certificate.GetCertHash(HashAlgorithmName.SHA256), expectedHash);
    }
}
