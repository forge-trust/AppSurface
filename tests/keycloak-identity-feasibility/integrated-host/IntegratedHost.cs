using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Aspire.Keycloak;
using ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Explicit local paths, ports and volume decisions. Reuse always names the original PostgreSQL creator.</summary>
internal sealed record CombinedRun(string LeaseRoot, string RunRoot, string Volume, int KeycloakPort, int WebPort,
    string DatabaseDirectory, string SeedDirectory, string WebDirectory, string? DatabaseCreator,
    string Scenario = "normal");

/// <summary>Private callbacks for execution-time parameter resolution. Never serialize the returned values.</summary>
internal sealed record CombinedBindings(Func<string> Admin, Func<string> Client, Func<string> Google,
    Func<string> User, Func<string> Database, Func<string> Reader);

/// <summary>Live ARM64 inputs supplied together by the capture host. Only the independent review may select
/// the image and existing test volume. Never deserialize an inspection to construct this object.</summary>
internal sealed record InspectedLaunch(AppSurfaceKeycloakBrandedImageReview Review, CapturedKeycloakPlan Plan,
    VerifiedKeycloakImageEvidence Inspection, OpenTelemetryApiRepair Repair, RuntimeUpdatePolicy Update,
    KeycloakBuildContext Context, string ThemeDirectory, string BaselineDirectory);

/// <summary>Registers the adopted application graph through the public adapter only.</summary>
internal static class IntegratedHost
{
    private const string SyntheticBaseline = "ac0bdaa0d337ac803434ec5c44e7f3769a4d2ed267ae347a2486d168dd5b9b2e";

