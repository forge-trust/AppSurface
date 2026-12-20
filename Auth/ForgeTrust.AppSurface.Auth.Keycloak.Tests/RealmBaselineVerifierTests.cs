using System.Net;
using System.Text;
using ForgeTrust.AppSurface.Auth.Keycloak;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

public sealed class RealmBaselineVerifierTests
{
    private const string BaselineAuthority = "https://localhost:8443/realms/sample";
    private static readonly Uri BaseAddress = new(BaselineAuthority);

    [Theory]
    [InlineData("missing")]
    [InlineData("false")]
    public async Task RealmBaselineRequiresVerifiedSeededUserEmail(string verificationState)
    {
        var directory = TestPathUtils.PathUnder(System.IO.Path.GetTempPath(), "issue888-baseline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(TestPathUtils.PathUnder(directory, "sample-realm.json"), BaselineImport(verificationState));
            var handler = BaselineRedirectHandler();
            using var client = new HttpClient(handler);

            var error = await Assert.ThrowsAsync<RealmBaselineException>(() => RealmBaselineVerifier.CheckOnceAsync(
                client,
                BaselineDesired(directory),
                File.ReadAllText,
                CancellationToken.None));

            Assert.Equal("ASKEYC005", error.Code);
            Assert.Contains("verified local profile email", error.SafeMessage, StringComparison.Ordinal);
            Assert.Single(handler.Requests);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("application")]
    public async Task RealmBaselineAcceptsVerifiedUserAndRedirectedAuthorizationChallenge(string? expectedTheme)
    {
        var directory = TestPathUtils.PathUnder(System.IO.Path.GetTempPath(), "issue888-baseline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(TestPathUtils.PathUnder(directory, "sample-realm.json"), BaselineImport("true"));
            var handler = BaselineRedirectHandler();
            using var client = new HttpClient(handler);

            await RealmBaselineVerifier.CheckOnceAsync(
                client,
                BaselineDesired(directory) with { LoginThemeName = expectedTheme },
                File.ReadAllText,
                CancellationToken.None);

            Assert.Equal(2, handler.Requests.Count);
            var authorizationRequest = Assert.Single(handler.Requests, request => request.PathAndQuery.StartsWith(
                "/realms/sample/protocol/openid-connect/auth?", StringComparison.Ordinal));
            var query = authorizationRequest.PathAndQuery.Split('?', 2)[1]
                .Split('&')
                .Select(part => part.Split('=', 2))
                .ToDictionary(pair => Uri.UnescapeDataString(pair[0]), pair => Uri.UnescapeDataString(pair[1]), StringComparer.Ordinal);
            Assert.Equal("web-app", query["client_id"]);
            Assert.Equal("http://localhost:5055/callback", query["redirect_uri"]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("other-theme", "local-user", "expected login theme")]
    [InlineData("application", "missing-user", "does not contain seeded user 'missing-user'")]
    public async Task RealmBaselineRejectsMismatchedThemeOrSeededUser(string expectedTheme, string expectedUser, string diagnostic)
    {
        var directory = TestPathUtils.PathUnder(System.IO.Path.GetTempPath(), "issue888-baseline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(TestPathUtils.PathUnder(directory, "sample-realm.json"), BaselineImport("true"));
            var handler = BaselineRedirectHandler();
            using var client = new HttpClient(handler);
            var desired = BaselineDesired(directory) with { LoginThemeName = expectedTheme, SeededUserNames = [expectedUser] };

            var error = await Assert.ThrowsAsync<RealmBaselineException>(() => RealmBaselineVerifier.CheckOnceAsync(
                client, desired, File.ReadAllText, CancellationToken.None));

            Assert.Equal("ASKEYC005", error.Code);
            Assert.Contains(diagnostic, error.SafeMessage, StringComparison.Ordinal);
            Assert.Single(handler.Requests);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RealmBaselineRejectsBlankImportDirectoryAfterMetadataCheck()
    {
        var handler = BaselineRedirectHandler();
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => RealmBaselineVerifier.CheckOnceAsync(
            client,
            BaselineDesired(" "),
            _ => throw new InvalidOperationException("The import reader must not be called."),
            CancellationToken.None));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RealmBaselineRejectsBackslashInUnixRealmImportFileName()
    {
        if (OperatingSystem.IsWindows()) return;

        var handler = BaselineRedirectHandler();
        using var client = new HttpClient(handler);

        var error = await Assert.ThrowsAsync<ArgumentException>(() => RealmBaselineVerifier.CheckOnceAsync(
            client,
            BaselineDesired("unused") with { Realm = "bad\\realm" },
            _ => throw new InvalidOperationException("The import reader must not be called."),
            CancellationToken.None));

        Assert.Equal("realm", error.ParamName);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RealmBaselineTransportFailureUsesUnknownPortForInvalidAuthority()
    {
        var handler = new ScriptedHandler((_, _) => throw new HttpRequestException("synthetic transport failure"));
        using var client = new HttpClient(handler) { BaseAddress = BaseAddress };

        var error = await Assert.ThrowsAsync<RealmBaselineException>(() => RealmBaselineVerifier.CheckOnceAsync(
            client,
            BaselineDesired("unused") with { Authority = string.Empty },
            _ => throw new InvalidOperationException("The import reader must not be called."),
            CancellationToken.None));

        Assert.Equal("ASKEYC003", error.Code);
        Assert.Contains("port unknown", error.SafeMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"secret-marker\":")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"secret-marker\"")]
    [InlineData("42")]
    public async Task RealmBaselineRejectsInvalidDiscoveryDocumentWithSafeDiagnostic(string json)
    {
        var handler = new ScriptedHandler((_, _) => Json(HttpStatusCode.OK, json));
        using var client = new HttpClient(handler);

        var error = await Assert.ThrowsAsync<RealmBaselineException>(() => RealmBaselineVerifier.CheckOnceAsync(
            client, BaselineDesired("unused"),
            _ => throw new InvalidOperationException("The import reader must not be called."),
            CancellationToken.None));

        Assert.Equal("ASKEYC004", error.Code);
        Assert.Contains("discovery response", error.SafeMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-marker", error.SafeMessage, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RealmBaselinePreservesDiscoveryIssuerAndHttpDiagnostics()
    {
        var issuerHandler = new ScriptedHandler((_, _) => Json(HttpStatusCode.OK, "{\"issuer\":\"https://other.example\"}"));
        using var issuerClient = new HttpClient(issuerHandler);
        var issuerError = await Assert.ThrowsAsync<RealmBaselineException>(() => RealmBaselineVerifier.CheckOnceAsync(
            issuerClient, BaselineDesired("unused"), File.ReadAllText, CancellationToken.None));
        Assert.Equal("ASKEYC004", issuerError.Code);
        Assert.Contains("issuer does not match", issuerError.SafeMessage, StringComparison.Ordinal);

        var httpHandler = new ScriptedHandler((_, _) => Json(HttpStatusCode.ServiceUnavailable, "secret-marker"));
        using var httpClient = new HttpClient(httpHandler);
        var httpError = await Assert.ThrowsAsync<RealmBaselineException>(() => RealmBaselineVerifier.CheckOnceAsync(
            httpClient, BaselineDesired("unused"), File.ReadAllText, CancellationToken.None));
        Assert.Equal("ASKEYC003", httpError.Code);
        Assert.Contains("HTTP 503", httpError.SafeMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-marker", httpError.SafeMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealmBaselinePropagatesDiscoveryCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var client = new HttpClient(new ScriptedHandler((_, _) =>
            throw new InvalidOperationException("A canceled request must not reach the fixture response.")));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RealmBaselineVerifier.CheckOnceAsync(
            client, BaselineDesired("unused"), File.ReadAllText, cancellation.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrefixReadStopsAtBudgetEvenWhenDeclaredLengthExceedsIt(bool declareLength)
    {
        const int limit = 8;
        using var stream = new ObservedReadStream(Encoding.UTF8.GetBytes("abcdefghijk"), stopAfter: limit);
        using var content = new StreamContent(stream);
        if (declareLength) content.Headers.ContentLength = 11;

        var result = await KeycloakResponseBody.ReadAsync(content, limit, requireComplete: false, CancellationToken.None);

        Assert.Equal("abcdefgh", result);
        Assert.Equal(limit, stream.BytesRead);
    }

    [Theory]
    [InlineData(7, false)]
    [InlineData(8, false)]
    [InlineData(9, false)]
    [InlineData(7, true)]
    [InlineData(8, true)]
    [InlineData(9, true)]
    public async Task CompleteReadRejectsOverflowAndAcceptsExactBudget(int size, bool declareLength)
    {
        const int limit = 8;
        using var stream = new ObservedReadStream(Encoding.UTF8.GetBytes(new string('a', size)));
        using var content = new StreamContent(stream);
        if (declareLength) content.Headers.ContentLength = size;

        var result = await KeycloakResponseBody.ReadAsync(content, limit, requireComplete: true, CancellationToken.None);

        Assert.Equal(size <= limit ? new string('a', size) : null, result);
        Assert.Equal(declareLength && size > limit ? 0 : size, stream.BytesRead);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task DiscoveryEnforcesByteLimit(bool stricterClientLimit, bool overflow, bool declareLength)
    {
        var limit = stricterClientLimit ? 128 : 1024 * 1024;
        var metadata = "{\"issuer\":\"" + BaselineAuthority + "\"}";
        var bytes = Encoding.UTF8.GetBytes(metadata.PadRight(limit + (overflow ? 1 : 0)));
        using var stream = new ObservedReadStream(bytes);
        var handler = new ScriptedHandler((_, requestNumber) =>
        {
            if (requestNumber == 1)
            {
                var content = new StreamContent(stream);
                if (declareLength) content.Headers.ContentLength = bytes.Length;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }

            return new HttpResponseMessage(HttpStatusCode.Redirect);
        });
        using var client = new HttpClient(handler)
        {
            MaxResponseContentBufferSize = stricterClientLimit ? limit : 2 * limit
        };
        var directory = TestPathUtils.PathUnder(System.IO.Path.GetTempPath(), "issue956-baseline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(TestPathUtils.PathUnder(directory, "sample-realm.json"), BaselineImport("true"));
            var check = () => RealmBaselineVerifier.CheckOnceAsync(
                client, BaselineDesired(directory), File.ReadAllText, CancellationToken.None);
            if (overflow)
            {
                var error = await Assert.ThrowsAsync<RealmBaselineException>(check);
                Assert.Equal("ASKEYC004", error.Code);
                Assert.Contains("byte limit", error.SafeMessage, StringComparison.Ordinal);
                Assert.Single(handler.Requests);
                Assert.Equal(declareLength ? 0 : limit + 1, stream.BytesRead);
            }
            else
            {
                await check();
                Assert.Equal(2, handler.Requests.Count);
                Assert.Equal(limit, stream.BytesRead);
            }
            Assert.True(stream.IsDisposed);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task DiscoveryRejectsInvalidUtf8WithoutReplacingBytes()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"issuer\":\"" + BaselineAuthority + "\",\"extra\":\"")
            .Concat(new byte[] { 0xff })
            .Concat(Encoding.UTF8.GetBytes("\"}")).ToArray();
        using var client = new HttpClient(new ScriptedHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes)
        }));

        var error = await Assert.ThrowsAsync<RealmBaselineException>(() => RealmBaselineVerifier.CheckOnceAsync(
            client, BaselineDesired("unused"), File.ReadAllText, CancellationToken.None));

        Assert.Equal("ASKEYC004", error.Code);
        Assert.Contains("discovery response", error.SafeMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task StalledBodiesRespectClientTimeoutAndCallerCancellation(bool challenge, bool callerCancels)
    {
        using var stream = new StallingReadStream();
        var handler = new ScriptedHandler((_, requestNumber) =>
            challenge && requestNumber == 1
                ? Json(HttpStatusCode.OK, "{\"issuer\":\"" + BaselineAuthority + "\"}")
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        using var client = new HttpClient(handler)
        {
            Timeout = callerCancels ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(2)
        };
        using var cancellation = new CancellationTokenSource();
        var directory = TestPathUtils.PathUnder(System.IO.Path.GetTempPath(), "issue956-baseline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(TestPathUtils.PathUnder(directory, "sample-realm.json"), BaselineImport("true"));
            var check = RealmBaselineVerifier.CheckOnceAsync(
                client, BaselineDesired(directory), File.ReadAllText, cancellation.Token);
            await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (callerCancels) cancellation.Cancel();
            var error = await Record.ExceptionAsync(() => check).WaitAsync(TimeSpan.FromSeconds(10));
            if (callerCancels)
            {
                var cancelled = Assert.IsAssignableFrom<OperationCanceledException>(error);
                Assert.Equal(cancellation.Token, cancelled.CancellationToken);
            }
            else if (challenge)
            {
                Assert.IsAssignableFrom<OperationCanceledException>(error);
                Assert.False(cancellation.IsCancellationRequested);
            }
            else
            {
                var timeout = Assert.IsType<RealmBaselineException>(error);
                Assert.Equal("ASKEYC003", timeout.Code);
                Assert.Contains("HTTP timeout", timeout.SafeMessage, StringComparison.Ordinal);
            }
            Assert.True(stream.IsDisposed);
        }
        finally
        {
            cancellation.Cancel();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("invalid_client", true)]
    [InlineData("invalid_redirect_uri", true)]
    [InlineData("login", false)]
    public async Task RealmBaselineInspectsOversizedChallengePrefix(string prefix, bool rejected)
    {
        var directory = TestPathUtils.PathUnder(System.IO.Path.GetTempPath(), "issue888-baseline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(TestPathUtils.PathUnder(directory, "sample-realm.json"), BaselineImport("true"));
            var handler = new ScriptedHandler((_, requestNumber) => requestNumber == 1
                ? Json(HttpStatusCode.OK, "{\"issuer\":\"" + BaselineAuthority + "\"}")
                : Json(HttpStatusCode.OK, prefix + new string('x', KeycloakResponseBody.AuthorizationChallengeLimit)));
            using var client = new HttpClient(handler);
            var check = () => RealmBaselineVerifier.CheckOnceAsync(
                client, BaselineDesired(directory), File.ReadAllText, CancellationToken.None);

            if (rejected)
            {
                var error = await Assert.ThrowsAsync<RealmBaselineException>(check);
                Assert.Equal("ASKEYC006", error.Code);
            }
            else
            {
                await check();
            }

            Assert.Equal(2, handler.Requests.Count);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class ObservedReadStream(byte[] bytes, int? stopAfter = null) : MemoryStream(bytes, writable: false)
    {
        internal int BytesRead { get; private set; }
        internal bool IsDisposed { get; private set; }
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (stopAfter is not null && BytesRead >= stopAfter)
                throw new InvalidOperationException("The prefix reader probed past its budget.");

            var count = await base.ReadAsync(buffer, cancellationToken);
            BytesRead += count;
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class StallingReadStream : MemoryStream
    {
        internal TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool IsDisposed { get; private set; }
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private static RealmBaselineDesired BaselineDesired(string realmImportDirectory) => new(
        BaselineAuthority,
        "web-app",
        "sample",
        ["http://localhost:5055/callback"],
        ["http://localhost:5055/signed-out", "http://localhost:5055/alternate-signed-out"],
        ["local-user"],
        realmImportDirectory,
        LoginThemeName: null);

    private static string BaselineImport(string verificationState)
    {
        var verifiedProperty = verificationState == "missing" ? string.Empty : $",\"emailVerified\":{verificationState}";
        return $$"""
            {
              "realm": "sample",
              "loginTheme": "application",
              "clients": [
                {
                  "clientId": "web-app",
                  "redirectUris": ["http://localhost:5055/callback"],
                  "attributes": { "post.logout.redirect.uris": "http://localhost:5055/signed-out ## http://localhost:5055/alternate-signed-out" }
                }
              ],
              "users": [
                {
                  "username": "local-user",
                  "lastName": "Local User",
                  "email": "local-user@appsurface.local"{{verifiedProperty}}
                }
              ]
            }
            """;
    }

    private static ScriptedHandler BaselineRedirectHandler() => new((request, _) =>
    {
        var path = request.RequestUri!.PathAndQuery;
        if (path == "/realms/sample/.well-known/openid-configuration")
            return Json(HttpStatusCode.OK, "{\"issuer\":\"" + BaselineAuthority + "\"}");
        if (path.StartsWith("/realms/sample/protocol/openid-connect/auth?", StringComparison.Ordinal))
            return new HttpResponseMessage(HttpStatusCode.Redirect) { Content = new StringContent(string.Empty) };
        throw new InvalidOperationException($"Unexpected baseline request: {request.Method} {path}.");
    });

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
    };

    private sealed record RecordedRequest(HttpMethod Method, string PathAndQuery);

    private sealed class ScriptedHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal List<RecordedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pathAndQuery = request.RequestUri!.PathAndQuery;
            Assert.Equal("https", request.RequestUri.Scheme);
            Assert.True(request.RequestUri.IsLoopback);
            Assert.Equal("localhost", request.RequestUri.Host);
            Assert.Equal(8443, request.RequestUri.Port);
            Requests.Add(new RecordedRequest(request.Method, pathAndQuery));
            return Task.FromResult(respond(request, Requests.Count));
        }
    }
}
