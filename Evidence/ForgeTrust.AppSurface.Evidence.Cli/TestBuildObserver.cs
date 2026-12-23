using System.Text;
using System.Text.RegularExpressions;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>Checks the private diagnostic log of one protected VSTest project invocation.</summary>
/// <remarks>
/// The controller must use the pinned SDK, a single MSBuild node, and a private scratch mount at <c>/tmp</c>.
/// The log contains private build and test information. Verification deletes it on success and failure.
/// This checks the SDK's observed execution and evaluated inputs. The controller remains responsible for
/// sealing the source, package and output mounts and checking their inventories.
/// </remarks>
internal static class TestBuildObserver
{
    private const long MaximumLogBytes = 256L * 1024 * 1024;
    private const int MaximumLineCharacters = 4 * 1024 * 1024;
    private static readonly UTF8Encoding LogEncoding = new(false, true);
    private static readonly Regex TaskStart = new(
        """^Task "(?<name>[A-Za-z0-9_]+)" \(TaskId:(?<id>[0-9]+)\)$""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex TaskEnd = new(
        """^Done executing task "(?<name>[A-Za-z0-9_]+)"(?<failure> -- FAILED)?\. \(TaskId:(?<id>[0-9]+)\)$""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex TaskParameter = new(
        """^Task Parameter:(?<name>[A-Za-z0-9_]+)=(?<value>.*) \(TaskId:(?<id>[0-9]+)\)$""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>Returns the switches to append to the controller's Release command for a phase.</summary>
    /// <param name="phase">One of <c>restore</c>, <c>build</c>, <c>discover</c> or <c>run</c>.</param>
    /// <returns>Separate process arguments for a private, single-node diagnostic log and import reporting.</returns>
    /// <remarks>The caller supplies the project, configuration, filter and phase-specific switches.</remarks>
    internal static string[] Arguments(string phase)
    {
        Require(IsPhase(phase));
        return
        [
            "-m:1",
            "-p:MSBuildProvideImportedProjects=true",
            $"-flp:logfile=/tmp/msbuild-{phase}.log;verbosity=diagnostic;ShowEventId;ShowCommandLine;Encoding=UTF-8"
        ];
    }

    /// <summary>Checks and removes the phase log in the host directory mounted at <c>/tmp</c>.</summary>
    /// <param name="scratchDirectory">Private host directory for this invocation.</param>
    /// <param name="phase">The phase supplied to <see cref="Arguments"/>.</param>
    /// <param name="assemblyPath">Recorded absolute Linux container path of the Release test assembly.</param>
    /// <param name="filter">Exact VSTest filter, or null when no filter was supplied.</param>
    /// <param name="failedRun">Whether execution exited with VSTest failure. The TRX must independently show failed cases.</param>
    /// <exception cref="InvalidDataException">The log is missing, incomplete, unsupported or inconsistent.</exception>
    internal static void Verify(string scratchDirectory, string phase, string assemblyPath, string? filter, bool failedRun = false)
    {
        Require(IsPhase(phase) && IsUnder(assemblyPath, "/src") && assemblyPath.EndsWith(".dll", StringComparison.Ordinal));
        Require(filter is null || (filter.Length is > 0 and <= 4096 && !filter.Any(char.IsControl)));
        string log;
        try
        {
            log = PathUtils.PathUnder(scratchDirectory, $"msbuild-{phase}.log");
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            throw Failure();
        }

        try
        {
            try
            {
                var info = new FileInfo(log);
                Require(info.Exists && info.LinkTarget is null && info.Length is > 0 and <= MaximumLogBytes);
                Observe(log, phase, assemblyPath, filter, failedRun);
            }
            finally
            {
                File.Delete(log);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or DecoderFallbackException or ArgumentException or NotSupportedException)
        {
            throw Failure();
        }
    }

    private static void Observe(string log, string phase, string assemblyPath, string? filter, bool failedRun)
    {
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        var taskId = "";
        var activeTask = "";
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        var rootProject = "";
        var lastLine = "";
        var readingProperties = false;
        var readingImports = false;
        var readingReferences = false;
        var rootImportList = false;
        var awaitingRootImports = false;
        var rootTarget = false;
        var rootRestore = false;
        var rootCompile = false;
        var compiledRoot = false;
        var compiled = false;
        var restored = false;
        var built = false;
        var testTasks = 0;
        var completedTests = 0;
        var compilerReferences = 0;
        var expectedSummary = failedRun ? "Build FAILED." : "Build succeeded.";
        var summarySeen = false;
        var errorsZero = false;

        foreach (var line in File.ReadLines(log, LogEncoding))
        {
            Require(line.Length <= MaximumLineCharacters);
            if (line.Length != 0)
            {
                lastLine = line;
            }

            if (line == "Initial Properties:")
            {
                Require(!awaitingRootImports);
                properties.Clear();
                readingProperties = true;
                continue;
            }

            if (readingProperties)
            {
                if (line.Length == 0 && properties.TryGetValue("MSBuildProjectFullPath", out var evaluatedProject)
                    && !IsUnder(evaluatedProject, "/src"))
                {
                    readingProperties = false;
                    continue;
                }

                if (line == "Initial Items:")
                {
                    readingProperties = false;
                    if (properties.TryGetValue("MSBuildProjectFullPath", out var project) && IsUnder(project, "/src"))
                    {
                        Require(properties.GetValueOrDefault("Configuration") == "Release");
                        Require(properties.GetValueOrDefault("MSBuildProvideImportedProjects") == "true");
                        var framework = properties.GetValueOrDefault("TargetFramework") ?? "";
                        var target = properties.GetValueOrDefault("TargetPath") ?? "";
                        Require(IsSegment(framework) && IsUnder(target, "/src"));
                        var directory = project[..project.LastIndexOf('/')];
                        var parts = target.Split('/');
                        Require(parts.Length >= 5 && parts[^4] == "bin" && parts[^3] == "Release"
                            && parts[^2] == framework && parts[^1].EndsWith(".dll", StringComparison.Ordinal)
                            && string.Join("/", parts[..^4]) == directory);
                        if (target == assemblyPath && phase is "discover" or "run")
                        {
                            Require(properties.GetValueOrDefault("VSTestNoBuild") == "true");
                        }
                        if (target == assemblyPath)
                        {
                            Require(rootProject.Length == 0 || rootProject == project);
                            rootProject = project;
                        }

                        awaitingRootImports = true;
                    }

                    continue;
                }

                var separator = line.IndexOf(" = ", StringComparison.Ordinal);
                if (separator > 0)
                {
                    var name = line[..separator];
                    if (name is "MSBuildProjectFullPath" or "Configuration" or "TargetFramework" or "TargetPath"
                        or "MSBuildProvideImportedProjects" or "VSTestNoBuild")
                    {
                        Require(properties.TryAdd(name, line[(separator + 3)..]));
                    }
                }

                continue;
            }

            if (readingImports)
            {
                if (line.StartsWith("    ", StringComparison.Ordinal))
                {
                    if (!line.StartsWith("        ", StringComparison.Ordinal))
                    {
                        Require(IsAllowedInput(line[4..]));
                        rootImportList = true;
                    }
                    else if (line.TrimStart().StartsWith("ImportingProjectPath = ", StringComparison.Ordinal))
                    {
                        Require(IsAllowedInput(line.TrimStart()["ImportingProjectPath = ".Length..]));
                    }

                    continue;
                }

                Require(rootImportList);
                readingImports = false;
                awaitingRootImports = false;
            }

            if (readingReferences)
            {
                if (line.StartsWith("          ", StringComparison.Ordinal))
                {
                    if (!line.StartsWith("            ", StringComparison.Ordinal))
                    {
                        Require(IsAllowedInput(line[10..]));
                        compilerReferences++;
                    }

                    continue;
                }

                readingReferences = false;
            }

            if (line == "MSBuildImportedProject")
            {
                readingImports = true;
                rootImportList = false;
                continue;
            }

            var trimmed = line.TrimStart();
            if (activeTask == "Csc" && trimmed == "References=")
            {
                readingReferences = true;
                continue;
            }

            var start = TaskStart.Match(trimmed);
            if (start.Success)
            {
                var name = start.Groups["name"].Value;
                if (name is "Csc" or "RestoreTask" or "VSTestTask")
                {
                    Require(activeTask.Length == 0);
                    activeTask = name;
                    taskId = start.Groups["id"].Value;
                    if (name == "Csc")
                    {
                        Require(phase == "build");
                        compiled = true;
                        compiledRoot |= rootCompile;
                    }
                    else if (name == "RestoreTask")
                    {
                        Require(phase == "restore");
                        restored = true;
                    }
                    else
                    {
                        Require(phase is "discover" or "run");
                        testTasks++;
                        Require(testTasks == 1);
                        parameters.Clear();
                    }
                }

                continue;
            }

            var end = TaskEnd.Match(trimmed);
            if (end.Success && end.Groups["name"].Value == activeTask)
            {
                Require(end.Groups["id"].Value == taskId);
                Require(end.Groups["failure"].Success == (failedRun && phase == "run" && activeTask == "VSTestTask"));
                if (activeTask == "VSTestTask")
                {
                    Require(parameters.GetValueOrDefault("TestFileFullPath") == assemblyPath);
                    Require(parameters.GetValueOrDefault("VSTestTestCaseFilter") == filter);
                    Require(phase == "discover"
                        ? parameters.GetValueOrDefault("VSTestListTests") == "True"
                        : !parameters.ContainsKey("VSTestListTests") || parameters["VSTestListTests"] == "False");
                    completedTests++;
                }

                activeTask = "";
                taskId = "";
                continue;
            }

            if (activeTask == "VSTestTask")
            {
                var parameter = TaskParameter.Match(trimmed);
                if (parameter.Success && parameter.Groups["id"].Value == taskId)
                {
                    var name = parameter.Groups["name"].Value;
                    if (name is "TestFileFullPath" or "VSTestTestCaseFilter" or "VSTestListTests")
                    {
                        Require(parameters.TryAdd(name, parameter.Groups["value"].Value));
                    }
                }
            }

            // Target starts also catch incremental builds where the compiler or restore task was skipped.
            var targetStart = trimmed.StartsWith("Target \"", StringComparison.Ordinal);
            if (targetStart)
            {
                if (trimmed.Contains("Target \"Build: (TargetId:", StringComparison.Ordinal))
                {
                    Require(phase == "build");
                    built |= trimmed.Contains($"from project \"{rootProject}\" (entry point)", StringComparison.Ordinal);
                }
                else if (trimmed.Contains("Target \"Restore: (TargetId:", StringComparison.Ordinal))
                {
                    Require(phase == "restore");
                    rootRestore |= trimmed.Contains($"from project \"{rootProject}\" (entry point)", StringComparison.Ordinal);
                }
                else if (trimmed.Contains("Target \"CoreCompile: (TargetId:", StringComparison.Ordinal)
                    || trimmed.Contains("Target \"Compile: (TargetId:", StringComparison.Ordinal))
                {
                    Require(phase == "build");
                    if (trimmed.Contains("Target \"CoreCompile:", StringComparison.Ordinal))
                    {
                        rootCompile = trimmed.Contains($"from project \"{rootProject}\"", StringComparison.Ordinal);
                    }
                }
                else if (trimmed.Contains("Target \"VSTest: (TargetId:", StringComparison.Ordinal))
                {
                    Require(phase is "discover" or "run");
                    rootTarget |= trimmed.Contains($"from project \"{rootProject}\" (entry point)", StringComparison.Ordinal);
                }
            }

            if (trimmed.StartsWith("Resolved file path is \"", StringComparison.Ordinal))
            {
                var close = trimmed.IndexOf('"', "Resolved file path is \"".Length);
                Require(close >= 0 && IsAllowedInput(trimmed["Resolved file path is \"".Length..close]));
            }

            if (line is "Build succeeded." or "Build FAILED.")
            {
                Require(!summarySeen && line == expectedSummary && (!failedRun || phase == "run"));
                summarySeen = true;
            }
            errorsZero |= line.Trim() == "0 Error(s)";
        }

        Require(rootProject.Length > 0 && !awaitingRootImports && !readingImports && activeTask.Length == 0);
        Require(summarySeen && errorsZero && lastLine.StartsWith("Time Elapsed ", StringComparison.Ordinal));
        Require(phase switch
        {
            "restore" => rootRestore && restored && !compiled && testTasks == 0,
            "build" => built && compiled && compiledRoot && compilerReferences > 0 && !restored && testTasks == 0,
            _ => rootTarget && testTasks == 1 && completedTests == 1 && !compiled && !restored
        });
    }

    private static bool IsPhase(string? phase) => phase is "restore" or "build" or "discover" or "run";

    private static bool IsSegment(string value) =>
        value.Length > 0 && value is not "." and not ".." && !value.Contains('/') && !value.Contains('\\')
        && !value.Any(char.IsControl);

    private static bool IsUnder(string? path, string root)
    {
        if (path is null || !path.StartsWith(root + "/", StringComparison.Ordinal))
        {
            return false;
        }

        return path[(root.Length + 1)..].Split('/').All(IsSegment);
    }

    private static bool IsAllowedInput(string path) =>
        IsUnder(path, "/src") || IsUnder(path, "/packages") || IsUnder(path, "/usr/share/dotnet");

    private static void Require(bool condition)
    {
        if (!condition)
        {
            throw Failure();
        }
    }

    private static InvalidDataException Failure() => new("The private MSBuild observation is missing or inconsistent.");
}
