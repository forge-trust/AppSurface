using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Validates and encodes the nonsecret reconciliation worker declaration.</summary>
/// <remarks>Shared by configuration projection and the worker before any HTTP or credential handling.</remarks>
internal static class RealmReconcileDeclaration
{
    /// <summary>Validates and encodes the immutable nonsecret declaration without transport or credentials.</summary>
    /// <param name="desired">The declaration in the reconciliation worker's wire shape.</param>
    /// <param name="utf8Json">The exact bounded UTF-8 JSON on success, or empty on rejection.</param>
    /// <returns>Whether the declaration satisfies the semantic and serialized size limits.</returns>
    internal static bool TrySerializeDeclaration(RealmReconcileDesired desired, out ReadOnlyMemory<byte> utf8Json) =>
        TryValidate(desired, out utf8Json, out _);

    /// <summary>Validates the declaration and returns its wire bytes and permitted transport origin.</summary>
    /// <param name="desired">The declaration in the reconciliation worker's wire shape.</param>
    /// <param name="utf8Json">The exact bounded UTF-8 JSON on success, or empty on rejection.</param>
    /// <param name="transport">The permitted local transport origin on success.</param>
    /// <returns>Whether the declaration is valid.</returns>
    internal static bool TryValidate(RealmReconcileDesired desired, out ReadOnlyMemory<byte> utf8Json,
        [NotNullWhen(true)] out Uri? transport)
    {
        try
        {
            transport = ValidateDeclaration(desired, out utf8Json);
            return true;
        }
        catch (InvalidDeclarationException)
        {
            utf8Json = default;
            transport = null;
            return false;
        }
    }

    /// <summary>Compares origins using the declaration's IDN rules, rejecting malformed hosts.</summary>
    internal static bool MatchesOrigin(Uri left, Uri right)
    {
        try
        {
            return SameOrigin(left, right);
        }
        catch (InvalidDeclarationException)
        {
            return false;
        }
    }

    private sealed class InvalidDeclarationException : Exception { }

    /// <summary>Validates declaration-only semantics and size, yielding the wire bytes and the permitted transport origin.</summary>
    private static Uri ValidateDeclaration(RealmReconcileDesired desired, out ReadOnlyMemory<byte> utf8Json)
    {
        var approvedOrigins = ParseApprovedHttpsOrigins(desired.ApprovedHttpsOrigins);
        if (!Id(desired.Realm) || !Id(desired.ClientId) || !Uri.TryCreate(desired.Authority, UriKind.Absolute, out var authority)
            || !ValidAuthority(authority, desired.Realm, approvedOrigins)
            || !TryOrigin(desired.TransportOrigin ?? authority.GetLeftPart(UriPartial.Authority), out var expectedTransport)
            || !KeycloakEndpointPolicy.IsLoopbackHttpsOrigin(expectedTransport)
            || authority.IsLoopback && !SameOrigin(authority, expectedTransport)
            || desired.LoginThemeName is { } theme && !Id(theme)
            || !IsValidBrowserEndpoints(desired, approvedOrigins)
            || !IsValidManagedCollections(desired))
            throw new InvalidDeclarationException();

        utf8Json = JsonSerializer.SerializeToUtf8Bytes(desired);
        if (utf8Json.Length > KeycloakWorkerProtocol.MaximumSerializedRealmDeclarationBytes)
            throw new InvalidDeclarationException();

        return expectedTransport;
    }

    private static bool IsValidBrowserEndpoints(RealmReconcileDesired desired, Uri[] approvedOrigins) =>
        Values(desired.RedirectUris, 32, Endpoint) && Values(desired.PostLogoutRedirectUris, 32, Endpoint)
        && !desired.RedirectUris.Concat(desired.PostLogoutRedirectUris).Any(value => Uri.TryCreate(value, UriKind.Absolute, out var callback)
            && callback.Scheme == "https" && !callback.IsLoopback && !IsApprovedOrigin(callback, approvedOrigins))
        && Values(desired.WebOrigins, 32, static value => TryOrigin(value, out _))
        && !desired.WebOrigins.Any(value => Uri.TryCreate(value, UriKind.Absolute, out var webOrigin)
            && !webOrigin.IsLoopback && !IsApprovedOrigin(webOrigin, approvedOrigins))
        && !desired.RedirectUris.IsEmpty && !desired.PostLogoutRedirectUris.IsEmpty;

