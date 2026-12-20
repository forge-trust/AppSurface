using System.Net;
using System.Security.Claims;
using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using ForgeTrust.AppSurface.Auth;
using ForgeTrust.AppSurface.Auth.Testing;
using ForgeTrust.AppSurface.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;

namespace AuthWebRazorWireProofExample.Tests;

[Collection(AuthWebRazorWireProofCollection.Name)]
public sealed class AuthWebRazorWireProofExampleTests
{
    private readonly AuthWebRazorWireProofFixture _fixture;

    public AuthWebRazorWireProofExampleTests(AuthWebRazorWireProofFixture fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData("viewer", HttpStatusCode.Forbidden, AppSurfaceAuthOutcome.Forbid, AppSurfaceAuthReason.Forbidden, "viewer-1")]
    [InlineData("operator", HttpStatusCode.OK, AppSurfaceAuthOutcome.Allowed, AppSurfaceAuthReason.None, "operator-1")]
    public async Task WebApplicationFactoryProof_UsesAppSurfaceAuthTestingPersonas(
        string persona,
        HttpStatusCode expectedStatusCode,
        AppSurfaceAuthOutcome expectedOutcome,
        AppSurfaceAuthReason expectedReason,
        string expectedSubject)
    {
        await WithAuthTestingFactoryAsync(async factory =>
        {
            using var client = factory.CreateAppSurfaceClient(persona);

            using var response = await client.GetAsync("/api/auth-proof");
            var body = await response.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(body);

            Assert.Equal(expectedStatusCode, response.StatusCode);
            Assert.Equal(expectedOutcome.ToString(), ReadString(json, "outcome"));
            Assert.Equal(expectedReason.ToString(), ReadString(json, "reason"));
            Assert.Equal(expectedSubject, ReadNullableString(json, "subject"));
        });
    }

