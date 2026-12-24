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
        var evaluation = new ProjectEvaluation(phase, assemblyPath);
        var execution = new Execution(phase, assemblyPath, filter, failedRun);
        var lastLine = "";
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

            // A list ends at the first unindented line. That same line can start the next event.
            if (evaluation.TryReadProperties(line) || evaluation.TryReadImport(line) || execution.TryReadReference(line))
            {
                continue;
            }

            if (line == "MSBuildImportedProject")
            {
                evaluation.BeginImports();
                continue;
            }

            var trimmed = line.TrimStart();
            if (execution.TryReadTask(trimmed))
            {
                continue;
            }

            execution.ReadTarget(trimmed, evaluation.RootProject);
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

        evaluation.RequireComplete();
        Require(summarySeen && errorsZero && lastLine.StartsWith("Time Elapsed ", StringComparison.Ordinal));
        execution.RequireComplete();
    }

    /// <summary>Checks project evaluations and requires an import list for each project under /src.</summary>
    private sealed class ProjectEvaluation(string phase, string assemblyPath)
    {
        private readonly Dictionary<string, string> _properties = new(StringComparer.Ordinal);
        private bool _readingProperties;
        private bool _readingImports;
        private bool _rootImportList;
        private bool _awaitingRootImports;

        internal string RootProject { get; private set; } = "";

        internal bool TryReadProperties(string line)
        {
            if (line == "Initial Properties:")
            {
                Require(!_awaitingRootImports);
                _properties.Clear();
                _readingProperties = true;
                return true;
            }

            if (!_readingProperties)
            {
                return false;
            }

            if (line.Length == 0 && _properties.TryGetValue("MSBuildProjectFullPath", out var evaluatedProject)
                && !IsUnder(evaluatedProject, "/src"))
            {
                _readingProperties = false;
                return true;
            }

            if (line == "Initial Items:")
            {
                _readingProperties = false;
                CheckProject();
                return true;
            }

            var separator = line.IndexOf(" = ", StringComparison.Ordinal);
            if (separator > 0)
            {
                var name = line[..separator];
                if (name is "MSBuildProjectFullPath" or "Configuration" or "TargetFramework" or "TargetPath"
                    or "MSBuildProvideImportedProjects" or "VSTestNoBuild")
                {
                    Require(_properties.TryAdd(name, line[(separator + 3)..]));
                }
            }

            return true;
        }

        private void CheckProject()
        {
            if (!_properties.TryGetValue("MSBuildProjectFullPath", out var project) || !IsUnder(project, "/src"))
            {
                return;
            }

            Require(_properties.GetValueOrDefault("Configuration") == "Release");
            Require(_properties.GetValueOrDefault("MSBuildProvideImportedProjects") == "true");
            var framework = _properties.GetValueOrDefault("TargetFramework") ?? "";
            var target = _properties.GetValueOrDefault("TargetPath") ?? "";
            Require(IsSegment(framework) && IsUnder(target, "/src"));
            var directory = project[..project.LastIndexOf('/')];
            var parts = target.Split('/');
            Require(parts.Length >= 5 && parts[^4] == "bin" && parts[^3] == "Release"
                && parts[^2] == framework && parts[^1].EndsWith(".dll", StringComparison.Ordinal)
                && string.Join("/", parts[..^4]) == directory);
            if (target == assemblyPath && phase is "discover" or "run")
            {
                Require(_properties.GetValueOrDefault("VSTestNoBuild") == "true");
            }
            if (target == assemblyPath)
            {
                Require(RootProject.Length == 0 || RootProject == project);
                RootProject = project;
            }

            _awaitingRootImports = true;
        }

        internal void BeginImports()
        {
            _readingImports = true;
            _rootImportList = false;
        }

        internal bool TryReadImport(string line)
        {
            if (!_readingImports)
            {
                return false;
            }

            if (line.StartsWith("    ", StringComparison.Ordinal))
            {
                if (!line.StartsWith("        ", StringComparison.Ordinal))
                {
                    Require(IsAllowedInput(line[4..]));
                    _rootImportList = true;
                }
                else if (line.TrimStart().StartsWith("ImportingProjectPath = ", StringComparison.Ordinal))
                {
                    Require(IsAllowedInput(line.TrimStart()["ImportingProjectPath = ".Length..]));
                }

                return true;
            }

            Require(_rootImportList);
            _readingImports = false;
            _awaitingRootImports = false;
            return false;
        }

        internal void RequireComplete() =>
            Require(RootProject.Length > 0 && !_awaitingRootImports && !_readingImports);
    }

    /// <summary>Tracks task IDs and target provenance across the single-node diagnostic stream.</summary>
    private sealed class Execution(string phase, string assemblyPath, string? filter, bool failedRun)
    {
        private readonly Dictionary<string, string> _parameters = new(StringComparer.Ordinal);
        private string _taskId = "";
        private string _activeTask = "";
        private bool _readingReferences;
        private int _compilerReferences;
        private bool _rootTarget;
        private bool _rootRestore;
        private bool _rootCompile;
        private bool _compiledRoot;
        private bool _compiled;
        private bool _restored;
        private bool _built;
        private int _testTasks;
        private int _completedTests;

        internal bool TryReadReference(string line)
        {
            if (!_readingReferences)
            {
                return false;
            }

            if (line.StartsWith("          ", StringComparison.Ordinal))
            {
                if (!line.StartsWith("            ", StringComparison.Ordinal))
                {
                    Require(IsAllowedInput(line[10..]));
                    _compilerReferences++;
                }

                return true;
            }

            _readingReferences = false;
            return false;
        }

        internal bool TryReadTask(string trimmed)
        {
            if (_activeTask == "Csc" && trimmed == "References=")
            {
                _readingReferences = true;
                return true;
            }

            var start = TaskStart.Match(trimmed);
            if (start.Success)
            {
                StartTask(start);
                return true;
            }

            var end = TaskEnd.Match(trimmed);
            if (end.Success && end.Groups["name"].Value == _activeTask)
            {
                EndTask(end);
                return true;
            }

            if (_activeTask == "VSTestTask")
            {
                var parameter = TaskParameter.Match(trimmed);
                if (parameter.Success && parameter.Groups["id"].Value == _taskId)
                {
                    var name = parameter.Groups["name"].Value;
                    if (name is "TestFileFullPath" or "VSTestTestCaseFilter" or "VSTestListTests")
                    {
                        Require(_parameters.TryAdd(name, parameter.Groups["value"].Value));
                    }
                }
            }

            return false;
        }

        private void StartTask(Match start)
        {
            var name = start.Groups["name"].Value;
            if (name is not ("Csc" or "RestoreTask" or "VSTestTask"))
            {
                return;
            }

            Require(_activeTask.Length == 0);
            _activeTask = name;
            _taskId = start.Groups["id"].Value;
            if (name == "Csc")
            {
                Require(phase == "build");
                _compiled = true;
                _compiledRoot |= _rootCompile;
            }
            else if (name == "RestoreTask")
            {
                Require(phase == "restore");
                _restored = true;
            }
            else
            {
                Require(phase is "discover" or "run");
                _testTasks++;
                Require(_testTasks == 1);
                _parameters.Clear();
            }
        }

        private void EndTask(Match end)
        {
            Require(end.Groups["id"].Value == _taskId);
            Require(end.Groups["failure"].Success == (failedRun && phase == "run" && _activeTask == "VSTestTask"));
            if (_activeTask == "VSTestTask")
            {
                Require(_parameters.GetValueOrDefault("TestFileFullPath") == assemblyPath);
                Require(_parameters.GetValueOrDefault("VSTestTestCaseFilter") == filter);
                Require(phase == "discover"
                    ? _parameters.GetValueOrDefault("VSTestListTests") == "True"
                    : !_parameters.ContainsKey("VSTestListTests") || _parameters["VSTestListTests"] == "False");
                _completedTests++;
            }

            _activeTask = "";
            _taskId = "";
        }

        internal void ReadTarget(string trimmed, string rootProject)
        {
            // Target starts also catch incremental builds where the compiler or restore task was skipped.
            if (!trimmed.StartsWith("Target \"", StringComparison.Ordinal))
            {
                return;
            }

            if (trimmed.Contains("Target \"Build: (TargetId:", StringComparison.Ordinal))
            {
                Require(phase == "build");
                _built |= trimmed.Contains($"from project \"{rootProject}\" (entry point)", StringComparison.Ordinal);
            }
            else if (trimmed.Contains("Target \"Restore: (TargetId:", StringComparison.Ordinal))
            {
                Require(phase == "restore");
                _rootRestore |= trimmed.Contains($"from project \"{rootProject}\" (entry point)", StringComparison.Ordinal);
            }
            else if (trimmed.Contains("Target \"CoreCompile: (TargetId:", StringComparison.Ordinal)
                || trimmed.Contains("Target \"Compile: (TargetId:", StringComparison.Ordinal))
            {
                Require(phase == "build");
                if (trimmed.Contains("Target \"CoreCompile:", StringComparison.Ordinal))
                {
                    _rootCompile = trimmed.Contains($"from project \"{rootProject}\"", StringComparison.Ordinal);
                }
            }
            else if (trimmed.Contains("Target \"VSTest: (TargetId:", StringComparison.Ordinal))
            {
                Require(phase is "discover" or "run");
                _rootTarget |= trimmed.Contains($"from project \"{rootProject}\" (entry point)", StringComparison.Ordinal);
            }
        }

        internal void RequireComplete()
        {
            Require(_activeTask.Length == 0);
            Require(phase switch
            {
                "restore" => _rootRestore && _restored && !_compiled && _testTasks == 0,
                "build" => _built && _compiled && _compiledRoot && _compilerReferences > 0 && !_restored && _testTasks == 0,
                _ => _rootTarget && _testTasks == 1 && _completedTests == 1 && !_compiled && !_restored
            });
        }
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
