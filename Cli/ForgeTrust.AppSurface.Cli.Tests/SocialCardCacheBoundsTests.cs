using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Testing;
using ForgeTrust.RazorWire.Cli;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class SocialCardCacheBoundsTests : IDisposable
{
    private const string Pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    private static readonly ExportCardJob Job = new("/card", "/og.png", 1, 1);
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("card-cache-bounds-");
    private readonly Site _site = new();
    private readonly HttpClient _client;
    private readonly CardResources _resources;
    private readonly SocialCardCache _cache;
    private readonly string _root;
    private int _captures;

    public SocialCardCacheBoundsTests()
    {
        _root = TestPathUtils.PathUnder(_temp.FullName, "cache");
        _client = new HttpClient(_site);
        _resources = new CardResources(new Uri("https://app.test/mount"), _client);
        _cache = new SocialCardCache(_root, _resources, NullLogger.Instance);
    }

    public void Dispose()
    {
        _client.Dispose();
        _temp.Delete(recursive: true);
    }

    private async Task<(byte[] Png, bool Cacheable)> CaptureAsync(Dictionary<string, string> inputs)
    {
        _captures++;
        var resource = await _resources.ReadAsync(_resources.Resolve(Job.Source), CancellationToken.None);
        inputs.Add(Job.Source, resource.Fingerprint);
        return (Convert.FromBase64String(Pixel), !resource.NoStore);
    }

    private Task<byte[]> GetAsync(Func<Dictionary<string, string>, Task<(byte[] Png, bool Cacheable)>>? capture = null,
        CancellationToken token = default)
        => _cache.GetOrCaptureAsync(Job, "test-browser", capture ?? CaptureAsync, token);

    [Fact]
    public async Task ReusesValidSnapshotsAndReplacesThemWhenInputsChange()
    {
        var png = await GetAsync();
        Assert.True(ExportCardPng.IsValid(png, 1, 1));
        var file = Assert.Single(Directory.GetFiles(_root));
        var original = await File.ReadAllBytesAsync(file);

        Assert.Equal(png, await GetAsync());
        Assert.Equal(1, _captures);
        Assert.Equal(original, await File.ReadAllBytesAsync(file));

        _site.Revision = "changed";
        Assert.Equal(png, await GetAsync());
        Assert.Equal(2, _captures);
        Assert.NotEqual(original, await File.ReadAllBytesAsync(file));
        Assert.Equal(png, await GetAsync());
        Assert.Equal(2, _captures);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoStoreDuringRevalidationNeverReusesOrReplacesTheSnapshot(bool initiallyNoStore)
    {
        // The true case simulates an older snapshot with a matching no-store fingerprint.
        _site.NoStore = initiallyNoStore;
        async Task<(byte[] Png, bool Cacheable)> SeedAsync(Dictionary<string, string> inputs)
        {
            var (png, _) = await CaptureAsync(inputs);
            return (png, true);
        }

        var png = await GetAsync(SeedAsync);
        var file = Assert.Single(Directory.GetFiles(_root));
        var original = await File.ReadAllBytesAsync(file);
        _site.NoStore = true;

        Assert.Equal(png, await GetAsync());
        Assert.Equal(2, _captures);
        Assert.Equal(original, await File.ReadAllBytesAsync(file));

        if (!initiallyNoStore)
        {
            _site.NoStore = false;
            Assert.Equal(png, await GetAsync());
            Assert.Equal(2, _captures);
        }
    }

    [Fact]
    public async Task OversizedSnapshotIsIgnoredAndPreservedUntilCaptureSucceeds()
    {
        var png = await GetAsync();
        var file = Assert.Single(Directory.GetFiles(_root));
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            stream.SetLength((long)SocialCardCache.MaxSnapshotBytes + 1);
        }

        Task<(byte[] Png, bool Cacheable)> FailAsync(Dictionary<string, string> _)
            => Task.FromException<(byte[], bool)>(new InvalidOperationException("capture failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => GetAsync(FailAsync));
        Assert.Equal((long)SocialCardCache.MaxSnapshotBytes + 1, new FileInfo(file).Length);

        Assert.Equal(png, await GetAsync());
        Assert.Equal(2, _captures);
        Assert.True(new FileInfo(file).Length < SocialCardCache.MaxSnapshotBytes);
        Assert.Equal(png, await GetAsync());
        Assert.Equal(2, _captures);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task MalformedSnapshotsAreRecaptured(string contents)
    {
        var png = await GetAsync();
        var file = Assert.Single(Directory.GetFiles(_root));
        await File.WriteAllTextAsync(file, contents);

        Assert.Equal(png, await GetAsync());
        Assert.Equal(2, _captures);
        Assert.Equal(png, await GetAsync());
        Assert.Equal(2, _captures);
    }

    [Fact]
    public async Task ModifiedManifestCannotAuthorizeReuse()
    {
        var png = await GetAsync();
        var file = Assert.Single(Directory.GetFiles(_root));
        var snapshot = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        snapshot["Inputs"]![Job.Source] = "tampered";
        await File.WriteAllTextAsync(file, snapshot.ToJsonString());

        Assert.Equal(png, await GetAsync());
        Assert.Equal(2, _captures);
        Assert.Equal(png, await GetAsync());
        Assert.Equal(2, _captures);
    }

    [Fact]
    public async Task InvalidManifestRouteForcesRecapture()
    {
        async Task<(byte[] Png, bool Cacheable)> SeedAsync(Dictionary<string, string> inputs)
        {
            var result = await CaptureAsync(inputs);
            inputs.Add("invalid-route", "fingerprint");
            return result;
        }

        var png = await GetAsync(SeedAsync);
        Assert.Equal(png, await GetAsync());
        Assert.Equal(2, _captures);
        Assert.Equal(png, await GetAsync());
        Assert.Equal(2, _captures);
    }

    [Fact]
    public async Task FailedOrInvalidCaptureLeavesThePreviousSnapshotIntact()
    {
        await GetAsync();
        var file = Assert.Single(Directory.GetFiles(_root));
        var original = await File.ReadAllBytesAsync(file);
        _site.Revision = "changed";

        await Assert.ThrowsAsync<InvalidOperationException>(() => GetAsync(_ =>
            Task.FromException<(byte[], bool)>(new InvalidOperationException("capture failed"))));
        Assert.Equal(original, await File.ReadAllBytesAsync(file));
        Assert.Equal(new byte[] { 1, 2, 3 }, await GetAsync(_ => Task.FromResult((new byte[] { 1, 2, 3 }, true))));
        Assert.Equal(original, await File.ReadAllBytesAsync(file));

        _site.Revision = "original";
        await GetAsync();
        Assert.Equal(1, _captures);
    }

    [Fact]
    public async Task CancellationStopsSnapshotReadingWithoutCapturing()
    {
        await GetAsync();
        var file = Assert.Single(Directory.GetFiles(_root));
        var original = await File.ReadAllBytesAsync(file);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GetAsync(token: new CancellationToken(true)));
        Assert.Equal(1, _captures);
        Assert.Equal(original, await File.ReadAllBytesAsync(file));
    }

    private sealed class Site : HttpMessageHandler
    {
        internal string Revision { get; set; } = "original";
        internal bool NoStore { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(CreateResponse());
        }

        /// <summary>Transfers the response and its content to the HTTP caller for disposal.</summary>
        private HttpResponseMessage CreateResponse()
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Revision, Encoding.UTF8, "text/html")
            };
            if (NoStore)
            {
                response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            }

            return response;
        }
    }
}
