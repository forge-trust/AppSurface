using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Auth.Keycloak;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>
/// Generates deterministic Keycloak realm import JSON for the AppSurface local proof.
/// </summary>
public static class AppSurfaceKeycloakRealmGenerator
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    private static readonly AsyncLocal<Action<string>?> BeforeMoveForTestingSlot = new();

    /// <summary>
    /// Gets or sets a test-only action invoked after temporary realm evidence is written and immediately before its
    /// atomic replacement.
    /// </summary>
    /// <remarks>
    /// The action is stored in <c>AsyncLocal&lt;Action&lt;string&gt;&gt;</c> so parallel test flows remain isolated. Tests must reset
    /// this property to <see langword="null"/> after use.
    /// </remarks>
    internal static Action<string>? BeforeMoveForTesting
    {
        get => BeforeMoveForTestingSlot.Value;
        set => BeforeMoveForTestingSlot.Value = value;
    }

    /// <summary>
    /// Generates deterministic legacy realm import JSON from validated options.
    /// </summary>
    /// <param name="options">The Keycloak proof options.</param>
    /// <returns>A JSON document suitable for Keycloak startup realm import.</returns>
    /// <exception cref="AppSurfaceKeycloakException">The options are invalid or request managed identity declarations that require supervised reconciliation.</exception>
    public static string Generate(AppSurfaceKeycloakOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        EnsureImportSupported(options);
        return GenerateValidated(options);
    }

    private static string GenerateValidated(AppSurfaceKeycloakOptions options)
    {
        var realm = new JsonObject
        {
            ["realm"] = options.Realm,
            ["enabled"] = true,
            ["clients"] = new JsonArray(CreateClient(options)),
            ["users"] = new JsonArray(options.SeededUsers.Select(CreateUser).ToArray<JsonNode?>()),
        };
        if (options.LoginTheme is not null)
        {
            realm["loginTheme"] = options.LoginTheme.Name;
        }

        return realm.ToJsonString(SerializerOptions);
    }

    /// <summary>
    /// Writes deterministic legacy realm import JSON into the configured import directory.
    /// </summary>
    /// <param name="options">The Keycloak proof options.</param>
    /// <returns>The written realm import file path.</returns>
    /// <exception cref="AppSurfaceKeycloakException">The options are invalid, request supervised reconciliation, or the import could not be written safely.</exception>
    public static string WriteRealmImport(AppSurfaceKeycloakOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        return WriteValidatedRealmImport(options);
    }

    /// <summary>Writes the realm import from the previously validated registration options.</summary>
    internal static string WriteRealmImport(AppSurfaceKeycloakRegistrationSnapshot registration) => WriteValidatedRealmImport(registration.Options);

    private static string WriteValidatedRealmImport(AppSurfaceKeycloakOptions options)
    {
        EnsureImportSupported(options);
        var path = AppSurfaceKeycloakRealmImportPaths.GetRealmImportFilePath(options.RealmImportDirectory, options.Realm);
        var temporaryPath = PathUtils.PathUnder(options.RealmImportDirectory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(options.RealmImportDirectory);
            File.WriteAllText(temporaryPath, GenerateValidated(options));
            BeforeMoveForTesting?.Invoke(path);
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw RealmEvidenceInvalid($"the realm import could not be materialized safely ({exception.GetType().Name}).");
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Preserve the primary write or replace failure; the next startup can remove the owned temporary file.
            }
        }

        return path;
    }

    /// <summary>Identifies removal declarations that require reconciliation instead of a startup import.</summary>
    internal static string? UnsupportedRemovalOption(AppSurfaceKeycloakOptions options) =>
        options.RemovedMapperNames.Count != 0 || options.RemovedIdentityProviderAliases.Count != 0
            ? $"{nameof(options.RemovedMapperNames)}/{nameof(options.RemovedIdentityProviderAliases)}" : null;

    /// <summary>Identifies mapper or provider declarations that require supervised reconciliation.</summary>
    internal static string? UnsupportedAdditionOption(AppSurfaceKeycloakOptions options) => options switch
    {
        { Mappers.Count: > 0 } => nameof(options.Mappers),
        { IdentityProviders.Count: > 0 } => nameof(options.IdentityProviders),
        _ => null,
    };

    private static void EnsureImportSupported(AppSurfaceKeycloakOptions options)
    {
        if (options.ClientMode != global::ForgeTrust.AppSurface.Auth.Keycloak.KeycloakClientMode.Public)
            throw new AppSurfaceKeycloakException(
                AppSurfaceKeycloakDiagnosticCodes.InvalidOptions,
                $"Problem: the legacy realm generator supports public clients only. Cause: confidential-client credentials are not part of a realm import. Fix: use the typed supervised registration flow. Docs: Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md#identity-credential-bindings. Code: {AppSurfaceKeycloakDiagnosticCodes.InvalidOptions}.");
        if ((UnsupportedRemovalOption(options) ?? UnsupportedAdditionOption(options)) is { } managedOption)
            throw new AppSurfaceKeycloakException(
                AppSurfaceKeycloakDiagnosticCodes.InvalidOptions,
                $"Problem: {managedOption} requires supervised Keycloak reconciliation. Fix: use the typed supervised registration flow for managed mapper and provider declarations. Docs: Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md#identity-credential-bindings. Code: {AppSurfaceKeycloakDiagnosticCodes.InvalidOptions}.");
    }

    private static JsonObject CreateClient(AppSurfaceKeycloakOptions options) =>
        new()
        {
            ["clientId"] = options.ClientId,
            ["name"] = options.ClientDisplayName,
            ["enabled"] = true,
            ["publicClient"] = true,
            ["protocol"] = "openid-connect",
            ["redirectUris"] = new JsonArray(options.RedirectUris.Select(uri => JsonValue.Create(uri.ToString())).ToArray<JsonNode?>()),
            ["webOrigins"] = options.WebOrigins.Count == 0
                ? new JsonArray(JsonValue.Create("+"))
                : new JsonArray(options.WebOrigins.Select(uri => JsonValue.Create(uri.GetLeftPart(UriPartial.Authority))).ToArray<JsonNode?>()),
            ["attributes"] = new JsonObject
            {
                [KeycloakPostLogoutRedirectUris.AttributeName] =
                    KeycloakPostLogoutRedirectUris.Format(options.PostLogoutRedirectUris.Select(uri => uri.ToString())),
            },
            ["protocolMappers"] = new JsonArray(CreateRoleMapper()),
        };

    private static AppSurfaceKeycloakException RealmEvidenceInvalid(string detail) =>
        new(
            AppSurfaceKeycloakDiagnosticCodes.RealmEvidenceInvalid,
            $"Problem: AppSurface Keycloak realm import evidence is invalid. Cause: {detail} Fix: use an application-owned writable local import directory and regenerate disposable proof data. Docs: Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md#persistent-data-recovery. Code: {AppSurfaceKeycloakDiagnosticCodes.RealmEvidenceInvalid}.");

    private static JsonObject CreateRoleMapper() =>
        new()
        {
            ["name"] = "appsurface_role",
            ["protocol"] = "openid-connect",
            ["protocolMapper"] = "oidc-usermodel-attribute-mapper",
            ["consentRequired"] = false,
            ["config"] = new JsonObject
            {
                ["user.attribute"] = "appsurface_role",
                ["claim.name"] = "appsurface_role",
                ["jsonType.label"] = "String",
                ["id.token.claim"] = "true",
                ["access.token.claim"] = "true",
                ["userinfo.token.claim"] = "true",
            },
        };

    private static JsonObject CreateUser(AppSurfaceKeycloakUserOptions user) =>
        new()
        {
            ["id"] = user.Subject,
            ["username"] = user.Username,
            ["enabled"] = true,
            ["firstName"] = user.DisplayName,
            ["lastName"] = AppSurfaceKeycloakDefaults.SeededUserLastName,
            ["email"] = AppSurfaceKeycloakDefaults.SeededUserEmail(user.Username),
            ["emailVerified"] = true,
            ["attributes"] = CreateAttributes(user),
            ["credentials"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = "password",
                    ["value"] = user.Password,
                    ["temporary"] = false,
                }),
        };

    private static JsonObject CreateAttributes(AppSurfaceKeycloakUserOptions user)
    {
        var attributes = new JsonObject
        {
            ["sub"] = new JsonArray(JsonValue.Create(user.Subject)),
        };

        foreach (var claim in user.Claims.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            attributes[claim.Key] = new JsonArray(JsonValue.Create(claim.Value));
        }

        return attributes;
    }
}
