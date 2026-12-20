namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

public sealed class AppSurfaceKeycloakSupervisedImageTests
{
    [Fact]
    public void QualifiedImageIdentity_IgnoresTagWhenRepositoryAndDigestMatch()
    {
        const string digest = "sha256:831330513f55695572286e521f94fcd3c7e285250ed5b848090265a33192f669";

        Assert.True(AppSurfaceKeycloakSupervisedRun.HasQualifiedKeycloakImageIdentity(
            $"quay.io/keycloak/keycloak:alternate-release@{digest}"));
        Assert.True(AppSurfaceKeycloakSupervisedRun.HasQualifiedKeycloakImageIdentity(
            AppSurfaceKeycloakSupervisedOptions.QualifiedKeycloakImage));
        Assert.False(AppSurfaceKeycloakSupervisedRun.HasQualifiedKeycloakImageIdentity(
            $"quay.io/other/keycloak:alternate-release@{digest}"));
        Assert.False(AppSurfaceKeycloakSupervisedRun.HasQualifiedKeycloakImageIdentity(
            $"quay.io/keycloak/keycloak:alternate-release@sha256:{new string('a', 64)}"));
        Assert.False(AppSurfaceKeycloakSupervisedRun.HasQualifiedKeycloakImageIdentity("not-an-immutable-image"));
    }
}
