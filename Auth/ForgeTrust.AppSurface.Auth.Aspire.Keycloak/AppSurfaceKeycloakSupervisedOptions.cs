using System.Collections.Immutable;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Keycloak;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Opts a local Run into the qualified macOS ARM64 owner and Linux ARM64 container boundary.</summary>
/// <remarks>Candidate profile: registration is effect-free. Use the returned supervised run helper for owned stop and a process exit result.</remarks>
public sealed class AppSurfaceKeycloakSupervisedOptions
{
    private const string ImagePinFix = "Use an image name followed by @sha256: and 64 lowercase hexadecimal characters.";
    private const string QualifiedKeycloakRepository = "quay.io/keycloak/keycloak";
    private const string QualifiedKeycloakTag = "26.7.2";
    private const string QualifiedKeycloakDigest = "sha256:831330513f55695572286e521f94fcd3c7e285250ed5b848090265a33192f669";

    /// <summary>The digest-only default for the image qualified for persisted database ownership.</summary>
    internal const string QualifiedKeycloakImage = QualifiedKeycloakRepository + "@" + QualifiedKeycloakDigest;

    /// <summary>The same qualified image with its release tag for Docker and theme references.</summary>
    internal const string TaggedQualifiedKeycloakImage = QualifiedKeycloakRepository + ":" + QualifiedKeycloakTag + "@" + QualifiedKeycloakDigest;

    /// <summary>Gets or sets the stable private lease root shared by sibling worktrees.</summary>
    /// <remarks>Set an explicit absolute path when the operating system supplies no local application data directory.</remarks>
    public string LeaseRoot { get; set; } = GetDefaultLeaseRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
    /// <summary>Gets or sets an existing private parent for collision-resistant run directories.</summary>
    public string RunRoot { get; set; } = GetDefaultRunRoot();
    /// <summary>Gets or sets the exact per-user Docker Unix endpoint or <c>unix:///var/run/docker.sock</c>.</summary>
    public string DockerEndpoint { get; set; } = SupervisedDocker.GetUserSocketEndpoint();
    /// <summary>Gets or sets the pinned Linux ARM64 .NET image containing the worker's framework.</summary>
    public string RuntimeImage { get; set; } = "mcr.microsoft.com/dotnet/sdk@sha256:de4fe90a98845d75910b9769662465c84de1a934665c431279d1382b2bddc02b";
    /// <summary>Gets or sets the pinned Keycloak image qualified by this profile.</summary>
    public string KeycloakImage { get; set; } = QualifiedKeycloakImage;
    /// <summary>Immutable launch binding captured by registration. Absent for ordinary runs.</summary>
    internal SupervisedKeycloakBrandedImage? BrandedImage { get; private set; }

    /// <summary>Checks an independent review and selects the inspected Linux ARM64 manifest for supervised launch.</summary>
    /// <param name="review">Explicit approval of the captured plan, final image, public profile and optional test data.</param>
    /// <param name="plan">The captured 26.8.4 Corretto Alpine security plan.</param>
    /// <param name="evidence">Passing in-process inspection of that exact plan and final platform image.</param>
    /// <param name="repair">Result of preparing the captured two-class OpenTelemetry API replacement.</param>
    /// <returns>This options instance with <see cref="KeycloakImage"/> set to the reviewed reference.</returns>
    /// <remarks>Call before registration and configure the matching Linux ARM64 login theme and baseline.
    /// The review is limited to Keycloak 26.8.4, the pinned ARM64 source manifest and its exact OTel replacement group.
    /// Guava and MariaDB stay at their exact source JAR bytes. Keycloak 26.8.2 is rejected for new branded launches.
    /// Use typed private bindings for credentials. Omit this call to keep the stock 26.7.2 server.</remarks>
    /// <exception cref="AppSurfaceKeycloakException">The candidate differs from the supported review.</exception>
    public AppSurfaceKeycloakSupervisedOptions UseBrandedImage(AppSurfaceKeycloakBrandedImageReview review,
        CapturedKeycloakPlan plan, VerifiedKeycloakImageEvidence evidence, OpenTelemetryApiRepair repair)
    {
        BrandedImage = SupervisedKeycloakBrandedImage.Bind(review, plan, evidence, repair);
        KeycloakImage = review.Image.Value;
        return this;
    }

    /// <summary>Gets or sets the maximum transport startup wait; defaults to 120 seconds.</summary>
    public TimeSpan TransportReadyTimeout { get; set; } = TimeSpan.FromSeconds(120);
    /// <summary>Gets or sets the deadline for each required consumer seed; defaults to 120 seconds.</summary>
    public TimeSpan LocalSeedTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Validates and copies the current ownership and startup settings without discovering defaults again.</summary>
    internal AppSurfaceKeycloakSupervisedOptions Snapshot()
    {
        var snapshot = (AppSurfaceKeycloakSupervisedOptions)MemberwiseClone();
        var ownership = snapshot.SnapshotOwnership();
        const string timeoutFix = "Use a duration greater than zero and at most 10 minutes.";
        RequireOption(AppSurfaceKeycloakImageReference.HasPinnedDigest(snapshot.KeycloakImage), nameof(KeycloakImage), ImagePinFix);
        RequireOption(ValidTimeout(snapshot.TransportReadyTimeout), nameof(TransportReadyTimeout), timeoutFix);
        RequireOption(ValidTimeout(snapshot.LocalSeedTimeout), nameof(LocalSeedTimeout), timeoutFix);
        snapshot.LeaseRoot = ownership.LeaseRoot;
        snapshot.RunRoot = ownership.RunRoot;
        return snapshot;
    }

