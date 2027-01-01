using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Names shared by the generated SDK drivers and the tasks that inspect their effective imports.</summary>
internal static class PathPolicyMsBuild
{
    /// <summary>Environment property holding the validator assembly path for each SDK process.</summary>
    internal const string ValidatorProperty = "PathPolicyValidator";

    /// <summary>Unevaluated property reference used by the drivers' UsingTask elements.</summary>
    internal const string ValidatorReference = "$(" + ValidatorProperty + ")";

    /// <summary>Global import hook used by a batch capture or an isolated Docs overlay.</summary>
    internal const string CaptureImportProperty = "CustomAfterMicrosoftCommonTargets";

    /// <summary>Unevaluated import expression used to detect an existing hook before installing ours.</summary>
    internal const string CaptureImportReference = "$(" + CaptureImportProperty + ")";

    /// <summary>Target invoked for each admitted owner after verifying its defining import.</summary>
    internal const string CaptureTarget = "PathPolicyCapture";

    /// <summary>Encodes a literal path embedded in a traversal item or an MSBuild command-line property.</summary>
    /// <param name="path">Unescaped filesystem path, including any literal percent sequences.</param>
    /// <returns>MSBuild escapes for item syntax and the comma and semicolon property delimiters.</returns>
    /// <remarks>Use only at the MSBuild syntax boundary. File APIs and evaluated property comparisons use the original path.</remarks>
    internal static string EscapePath(string path) =>
        string.Concat(path.Select(c => "%$@();,' *?".Contains(c) ? $"%{(int)c:X2}" : c.ToString()));
}

