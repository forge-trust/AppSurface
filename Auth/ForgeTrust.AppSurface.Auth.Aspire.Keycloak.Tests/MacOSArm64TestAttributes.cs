using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

/// <summary>Identifies the native process that can exercise the supervised Keycloak adapter.</summary>
internal static class MacOSArm64TestPlatform
{
    internal const string SkipReason = "Requires a macOS ARM64 process for supervised Keycloak.";

    [SupportedOSPlatformGuard("macos")]
    internal static bool IsSupported => OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
}

/// <summary>Runs the test on the supervised adapter's native macOS ARM64 process.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class MacOSArm64FactAttribute : FactAttribute
{
    public MacOSArm64FactAttribute()
    {
        if (!MacOSArm64TestPlatform.IsSupported) Skip = MacOSArm64TestPlatform.SkipReason;
    }
}

/// <summary>Runs the test rows on the supervised adapter's native macOS ARM64 process.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class MacOSArm64TheoryAttribute : TheoryAttribute
{
    public MacOSArm64TheoryAttribute()
    {
        if (!MacOSArm64TestPlatform.IsSupported) Skip = MacOSArm64TestPlatform.SkipReason;
    }
}