    /// <summary>Validates and captures the ownership settings needed by both normal startup and guarded recovery.</summary>
    /// <remarks>The Docker inventory client checks the endpoint before running a Docker command.</remarks>
    internal OwnershipSettings SnapshotOwnership()
    {
        const string pathFix = "Use a fully qualified path without commas or control characters.";
        var leaseRoot = LeaseRoot;
        var runRoot = RunRoot;
        var runtimeImage = RuntimeImage;
        RequireOption(ValidRoot(leaseRoot), nameof(LeaseRoot), pathFix);
        RequireOption(ValidRoot(runRoot), nameof(RunRoot), pathFix);
        RequireOption(AppSurfaceKeycloakImageReference.HasPinnedDigest(runtimeImage), nameof(RuntimeImage), ImagePinFix);
        return new(Path.GetFullPath(leaseRoot), Path.GetFullPath(runRoot), DockerEndpoint, runtimeImage);
    }

    /// <summary>The filesystem and Docker inputs shared by launch and guarded recovery.</summary>
    /// <param name="LeaseRoot">The absolute root for the shared ownership lease.</param>
    /// <param name="RunRoot">The absolute parent of the owner-specific run directory.</param>
    /// <param name="DockerEndpoint">The configured local Docker socket endpoint.</param>
    /// <param name="RuntimeImage">The digest-pinned runtime reference for the worker and metadata observer.</param>
    internal readonly record struct OwnershipSettings(string LeaseRoot, string RunRoot, string DockerEndpoint, string RuntimeImage);

    private static bool ValidRoot(string value) =>
        Path.IsPathFullyQualified(value) && !value.Any(char.IsControl) && !value.Contains(',');

    private static bool ValidTimeout(TimeSpan value) => value > TimeSpan.Zero && value <= TimeSpan.FromMinutes(10);

    private static void RequireOption(bool valid, string optionName, string fix)
    {
        if (!valid) throw InvalidRegistration($"SupervisedExecution.{optionName} is invalid.", fix);
    }

    /// <summary>Describes a rejected supervised setting with safe guidance and the existing diagnostic code.</summary>
    /// <remarks>Use fixed messages that name the setting without including supplied values.</remarks>
    internal static AppSurfaceKeycloakException InvalidRegistration(string problem, string fix)
    {
        const string code = AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding;
        return new(code,
            $"Problem: {problem} Fix: {fix} Docs: docs/supervised-keycloak-execution.md#defaults-and-constraints. Code: {code}.");
    }

    /// <summary>Builds the lease root under the OS local application data directory, when available.</summary>
    /// <returns>An absolute lease root, or an empty path that requires an explicit override before registration.</returns>
    internal static string GetDefaultLeaseRoot(string localApplicationData) =>
        Path.IsPathFullyQualified(localApplicationData)
            ? PathUtils.PathUnder(localApplicationData, "AppSurface", "Keycloak", "leases")
            : string.Empty;

    /// <summary>Builds the default run root from the physical path of the given or OS temporary directory.</summary>
    internal static string GetDefaultRunRoot(string? temporaryDirectory = null) =>
        PathUtils.PathUnder(PathUtils.ResolvePhysicalDirectory(new DirectoryInfo(temporaryDirectory ?? Path.GetTempPath())),
            "appsurface-keycloak-runs");
}

/// <summary>Describes a copied framework-dependent consumer payload executed inside the owned namespace.</summary>
/// <param name="Name">Unique lower-case resource name from 3 to 63 characters. Package-owned roles and generated container names are reserved.</param>
/// <param name="PayloadDirectory">Absolute output directory containing the complete portable publish closure.</param>
/// <param name="AssemblyName">Simple DLL filename in that directory.</param>
/// <param name="Arguments">Nonsecret arguments. Use only public metadata and private-input paths.</param>
/// <remarks>No checkout project is launched. The directory is copied after ownership acquisition. No secret may appear in arguments.</remarks>
public sealed record AppSurfaceKeycloakSupervisedWorkload(string Name, string PayloadDirectory, string AssemblyName,
    ImmutableArray<string> Arguments)
{
    /// <summary>Gets nonsecret environment settings for the consumer workload.</summary>
    /// <remarks>The runtime reserves <c>NUGET_PACKAGES</c> and <c>HOME</c>. Use private typed bindings for credentials.</remarks>
    public ImmutableDictionary<string, string> Environment { get; init; } = ImmutableDictionary<string, string>.Empty;
    /// <summary>Gets consumer-owned private JSON field to typed parameter bindings. Values are resolved only under the owner lease.</summary>
    public ImmutableDictionary<string, IResourceBuilder<ParameterResource>> PrivateInputs { get; init; } = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty;
}

/// <summary>Returns the final process-level outcome after verified owned teardown.</summary>
/// <param name="ExitCode">Zero for clean cancellation/success, nonzero for required-gate or shutdown failure.</param>
/// <param name="Code">Safe stable diagnostic code.</param>
/// <param name="OwnerId">Opaque run owner identifier.</param>
/// <param name="ActiveRetained">Whether this run's active marker remains or its absence could not be verified under the lease.</param>
/// <param name="StopSeconds">Observed shared stop/verify/cleanup duration.</param>
public sealed record AppSurfaceKeycloakSupervisedResult(int ExitCode, string Code, string OwnerId, bool ActiveRetained, double StopSeconds);

/// <summary>Returns a verification-only recovery result; a successful result never continues ordinary startup.</summary>
/// <param name="Kind">RecoveryOnlyCompleted on success.</param>
/// <param name="WorkloadsStarted">Always false.</param>
/// <param name="Cleared">Whether only the verified expected active marker was cleared.</param>
public sealed record AppSurfaceKeycloakSupervisedRecoveryResult(string Kind, bool WorkloadsStarted, bool Cleared);
