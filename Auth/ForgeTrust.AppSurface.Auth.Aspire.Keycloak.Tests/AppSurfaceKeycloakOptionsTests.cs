using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Aspire.Keycloak;
using ForgeTrust.AppSurface.Auth.Keycloak;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

public sealed class AppSurfaceKeycloakOptionsTests
{
    [Fact]
    public void Validate_WhenDefaults_AcceptsAndAddsDeterministicUris()
    {
        var options = new AppSurfaceKeycloakOptions();

        options.Validate();

        Assert.Equal(AppSurfaceKeycloakDefaults.Realm, options.Realm);
        Assert.Equal(AppSurfaceKeycloakDefaults.ClientId, options.ClientId);
        Assert.Equal(new Uri("http://localhost:5059/signin-appsurface-oidc"), options.RedirectUris.Single());
        Assert.Equal(new Uri("http://localhost:5059/signout-callback-appsurface-oidc"), options.PostLogoutRedirectUris.Single());
        Assert.False(options.UsePersistentDataVolume);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".volume")]
    [InlineData("_volume")]
    [InlineData("-volume")]
    [InlineData("skoolit/identity")]
    [InlineData("skoolit:identity")]
    [InlineData("skoolit identity")]
    [InlineData("skoolit-identity-ä")]
    public void ValidateRejectsUnusableNamedVolumes(string volumeName)
    {
        var options = new AppSurfaceKeycloakOptions { PersistentVolumeName = volumeName };

        var error = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, error.Code);
        Assert.Contains(nameof(AppSurfaceKeycloakOptions.PersistentVolumeName), error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public void ValidateBoundsNamedVolumeLength(int length, bool accepted)
    {
        var name = "fixture.keycloak_" + new string('7', length - "fixture.keycloak_".Length);
        var options = new AppSurfaceKeycloakOptions { PersistentVolumeName = name };

        if (accepted)
        {
            options.Validate();
            Assert.Equal(name, options.PersistentVolumeName);
        }
        else
        {
            var error = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);
            Assert.Contains(nameof(AppSurfaceKeycloakOptions.PersistentVolumeName), error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ValidateRejectsABlankAdditionalLocalEnvironment()
    {
        var options = new AppSurfaceKeycloakOptions();
        options.AdditionalLocalEnvironmentNames.Add("TestingFixture");
        options.AdditionalLocalEnvironmentNames.Add(" ");

        var error = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, error.Code);
        Assert.Contains(nameof(AppSurfaceKeycloakOptions.AdditionalLocalEnvironmentNames), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RealmImportDirectory_DefaultUsesSafeResourceNameSegment()
    {
        var options = new AppSurfaceKeycloakOptions();

        var expectedSuffix = Path.Join(
            "appsurface-keycloak-realms",
            Path.GetFileName(AppSurfaceKeycloakDefaults.ResourceName));

        Assert.EndsWith(expectedSuffix, options.RealmImportDirectory, StringComparison.Ordinal);
    }

    [Fact]
    public void RealmImportPaths_ResolveImportDirectoryUsesFileNameSegment()
    {
        var directory = AppSurfaceKeycloakRealmImportPaths.ResolveImportDirectory("/tmp/appsurface", "nested/keycloak-proof");

        Assert.Equal(Path.Join("/tmp/appsurface", "appsurface-keycloak-realms", "keycloak-proof"), directory);
    }

    [Fact]
    public void RealmImportPaths_GetRealmImportFilePathUsesFileNameSegment()
    {
        var path = AppSurfaceKeycloakRealmImportPaths.GetRealmImportFilePath("/tmp/appsurface/realms", "/appsurface-dev");

        Assert.Equal(Path.Join("/tmp/appsurface/realms", "appsurface-dev-realm.json"), path);
    }

    [Fact]
    public void RealmImportPaths_GetRealmImportFilePathPreservesRelativeDirectory()
    {
        var directory = TestPathUtils.RelativePath("imports", "local");
        var path = AppSurfaceKeycloakRealmImportPaths.GetRealmImportFilePath(directory, "appsurface-dev");

        Assert.Equal(TestPathUtils.RelativePath("imports", "local", "appsurface-dev-realm.json"), path);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void RealmImportPaths_WhenDirectoryBlank_ThrowsArgumentException(string directory)
    {
        Assert.Throws<ArgumentException>(() => AppSurfaceKeycloakRealmImportPaths.ResolveImportDirectory(directory, "keycloak-proof"));
        Assert.Throws<ArgumentException>(() => AppSurfaceKeycloakRealmImportPaths.GetRealmImportFilePath(directory, "appsurface-dev"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("nested\\keycloak-proof")]
    public void RealmImportPaths_WhenSegmentUnsafe_ThrowsArgumentException(string segment)
    {
        Assert.Throws<ArgumentException>(() => AppSurfaceKeycloakRealmImportPaths.ResolveImportDirectory("/tmp/appsurface", segment));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Arealm")]
    [InlineData("ab")]
    [InlineData("realm_underscore")]
    public void Validate_WhenRealmInvalid_ThrowsSafeDiagnostic(string realm)
    {
        var options = new AppSurfaceKeycloakOptions { Realm = realm };

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, exception.Code);
        Assert.DoesNotContain("password", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("AB")]
    [InlineData("client/slash")]
    [InlineData("..")]
    public void Validate_WhenClientIdInvalid_ThrowsSafeDiagnostic(string clientId)
    {
        var options = new AppSurfaceKeycloakOptions { ClientId = clientId };

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, exception.Code);
        Assert.Contains(nameof(AppSurfaceKeycloakOptions.ClientId), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_WhenClientDisplayNameBlank_ThrowsSafeDiagnostic()
    {
        var options = new AppSurfaceKeycloakOptions { ClientDisplayName = " " };

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, exception.Code);
        Assert.Contains(nameof(AppSurfaceKeycloakOptions.ClientDisplayName), exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("signin-appsurface-oidc")]
    [InlineData("//signin-appsurface-oidc")]
    [InlineData("/signin\\appsurface-oidc")]
    [InlineData("/signin-appsurface-oidc?x=1")]
    [InlineData("/signin-appsurface-oidc#fragment")]
    [InlineData("/signin%2fappsurface-oidc")]
    public void Validate_WhenCallbackPathInvalid_ThrowsSafeDiagnostic(string callbackPath)
    {
        var options = new AppSurfaceKeycloakOptions { CallbackPath = callbackPath };

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, exception.Code);
        Assert.Contains(nameof(AppSurfaceKeycloakOptions.CallbackPath), exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative")]
    [InlineData("/signed-out?query=1")]
    public void Validate_WhenSignedOutCallbackPathInvalid_ThrowsSafeDiagnostic(string callbackPath)
    {
        var options = new AppSurfaceKeycloakOptions { SignedOutCallbackPath = callbackPath };

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, exception.Code);
        Assert.Contains(nameof(AppSurfaceKeycloakOptions.SignedOutCallbackPath), exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void Validate_WhenFixedPortInvalid_ThrowsSafeDiagnostic(int port)
    {
        var options = new AppSurfaceKeycloakOptions { KeycloakPort = port };

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, exception.Code);
        Assert.Contains(nameof(AppSurfaceKeycloakOptions.KeycloakPort), exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    public void Validate_WhenWebProofPortInvalid_ThrowsSafeDiagnostic(int port)
    {
        var options = new AppSurfaceKeycloakOptions { WebProofPort = port };

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, exception.Code);
        Assert.Contains(nameof(AppSurfaceKeycloakOptions.WebProofPort), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_WhenRealmImportDirectoryBlank_ThrowsSafeDiagnostic()
    {
        var options = new AppSurfaceKeycloakOptions { RealmImportDirectory = " " };

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, exception.Code);
        Assert.Contains(nameof(AppSurfaceKeycloakOptions.RealmImportDirectory), exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://example.com/signin-appsurface-oidc")]
    [InlineData("https://[::1]/signin-appsurface-oidc")]
    [InlineData("ftp://localhost/signin-appsurface-oidc")]
    [InlineData("http://localhost/signin-appsurface-oidc?x=1")]
    [InlineData("http://localhost/signin-appsurface-oidc#x")]
    [InlineData("http://user@localhost/signin-appsurface-oidc")]
    [InlineData("http://localhost/other")]
    [InlineData("http://localhost/signin%2fappsurface-oidc")]
    [InlineData("http://localhost/signin%5cappsurface-oidc")]
    public void Validate_WhenRedirectUnsafe_Throws(string redirect)
    {
        var options = new AppSurfaceKeycloakOptions();
        options.RedirectUris.Add(new Uri(redirect, UriKind.Absolute));

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, exception.Code);
    }

    [Fact]
    public void Validate_WhenRedirectRelative_Throws()
    {
        var options = new AppSurfaceKeycloakOptions();
        options.RedirectUris.Add(new Uri("/signin-appsurface-oidc", UriKind.Relative));

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, exception.Code);
    }

    [Fact]
    public void Validate_WhenLoopbackHttpsRedirects_Accepts()
    {
        var options = new AppSurfaceKeycloakOptions();
        options.RedirectUris.Add(new Uri("https://127.0.0.1:5059/signin-appsurface-oidc", UriKind.Absolute));
        options.PostLogoutRedirectUris.Add(new Uri("https://localhost:5059/signout-callback-appsurface-oidc", UriKind.Absolute));

        options.Validate();

        Assert.Equal("https", options.RedirectUris.Single().Scheme);
        Assert.Equal("127.0.0.1", options.RedirectUris.Single().Host);
    }

    [Fact]
    public void PublicValidationRejectsAnInvalidSupervisedProfileWithoutATheme()
    {
        var options = new AppSurfaceKeycloakOptions
        {
            SupervisedExecution = new AppSurfaceKeycloakSupervisedOptions { LocalSeedTimeout = TimeSpan.Zero },
        };

        var validationError = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);
        var declarationError = Assert.Throws<AppSurfaceKeycloakException>(() => options.CreateDesiredConfiguration());

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding, validationError.Code);
        Assert.Contains("SupervisedExecution.LocalSeedTimeout", validationError.Message, StringComparison.Ordinal);
        Assert.Equal(validationError.Code, declarationError.Code);
        Assert.Equal(validationError.Message, declarationError.Message);
    }

    [Theory]
    [InlineData("https://example.com/signout-callback-appsurface-oidc")]
    [InlineData("http://localhost/signout-callback-appsurface-oidc#x")]
    [InlineData("http://localhost/other")]
    [InlineData("http://user@localhost/signout-callback-appsurface-oidc")]
    public void Validate_WhenPostLogoutRedirectUnsafe_Throws(string redirect)
    {
        var options = new AppSurfaceKeycloakOptions();
        options.PostLogoutRedirectUris.Add(new Uri(redirect, UriKind.Absolute));

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, exception.Code);
    }

    [Fact]
    public void Validate_WhenDuplicateUsers_Throws()
    {
        var options = new AppSurfaceKeycloakOptions();
        options.SeededUsers.Add(new AppSurfaceKeycloakUserOptions("admin", "local-password", "other-subject", "Duplicate"));

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Contains("duplicate username", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_WhenDuplicateSubjects_Throws()
    {
        var options = new AppSurfaceKeycloakOptions();
        options.SeededUsers.Add(new AppSurfaceKeycloakUserOptions("other", "local-password", "appsurface-admin", "Duplicate"));

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Contains("duplicate subject", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_WhenNoSeededUsers_Throws()
    {
        var options = new AppSurfaceKeycloakOptions();
        options.SeededUsers.Clear();

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Contains("at least one local proof user", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Auser", "local-password", "valid-subject", "Valid Name", nameof(AppSurfaceKeycloakUserOptions.Username))]
    [InlineData(".", "local-password", "valid-subject", "Valid Name", nameof(AppSurfaceKeycloakUserOptions.Username))]
    [InlineData("..", "local-password", "valid-subject", "Valid Name", nameof(AppSurfaceKeycloakUserOptions.Username))]
    [InlineData("valid-user", "", "valid-subject", "Valid Name", nameof(AppSurfaceKeycloakUserOptions.Password))]
    [InlineData("valid-user", "local-password", "InvalidSubject", "Valid Name", nameof(AppSurfaceKeycloakUserOptions.Subject))]
    [InlineData("valid-user", "local-password", ".", "Valid Name", nameof(AppSurfaceKeycloakUserOptions.Subject))]
    [InlineData("valid-user", "local-password", "..", "Valid Name", nameof(AppSurfaceKeycloakUserOptions.Subject))]
    [InlineData("valid-user", "local-password", "valid-subject", " ", nameof(AppSurfaceKeycloakUserOptions.DisplayName))]
    public void Validate_WhenSeededUserInvalid_ThrowsSafeDiagnostic(
        string username,
        string password,
        string subject,
        string displayName,
        string optionName)
    {
        var options = new AppSurfaceKeycloakOptions();
        options.SeededUsers.Clear();
        options.SeededUsers.Add(new AppSurfaceKeycloakUserOptions(username, password, subject, displayName));

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, exception.Code);
        Assert.Contains(optionName, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_WhenSeededUserClaimBlank_ThrowsSafeDiagnostic()
    {
        var options = new AppSurfaceKeycloakOptions();
        options.SeededUsers[0].Claims[""] = "role";

        var exception = Assert.Throws<AppSurfaceKeycloakException>(options.Validate);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, exception.Code);
        Assert.Contains(nameof(AppSurfaceKeycloakUserOptions.Claims), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Projection_ContainsOnlyAllowlistedValues()
    {
        var options = new AppSurfaceKeycloakOptions();
        var projection = options.CreateConfigurationProjection();

        Assert.Equal(AppSurfaceKeycloakDefaults.Authority(), projection.Authority);
        Assert.Equal(projection.Authority, options.CreateRegistrationSnapshot().Projection.Authority);
        Assert.Equal(
            [
                "Authentication__Oidc__Authority",
                "Authentication__Oidc__CallbackPath",
                "Authentication__Oidc__ClientId",
                "Authentication__Oidc__RequireClientSecret",
                "Authentication__Oidc__SignedOutCallbackPath",
            ],
            projection.EnvironmentVariables.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.DoesNotContain(projection.EnvironmentVariables, pair => pair.Key.Contains("Password", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(projection.EnvironmentVariables, pair => pair.Value.Contains("local-only", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ProjectionPreservesAnExplicitApprovedIssuer()
    {
        var origin = new Uri("https://identity.example.test");
        var options = new AppSurfaceKeycloakOptions
        {
            Authority = new Uri(origin, "/realms/" + AppSurfaceKeycloakDefaults.Realm)
        };
        options.ApprovedHttpsOrigins.Add(origin);

        var projection = options.CreateConfigurationProjection();

        Assert.Equal(options.Authority.AbsoluteUri, projection.Authority);
        Assert.Equal(projection.Authority, options.CreateRegistrationSnapshot().Projection.Authority);
        Assert.Equal(projection.Authority, projection.EnvironmentVariables["Authentication__Oidc__Authority"]);
    }

    [Fact]
    public void RealmGenerator_EmitsExpectedPublicClientUsersAndNoAdminCredentials()
    {
        var options = new AppSurfaceKeycloakOptions();

        var json = AppSurfaceKeycloakRealmGenerator.Generate(options);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(AppSurfaceKeycloakDefaults.Realm, root.GetProperty("realm").GetString());
        var client = root.GetProperty("clients").EnumerateArray().Single();
        Assert.True(client.GetProperty("publicClient").GetBoolean());
        Assert.Equal(AppSurfaceKeycloakDefaults.ClientId, client.GetProperty("clientId").GetString());
        Assert.Equal("http://localhost:5059/signin-appsurface-oidc", client.GetProperty("redirectUris").EnumerateArray().Single().GetString());
        Assert.Equal("http://localhost:5059/signout-callback-appsurface-oidc", client.GetProperty("attributes").GetProperty("post.logout.redirect.uris").GetString());
        var usernames = root.GetProperty("users").EnumerateArray()
            .Select(user => user.GetProperty("username").GetString() ?? string.Empty)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["admin", "viewer"], usernames);
        var subjects = root.GetProperty("users").EnumerateArray()
            .Select(user => user.GetProperty("id").GetString() ?? string.Empty)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["appsurface-admin", "appsurface-viewer"], subjects);
        Assert.DoesNotContain(AppSurfaceKeycloakDefaults.AdminPasswordParameterName, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("clientSecret", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RealmGenerator_UsesExplicitWebOriginsInsteadOfRedirectDerivedPlus()
    {
        var options = new AppSurfaceKeycloakOptions();
        options.WebOrigins.Add(new Uri("http://localhost:6060"));

        using var document = JsonDocument.Parse(AppSurfaceKeycloakRealmGenerator.Generate(options));
        var webOrigin = Assert.Single(document.RootElement.GetProperty("clients")[0].GetProperty("webOrigins").EnumerateArray());
        Assert.Equal("http://localhost:6060", webOrigin.GetString());
    }

    [Fact]
    public void RealmGenerator_RejectsConfidentialClientBeforeGenerationOrFilesystemWrites()
    {
        using var directory = new TempDirectory();
        var importDirectory = TestPathUtils.PathUnder(directory.Path, "confidential-import");
        var options = new AppSurfaceKeycloakOptions
        {
            ClientMode = ForgeTrust.AppSurface.Auth.Keycloak.KeycloakClientMode.Confidential,
            RealmImportDirectory = importDirectory,
        };

        var generated = Assert.Throws<AppSurfaceKeycloakException>(() => AppSurfaceKeycloakRealmGenerator.Generate(options));
        var written = Assert.Throws<AppSurfaceKeycloakException>(() => AppSurfaceKeycloakRealmGenerator.WriteRealmImport(options));

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, generated.Code);
        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, written.Code);
        Assert.False(Directory.Exists(importDirectory));
    }

    [Theory]
    [InlineData(nameof(AppSurfaceKeycloakOptions.Mappers))]
    [InlineData(nameof(AppSurfaceKeycloakOptions.IdentityProviders))]
    [InlineData(nameof(AppSurfaceKeycloakOptions.RemovedMapperNames))]
    [InlineData(nameof(AppSurfaceKeycloakOptions.RemovedIdentityProviderAliases))]
    public void RealmGenerator_RejectsManagedIdentityDeclarationsBeforeGenerationOrFilesystemWrites(string optionName)
    {
        using var directory = new TempDirectory();
        var importDirectory = TestPathUtils.PathUnder(directory.Path, "managed-identity-import");
        var options = new AppSurfaceKeycloakOptions
        {
            ClientMode = KeycloakClientMode.Public,
            RealmImportDirectory = importDirectory,
        };

        switch (optionName)
        {
            case nameof(AppSurfaceKeycloakOptions.Mappers):
                options.Mappers.Add(new KeycloakClaimMapper("appsurface-role", "appsurface_role", "founder"));
                break;
            case nameof(AppSurfaceKeycloakOptions.IdentityProviders):
                options.IdentityProviders.Add(new KeycloakIdentityProviderConfiguration("google", "synthetic-google-client", "Google"));
                break;
            case nameof(AppSurfaceKeycloakOptions.RemovedMapperNames):
                options.RemovedMapperNames.Add("retired-mapper");
                break;
            case nameof(AppSurfaceKeycloakOptions.RemovedIdentityProviderAliases):
                options.RemovedIdentityProviderAliases.Add("retired-provider");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(optionName), optionName, "Unsupported test declaration.");
        }

        Assert.False(Directory.Exists(importDirectory));

        var generated = Assert.Throws<AppSurfaceKeycloakException>(() => AppSurfaceKeycloakRealmGenerator.Generate(options));
        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, generated.Code);
        Assert.Contains(optionName, generated.Message, StringComparison.Ordinal);

        var written = Assert.Throws<AppSurfaceKeycloakException>(() => AppSurfaceKeycloakRealmGenerator.WriteRealmImport(options));
        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, written.Code);
        Assert.Contains(optionName, written.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(importDirectory));
    }

    [Fact]
    public void RealmGenerator_EmitsPostLogoutUrisInDeclarationOrder()
    {
        var options = new AppSurfaceKeycloakOptions();
        options.PostLogoutRedirectUris.Add(new Uri("http://localhost:5059/signout-callback-appsurface-oidc"));
        options.PostLogoutRedirectUris.Add(new Uri("http://127.0.0.1:5059/signout-callback-appsurface-oidc"));

        using var document = JsonDocument.Parse(AppSurfaceKeycloakRealmGenerator.Generate(options));
        var attributes = document.RootElement.GetProperty("clients")[0].GetProperty("attributes");
        Assert.Equal("http://localhost:5059/signout-callback-appsurface-oidc##http://127.0.0.1:5059/signout-callback-appsurface-oidc",
            attributes.GetProperty("post.logout.redirect.uris").GetString());
    }

    [Fact]
    public void RealmGenerator_WhenImportParentIsAFile_ThrowsRedactedRealmEvidenceDiagnostic()
    {
        using var directory = new TempDirectory();
        var occupiedParent = Path.Join(directory.Path, "occupied-parent");
        File.WriteAllText(occupiedParent, "occupied");
        var options = new AppSurfaceKeycloakOptions
        {
            RealmImportDirectory = Path.Join(occupiedParent, "realms"),
        };

        var exception = Assert.Throws<AppSurfaceKeycloakException>(() => AppSurfaceKeycloakRealmGenerator.WriteRealmImport(options));

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.RealmEvidenceInvalid, exception.Code);
        Assert.DoesNotContain(options.SeededUsers[0].Password, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(occupiedParent, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RealmGenerator_WhenDestinationAppearsDuringAtomicMove_ThrowsRealmDiagnosticAndCleansTemporaryFile()
    {
        using var directory = new TempDirectory();
        var options = new AppSurfaceKeycloakOptions { RealmImportDirectory = directory.Path };
        var realmFile = AppSurfaceKeycloakRealmImportPaths.GetRealmImportFilePath(directory.Path, options.Realm);
        AppSurfaceKeycloakRealmGenerator.BeforeMoveForTesting = path => _ = Directory.CreateDirectory(path);
        try
        {
            var exception = Assert.Throws<AppSurfaceKeycloakException>(() => AppSurfaceKeycloakRealmGenerator.WriteRealmImport(options));

            Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.RealmEvidenceInvalid, exception.Code);
            Assert.Empty(Directory.EnumerateFiles(directory.Path, $".{Path.GetFileName(realmFile)}.*.tmp"));
        }
        finally
        {
            AppSurfaceKeycloakRealmGenerator.BeforeMoveForTesting = null;
        }
    }
}
