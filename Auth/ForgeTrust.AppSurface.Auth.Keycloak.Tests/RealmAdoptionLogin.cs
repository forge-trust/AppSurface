using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;
using static ForgeTrust.AppSurface.Auth.Keycloak.Tests.RealmAdoptionFixture;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

/// <summary>Exercises Keycloak's own local login form, code exchange and RP-initiated logout with fresh cookies.</summary>
internal static class RealmAdoptionLogin
{
    private const string Protocol = "realms/migration/protocol/openid-connect/";

    internal static async Task VerifyAsync(HttpClient browser, string password, string secret, string expectedUser)
    {
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = NewSecret();
        var authorize = Protocol + "auth?client_id=existing-web&response_type=code&scope=openid&state=" + state
            + "&redirect_uri=" + Uri.EscapeDataString(Callback) + "&code_challenge_method=S256&code_challenge=" + challenge;
        var html = await browser.GetStringAsync(authorize);
        var match = Regex.Match(html, @"<form\b[^>]*\baction=""([^""]+)""", RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
        Assert.True(match.Success);
        var action = new Uri(WebUtility.HtmlDecode(match.Groups[1].Value));
        Assert.True(action.GetLeftPart(UriPartial.Authority) == browser.BaseAddress!.GetLeftPart(UriPartial.Authority)
            && action.AbsolutePath == "/realms/migration/login-actions/authenticate");
        using var login = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "alpha",
            ["password"] = password
        });
        using var callback = await browser.PostAsync(action, login);
        var parameters = Redirect(callback, Callback);
        Assert.True(parameters["state"] == state && !string.IsNullOrEmpty(parameters["code"]));
        using var exchange = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = "existing-web",
            ["client_secret"] = secret,
            ["code"] = parameters["code"]!,
            ["grant_type"] = "authorization_code",
            ["redirect_uri"] = Callback,
            ["code_verifier"] = verifier
        });
        using var response = await browser.PostAsync(Protocol + "token", exchange);
        response.EnsureSuccessStatusCode();
        var idToken = (await response.Content.ReadFromJsonAsync<JsonObject>())!["id_token"]!.GetValue<string>();
        // The token was obtained directly over the fixture's pinned connection. Inspect only the synthetic claims.
        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(idToken.Split('.')[1]))!;
        Assert.True(claims["sub"]!.GetValue<string>() == expectedUser);
        Assert.True(claims["appsurface"]!["subject_id"]!.GetValue<string>() == "subject-alpha");
        using var logout = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["id_token_hint"] = idToken,
            ["post_logout_redirect_uri"] = Logout,
            ["state"] = state
        });
        using var signedOut = await browser.PostAsync(Protocol + "logout", logout);
        Assert.True(Redirect(signedOut, Logout)["state"] == state);
        using var silent = await browser.GetAsync(authorize + "&prompt=none");
        Assert.True(Redirect(silent, Callback)["error"] == "login_required");
    }

    private static System.Collections.Specialized.NameValueCollection Redirect(HttpResponseMessage response, string target)
    {
        Assert.True(response.StatusCode is HttpStatusCode.Found or HttpStatusCode.SeeOther);
        var location = response.Headers.Location!;
        Assert.True(location.GetLeftPart(UriPartial.Path) == target && location.Fragment.Length == 0);
        return HttpUtility.ParseQueryString(location.Query);
    }
}