    [Fact]
    public async Task WebApplicationFactoryProof_PersonaClientUsesSuppliedClientOptions()
    {
        await WithAuthTestingFactoryAsync(async factory =>
        {
            using var client = factory.CreateAppSurfaceClient(
                "operator",
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

            using var response = await client.GetAsync("/api/auth-proof");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        });
    }

    [Fact]
    public async Task WebApplicationFactoryProof_PersonaClientTrimsPersonaName()
    {
        await WithAuthTestingFactoryAsync(async factory =>
        {
            using var client = factory.CreateAppSurfaceClient(" operator ");

            using var response = await client.GetAsync("/api/auth-proof");
            var body = await response.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(body);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("operator-1", ReadNullableString(json, "subject"));
        });
    }

    [Fact]
    public async Task WebApplicationFactoryProof_NoPersonaSelectionRemainsAnonymous()
    {
        await WithAuthTestingFactoryAsync(async factory =>
        {
            using var client = factory.CreateClient();

            using var response = await client.GetAsync("/api/auth-proof");
            var body = await response.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(body);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal(AppSurfaceAuthOutcome.Challenge.ToString(), ReadString(json, "outcome"));
            Assert.Equal(AppSurfaceAuthReason.Unauthenticated.ToString(), ReadString(json, "reason"));
            Assert.Null(ReadNullableString(json, "subject"));
        });
    }

    [Fact]
    public async Task WebApplicationFactoryProof_DefaultTestAuthConfigurationAllowsAnonymousProof()
    {
        await using var baseFactory = new TestWebApplicationFactory<Program>();
        await using var factory = baseFactory.WithAppSurfaceTestAuth();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/api/auth-proof");
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(AppSurfaceAuthOutcome.Challenge.ToString(), ReadString(json, "outcome"));
        Assert.Equal(AppSurfaceAuthReason.Unauthenticated.ToString(), ReadString(json, "reason"));
        Assert.Null(ReadNullableString(json, "subject"));
    }

    [Fact]
    public async Task WebApplicationFactoryProof_PersonaClientRequiresAuthTestingRegistration()
    {
        await using var factory = new TestWebApplicationFactory<Program>();

        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateAppSurfaceClient("operator"));

        Assert.Contains("WithAppSurfaceTestAuth", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WebApplicationFactoryProof_UnknownPersonaFailsBeforeSendingRequest()
    {
        await WithAuthTestingFactoryAsync(factory =>
        {
            var error = Assert.Throws<InvalidOperationException>(() => factory.CreateAppSurfaceClient("missing"));

            Assert.Contains(AppSurfaceTestAuthDiagnosticCodes.UnknownPersona, error.Message, StringComparison.Ordinal);

            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized, "Challenge", "Unauthenticated", null)]
    [InlineData("unknown", HttpStatusCode.Unauthorized, "Challenge", "Unauthenticated", null)]
    [InlineData("viewer", HttpStatusCode.Forbidden, "Forbid", "Forbidden", "viewer-1")]
    [InlineData("operator", HttpStatusCode.OK, "Allowed", "None", "operator-1")]
    public async Task ApiProof_ReturnsCanonicalOutcomeForProofUser(
        string? proofUser,
        HttpStatusCode expectedStatusCode,
        string expectedOutcome,
        string expectedReason,
        string? expectedSubject)
    {
        using var client = _fixture.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth-proof");
        if (!string.IsNullOrWhiteSpace(proofUser))
        {
            request.Headers.Add("X-Proof-User", proofUser);
        }

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);

        Assert.Equal(expectedStatusCode, response.StatusCode);
        Assert.Equal("Minimal API", ReadString(json, "surface"));
        Assert.Equal("OperatorsOnly", ReadString(json, "policy"));
        Assert.Equal(expectedOutcome, ReadString(json, "outcome"));
        Assert.Equal(expectedReason, ReadString(json, "reason"));
        Assert.Equal((int)expectedStatusCode, ReadInt32(json, "statusCode"));
        Assert.Equal(expectedSubject, ReadNullableString(json, "subject"));
    }

    [Fact]
    public async Task ApiProof_UsesProofUserQueryForBrowserParity()
    {
        using var client = _fixture.CreateClient();

        using var response = await client.GetAsync("/api/auth-proof?proofUser=viewer");
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Forbid", ReadString(json, "outcome"));
        Assert.Equal("Forbidden", ReadString(json, "reason"));
        Assert.Equal("viewer-1", ReadNullableString(json, "subject"));
    }

    [Fact]
    public async Task ApiProof_HeaderTakesPrecedenceOverProofUserQuery()
    {
        using var client = _fixture.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth-proof?proofUser=operator");
        request.Headers.Add("X-Proof-User", "viewer");

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Forbid", ReadString(json, "outcome"));
        Assert.Equal("Forbidden", ReadString(json, "reason"));
        Assert.Equal("viewer-1", ReadNullableString(json, "subject"));
    }

    [Fact]
    public async Task BrowserProof_HeaderTakesPrecedenceOverProofUserQuery()
    {
        using var client = _fixture.CreateBrowserClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/?proofUser=operator");
        request.Headers.Add("X-Proof-User", "unknown");

        var html = await (await client.SendAsync(request)).Content.ReadAsStringAsync();

        Assert.Contains("data-auth-proof-persona=\"anonymous\"", html, StringComparison.Ordinal);
        Assert.Contains("data-auth-proof-api-outcome=\"Challenge\"", html, StringComparison.Ordinal);
        Assert.Contains("data-auth-proof-ui-outcome=\"Challenge\"", html, StringComparison.Ordinal);
        Assert.Contains("data-auth-proof-subject=\"\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("anonymous", "anonymous", "Challenge", "Unauthenticated", "anonymous", null)]
    [InlineData("unknown", "anonymous", "Challenge", "Unauthenticated", "anonymous", null)]
    [InlineData("viewer", "viewer", "Forbid", "Forbidden", "forbidden", "viewer-1")]
    [InlineData("operator", "operator", "Allowed", "None", "allowed", "operator-1")]
    public async Task BrowserProof_RendersApiAndRazorWireStatesForPersona(
        string proofUser,
        string expectedPersona,
        string expectedOutcome,
        string expectedReason,
        string expectedState,
        string? expectedSubject)
    {
        using var client = _fixture.CreateBrowserClient();

        var html = await client.GetStringAsync($"/?proofUser={proofUser}");

        Assert.Contains($"data-auth-proof-persona=\"{expectedPersona}\"", html, StringComparison.Ordinal);
        Assert.Contains($"data-auth-proof-api-outcome=\"{expectedOutcome}\"", html, StringComparison.Ordinal);
        Assert.Contains($"data-auth-proof-ui-outcome=\"{expectedOutcome}\"", html, StringComparison.Ordinal);
        Assert.Contains($"data-auth-proof-ui-reason=\"{expectedReason}\"", html, StringComparison.Ordinal);
        Assert.Contains($"data-auth-proof-state=\"{expectedState}\"", html, StringComparison.Ordinal);
        Assert.Contains($"<td>{expectedPersona}</td>", html, StringComparison.Ordinal);
        Assert.Contains($"data-auth-proof-rendered-slot=\"{expectedState}\"", html, StringComparison.Ordinal);

        if (expectedSubject is null)
        {
            Assert.Contains("<dd>none</dd>", html, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains($"data-auth-proof-subject=\"{expectedSubject}\"", html, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("/_content/ForgeTrust.RazorWire/razorwire/razorwire.js")]
    [InlineData("/_content/ForgeTrust.RazorWire/razorwire/razorwire.islands.js")]
    [InlineData("/_content/ForgeTrust.RazorWire/razorwire/form-interactions.js")]
    public async Task BrowserProof_ServesRazorWireRuntimeAssets(string assetPath)
    {
        using var client = _fixture.CreateClient();

        using var response = await client.GetAsync(assetPath);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/javascript", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public void Documentation_DiscoverySurfacesPointToTheBrowserFirstProof()
    {
        var sampleReadme = _fixture.ReadRepositoryFile("examples", "auth-web-razorwire-proof", "README.md");
        var authAspNetCoreReadme = _fixture.ReadRepositoryFile("Auth", "ForgeTrust.AppSurface.Auth.AspNetCore", "README.md");
        var authReadme = _fixture.ReadRepositoryFile("Auth", "ForgeTrust.AppSurface.Auth", "README.md");
        var examplesReadme = _fixture.ReadRepositoryFile("examples", "README.md");
        var rootReadme = _fixture.ReadRepositoryFile("README.md");
        var packageIndex = _fixture.ReadRepositoryFile("packages", "package-index.yml");
        var packageReadme = _fixture.ReadRepositoryFile("packages", "README.md");

        Assert.Contains(
            "dotnet run --project examples/auth-web-razorwire-proof/AuthWebRazorWireProofExample.csproj --urls http://127.0.0.1:5058",
            sampleReadme,
            StringComparison.Ordinal);
        Assert.Contains("Your host owns auth. This sample only changes the local proof persona.", sampleReadme, StringComparison.Ordinal);
        Assert.Contains("The browser switch keeps the selected persona in URL-local proof state.", sampleReadme, StringComparison.Ordinal);
        Assert.Contains("registers it with `AddAppSurfacePolicy(...)`", sampleReadme, StringComparison.Ordinal);
        Assert.Contains("`AddRazorWireAspNetCoreAuth()` lets `rw:auth-view` project that result", sampleReadme, StringComparison.Ordinal);
        Assert.Contains("prefer `RequireSurfacePolicy(...)`", sampleReadme, StringComparison.Ordinal);
        Assert.Contains("| `anonymous` | `401` | `Challenge` | `Unauthenticated` | anonymous |", sampleReadme, StringComparison.Ordinal);
        Assert.Contains("| `operator` | `200` | `Allowed` | `None` | allowed |", sampleReadme, StringComparison.Ordinal);
        Assert.Contains("X-Proof-User", sampleReadme, StringComparison.Ordinal);
        Assert.Contains("auth-web-razorwire-proof/README.md", authAspNetCoreReadme, StringComparison.Ordinal);
        Assert.Contains("Auth Web/RazorWire proof", examplesReadme, StringComparison.Ordinal);
        Assert.Contains("examples/auth-web-razorwire-proof/README.md", rootReadme, StringComparison.Ordinal);
        Assert.Contains("examples/auth-web-razorwire-proof/README.md", packageIndex, StringComparison.Ordinal);

        var publicDocs = string.Join(
            Environment.NewLine,
            sampleReadme,
            authAspNetCoreReadme,
            authReadme,
            examplesReadme,
            rootReadme,
            packageIndex,
            packageReadme);

        Assert.DoesNotContain("#419", publicDocs, StringComparison.Ordinal);
        Assert.DoesNotContain("#421", publicDocs, StringComparison.Ordinal);
        Assert.DoesNotContain("#422", publicDocs, StringComparison.Ordinal);
        Assert.Contains("ForgeTrust.RazorWire.Auth.AspNetCore", publicDocs, StringComparison.Ordinal);
        Assert.Contains("rw:auth-view", publicDocs, StringComparison.Ordinal);
    }

    [Fact]
    public void ProductSource_KeepsRazorWireAuthProjectionSeparateFromDevAuth()
    {
        var source = string.Join(
            Environment.NewLine,
            _fixture.ReadProductSourceFiles("Web/ForgeTrust.RazorWire", "Web/ForgeTrust.RazorWire.Auth.AspNetCore"));

        Assert.Contains("class AuthGateTagHelper", source, StringComparison.Ordinal);
        Assert.Contains("class AuthViewTagHelper", source, StringComparison.Ordinal);
        Assert.Contains("class PermissionGateTagHelper", source, StringComparison.Ordinal);
        Assert.DoesNotContain("AppSurfaceDevAuthMarker", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ProofSampleSource_DoesNotPersistPersonaInCookies()
    {
        var source = string.Join(
            Environment.NewLine,
            _fixture.ReadProductSourceFiles("examples/auth-web-razorwire-proof"));

        Assert.DoesNotContain("Response.Cookies", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Request.Cookies", source, StringComparison.Ordinal);
        Assert.DoesNotContain("CookieOptions", source, StringComparison.Ordinal);
    }

    private static string ReadString(JsonDocument json, string propertyName)
    {
        return json.RootElement.GetProperty(propertyName).GetString()
            ?? throw new InvalidOperationException($"JSON property '{propertyName}' was null.");
    }

    private static string? ReadNullableString(JsonDocument json, string propertyName)
    {
        var property = json.RootElement.GetProperty(propertyName);

        return property.ValueKind == JsonValueKind.Null ? null : property.GetString();
    }

    private static int ReadInt32(JsonDocument json, string propertyName)
    {
        return json.RootElement.GetProperty(propertyName).GetInt32();
    }

    private static async Task WithAuthTestingFactoryAsync(Func<WebApplicationFactory<Program>, Task> action)
    {
        await using var baseFactory = new TestWebApplicationFactory<Program>();
        await using var factory = baseFactory.WithAppSurfaceTestAuth(options =>
        {
            options.SubjectClaimType = "sub";
            options.AddPersona("operator", "operator-1", [new Claim("role", "operator")]);
            options.AddPersona("viewer", "viewer-1", [new Claim("role", "viewer")]);
        });

        await action(factory);
    }
}

/// <summary>Checks configuration behavior through the sample's factory and its auth clone.</summary>
public sealed class WebApplicationFactoryReloadTests
{
    /// <summary>Checks the real default JSON providers through the factory and its auth clone.</summary>
    /// <param name="hostChoice">An explicit factory setting, or null to use the invocation or test default.</param>
    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreservesReloadChoiceBeforeLoadingJson(bool? hostChoice)
    {
        using var invocation = new ConfigurationManager();
        invocation.AddEnvironmentVariables("ASPNETCORE_").AddEnvironmentVariables("DOTNET_");
        var value = invocation[TestWebApplicationFactory<Program>.ReloadKey];
        var expected = hostChoice ?? (value is not null && bool.Parse(value));

        await AssertReloadChoiceAsync(hostChoice, expected);
    }

    /// <summary>Checks web-only environment precedence in a child without changing the test process environment.</summary>
    [Fact]
    public async Task WebOnlyInvocationPreservesReloadAndHonorsFactoryOverride()
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (string name in Environment.GetEnvironmentVariables().Keys)
        {
            var normalized = name.Replace("__", ":", StringComparison.Ordinal);
            if (normalized.Equals("DOTNET_" + TestWebApplicationFactory<Program>.ReloadKey, StringComparison.OrdinalIgnoreCase)
                || normalized.Equals("ASPNETCORE_" + TestWebApplicationFactory<Program>.ReloadKey, StringComparison.OrdinalIgnoreCase))
            {
                environment[name] = null;
            }
        }

        environment[WebApplicationFactoryReloadTestProcess.DotNetKey] = null;
        environment[WebApplicationFactoryReloadTestProcess.WebKey] = "true";

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var child = await Cli.Wrap(TestDotnetHost.ResolveExisting())
            .WithArguments([TestPathUtils.PathUnder(AppContext.BaseDirectory, "AuthWebRazorWireProofExample.Tests.dll")])
            .WithEnvironmentVariables(environment)
            .WithValidation(CommandResultValidation.None)
            .ExecuteBufferedAsync(deadline.Token);

        Assert.True(child.ExitCode == 0, $"Exit {child.ExitCode}\n{child.StandardOutput}\n{child.StandardError}");
        Assert.Contains(WebApplicationFactoryReloadTestProcess.SuccessMarker, child.StandardOutput);
    }

    /// <summary>Checks a factory and its auth clone against an explicit expected reload choice.</summary>
    internal static async Task AssertReloadChoiceAsync(bool? hostChoice, bool expected)
    {
        var root = Directory.CreateTempSubdirectory("appsurface-998-factory-");
        try
        {
            await File.WriteAllTextAsync(
                TestPathUtils.PathUnder(root.FullName, "appsettings.json"),
                """{"TestProof":{"Value":"from file"}}""");

            await using var baseFactory = new TestWebApplicationFactory<Program>();
            await using var configuredFactory = baseFactory.WithWebHostBuilder(builder =>
            {
                builder.UseContentRoot(root.FullName);
                if (hostChoice is { } choice)
                {
                    builder.UseSetting(TestWebApplicationFactory<Program>.ReloadKey, choice ? "true" : "false");
                }
            });
            await using var authFactory = configuredFactory.WithAppSurfaceTestAuth();

            var configuration = Assert.IsAssignableFrom<IConfigurationRoot>(
                authFactory.Services.GetRequiredService<IConfiguration>());
            Assert.Equal("from file", configuration["TestProof:Value"]);

            var defaultJson = configuration.Providers.OfType<JsonConfigurationProvider>()
                .Where(provider => string.Equals(provider.Source.Path, "appsettings.json", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(provider.Source.Path, "appsettings.Testing.json", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Assert.NotEmpty(defaultJson);
            Assert.Contains(defaultJson, provider => string.Equals(provider.Source.Path, "appsettings.json", StringComparison.OrdinalIgnoreCase));
            Assert.All(defaultJson, provider => Assert.Equal(expected, provider.Source.ReloadOnChange));
        }
        finally
        {
            Directory.Delete(root.FullName, recursive: true);
        }
    }
}
