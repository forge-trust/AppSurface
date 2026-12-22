using System.Security.Cryptography;
using System.Text.Json;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Captures the test configuration shared by receipt lookup, execution and local validation.</summary>
/// <remarks>Callers select trusted projects and supervise evaluation-only SDK processes under a bounded deadline.</remarks>
internal sealed class CoverageReloadIdentity
{
    private const int MaximumProjects = 1024;
    private readonly string _root;

    private CoverageReloadIdentity(string root, TestReloadSnapshot[] projects)
    {
        _root = root;
        Projects = Array.AsReadOnly(projects);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, projects = projects.Select(p => p.ReuseDigest) });
        Digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    /// <summary>Versioned SHA-256 of the ordered project digests. Never substitute an empty identity on failure.</summary>
    internal string Digest { get; }

    /// <summary>The complete immutable selection in ordinal repository path order.</summary>
    internal IReadOnlyList<TestReloadSnapshot> Projects { get; }

    /// <summary>Reads the bounded set of solution-relative test paths shared by receipt and local archive lookup.</summary>
    /// <param name="listing">Complete SDK solution listing, before project paths are rebased to the repository.</param>
    /// <returns>Test paths in ordinal order, or null for an empty, duplicate, unsafe or oversized selection.</returns>
    internal static string[]? ReadSolutionTestProjects(string listing)
    {
        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in CoverageRunWorkflow.ReadSolutionProjects(listing))
        {
            if (!CoverageRunWorkflow.IsDiscoveredTestProject(path)) continue;
            if (!EvidenceProducerIdentityBuilder.IsValidInputRelativePath(path)
                || !projects.Add(path) || projects.Count > MaximumProjects) return null;
        }

        return projects.Count == 0 ? null : projects.Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Builds evaluation-only dotnet arguments. A null framework selects the outer evaluation.</summary>
    internal static IReadOnlyList<string> QueryArguments(string projectPath, string? framework, string configuration)
    {
        var arguments = new List<string>
        {
            "msbuild", projectPath, "-getProperty:" + CoverageArtifactSettings.EvaluationProperties,
            $"-property:Configuration={configuration}", "-nologo",
        };
        if (framework is not null) arguments.Add($"-property:TargetFramework={framework}");
        return arguments;
    }

    /// <summary>Reads a complete selection or returns null for an unsafe, incomplete or ambiguous observation.</summary>
    /// <param name="repositoryRoot">Absolute worktree root owning all declared files.</param>
    /// <param name="workingDirectory">Actual test working directory for relative runsettings.</param>
    /// <param name="projects">Repository-relative slash paths of all selected test projects.</param>
    /// <param name="configuration">Configuration supplied to MSBuild and test execution.</param>
    /// <param name="isDeclared">Checks exact membership in the current declared input inventory.</param>
    /// <param name="evaluate">Supervised property query for the full path and optional inner framework. Return null on failure.</param>
    /// <param name="cancellationToken">Caller's bounded deadline. Cancellation propagates.</param>
    /// <param name="getEnvironmentVariable">Optional inherited-value reader for isolated tests.</param>
    internal static async Task<CoverageReloadIdentity?> CaptureAsync(
        string repositoryRoot, string workingDirectory, IReadOnlyList<string> projects, string configuration,
        Func<string, bool> isDeclared, Func<string, string?, CancellationToken, Task<string?>> evaluate,
        CancellationToken cancellationToken, Func<string, string?>? getEnvironmentVariable = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (projects.Count is 0 or > MaximumProjects || !IsLiteral(configuration)
            || !Path.IsPathFullyQualified(repositoryRoot) || !Path.IsPathFullyQualified(workingDirectory)) return null;
        try
        {
            var root = Path.GetFullPath(repositoryRoot);
            var paths = projects.Order(StringComparer.Ordinal).ToArray();
            var selected = new CoverageRunProject[paths.Length];
            var snapshots = new TestReloadSnapshot[paths.Length];
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < paths.Length; i++)
            {
                var path = paths[i];
                if (!path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || !unique.Add(path)
                    || !EvidenceProducerIdentityBuilder.IsValidInputRelativePath(path) || !isDeclared(path)) return null;
                var full = EvidenceProducerIdentityBuilder.ResolveContainedPath(root, path);
                if (!CoverageArtifactInspector.TryOpenRegularFile(full, out var file, out _)) return null;
                file!.Dispose();
                selected[i] = new(path, full, "", false) { InvocationDirectory = workingDirectory };
            }

            var (dotNet, web) = CoverageReloadPlan.ReadInherited("coverage",
                getEnvironmentVariable ?? Environment.GetEnvironmentVariable, Environment.GetEnvironmentVariables().Keys.Cast<string>());
            var inherited = TestConfigurationReload.Resolve(null, dotNet, web);
            if (inherited.Enabled is null) return null;
            var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(Enumerable.Range(0, paths.Length), options, async (index, token) =>
            {
                var project = selected[index];
                var outer = await evaluate(project.FullPath, null, token).ConfigureAwait(false);
                if (!TryReadSelection(outer, configuration, out var frameworks, out var multi)) return;
                var targets = new List<TestReloadSnapshot.Target>();
                foreach (var framework in frameworks)
                {
                    token.ThrowIfCancellationRequested();
                    var json = outer;
                    if (multi)
                    {
                        json = await evaluate(project.FullPath, framework, token).ConfigureAwait(false);
                        if (!TryReadSelection(json, configuration, out _, out _)) return;
                    }
                    var target = CoverageReloadSettings.Resolve(project, framework, json!, configuration, [], dotNet, web, DeclaredPath);
                    if (target.Effective?.Enabled is null) return;
                    targets.Add(target);
                }
                snapshots[index] = new(project.RelativePath, inherited, targets);
            }).ConfigureAwait(false);
            return snapshots.All(s => s?.ReuseDigest is not null) ? new(root, snapshots) : null;

            string? DeclaredPath(string full)
            {
                var relative = Relative(root, full);
                if (!EvidenceProducerIdentityBuilder.IsValidInputRelativePath(relative) || !isDeclared(relative)) return null;
                _ = EvidenceProducerIdentityBuilder.ResolveContainedPath(root, relative);
                return relative;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is
            IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
            or NotSupportedException or JsonException or CoverageExecutionException or TimeoutException or OperationCanceledException)
        {
            return null;
        }
    }

    // Never forward evaluated properties as extra MSBuild switches or assignments.
    private static bool IsLiteral(string value) => value.Length is > 0 and <= 256
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool TryReadSelection(string? json, string configuration, out string[] frameworks, out bool multi)
    {
        frameworks = [];
        multi = false;
        if (json is null || json.Length > 1024 * 1024) return false;
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1
            || !root.TryGetProperty("Properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
            return false;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in properties.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String || !values.TryAdd(property.Name, property.Value.GetString()!))
                return false;
        }
        if (!CoverageArtifactSettings.EvaluationProperties.Split(',').All(values.ContainsKey)
            || !configuration.Equals(values["Configuration"], StringComparison.OrdinalIgnoreCase)) return false;
        multi = !string.IsNullOrWhiteSpace(values["TargetFrameworks"]);
        frameworks = multi ? values["TargetFrameworks"].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [values["TargetFramework"]];
        return frameworks.Length is > 0 and <= 64 && frameworks.All(IsLiteral)
            && frameworks.Distinct(StringComparer.OrdinalIgnoreCase).Count() == frameworks.Length;
    }

    private static string Relative(string root, string full) =>
        Path.GetRelativePath(CoverageRunOutputLease.NormalizePlatformPath(root),
            CoverageRunOutputLease.NormalizePlatformPath(full)).Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>Uses the lookup snapshot only when fresh preflight observed the same selection, decisions and bytes.</summary>
    /// <remarks>On drift keep the recomputed plans for execution. The caller must withhold the receipt.</remarks>
    internal bool TryBind(IReadOnlyDictionary<string, CoverageReloadPlan> plans,
        out IReadOnlyDictionary<string, CoverageReloadPlan> bound)
    {
        bound = plans;
        if (plans.Count != Projects.Count) return false;
        var expected = Projects.ToDictionary(p => p.Project, StringComparer.Ordinal);
        var result = new Dictionary<string, CoverageReloadPlan>(StringComparer.Ordinal);
        foreach (var (full, plan) in plans)
        {
            if (!expected.Remove(Relative(_root, full), out var snapshot)
                || snapshot.Invocation != plan.Snapshot.Invocation
                || snapshot.Targets.Length != plan.Snapshot.Targets.Length) return false;
            for (var i = 0; i < snapshot.Targets.Length; i++)
            {
                var actual = plan.Snapshot.Targets[i];
                var target = snapshot.Targets[i];
                if (target.Framework != actual.Framework || target.Effective != actual.Effective
                    || target.DeclaredSha256 != actual.InspectedSha256
                    || target.SettingsPath != (actual.SettingsPath is null ? null : Relative(_root, actual.SettingsPath)))
                    return false;
            }
            result.Add(full, plan with { Snapshot = snapshot });
        }
        bound = result;
        return true;
    }
}

/// <summary>Tracks one solution launch. A mismatch remains disqualifying even if a later read matches again.</summary>
internal sealed class CoverageReloadAdmission(CoverageReloadIdentity identity)
{
    private bool? _matched;

    /// <summary>True only after preflight verified the complete lookup and no subsequent drift was seen.</summary>
    internal bool Matched => _matched == true;

    /// <summary>Reuses the immutable lookup for agreeing plans or returns the freshly evaluated plans on drift.</summary>
    internal IReadOnlyDictionary<string, CoverageReloadPlan> Bind(IReadOnlyDictionary<string, CoverageReloadPlan> plans)
    {
        _matched = identity.TryBind(plans, out var bound) && _matched != false;
        return bound;
    }
}
