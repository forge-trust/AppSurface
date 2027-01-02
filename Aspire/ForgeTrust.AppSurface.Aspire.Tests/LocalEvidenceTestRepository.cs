using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>Provides the Git-backed solution and SDK responses shared by local evidence tests.</summary>
internal record LocalEvidenceTestRepository(string Root, string Head)
{
    /// <summary>Creates a committed solution using the repository's SDK selection.</summary>
    /// <param name="root">The test-owned directory for the repository.</param>
    /// <param name="addBaselineFiles">Optional workflow files to add before the baseline commit.</param>
    /// <returns>The repository and its baseline commit.</returns>
    internal static async Task<LocalEvidenceTestRepository> CreateAsync(string root, Action? addBaselineFiles = null)
    {
        Directory.CreateDirectory(root);
        TestSdkSelection.CopyTo(root);
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(root, ".gitignore"), "TestResults/\n[Bb]in/\n[Oo]bj/\n");
        var tests = Directory.CreateDirectory(TestPathUtils.PathUnder(root, "Tests")).FullName;
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(tests, "Fixture.Tests.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(tests, "Other.Tests.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup></Project>");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(root, "ForgeTrust.AppSurface.slnx"),
            "<Solution><Project Path=\"Tests/Fixture.Tests.csproj\" /></Solution>");
        addBaselineFiles?.Invoke();
        // Skip Git's sample hooks in the template and every copy. Cases append their own excludes.
        await GitAsync(root, "init", "-q", "--template=");
        Directory.CreateDirectory(TestPathUtils.PathUnder(root, ".git", "info"));
        await GitAsync(root, "add", ".");
        await GitAsync(root, "commit", "-qm", "baseline");
        var head = await GitAsync(root, "rev-parse", "HEAD");
        return new(root, head.Trim());
    }

    /// <summary>Writes a fixture file beneath the repository, creating its parent directory if needed.</summary>
    /// <param name="relativePath">The repository-relative path using forward slashes.</param>
    /// <param name="content">The complete file contents.</param>
    internal async Task ChangeAsync(string relativePath, string content)
    {
        var path = TestPathUtils.PathUnder(Root, relativePath.Split('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);
    }

    /// <summary>Models solution listing and MSBuild evaluation for tests that control probe results.</summary>
    /// <param name="request">The solution listing or MSBuild property query to simulate.</param>
    /// <returns>The simulated command output.</returns>
    /// <remarks>The SDK identity probe and tests that request a real evaluation still run the selected SDK.</remarks>
    internal EvidenceCommandResult Evaluate(EvidenceCommandRequest request)
    {
        if (request.Arguments is ["sln", var solution, "list"])
        {
            var paths = System.Xml.Linq.XDocument.Load(solution).Descendants("Project")
                .Select(project => project.Attribute("Path")!.Value);
            return new(0, "Project(s)\n----------\n" + string.Join('\n', paths), string.Empty, 0);
        }

        var configuration = request.Arguments.Single(argument => argument.StartsWith("-property:Configuration=", StringComparison.Ordinal))
            ["-property:Configuration=".Length..];
        var framework = request.Arguments.FirstOrDefault(argument => argument.StartsWith("-property:TargetFramework=", StringComparison.Ordinal))
            ?["-property:TargetFramework=".Length..] ?? "net10.0";
        var settings = TestPathUtils.PathUnder(Root, "Tests", "policy.runsettings");
        return EvaluationResult(configuration, framework, File.Exists(settings) ? settings : null);
    }

    /// <summary>Creates the MSBuild property response used by simulated evaluations.</summary>
    /// <param name="configuration">The evaluated build configuration.</param>
    /// <param name="framework">The evaluated target framework.</param>
    /// <param name="settings">The run settings path, or <see langword="null" /> for no settings.</param>
    /// <returns>A successful command result containing the evaluated properties.</returns>
    internal static EvidenceCommandResult EvaluationResult(string configuration, string framework, string? settings = null)
    {
        var json = JsonSerializer.Serialize(new
        {
            Properties = new
            {
                Configuration = configuration,
                TargetFramework = framework,
                TargetFrameworks = "",
                VSTestSetting = "",
                RunSettingsFilePath = settings ?? "",
                VSTestCLIRunSettings = "",
            }
        });
        return new(0, json, string.Empty, 0);
    }

    /// <summary>Reads the selected SDK directory from the real host in the fixture's working directory.</summary>
    /// <param name="dotnet">The selected .NET host.</param>
    /// <param name="directory">The fixture directory containing the SDK selection.</param>
    /// <returns>The SDK base path reported by the host.</returns>
    internal static async Task<string> GetSdkBasePathAsync(string dotnet, string directory)
    {
        var request = new EvidenceCommandRequest(dotnet, ["--info"], directory, TimeSpan.FromSeconds(15))
        {
            Environment = new Dictionary<string, string> { ["DOTNET_CLI_UI_LANGUAGE"] = "en-US" },
            MaximumOutputBytes = 16 * 1024,
        };
        var result = await new EvidenceCommandRunner().RunAsync(request, CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        return Assert.IsType<DotnetToolchainReport.SdkIdentity>(DotnetToolchainReport.ReadIdentity(result.StandardOutput)).BasePath;
    }

    /// <summary>Creates run settings for the reload configuration under test.</summary>
    /// <param name="value">The raw reload setting to place in the run settings.</param>
    /// <returns>The run settings XML.</returns>
    internal static string Settings(string value) =>
        "<RunSettings><RunConfiguration><EnvironmentVariables><DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE>"
        + value + "</DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE></EnvironmentVariables></RunConfiguration></RunSettings>";

    /// <summary>Runs Git in the fixture repository and returns its unmodified standard output.</summary>
    /// <param name="workingDirectory">The fixture repository directory.</param>
    /// <param name="arguments">The arguments to pass to Git.</param>
    /// <returns>Standard output, including any trailing line endings.</returns>
    /// <exception cref="InvalidOperationException">Git returned a nonzero exit code.</exception>
    internal static async Task<string> GitAsync(string workingDirectory, params string[] arguments)
    {
        // Keep the committed template stable for copying. A detached maintenance process can create
        // and remove .git/objects/maintenance.lock between inventory and the first copy.
        IReadOnlyList<string> command = arguments is ["commit" or "commit-tree", ..]
            ? ["-c", "user.email=evidence-tests@example.invalid", "-c", "user.name=Evidence Tests",
                "-c", "commit.gpgsign=false", "-c", "core.hooksPath=" + TestPathUtils.PathUnder(workingDirectory, "no-hooks"),
                "-c", "maintenance.auto=false", "-c", "gc.auto=0",
                .. arguments]
            : arguments;
        var result = await TestGitCommandRunner.RunAsync(
            workingDirectory, command, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(4),
            isolateSystemAndGlobalConfig: true, createNoWindow: true);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"Git fixture command failed (exit code {result.ExitCode}).\nStandard output:\n{result.StandardOutput}\nStandard error:\n{result.StandardError}");
        return result.StandardOutput;
    }
}
