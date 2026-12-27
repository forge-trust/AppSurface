using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Aspire.Keycloak;
using ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>Registers a test-owned branded server with a confidential client using public APIs only.</summary>
/// <remarks>The host supplies independent approvals and inspected inputs in process. Register the required seed
/// and web workload on the returned run before building the AppHost. No credentials are read here.</remarks>
internal static class ReviewedBrandedLaunch
{
    /// <summary>Applies a reviewed image and its private live theme copy to the normal supervised registration.</summary>
    /// <param name="builder">Local AppHost builder that owns every parameter.</param>
    /// <param name="adminUsername">Typed administrator username.</param>
    /// <param name="adminPassword">Secret administrator password parameter.</param>
    /// <param name="credentials">Same-builder secret bindings including the client secret.</param>
    /// <param name="review">Independent approval with optional existing test volume identity.</param>
    /// <param name="plan">Live captured Linux ARM64 security plan.</param>
    /// <param name="evidence">Successful inspection of this plan and final local manifest.</param>
    /// <param name="repair">Verified repair result for the exact captured API replacement.</param>
    /// <param name="themeDirectory">Private editable copy of the approved login theme root.</param>
    /// <param name="baselineDirectory">Root containing the single reviewed upstream login template.</param>
    /// <param name="volumeName">New or independently reviewed test volume name.</param>
    internal static AppSurfaceKeycloakSupervisedRun Register(
        IDistributedApplicationBuilder builder, IResourceBuilder<ParameterResource> adminUsername,
        IResourceBuilder<ParameterResource> adminPassword, AppSurfaceKeycloakCredentialBindings credentials,
        AppSurfaceKeycloakBrandedImageReview review, CapturedKeycloakPlan plan,
        VerifiedKeycloakImageEvidence evidence, OpenTelemetryApiRepair repair,
        string themeDirectory, string baselineDirectory, string volumeName)
    {
        var execution = new AppSurfaceKeycloakSupervisedOptions().UseBrandedImage(review, plan, evidence, repair);
        var keycloak = builder.AddAppSurfaceKeycloak("identity", adminUsername, adminPassword, credentials, options =>
        {
            options.SupervisedExecution = execution;
            options.LoginTheme = new(review.Profile.ThemeName, themeDirectory, review.Image)
            {
                Platform = "linux/arm64",
                TemplateBaselineDirectory = baselineDirectory
            };
            options.ClientMode = KeycloakClientMode.Confidential;
            options.RequireIdentitySeed = true;
            options.SeededUsers.Clear();
            options.PersistentVolumeName = volumeName;
        });
        return keycloak.SupervisedRun!;
    }
}
