using System.Net;
using System.Security.Cryptography;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

/// <summary>Scripted responses test protocol controls without contacting a mirror or establishing TLS trust.</summary>
public sealed class AlpineDownloadTests
{
    private static readonly Uri ApprovedUri = new("https://repo.example.test/alpine/pkg.apk");

    /// <summary>Reject invalid bounds and a noncanonical or unavailable destination before issuing any request.</summary>
    [Fact]
    public async Task InvalidRequestCannotReachTransport()
    {
        using var root = new TempDirectory();
        using var unused = new AlpineDownload(new Handler((_, _) => throw new InvalidOperationException("unexpected request")));
        var destination = TestPathUtils.PathUnder(root.Path, "new");
        foreach (var limit in new[] { 0L, TemporaryDiskBudget.MaximumBytes + 1 })
            Assert.Equal(KeycloakFailureCode.Invalid, (await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
                unused.FetchAsync(ApprovedUri, destination, limit, default))).Code);
        foreach (var uri in new[] { new Uri("http://repo.example.test/pkg.apk"), new Uri("https://REPO.example.test/pkg.apk") })
            Assert.Equal(KeycloakFailureCode.Invalid, (await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
                unused.FetchAsync(uri, destination, 8, default))).Code);
        foreach (var path in new[] { root.Path, TestPathUtils.PathUnder(destination, "nested") })
            Assert.Equal(KeycloakFailureCode.PublicationFailed, (await Assert.ThrowsAsync<KeycloakSecurityException>(() =>
                unused.FetchAsync(ApprovedUri, path, 8, default))).Code);
        Assert.Empty(Directory.EnumerateFileSystemEntries(root.Path));
    }

    [Fact]
    public async Task FetchPublishesOnlyCompleteBytesWithTheirDigest()
    {
        using var root = new TempDirectory();
        var destination = TestPathUtils.PathUnder(root.Path, "pkg.apk");
        var bytes = new byte[] { 1, 2, 3, 4 };
        using var download = new AlpineDownload(new Handler((request, _) => Response(request, HttpStatusCode.OK, new ByteArrayContent(bytes))));

        var digest = await download.FetchAsync(ApprovedUri, destination, bytes.Length, default);

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), digest);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(destination));
        Assert.Empty(Directory.EnumerateFileSystemEntries(root.Path, ".alpine-download-*.tmp"));
    }

    [Fact]
    public async Task FetchRejectsRedirectsAndChangedFinalUri()
    {
        using var root = new TempDirectory();
        var redirect = new AlpineDownload(new Handler((request, _) => Response(request, HttpStatusCode.Redirect, new ByteArrayContent([1]), new Uri("https://other.example.test/pkg"))));
        using (redirect)
        {
            var error = await Assert.ThrowsAsync<KeycloakSecurityException>(() => redirect.FetchAsync(ApprovedUri, TestPathUtils.PathUnder(root.Path, "redirect"), 8, default));
            Assert.Equal(KeycloakFailureCode.ProvenanceRejected, error.Code);
        }

        using var changed = new AlpineDownload(new Handler((request, _) =>
        {
            request.RequestUri = new Uri("https://other.example.test/pkg");
            return Response(request, HttpStatusCode.OK, new ByteArrayContent([1]));
        }));
        var changedError = await Assert.ThrowsAsync<KeycloakSecurityException>(() => changed.FetchAsync(ApprovedUri, TestPathUtils.PathUnder(root.Path, "changed"), 8, default));
        Assert.Equal(KeycloakFailureCode.ProvenanceRejected, changedError.Code);
    }

    [Fact]
    public async Task FetchRejectsFailedEncodedTruncatedAndEmptyResponses()
    {
        using var root = new TempDirectory();
        var encoded = new ByteArrayContent([1]);
        encoded.Headers.ContentEncoding.Add("gzip");
        var tooLong = new ByteArrayContent([1]);
        tooLong.Headers.ContentLength = 2;
        foreach (var (status, content) in new[]
        {
            (HttpStatusCode.ServiceUnavailable, new ByteArrayContent([1])),
            (HttpStatusCode.OK, encoded),
            (HttpStatusCode.OK, new ByteArrayContent(new byte[9])),
            (HttpStatusCode.OK, tooLong),
            (HttpStatusCode.OK, new ByteArrayContent([]))
        })
        {
            using var download = new AlpineDownload(new Handler((request, _) => Response(request, status, content)));
            var destination = TestPathUtils.PathUnder(root.Path, Guid.NewGuid().ToString("N"));
            var error = await Assert.ThrowsAsync<KeycloakSecurityException>(() => download.FetchAsync(ApprovedUri, destination, 8, default));
            Assert.Equal(KeycloakFailureCode.MaterialUnavailable, error.Code);
            Assert.False(File.Exists(destination));
        }
    }

    [Fact]
    public async Task FetchEnforcesStreamCeilingAndHonorsCancellation()
    {
        using var root = new TempDirectory();
        using var oversized = new AlpineDownload(new Handler((request, _) => Response(request, HttpStatusCode.OK, new UnknownLengthContent(new byte[9]))));
        var tooLarge = await Assert.ThrowsAsync<KeycloakSecurityException>(() => oversized.FetchAsync(ApprovedUri, TestPathUtils.PathUnder(root.Path, "large"), 8, default));
        Assert.Equal(KeycloakFailureCode.MaterialUnavailable, tooLarge.Code);

        using var failed = new AlpineDownload(new Handler((_, _) => throw new HttpRequestException()));
        var unavailable = await Assert.ThrowsAsync<KeycloakSecurityException>(() => failed.FetchAsync(ApprovedUri, TestPathUtils.PathUnder(root.Path, "failed"), 8, default));
        Assert.Equal(KeycloakFailureCode.MaterialUnavailable, unavailable.Code);

        using var cancelledSource = new CancellationTokenSource();
        cancelledSource.Cancel();
        using var cancelled = new AlpineDownload(new Handler((_, _) => throw new InvalidOperationException("must not send")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.FetchAsync(ApprovedUri, TestPathUtils.PathUnder(root.Path, "cancelled"), 8, cancelledSource.Token));
    }

    [Fact]
    public async Task FetchPreservesExistingAndRacingDestinations()
    {
        using var root = new TempDirectory();
        var existing = TestPathUtils.PathUnder(root.Path, "existing");
        await File.WriteAllTextAsync(existing, "prior");
        using var unused = new AlpineDownload(new Handler((_, _) => throw new InvalidOperationException("existing destination must stop before transport")));
        var existingError = await Assert.ThrowsAsync<KeycloakSecurityException>(() => unused.FetchAsync(ApprovedUri, existing, 8, default));
        Assert.Equal(KeycloakFailureCode.PublicationFailed, existingError.Code);
        Assert.Equal("prior", await File.ReadAllTextAsync(existing));

        var raced = TestPathUtils.PathUnder(root.Path, "raced");
        using var winner = new AlpineDownload(new Handler((request, _) =>
        {
            File.WriteAllText(raced, "winner");
            return Response(request, HttpStatusCode.OK, new ByteArrayContent([1]));
        }));
        var raceError = await Assert.ThrowsAsync<KeycloakSecurityException>(() => winner.FetchAsync(ApprovedUri, raced, 8, default));
        Assert.Equal(KeycloakFailureCode.PublicationFailed, raceError.Code);
        Assert.Equal("winner", await File.ReadAllTextAsync(raced));
    }

    private static HttpResponseMessage Response(HttpRequestMessage request, HttpStatusCode status, HttpContent content, Uri? location = null)
    {
        var response = new HttpResponseMessage(status) { RequestMessage = request, Content = content };
        if (location is not null) response.Headers.Location = location;
        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request, cancellationToken));
    }

    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    private sealed class TempDirectory : IDisposable
    {
        internal string Path { get; } = TestPathUtils.PathUnder(KeycloakSecurity.PrivateTemporaryRoot(), "alpine-download-tests-" + Guid.NewGuid().ToString("N"));
        internal TempDirectory()
        {
            Directory.CreateDirectory(Path);
        }
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
