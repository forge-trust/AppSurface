using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>Recomputes the coverage launch inputs for both read-only explanation and local receipt ownership.</summary>
/// <remarks>
/// Only evaluate projects selected by the declared solution and present in the producer's Git input inventory.
/// Evaluation trusts the project's MSBuild code. Never restore packages, run targets or start a child session here.
/// The enclosing key callback supplies a single bounded deadline for discovery and all framework queries.
/// </remarks>
internal static class CoverageReloadProbe
{
    /// <summary>Returns null on incomplete selection or unverifiable settings. A miss still permits fresh preflight.</summary>
    internal static async Task<CoverageReloadIdentity?> CaptureAsync(EvidenceProducerDeclaration producer,
        string root, string solution, CancellationToken token)
    {
        if (producer.Inputs is not { } inputs || producer.CoverageScope is not null) return null;
        var files = (await EvidenceProducerIdentityBuilder.ReadExistingInventoryAsync(root, token).ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);
        bool Declared(string path) => files.Contains(path)
            && inputs.Include.Any(pattern => EvidenceProducerInputPattern.MatchesPath(pattern, path, token))
            && !(inputs.Exclude ?? []).Any(pattern => EvidenceProducerInputPattern.MatchesPath(pattern, path, token));

        var relative = Path.GetRelativePath(root, solution).Replace(Path.DirectorySeparatorChar, '/');
        if (!Declared(relative)) return null;
        var selected = EvidenceProducerIdentityBuilder.ResolveContainedPath(root, relative);
        if (!CoverageArtifactInspector.TryOpenRegularFile(selected, out var file, out _)) return null;
        file!.Dispose();
        var directory = Path.GetDirectoryName(selected)!;
        var configuration = new CoverageEvidenceRunSettings(producer.CoverageExecution).Configuration;
        var runner = new EvidenceCoverageProcessRunner(new CliWrapCoverageRunProcessRunner(), new Dictionary<string, string>());
        await using var supervisor = new CoverageRunWatchdogSupervisor(CoverageRunWatchdogMode.Off,
            TimeSpan.Zero, TimeSpan.FromSeconds(30), CoverageTextWriters.Create(TextWriter.Null, TextWriter.Null),
            TimeProvider.System, token);
        var listing = await QueryAsync(["sln", selected, "list"], token).ConfigureAwait(false);
        if (listing is null) return null;
        var projects = new List<string>();
        foreach (var line in listing.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var path = line.Trim().Replace('\\', '/');
            if (!path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                || !CoverageRunWorkflow.IsDiscoveredTestProject(path)) continue;
            if (!EvidenceProducerIdentityBuilder.IsValidInputRelativePath(path)) return null;
            var full = PathUtils.PathUnder(directory, path.Split('/'));
            projects.Add(Path.GetRelativePath(root, full).Replace(Path.DirectorySeparatorChar, '/'));
        }
        return await CoverageReloadIdentity.CaptureAsync(root, directory, projects, configuration, Declared,
            (project, framework, cancellation) => QueryAsync(
                CoverageReloadIdentity.QueryArguments(project, framework, configuration), cancellation), token).ConfigureAwait(false);

        async Task<string?> QueryAsync(IReadOnlyList<string> arguments, CancellationToken cancellation)
        {
            using var operation = supervisor.Start("discovery", commandOptions: [arguments[0]]);
            var request = new CoverageRunProcessRequest("dotnet", arguments, directory, null,
                operation.ObserveBytes, operation.ReserveProcess())
            { StrictUtf8 = true };
            var result = await runner.RunAsync(request, cancellation).ConfigureAwait(false);
            return result.ExitCode == 0 && !result.OutputTruncated ? result.StandardOutput : null;
        }
    }
}
