namespace ForgeTrust.AppSurface.Testing;

/// <summary>Environment keys and relative file names shared by the renamed identity probes and their test controllers.</summary>
/// <remarks>
/// Set the root and mode for the selected executable only. The probe checks its own name and
/// requires a nonempty root before impersonating the tool. Resolve each file under that root
/// with <see cref="TestPathUtils.PathUnder"/>. The controller owns the root until all children exit.
/// </remarks>
public static class IdentityProbeProtocol
{
    /// <summary>Directory for the renamed dotnet host's markers and process IDs.</summary>
    public const string SdkRootVariable = "APPSURFACE_IDENTITY_SDK_PROBE_ROOT";
    /// <summary>SDK scenario to simulate. An unset value selects a successful version query.</summary>
    public const string SdkModeVariable = "APPSURFACE_IDENTITY_SDK_PROBE_MODE";
    /// <summary>Last mode observed by the SDK probe.</summary>
    public const string SdkObservedFile = "sdk-probe.observed";
    /// <summary>One line per version query in count mode.</summary>
    public const string SdkInvocationsFile = "sdk-probe.invocations";
    /// <summary>Marker that distinguishes the initial SDK query from subsequent queries.</summary>
    public const string SdkFirstQueryFile = "sdk-probe.first-query";
    /// <summary>Process ID for a blocking SDK query.</summary>
    public const string SdkPidFile = "sdk-probe.pid";
    /// <summary>Process ID of the SDK host that exits while its child holds the output pipe.</summary>
    public const string SdkRootPidFile = "sdk-probe.root-pid";
    /// <summary>Process ID of the child holding the SDK output pipe.</summary>
    public const string SdkChildPidFile = "sdk-probe.child-pid";
    /// <summary>Creating this marker releases a waiting SDK probe or pipe holder.</summary>
    public const string SdkStopFile = "stop-sdk-probe";

    /// <summary>Directory for the renamed Git host's inventory, markers and process ID.</summary>
    public const string GitRootVariable = "APPSURFACE_IDENTITY_GIT_PROBE_ROOT";
    /// <summary>Git scenario to simulate. An unrecognized mode returns a command failure.</summary>
    public const string GitModeVariable = "APPSURFACE_IDENTITY_GIT_PROBE_MODE";
    /// <summary>JSON array of file names the controller supplies for Git inventory queries.</summary>
    public const string GitInventoryFile = "git-probe-files.json";
    /// <summary>Number of inventory commands observed, including stage-only queries and overflow retries.</summary>
    public const string GitInventoryQueryCountFile = "git-probe-listing-count";
    /// <summary>Process ID for a blocking Git command.</summary>
    public const string GitPidFile = "git-probe.pid";
    /// <summary>Creating this marker releases a waiting Git probe.</summary>
    public const string GitStopFile = "stop-git-probe";
}
