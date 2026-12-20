namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>
/// Represents a safe AppSurface Keycloak proof diagnostic with a stable code.
/// </summary>
public sealed class AppSurfaceKeycloakException : InvalidOperationException
{
    /// <summary>
    /// Creates a new exception with a stable diagnostic code and safe message.
    /// </summary>
    /// <param name="code">The AppSurface Keycloak diagnostic code.</param>
    /// <param name="message">The safe diagnostic message.</param>
    public AppSurfaceKeycloakException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    /// <summary>
    /// Gets the stable AppSurface Keycloak diagnostic code.
    /// </summary>
    public string Code { get; }

    /// <summary>Creates a supervised-execution diagnostic from a fixed code without exposing runtime input.</summary>
    internal static AppSurfaceKeycloakException ForSupervisedExecution(string code) => new(code,
        "Local supervised Keycloak execution could not establish its required ownership/readiness proof. Inspect the safe code and expected-owner record; use guarded recovery only after stopped verification. Docs: docs/supervised-keycloak-execution.md.");

    /// <summary>Creates the shared diagnostic when the realm-ready worker is unavailable.</summary>
    internal static AppSurfaceKeycloakException WorkerUnavailable() =>
        new(
            AppSurfaceKeycloakDiagnosticCodes.RealmReadyWorkerUnavailable,
            $"Problem: the AppSurface Keycloak realm-ready worker is unavailable. Cause: the AppHost cannot resolve the package-owned local verification payload. Fix: restore the AppHost package and run it with the supported .NET SDK. Docs: Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md. Code: {AppSurfaceKeycloakDiagnosticCodes.RealmReadyWorkerUnavailable}.");
}
