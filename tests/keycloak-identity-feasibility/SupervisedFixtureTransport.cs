using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

/// <summary>Creates the pinned loopback HTTP transport used by the supervised seed and web fixtures.</summary>
internal static class SupervisedFixtureTransport
{
    /// <summary>Creates a caller-owned client with no proxy or automatic redirects and a bounded response buffer.</summary>
    /// <remarks>The request authority governs TLS and request admission. The loopback port is the physical
    /// destination and can differ from the authority port in the public tunnel fixture.</remarks>
    /// <param name="authority">The allowed request host and port.</param>
    /// <param name="loopbackPort">The port to dial on IPv4 loopback.</param>
    /// <param name="certificatePem">The expected leaf certificate in PEM form.</param>
    /// <param name="targetRejection">The caller's safe diagnostic for a request to another authority.</param>
    internal static HttpClient CreateClient(Uri authority, int loopbackPort, string certificatePem, string targetRejection)
    {
        using var expectedCertificate = X509Certificate2.CreateFromPem(certificatePem);
        var certificatePin = expectedCertificate.GetCertHash(HashAlgorithmName.SHA256);
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (connection, cancellationToken) =>
            {
                if (!string.Equals(connection.DnsEndPoint.Host, authority.Host, StringComparison.OrdinalIgnoreCase)
                    || connection.DnsEndPoint.Port != authority.Port)
                    throw new IOException(targetRejection);

                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback, loopbackPort, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) => certificate is X509Certificate2 leaf
                    && (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0
                    && DateTime.UtcNow >= leaf.NotBefore.ToUniversalTime()
                    && DateTime.UtcNow <= leaf.NotAfter.ToUniversalTime()
                    && CryptographicOperations.FixedTimeEquals(
                        leaf.GetCertHash(HashAlgorithmName.SHA256), certificatePin)
            }
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = 1024 * 1024
        };
    }
}