    private static bool IsValidManagedCollections(RealmReconcileDesired desired) =>
        !desired.Mappers.IsDefault && !desired.Brokers.IsDefault && !desired.RemoveMappers.IsDefault && !desired.RemoveBrokers.IsDefault
        && desired.Mappers.Length <= 128 && desired.Brokers.Length <= KeycloakWorkerProtocol.MaximumProviderProfiles
        && !desired.Mappers.Any(static mapper => mapper is null || !IsValidMapper(mapper))
        && !desired.Brokers.Any(static broker => broker is null || !IsValidBroker(broker))
        && Values(desired.RemoveMappers, 128, MapperName) && Values(desired.RemoveBrokers, 16, Id)
        && desired.Mappers.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() == desired.Mappers.Length
        && desired.Brokers.Select(x => x.Alias).Distinct(StringComparer.Ordinal).Count() == desired.Brokers.Length
        && !desired.Mappers.Any(x => desired.RemoveMappers.Contains(x.Name)) && !desired.Brokers.Any(x => desired.RemoveBrokers.Contains(x.Alias));

    private static bool IsValidMapper(RealmReconcileMapper mapper) =>
        MapperName(mapper.Name)
        && Id(mapper.Claim)
        && mapper.Value is { Length: <= 256 }
        && (mapper.UserAttribute is null || Id(mapper.UserAttribute))
        && (mapper.SessionNote is null || Id(mapper.SessionNote))
        && (mapper.UserAttribute is null || mapper.SessionNote is null);

    private static bool IsValidBroker(RealmReconcileBroker broker)
    {
        if (!Id(broker.Alias) || broker.ProviderId is not ("oidc" or "google"))
            return false;
        if (broker.DisplayName is { } display
            && (string.IsNullOrWhiteSpace(display) || display.Length > 128 || display.Any(char.IsControl)))
            return false;

        return broker.ProviderId == "oidc"
            ? !broker.Enabled && broker.ClientId is null
            : broker.Enabled && ClientIdentifier(broker.ClientId);
    }

    private static Uri[] ParseApprovedHttpsOrigins(ImmutableArray<string> values)
    {
        if (values.IsDefault || values.Length > 32)
            throw new InvalidDeclarationException();

        var origins = new Uri[values.Length];
        for (var index = 0; index < values.Length; index++)
        {
            var value = values[index];
            if (!Uri.TryCreate(value, UriKind.Absolute, out var origin) || value.Contains('*')
                || !KeycloakEndpointPolicy.IsDefaultPortHttpsOrigin(origin) || origin.IsLoopback)
                throw new InvalidDeclarationException();
            _ = ReadIdnHost(origin);
            origins[index] = origin;
        }
        return origins;
    }

    private static bool Values(ImmutableArray<string> values, int maximum, Func<string, bool> valid) =>
        !values.IsDefault && values.Length <= maximum && values.All(valid) && values.Distinct(StringComparer.Ordinal).Count() == values.Length;
    private static bool Id(string? value) => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static bool MapperName(string? value) => value is { Length: > 0 and <= 128 } && value == value.Trim() && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ' ');
    private static bool ClientIdentifier(string? value) => value is { Length: > 0 and <= 512 } && !string.IsNullOrWhiteSpace(value) && value.All(c => !char.IsControl(c));
    private static bool TryOrigin(string value, out Uri origin) =>
        Uri.TryCreate(value, UriKind.Absolute, out origin!) && KeycloakEndpointPolicy.IsWebOrigin(origin);

    private static bool SameOrigin(Uri left, Uri right) => left.Scheme == right.Scheme
        && ReadIdnHost(left).Equals(ReadIdnHost(right), StringComparison.OrdinalIgnoreCase)
        && left.Port == right.Port;

    private static string ReadIdnHost(Uri uri)
    {
        try
        {
            return uri.IdnHost;
        }
        catch (UriFormatException)
        {
            // URI parsing can succeed before IDN host normalization rejects the hostname.
            throw new InvalidDeclarationException();
        }
    }

    private static bool IsApprovedOrigin(Uri uri, Uri[] approvedOrigins) =>
        approvedOrigins.Any(origin => SameOrigin(uri, origin));

    private static bool ValidAuthority(Uri uri, string realm, Uri[] approvedOrigins) =>
        KeycloakEndpointPolicy.HasHttpsRealmIssuerShape(uri, realm)
        && (uri.IsLoopback || IsApprovedOrigin(uri, approvedOrigins));
    private static bool Endpoint(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0
        && uri.Fragment.Length == 0 && uri.Query.Length == 0 && !value.Contains('*') && (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback);
}