/// <summary>Global settings shared by SDK discovery and compiler capture. Equal settings identify compatible builds.</summary>
/// <param name="Configuration">Configuration of the isolated snapshot.</param>
/// <param name="TargetFramework">Explicit inner build, or null during initial discovery and for file-based programs.</param>
/// <param name="Locked">Whether compiler capture must honor the owner's checked-in package lock.</param>
/// <param name="StandaloneConsumer">Whether the consumer is built outside repository props and targets.</param>
/// <param name="FileBasedConsole">Whether the sample's explicit package directives replace central versions.</param>
internal readonly record struct PathPolicyBuildSettings(
    string Configuration, string? TargetFramework, bool Locked, bool StandaloneConsumer, bool FileBasedConsole)
{
    /// <summary>Name of the automatic MSBuild response file searched from a command-line project upwards.</summary>
    internal const string DirectoryResponseFile = "Directory.Build.rsp";

    /// <summary>Name of the automatic response file beside an MSBuild entry project.</summary>
    internal const string ProjectResponseFile = "MSBuild.rsp";

    /// <summary>Applies the same repository import policy before discovery and before any build.</summary>
    /// <param name="entry">Normalized repository-relative project or file-based entry path.</param>
    /// <param name="configuration">Requested build configuration.</param>
    /// <returns>Settings that let the SDK discover the framework without running restore.</returns>
    internal static PathPolicyBuildSettings ForEvaluation(string entry, string configuration)
    {
        var fileBasedConsole = entry == "examples/file-based-console/Program.cs";
        return new(configuration, TargetFramework: null, Locked: false,
            StandaloneConsumer: fileBasedConsole || entry.StartsWith(
                "tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/consumer/", StringComparison.Ordinal),
            FileBasedConsole: fileBasedConsole);
    }

    /// <summary>Optional Docs import for inventory. The isolated compiler build receives the same hook via its fixture arguments.</summary>
    internal string? DocsOverlayPath { get; init; }

    /// <summary>Resolves the framework and restore policy before selecting individual or batch capture.</summary>
    /// <param name="input">Absolute project or script path in the snapshot.</param>
    /// <param name="entry">Normalized repository-relative entry path.</param>
    /// <param name="configuration">Requested build configuration.</param>
    /// <param name="framework">Explicit target, omitted during discovery and for file-based programs.</param>
    /// <param name="docsOverlayPath">When present, Docs consumers use normal project locks instead of a private feed.</param>
    /// <returns>Compiler settings for inventory and build. Isolated package fixtures supply their own locks.</returns>
    internal static PathPolicyBuildSettings ForCapture(string input, string entry, string configuration,
        string? framework = null, string? docsOverlayPath = null)
    {
        var family = PathPolicyFixtureFeed.GetPackageFamily(entry);
        var usesProjectLock = family is null || (family == PathPolicyFixturePackages.DocsCandidate && docsOverlayPath is not null);
        return ForEvaluation(entry, configuration) with
        {
            TargetFramework = framework,
            Locked = usesProjectLock
                && File.Exists(PathUtils.PathUnder(Path.GetDirectoryName(input)!, "packages.lock.json")),
        };
    }

    private Dictionary<string, string> GlobalProperties()
    {
        var properties = new Dictionary<string, string> { ["Configuration"] = Configuration };
        if (!string.IsNullOrEmpty(TargetFramework))
            properties["TargetFramework"] = TargetFramework;
        if (StandaloneConsumer)
        {
            properties["ImportDirectoryBuildProps"] = "false";
            properties["ImportDirectoryBuildTargets"] = "false";
        }
        if (FileBasedConsole)
            properties["ManagePackageVersionsCentrally"] = "false";
        return properties;
    }

    /// <summary>Creates the compiler property map used to check imports before installing the batch capture hook.</summary>
    /// <returns>A fresh map of the global properties common to inventory and compiler builds.</returns>
    internal Dictionary<string, string> CaptureProperties()
    {
        var properties = GlobalProperties();
        properties["ProvideCommandLineArgs"] = "true";
        properties["EmitCompilerGeneratedFiles"] = "true";
        if (DocsOverlayPath is not null)
            properties[PathPolicyMsBuild.CaptureImportProperty] = PathPolicyMsBuild.EscapePath(DocsOverlayPath);
        if (Locked)
            properties["RestoreLockedMode"] = "true";
        return properties;
    }

    /// <summary>Starts a file-based SDK item query without requesting compilation or locked restore.</summary>
    /// <param name="input">Absolute file-based entry path.</param>
    /// <returns>Mutable arguments for adding the caller's item or property queries.</returns>
    internal List<string> EvaluationArguments(string input) =>
        ["build", input, .. PropertyArguments(GlobalProperties())];

    /// <summary>Queries a project as the SDK entry point so MSBuild applies its automatic response file.</summary>
    /// <param name="project">Absolute project path in the snapshot.</param>
    /// <param name="output">Fresh path for the complete JSON response, independent of the bounded process log.</param>
    /// <param name="includeSources">Request source items only when discovering an explicit framework's owners.</param>
    /// <returns>MSBuild arguments for reading the compiler's evaluated items before build targets run.</returns>
    /// <remarks>Quote the result filename inside the switch. MSBuild splits unquoted commas and semicolons
    /// and treats percent escapes in this filename literally.</remarks>
    internal List<string> InventoryArguments(string project, string output, bool includeSources) =>
        ["msbuild", project, "-nologo", .. PropertyArguments(CaptureProperties()),
            "-getProperty:TargetFramework,TargetFrameworks",
            includeSources ? "-getItem:Compile,ProjectReference," + StagedFixtureSource.ItemName : "-getItem:ProjectReference",
            $"-getResultOutputFile:\"{output}\""];

    /// <summary>Defines both the grouping key and the MSBuild settings for an ordering restore.</summary>
    /// <returns>Capture settings without an inner framework, so dependencies restore their own frameworks.</returns>
    internal PathPolicyBuildSettings ForOrderingRestore() => this with { TargetFramework = null };

    /// <summary>Restores an owner or traversal without compiling, so ordering can account for newly visible references.</summary>
    /// <param name="input">Absolute project or restore driver path. Individual projects retain automatic response files.</param>
    /// <returns>Capture settings without an explicit framework. Each dependency restores its own framework and lock file.</returns>
    internal List<string> RestoreArguments(string input) =>
        ["msbuild", input, "-nologo", "-v:q", "-t:Restore", .. PropertyArguments(ForOrderingRestore().CaptureProperties())];

    /// <summary>Requests a normal Build with the compiler inputs needed for semantic analysis.</summary>
    /// <param name="input">Absolute SDK project, traversal driver or file-based entry path.</param>
    /// <returns>Mutable arguments for adding the capture transport or isolated fixture feed.</returns>
    internal List<string> CaptureArguments(string input) =>
        ["build", input, "-t:Build", .. PropertyArguments(CaptureProperties())];

    private static IEnumerable<string> PropertyArguments(Dictionary<string, string> properties) =>
        properties.Select(property => $"-p:{property.Key}={property.Value}");
}
