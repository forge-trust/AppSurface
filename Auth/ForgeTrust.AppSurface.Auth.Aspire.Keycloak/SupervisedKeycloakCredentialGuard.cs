namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Screens public text against the credentials resolved for the owned run.</summary>
internal static class SupervisedKeycloakCredentialGuard
{
    /// <summary>Checks arguments and both parts of each named value for an ordinal credential substring.</summary>
    /// <remarks>An invalid empty credential also fails screening. The caller supplies the boundary's safe diagnostic.</remarks>
    internal static bool ContainsResolvedSecret(IEnumerable<string> secrets, IEnumerable<string>? arguments = null,
        IReadOnlyDictionary<string, string>? namedValues = null)
    {
        return secrets.Any(secret => string.IsNullOrEmpty(secret)
            || arguments?.Any(argument => argument.Contains(secret, StringComparison.Ordinal)) == true
            || namedValues?.Any(entry => entry.Key.Contains(secret, StringComparison.Ordinal)
                || entry.Value.Contains(secret, StringComparison.Ordinal)) == true);
    }
}
