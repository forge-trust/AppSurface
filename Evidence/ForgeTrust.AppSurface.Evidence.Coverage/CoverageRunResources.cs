using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CoverageResourceRequirements = ForgeTrust.AppSurface.Evidence.Coverage.CoverageResourceResolver.CoverageResourceRequirements;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>
/// Resource plan for one project. Listing index zero is the unfiltered listing. The remaining
/// listings and executions follow default then declaration order. An unsplit project has just
/// one execution and no listings. Keep job identities through terminal timing publication.
/// </summary>
internal sealed record CoverageProjectResources(
    CoverageRunTestHostPlan? Plan,
    IReadOnlyList<CoverageResourceRequirements> Targets,
    IReadOnlyList<CoverageResourceJob> Listings,
    IReadOnlyList<CoverageResourceJob> Executions,
    string? Reason,
    string? Failure,
    bool Unresolved);

internal sealed partial class CoverageRunWorkflow
{
    private const string ResourceHelp = "Cli/ForgeTrust.AppSurface.Cli/README.md#resource-capacities-for-shared-test-environments";

    // This failure is local to one project. Keep it distinct from runner exceptions which close the run.
    private sealed class ResourceMismatchException(string cause) : Exception(cause);

    /// <summary>
    /// Starts a listing, a split host, or an unsplit command. Check the selected output before
    /// reserving a process lease so a failed check cannot leave the supervisor awaiting attachment.
    /// </summary>
    private Task<CoverageRunProcessResult> RunVerifiedCommandAsync(
        ProjectRunContext context,
        IReadOnlyList<string> arguments,
        string logFile,
        CoverageRunOperation operation,
        CoverageResourceGrant? grant,
        string? copy = null,
        IReadOnlyDictionary<string, string?>? environmentOverrides = null,
        bool appendOutput = false)
    {
        VerifyLaunch(context.Request, context.Resources, copy, context.CancellationToken);
        return _dependencies.ProcessRunner.RunAsync(
            new CoverageRunProcessRequest("dotnet", arguments, context.Resolution.SolutionDirectory, logFile,
                operation.ObserveBytes, operation.ReserveProcess())
            {
                ResourceGrant = grant,
                AppendOutput = appendOutput,
                EnvironmentOverrides = environmentOverrides,
            },
            context.CancellationToken);
    }

    private static void VerifyLaunch(CoverageRunRequest request, CoverageProjectResources resources, string? copy,
        CancellationToken token)
    {
        if (request.ResourceInputs is null) return;
        try
        {
            foreach (var target in resources.Targets) target.Verify(copy, token);
        }
        catch (Exception exception) when (IsMetadataError(exception))
        {
            throw new ResourceMismatchException(MetadataError(exception));
        }
    }

