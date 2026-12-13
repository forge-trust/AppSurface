using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Global settings shared by SDK discovery and compiler capture. Equal settings identify compatible builds.</summary>
/// <param name="Configuration">Configuration of the isolated snapshot.</param>
/// <param name="TargetFramework">Explicit inner build, or null during initial discovery and for file-based programs.</param>
/// <param name="Locked">Whether compiler capture must honor the owner's checked-in package lock.</param>
/// <param name="StandaloneConsumer">Whether the consumer is built outside repository props and targets.</param>
/// <param name="FileBasedConsole">Whether the sample's explicit package directives replace central versions.</param>
internal readonly record struct PathPolicyBuildSettings(
    string Configuration, string? TargetFramework, bool Locked, bool StandaloneConsumer, bool FileBasedConsole)
{
    /// <summary>Applies the same repository import policy before discovery and before any build.</summary>
    /// <param name="entry">Normalized repository-relative project or file-based entry path.</param>
    /// <param name="configuration">Requested build configuration.</param>
    /// <returns>Settings that let the SDK discover the framework without running restore.</returns>
    internal static PathPolicyBuildSettings ForEvaluation(string entry, string configuration) =>
        new(configuration, TargetFramework: null, Locked: false,
            StandaloneConsumer: entry.StartsWith("tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/consumer/", StringComparison.Ordinal),
            FileBasedConsole: entry == "examples/file-based-console/Program.cs");

    /// <summary>Resolves the framework and restore policy before selecting individual or batch capture.</summary>
    /// <param name="input">Absolute project or script path in the snapshot.</param>
    /// <param name="entry">Normalized repository-relative entry path.</param>
    /// <param name="configuration">Requested build configuration.</param>
    /// <param name="framework">Evaluated project framework. File-based programs choose their own.</param>
    /// <param name="fixtureFeed">An isolated package fixture supplies its own lock and must build individually.</param>
    /// <returns>Settings for a completed compiler build, including early imports conditioned on the framework.</returns>
    internal static PathPolicyBuildSettings ForCapture(string input, string entry, string configuration,
        string? framework = null, PathPolicyFixtureFeed? fixtureFeed = null) =>
        ForEvaluation(entry, configuration) with
        {
            TargetFramework = framework,
            Locked = fixtureFeed is null && File.Exists(PathUtils.PathUnder(Path.GetDirectoryName(input)!, "packages.lock.json")),
        };

    /// <summary>Creates a fresh property map for MSBuild evaluation or the equivalent SDK command line.</summary>
    /// <returns>Global properties visible before the SDK imports Directory.Build.props.</returns>
    internal Dictionary<string, string> GlobalProperties()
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

    /// <summary>Starts an SDK evaluation with the same properties as the in-process inventory.</summary>
    /// <param name="input">Absolute SDK project, traversal driver or file-based entry path.</param>
    /// <returns>Mutable arguments for adding the caller's item or property queries.</returns>
    internal List<string> EvaluationArguments(string input) =>
        ["build", input, .. GlobalProperties().Select(property => $"-p:{property.Key}={property.Value}")];

    /// <summary>Requests a normal Build with the compiler inputs needed for semantic analysis.</summary>
    /// <param name="input">Absolute SDK project, traversal driver or file-based entry path.</param>
    /// <returns>Mutable arguments for adding the capture transport or isolated fixture feed.</returns>
    internal List<string> CaptureArguments(string input)
    {
        var arguments = EvaluationArguments(input);
        arguments.AddRange(["-t:Build", "-p:ProvideCommandLineArgs=true", "-p:EmitCompilerGeneratedFiles=true"]);
        if (Locked)
            arguments.Add("-p:RestoreLockedMode=true");
        return arguments;
    }
}