    /// <summary>Hold startup until the independent caller checks the owner, reviewed transfer and live plan.
    /// The finite migration and mapping workloads then hold the two managed-read barriers.</summary>
    /// <remarks>Supply a local Run builder, private callback bindings and the same in-process inspection.
    /// Cancel on observer failure and await the supervisor's own bounded stop before exiting.</remarks>
    internal static async Task<AppSurfaceKeycloakSupervisedResult> RunAsync(IDistributedApplicationBuilder builder,
        CombinedRun input, CombinedBindings bindings, InspectedLaunch launch,
        Func<JsonElement, CancellationToken, Task> beforeStart, CancellationToken cancellationToken)
    {
        var review = launch.Review;
        if (review.ExistingVolume is not { } volume || volume.Name != input.Volume
            || review.Profile is not { ThemeName: "harbor", SettingPrefix: "HARBOR" }
            || review.Profile.TemplateSha256 == SyntheticBaseline
            || launch.Plan.ResolutionDigest is null || launch.Update.Platform != "linux/arm64")
            throw new InvalidDataException("Missing or incompatible inspected launch.");

        launch.Context.Verify(cancellationToken);
        var execution = Execution(input).UseBrandedImage(review, launch.Plan, launch.Inspection, launch.Repair);
        var theme = new AppSurfaceKeycloakThemeOptions(review.Profile.ThemeName, launch.ThemeDirectory, review.Image)
        {
            Platform = "linux/arm64",
            TemplateBaselineDirectory = launch.BaselineDirectory
        };
        var resource = Register(builder, input, bindings, execution, theme);
        var run = resource.SupervisedRun!;
        var source = launch.Plan.Recipe.SourceImage;
        var projection = JsonSerializer.SerializeToElement(new
        {
            owner = run.OwnerId,
            volume,
            issuer = resource.Configuration.Authority,
            webPort = input.WebPort,
            databaseCreator = input.DatabaseCreator ?? run.OwnerId,
            planDigest = launch.Plan.Digest,
            recipeDigest = launch.Plan.RecipeDigest,
            policyDigest = launch.Plan.PolicyDigest,
            updatePolicySha256 = Convert.ToHexStringLower(SHA256.HashData(launch.Update.Write())),
            resolutionSha256 = launch.Plan.ResolutionDigest,
            contextDigest = launch.Context.Digest,
            sourceImage = new { source.Platform, source.Index, source.PlatformManifest, source.ConfigDigest, source.DiffIds },
            inputImages = launch.Inspection.InputImages,
            image = launch.Inspection.Image,
            theme = review.Profile.ThemeName,
            entrypoint = launch.Plan.Recipe.EntrypointPath,
            launchDigest = HarborLaunchDigest(review.Profile),
            wrapperSha256 = review.Profile.EntrypointSha256,
            templateBaselineSha256 = launch.Inspection.TemplateBaselineSha256,
            repair = new { launch.Repair.OriginalSha256, launch.Repair.PristineSha256, launch.Repair.DerivedSha256 }
        });
        await beforeStart(projection, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        launch.Context.Verify(cancellationToken);
        return await run.RunAsync(builder.Build(), cancellationToken);
    }

    /// <summary>Bind the three approved public links before start. The observer repeats the hash from Docker.</summary>
    private static string HarborLaunchDigest(AppSurfaceKeycloakBrandedProfile profile) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            profile.EntrypointPath,
            "HARBOR_PRIVACY_URL=" + profile.LegalOrigin + "/privacy/",
            "HARBOR_TERMS_URL=" + profile.LegalOrigin + "/terms/",
            "HARBOR_SUPPORT_URL=" + profile.SupportOrigin + "/support/"
        })));

    /// <summary>Ensure the confidential declaration and database graph compile and register without starting
    /// workloads. This control uses stock defaults and returns only the configuration projection.</summary>
    internal static AppSurfaceKeycloakConfigurationProjection CheckRegistration(IDistributedApplicationBuilder builder,
        CombinedRun input, CombinedBindings bindings) =>
        Register(builder, input, bindings, Execution(input), null).Configuration;

    private static AppSurfaceKeycloakSupervisedOptions Execution(CombinedRun input) => new()
    {
        LeaseRoot = input.LeaseRoot,
        RunRoot = input.RunRoot,
        LocalSeedTimeout = TimeSpan.FromSeconds(input.Scenario == "timeout" ? 40 : 60)
    };

    private static AppSurfaceKeycloakResource Register(IDistributedApplicationBuilder builder, CombinedRun input,
        CombinedBindings bindings, AppSurfaceKeycloakSupervisedOptions execution, AppSurfaceKeycloakThemeOptions? theme)
    {
        if (input.Scenario is not ("normal" or "migration-failure" or "timeout" or "cancel" or "seed-failure" or "map-failure"))
            throw new InvalidDataException("Unknown combined control.");

        var admin = builder.AddParameter("admin-name", () => "proof-admin");
        var password = builder.AddParameter("admin-password", bindings.Admin, secret: true);
        var credentials = new AppSurfaceKeycloakCredentialBindings
        {
            ClientSecret = builder.AddParameter("client-password", bindings.Client, secret: true)
        };
        credentials.IdentityProviderSecrets.Add("google", builder.AddParameter("google-password", bindings.Google, secret: true));
        var resource = builder.AddAppSurfaceKeycloak("identity", admin, password, credentials,
            options => Configure(options, input, execution, theme));
        var run = resource.SupervisedRun!;
        run.WithPublicInputs(new Dictionary<string, string>
        {
            ["SeedMode"] = input.Scenario == "seed-failure" ? "fail" : "success"
        });
        var data = input.Volume + "-pg";
        run.WithPostgres(new()
        {
            DatabaseName = "school_portal",
            DataVolume = input.DatabaseCreator is { } creator
                ? AppSurfaceKeycloakPostgresVolume.Reuse(data, creator)
                : AppSurfaceKeycloakPostgresVolume.Create(data),
            DatabasePassword = builder.AddParameter("db-password", bindings.Database, secret: true),
            ReaderPassword = builder.AddParameter("reader-password", bindings.Reader, secret: true),
            Migration = Step("migration", input.Scenario switch
            {
                "migration-failure" => "fail",
                "timeout" or "cancel" => "timeout",
                _ => "migrate"
            }),
            IdentitySeed = new("identity-seed", input.SeedDirectory, "MixedSeed.dll",
                ["/proof/public/config.json", "/proof/private/input.json", "/proof/state/seed-result.json"])
            {
                PrivateInputs = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty
                    .Add("AdminUsername", admin).Add("AdminPassword", password)
                    .Add("UserPassword", builder.AddParameter("user-password", bindings.User, secret: true))
            },
            SubjectMapping = Step("subject-map", input.Scenario == "map-failure" ? "map-failure"
                : input.DatabaseCreator is null ? "map" : "verify-map"),
            Web = new("real-web", input.WebDirectory, "MixedWeb.dll", ["/proof/public/config.json"])
        });
        return resource;

        AppSurfaceKeycloakSupervisedWorkload Step(string name, string step) =>
            new(name, input.DatabaseDirectory, "Database.dll", [])
            {
                Environment = ImmutableDictionary<string, string>.Empty.Add("FIXTURE_STEP", step)
            };
    }

    /// <summary>Set the complete synthetic Skoolit profile. The issuer stays on loopback across web-port changes.</summary>
    internal static void Configure(AppSurfaceKeycloakOptions options, CombinedRun input,
        AppSurfaceKeycloakSupervisedOptions execution, AppSurfaceKeycloakThemeOptions? theme)
    {
        var profile = SupervisedFixtureIdentity.GetProfile(SupervisedFixture.Skoolit);
        options.SupervisedExecution = execution;
        options.LoginTheme = theme;
        options.PersistentVolumeName = input.Volume;
        options.KeycloakPort = input.KeycloakPort;
        options.WebProofPort = input.WebPort;
        options.Realm = profile.Realm;
        options.ClientId = profile.ClientId;
        options.CallbackPath = profile.CallbackPath;
        options.SignedOutCallbackPath = profile.SignedOutCallbackPath;
        options.ClientMode = KeycloakClientMode.Confidential;
        options.RequireIdentitySeed = true;
        options.SeededUsers.Clear();
        options.Mappers.Add(new("skoolit app user id", SupervisedFixtureIdentity.ApplicationSubjectClaim,
            UserAttribute: SupervisedFixtureIdentity.SkoolitApplicationSubjectAttribute));
        options.Mappers.Add(new("skoolit identity provider alias", "identity_provider", SessionNote: "identity_provider"));
        options.IdentityProviders.Add(new("google", "synthetic-proof-client"));
        var web = new Uri(SupervisedFixtureIdentity.TunnelWebOrigin);
        options.ApprovedHttpsOrigins.Add(web);
        options.ApprovedHttpsOrigins.Add(new Uri(SupervisedFixtureIdentity.TunnelAuthorityOrigin));
        var origins = from port in new[] { input.WebPort, 5000, 5055 }.Distinct()
                      from host in new[] { "localhost", "127.0.0.1" }
                      select new Uri($"http://{host}:{port}");
        foreach (var origin in origins.Append(web))
        {
            options.WebOrigins.Add(origin);
            options.RedirectUris.Add(new Uri(origin, profile.CallbackPath));
            options.PostLogoutRedirectUris.Add(new Uri(origin, profile.SignedOutCallbackPath));
        }
    }
}