    // Snapshot even internal callers' maps. CLI options have already been validated at binding.
    private static CoverageRunRequest PrepareResourceInputs(CoverageRunRequest request, string workingDirectory)
    {
        if (request.ResourceCapacities.Count == 0)
        {
            return request;
        }

        var limits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, count) in request.ResourceCapacities)
        {
            if (!CoverageResourceResolver.IsValidId(id) || count <= 0 || !limits.TryAdd(id, count))
            {
                throw InvalidResource("Expected distinct resource IDs and positive capacities.");
            }
        }

        try
        {
            var inputs = CoverageResourceBuildInputs.Create(request.TestArguments, request.Configuration, workingDirectory);
            if (request.Build && inputs.NoBuild)
            {
                throw new FormatException("--build conflicts with a test argument requesting --no-build.");
            }

            return request with
            {
                ResourceCapacities = new ReadOnlyDictionary<string, int>(limits),
                ResourceInputs = inputs,
                TestArguments = inputs.ExecutionArguments,
                NoBuild = request.NoBuild || inputs.NoBuild,
                NoRestore = request.NoRestore || inputs.NoRestore,
            };
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or IOException or NotSupportedException)
        {
            throw InvalidResource(MetadataError(exception));
        }
    }

    private static CoverageExecutionException InvalidResource(string reason) =>
        CoverageRunDiagnostics.Create("ASCOV148", "Invalid coverage resource configuration.", reason,
            "Check TestResource traits, TestHostResource items and --resource-capacity options.", ResourceHelp);

    // Detect redirected outputs before a build can overwrite another project's binaries.
    // The post-build evaluations below repeat this check before instrumentation.
    private static StringComparer ResourcePathComparer => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static void ValidateResourceOutputDirectories(IReadOnlyList<CoverageRunProjectExecutionState> states)
    {
        var directories = new Dictionary<string, string>(ResourcePathComparer);
        foreach (var state in states)
        {
            foreach (var json in state.ResourceEvaluations)
            {
                using var document = JsonDocument.Parse(json);
                var properties = document.RootElement.GetProperty("Properties");
                if (properties.TryGetProperty("TargetPath", out var path) && path.ValueKind == JsonValueKind.String)
                    CheckResourceOutput(directories, path.GetString()!, state.Entry.Project.RelativePath);
            }
        }
    }

    private static void CheckResourceOutput(Dictionary<string, string> directories, string target, string project)
    {
        if (!Path.IsPathFullyQualified(target)) return;
        string? directory;
        try
        {
            // Resolve existing ancestors even before the first build creates the target.
            directory = Path.GetDirectoryName(CoverageMergePathSafety.ResolvePhysicalPath(target));
        }
        catch (Exception error) when (IsMetadataError(error))
        {
            throw InvalidResource($"{project} output path could not be resolved. {MetadataError(error)}");
        }
        if (directory is null) return;
        if (directories.TryGetValue(directory, out var other))
            throw InvalidResource($"{project} and {other} share a test output directory. Use distinct output directories.");
        directories[directory] = project;
    }

    /// <summary>
    /// Resolves every selected target without executing test code. A normal inline run can create
    /// its first readable assembly during testing. In that case only diagnostics are updated afterwards.
    /// </summary>
    private async Task ResolveResourcesAsync(
        CoverageRunRequest request,
        CoverageProjectResolution resolution,
        CoverageRunTestHostState testHosts,
        IReadOnlyList<CoverageRunProjectExecutionState> states,
        CoverageRunWatchdogSupervisor supervisor,
        CoverageRunConsoleSink console,
        CancellationToken token,
        bool afterInlineBuild = false)
    {
        var enforced = request.ResourceInputs is not null;
        var awaitingInlineResults = request.InlineBuild && !enforced && !afterInlineBuild;
        var reportNow = !awaitingInlineResults || request.DryRun;
        // An unrestricted inline build can replace an old assembly. Validate current MSBuild items now
        // and inspect traits only after that build, unless the caller will use the existing output.
        var deferAssemblyRead = !reportNow &&
            !request.TestArguments.TakeWhile(argument => argument != "--").Contains("--no-build", StringComparer.OrdinalIgnoreCase);
        var outputs = enforced
            ? new Dictionary<string, string>(ResourcePathComparer)
            : null;
        foreach (var state in states)
        {
            token.ThrowIfCancellationRequested();
            var project = state.Entry.Project;
            var previous = state.Resources;
            var evaluations = state.ResourceEvaluations;
            var plan = testHosts.Plans.GetValueOrDefault(project.FullPath);
            var reason = plan is null ? null : CoverageRunTestHosts.StepAsideReason(request, testHosts, project, !request.InlineBuild);
            if (reason is not null) plan = null;
            var discovery = new ProjectResourceDiscovery(requireItems: enforced, ignoreInvalidHosts: !request.TestHosts);
            string? failure = null;
            try
            {
                evaluations = await RefreshResourceEvaluationsAsync(
                    request, resolution.SolutionDirectory, state, plan, supervisor, afterInlineBuild, token) ?? evaluations;
                if (evaluations.Count == 0) throw new InvalidDataException("Missing target evaluation.");
                foreach (var json in evaluations)
                {
                    discovery.ReadTarget(json, project, outputs, deferAssemblyRead, token);
                }

                if (discovery.Incomplete && !request.DryRun)
                {
                    const string message = "The selected TargetPath is missing or is not an absolute built assembly path.";
                    if (enforced)
                        failure = message;
                    else if (discovery.MissingOutput && reportNow)
                        await WarnAsync(message);
                }
            }
            catch (FormatException exception) when (!afterInlineBuild && (!enforced || request.DryRun))
            {
                throw InvalidResource($"{project.RelativePath}: {exception.Message}");
            }
            catch (Exception exception) when (IsMetadataError(exception))
            {
                discovery.Incomplete = true;
                var detail = MetadataError(exception);
                if (enforced && !request.DryRun)
                {
                    failure = detail;
                }
                else if (reportNow)
                {
                    await WarnAsync(detail);
                }
            }

            async Task WarnAsync(string detail) =>
                await console.WriteErrorAsync($"Coverage warning: {project.RelativePath} resource metadata is incomplete. {detail}", token);

            if (evaluations.Count > 1) reason ??= "multiple target frameworks";
            if (!awaitingInlineResults) state.ClearTargetEvaluations();
            state.Resources = discovery.CreatePlan(request, testHosts, state.Entry, plan, reason, failure);
            if (afterInlineBuild && previous is not null)
            {
                // Preserve the job that actually ran. The late discovery only supplies its reported IDs.
                state.ObservedExecution = previous.Executions[0];
            }
        }

        if (reportNow)
        {
            await PrintResourcePlanAsync(request, states, console, token);
        }
    }

    /// <summary>Returns updated inner builds, or null when the preflight already describes the selected output.</summary>
    private async Task<IReadOnlyList<string>?> RefreshResourceEvaluationsAsync(
        CoverageRunRequest request,
        string solutionDirectory,
        CoverageRunProjectExecutionState state,
        CoverageRunTestHostPlan? plan,
        CoverageRunWatchdogSupervisor supervisor,
        bool afterInlineBuild,
        CancellationToken token)
    {
        var project = state.Entry.Project;
        if (request.ResourceInputs is not null && (request.DryRun || request.NoBuild)) return null;
        var inputs = request.ResourceInputs ?? ProjectPassiveInputs(request, solutionDirectory);
        if (inputs is null) return null;

        // Enforced preflight uses these inputs directly. Passive discovery may project different
        // properties. Never carry a pre-build response across an inline test build.
        var usePreflight = !afterInlineBuild && (request.ResourceInputs is not null || inputs.MatchesEvaluation(state.Reload.Inputs));
        var refreshed = await CoverageRunDriverPreflight.EvaluateResourceTargetsAsync(
            project, request.Configuration, solutionDirectory, _dependencies.ProcessRunner, supervisor, inputs, token,
            usePreflight ? state.FindTargetEvaluation : null);
        if (plan is not null && (refreshed.Count != 1
            || CoverageRunTestHosts.TryReadPlan(refreshed[0]) is not { } actual
            || !actual.Hosts.SequenceEqual(plan.Hosts)
            // A warning-only projection can describe a caller-selected directory
            // different from the legacy host plan. Only enforced copies must match.
            || (request.ResourceInputs is not null && actual.TargetDirectory != plan.TargetDirectory)))
        {
            throw new InvalidDataException("The built output no longer matches the selected TestHosts.");
        }

        return refreshed;
    }

    /// <summary>Projects build inputs for warnings without changing the unrestricted test command or its verdict.</summary>
    private static CoverageResourceBuildInputs? ProjectPassiveInputs(CoverageRunRequest request, string solutionDirectory)
    {
        if (request.TestArguments.Count == 0) return null;
        try
        {
            var projected = CoverageResourceBuildInputs.Create(request.TestArguments, request.Configuration, solutionDirectory);
            // The collector already observes a standalone settings path in passive mode.
            var requiresEvaluation = projected.EnvironmentOverrides.Count > 0 || projected.EvaluationArguments.Any(argument =>
                !argument.StartsWith("-property:RunSettingsFilePath=", StringComparison.OrdinalIgnoreCase)
                || argument.Contains(';'));
            return requiresEvaluation ? projected : null;
        }
        catch (Exception error) when (error is FormatException or CoverageExecutionException)
        {
            throw new InvalidDataException("Build inputs could not be projected for resource discovery.");
        }
    }

    /// <summary>
    /// Accumulates one project's declarations and resolved targets. Earlier declarations still
    /// contribute to the reported plan if an assembly is unavailable or a later target fails.
    /// </summary>
    /// <param name="requireItems">Enforced discovery requires an explicit item collection even if it is empty.</param>
    /// <param name="ignoreInvalidHosts">When host splitting is explicitly disabled, skip invalid list entries while
    /// validating resource items against the remaining hosts and collecting the full project union.</param>
    private sealed class ProjectResourceDiscovery(bool requireItems, bool ignoreInvalidHosts)
    {
        private readonly List<CoverageResourceRequirements> _targets = [];
        private readonly List<(string Id, string? Host)> _known = [];

        /// <summary>At least one evaluation or assembly could not be resolved.</summary>
        internal bool Incomplete { get; set; }

        /// <summary>A declared path or resource has no usable assembly for passive diagnostics.</summary>
        internal bool MissingOutput { get; private set; }

        /// <summary>
        /// Validates current declarations and checks output isolation for enforced runs.
        /// When <paramref name="deferAssemblyRead"/> is set, the next inline build supplies the assembly.
        /// </summary>
        internal void ReadTarget(
            string json, CoverageRunProject project, Dictionary<string, string>? outputs, bool deferAssemblyRead, CancellationToken token)
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("Properties", out var properties)
                || properties.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("Missing MSBuild properties.");
            }
            var hosts = CoverageRunTestHosts.ParseNames(ReadProperty(properties, "TestHosts"), ignoreInvalidHosts);
            var items = ReadResourceItems(document.RootElement, required: requireItems);
            CoverageResourceResolver.ValidateItems(hosts, items);
            _known.AddRange(items);
            if (deferAssemblyRead) return;

            var path = ReadProperty(properties, "TargetPath");
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
            {
                Incomplete = true;
                MissingOutput |= !string.IsNullOrEmpty(path) || items.Count != 0;
                return;
            }

            if (outputs is not null) CheckResourceOutput(outputs, path, project.RelativePath);
            _targets.Add(CoverageResourceResolver.Resolve(path, hosts, items, token));
        }

        /// <summary>Creates one unsplit job or a set of listings and executions in declared host order.</summary>
        internal CoverageProjectResources CreatePlan(
            CoverageRunRequest request,
            CoverageRunTestHostState testHosts,
            CoverageRunScheduleEntry entry,
            CoverageRunTestHostPlan? plan,
            string? reason,
            string? failure)
        {
            var all = ResourceSet(_known.Select(x => x.Id).Concat(_targets.SelectMany(t => t.All)));
            var discovery = ResourceSet(_targets.SelectMany(t => t.Discovery));
            var shared = CoverageRunTestHosts.SharesTestProcessSlots(testHosts, entry.Project);
            var hostLimit = CoverageRunTestHosts.HostLimit(request, testHosts, entry.Project, plan?.AllHosts.Count ?? 1);
            CoverageResourceJob Job(int rank, IReadOnlyList<string> ids) =>
                new(entry.ExecutionIndex, rank, hostLimit, shared, ids);
            CoverageResourceJob HostJob(string host, int rank)
            {
                var direct = _known.Where(x => string.IsNullOrEmpty(x.Host) ||
                    string.Equals(x.Host, host, StringComparison.OrdinalIgnoreCase)).Select(x => x.Id);
                return Job(rank, ResourceSet(direct.Concat(_targets.SelectMany(t => t.Hosts[host]))));
            }

            return new CoverageProjectResources(
                plan, _targets,
                plan is null ? [] : Enumerable.Range(0, plan.AllHosts.Count + 1).Select(i => Job(i, discovery)).ToArray(),
                plan is null ? [Job(0, all)] : plan.AllHosts.Select(HostJob).ToArray(),
                reason ?? _targets.Select(t => t.FallbackReason).FirstOrDefault(s => s is not null),
                failure, Incomplete);
        }
    }

    private static IReadOnlyList<string> ResourceSet(IEnumerable<string> values) =>
        values.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string ReadProperty(JsonElement element, string name)
    {
        // MSBuild preserves the author's metadata spelling but compares names case-insensitively.
        string? result = null;
        foreach (var property in element.EnumerateObject().Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            if (property.Value.ValueKind == JsonValueKind.Null && name is "TargetPath" or "TestHosts") continue;
            if (result is not null || property.Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"Invalid MSBuild {name}.");
            result = property.Value.GetString();
        }

        return result ?? string.Empty;
    }

    private static IReadOnlyList<(string Id, string? Host)> ReadResourceItems(JsonElement root, bool required)
    {
        // MSBuild returns an empty array for an explicitly requested item with no declarations.
        // A missing property gives an enforcing caller no evidence that the array was empty.
        if (!root.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Invalid MSBuild items.");
        if (!items.TryGetProperty("TestHostResource", out var resources))
        {
            if (required) throw new InvalidDataException("Missing MSBuild TestHostResource collection.");
            return [];
        }
        if (resources.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Invalid MSBuild TestHostResource collection.");
        return resources.EnumerateArray().Select(item =>
        {
            if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid MSBuild TestHostResource item.");
            var host = ReadProperty(item, "Host");
            return (ReadProperty(item, "Identity"), host.Length == 0 ? null : host);
        }).ToArray();
    }

    private static bool IsMetadataError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or BadImageFormatException
            or FormatException or JsonException or ArgumentException or NotSupportedException;

    private static string MetadataError(Exception error) =>
        error is FormatException or InvalidDataException ? error.Message : $"Cannot verify test metadata ({error.GetType().Name}).";

    // A cancelled command may never have produced a host result. The dispatcher still knows
    // its interval of resource contention. Do not turn a missing launch into a zero timestamp.
    private static object CommandTiming(CoverageRunRequest request, CoverageResourceJob job, string? host,
        CoverageRunTestHostResult? result, string outputDirectory)
    {
        var timing = request.Dispatcher?.Snapshot(job);
        return new
        {
            host,
            seconds = result?.Seconds,
            exitCode = result?.ExitCode,
            log = result is null ? null : ToArtifactPath(outputDirectory, result.LogFile),
            listedTests = result?.ListedTests,
            requiredResources = job.Resources,
            uncappedResources = job.Resources.Where(id => !request.ResourceCapacities.ContainsKey(id)),
            launchOrdinal = timing?.LaunchOrdinal,
            startMs = timing?.StartMs,
            finishMs = timing?.FinishMs,
            resourceWaitMs = timing?.ResourceWaitMs,
            blockingResources = timing?.BlockingResources ?? [],
        };
    }

    private static async Task PrintResourcePlanAsync(CoverageRunRequest request,
        IReadOnlyList<CoverageRunProjectExecutionState> states, CoverageRunConsoleSink console, CancellationToken token)
    {
        var missing = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (request.ResourceCapacities.Count != 0)
        {
            var limits = request.ResourceCapacities.Select(p => $"{p.Key}={p.Value.ToString(CultureInfo.InvariantCulture)}");
            await console.WriteOutputAsync($"Resource capacities: {string.Join(", ", limits)}", token);
        }

        foreach (var state in states)
        {
            var resources = state.Resources!;
            if (!resources.Executions.Any(j => j.Resources.Count > 0) && request.ResourceCapacities.Count == 0
                && !(request.DryRun && resources.Unresolved))
            {
                continue;
            }

            var label = state.Entry.Project.RelativePath;
            var reason = resources.Reason is null ? "" : $" ({resources.Reason})";
            var status = resources.Failure ?? (resources.Unresolved ? "unresolved" : "resolved");
            await console.WriteOutputAsync($"Resources: {label} {status}{reason}", token);
            if (resources.Listings.Count != 0)
            {
                await console.WriteOutputAsync($"  discovery: {string.Join(", ", resources.Listings[0].Resources)}", token);
            }
            for (var i = 0; i < resources.Executions.Count; i++)
            {
                var ids = resources.Executions[i].Resources;
                var host = resources.Plan?.AllHosts[i] ?? "single host";
                await console.WriteOutputAsync($"  {host}: {string.Join(", ", ids)}", token);
                foreach (var id in ids.Where(id => !request.ResourceCapacities.ContainsKey(id)))
                {
                    missing[id] = missing.GetValueOrDefault(id) + 1;
                }
            }
        }
        foreach (var (id, count) in missing)
        {
            await console.WriteErrorAsync($"ASCOV149 Resource '{id}' is uncapped for {count.ToString(CultureInfo.InvariantCulture)} workload(s). " +
                $"Contention is not considered. Set --resource-capacity {id}=<limit> to enforce a limit.", token);
        }
    }
}
