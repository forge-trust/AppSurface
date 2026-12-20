using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using CliWrap;
using ForgeTrust.AppSurface.Testing;
using Xunit.Abstractions;

namespace ForgeTrust.AppSurface.Auth.Testing.Tests;

/// <summary>Checks default JSON reload using installed auth packages and consumer-owned application entry points.</summary>
public sealed class PackedAuthReloadConsumerTests(ITestOutputHelper output)
{
    private const string PublicFeed = "https://api.nuget.org/v3/index.json";
    private static readonly string[] PackageIds =
    [
        "ForgeTrust.AppSurface.Core",
        "ForgeTrust.AppSurface.Auth",
        "ForgeTrust.AppSurface.Auth.AspNetCore",
        "ForgeTrust.AppSurface.Auth.Testing"
    ];

    /// <summary>Runs both the app and its factory independently, with inherited off and with a host opt-in.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task PackedConsumer_PreservesIndependentAndInheritedWebReload()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var dotnet = TestDotnetHost.ResolveExisting();
        var work = TestPathUtils.PathUnder(Path.GetTempPath(), "appsurface-issue998-auth-" + Guid.NewGuid().ToString("N"));
        var feed = TestPathUtils.PathUnder(work, "feed");
        var artifacts = TestPathUtils.PathUnder(work, "producer-artifacts");
        var consumer = TestPathUtils.PathUnder(work, "consumer");
        var packages = TestPathUtils.PathUnder(work, "consumer-cache", "packages");
        var version = "0.1.0-issue998-auth-" + Guid.NewGuid().ToString("N");
        var budget = Stopwatch.StartNew();
        Directory.CreateDirectory(feed);
        Directory.CreateDirectory(consumer);

        try
        {
            var producerEnvironment = new Dictionary<string, string>();
            var projects = new[]
            {
                TestPathUtils.PathUnder(repository, "ForgeTrust.AppSurface.Core", "ForgeTrust.AppSurface.Core.csproj"),
                TestPathUtils.PathUnder(repository, "Auth", "ForgeTrust.AppSurface.Auth", "ForgeTrust.AppSurface.Auth.csproj"),
                TestPathUtils.PathUnder(repository, "Auth", "ForgeTrust.AppSurface.Auth.AspNetCore", "ForgeTrust.AppSurface.Auth.AspNetCore.csproj"),
                TestPathUtils.PathUnder(repository, "Auth", "ForgeTrust.AppSurface.Auth.Testing", "ForgeTrust.AppSurface.Auth.Testing.csproj")
            };
            var properties = new[]
            {
                "-p:Version=" + version,
                "-p:PackageVersion=" + version,
                "-p:RestoreLockedMode=true",
                "-p:UseSharedCompilation=false"
            };

            // A fresh artifacts path keeps producer builds clear of other worktree builds.
            await RunAsync(dotnet, repository,
                ["build", projects[^1], "-c", "Release", "--disable-build-servers", "--artifacts-path", artifacts, .. properties],
                "build candidate packages", budget, TimeSpan.FromMinutes(2), producerEnvironment);
            foreach (var project in projects)
            {
                await RunAsync(dotnet, repository,
                    ["pack", project, "-c", "Release", "--no-build", "--no-restore", "--disable-build-servers",
                        "--artifacts-path", artifacts, "--output", feed, .. properties],
                    "pack " + Path.GetFileNameWithoutExtension(project), budget, TimeSpan.FromMinutes(2), producerEnvironment);
            }

            var hashes = PackageIds.ToDictionary(
                id => id,
                id => Convert.ToBase64String(SHA512.HashData(
                    File.ReadAllBytes(TestPathUtils.PathUnder(feed, $"{id}.{version}.nupkg")))),
                StringComparer.Ordinal);
            var webDirectory = TestPathUtils.PathUnder(consumer, "AuthReloadConsumer");
            var driverDirectory = TestPathUtils.PathUnder(consumer, "FactoryProbe");
            Directory.CreateDirectory(webDirectory);
            Directory.CreateDirectory(driverDirectory);
            await CopyFixtureAsync("AuthReloadConsumer.csproj", webDirectory, "AuthReloadConsumer.csproj", version);
            await CopyFixtureAsync("Program.cs", webDirectory, "Program.cs", version);
            await CopyFixtureAsync("FactoryProbe.csproj", driverDirectory, "FactoryProbe.csproj", version);
            await CopyFixtureAsync("FactoryProbe.cs", driverDirectory, "FactoryProbe.cs", version);
            File.Copy(TestPathUtils.PathUnder(repository, "global.json"), TestPathUtils.PathUnder(consumer, "global.json"));
            // WebApplicationFactory uses a solution marker to locate the sibling Web project.
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(consumer, "AuthReloadConsumer.sln"),
                "Microsoft Visual Studio Solution File, Format Version 12.00" + Environment.NewLine);

            var config = TestPathUtils.PathUnder(consumer, "NuGet.Config");
            var document = new XDocument(new XElement("configuration",
                new XElement("packageSources",
                    new XElement("clear"),
                    new XElement("add", new XAttribute("key", "candidate"), new XAttribute("value", feed)),
                    new XElement("add", new XAttribute("key", "nuget.org"), new XAttribute("value", PublicFeed)))));
            document.Save(config);

            var consumerEnvironment = new Dictionary<string, string>
            {
                ["NUGET_PACKAGES"] = packages,
                ["NUGET_HTTP_CACHE_PATH"] = TestPathUtils.PathUnder(work, "consumer-cache", "http")
            };
            var driverProject = TestPathUtils.PathUnder(driverDirectory, "FactoryProbe.csproj");
            await RunAsync(dotnet, consumer,
                ["restore", driverProject, "--configfile", config, "--packages", packages, "--no-http-cache",
                    "--disable-build-servers", "-p:RestorePackagesWithLockFile=false"],
                "restore isolated consumer", budget, TimeSpan.FromMinutes(2), consumerEnvironment);
            foreach (var directory in new[] { webDirectory, driverDirectory })
            {
                AssertCandidateAssets(directory, webDirectory, packages, feed, version, hashes);
            }
            output.WriteLine($"Candidate version {version}, {hashes.Count} package hashes verified in both consumer assets files.");

            await RunAsync(dotnet, consumer,
                ["build", driverProject, "-c", "Release", "--no-restore", "--disable-build-servers",
                    "-p:UseSharedCompilation=false"],
                "build isolated consumer", budget, TimeSpan.FromMinutes(2), consumerEnvironment);

            var webAssembly = TestPathUtils.PathUnder(webDirectory, "bin", "Release", "net10.0", "AuthReloadConsumer.dll");
            var driverAssembly = TestPathUtils.PathUnder(driverDirectory, "bin", "Release", "net10.0", "FactoryProbe.dll");
            foreach (var factory in new[] { false, true })
            {
                foreach (var mode in new[] { "independent", "inherit", "override" })
                {
                    var scenario = TestPathUtils.PathUnder(work, "runs", factory ? "factory" : "web", mode);
                    Directory.CreateDirectory(scenario);
                    var settings = TestPathUtils.PathUnder(scenario, "appsettings.json");
                    await File.WriteAllTextAsync(settings, """{"Issue998":{"Value":"initial"}}""");
                    var environment = new Dictionary<string, string>(consumerEnvironment)
                    {
                        ["ISSUE998_AUTH_CASE"] = mode,
                        ["ISSUE998_AUTH_SETTINGS_FILE"] = settings,
                        ["ISSUE998_AUTH_STAGING_FILE"] = TestPathUtils.PathUnder(scenario, "appsettings.next.json"),
                        ["DOTNET_ENVIRONMENT"] = "Production",
                        ["ASPNETCORE_ENVIRONMENT"] = "Production"
                    };
                    if (mode != "independent")
                    {
                        environment["DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE"] = "false";
                    }

                    var arguments = new List<string> { factory ? driverAssembly : webAssembly };
                    if (!factory && mode == "override")
                    {
                        arguments.Add("--hostBuilder:reloadConfigOnChange=true");
                    }

                    var result = await RunAsync(dotnet, scenario, arguments,
                        $"{(factory ? "factory" : "web")} {mode}", budget, TimeSpan.FromSeconds(30), environment,
                        clearReloadSettings: true);
                    var expectedReload = mode != "inherit";
                    Assert.Contains(
                        $"ISSUE998_AUTH_PROOF case={mode} factory={factory} reload={expectedReload} edit=verified",
                        result, StringComparison.Ordinal);
                }
            }
        }
        finally
        {
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                output.WriteLine($"Could not remove the temporary consumer directory '{work}': {error.Message}");
            }
        }
    }

    private static async Task CopyFixtureAsync(string sourceName, string destinationDirectory, string destinationName, string version)
    {
        var source = TestPathUtils.PathUnder(AppContext.BaseDirectory, "Fixtures", "AuthReloadConsumer", sourceName + ".fixture");
        var contents = await File.ReadAllTextAsync(source);
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(destinationDirectory, destinationName),
            contents.Replace("__APP_SURFACE_VERSION__", version, StringComparison.Ordinal));
    }

    private static void AssertCandidateAssets(
        string directory, string webDirectory, string packages, string feed, string version,
        IReadOnlyDictionary<string, string> hashes)
    {
        var assets = TestPathUtils.PathUnder(directory, "obj", "project.assets.json");
        using var document = JsonDocument.Parse(File.ReadAllText(assets));
        var root = document.RootElement;
        var packageFolder = Assert.Single(root.GetProperty("packageFolders").EnumerateObject());
        Assert.True(PathComparer.Equals(CanonicalDirectory(packages), CanonicalDirectory(packageFolder.Name)),
            $"Unexpected package folder '{packageFolder.Name}'.");
        var sources = root.GetProperty("project").GetProperty("restore").GetProperty("sources").EnumerateObject()
            .Select(source => source.Name).ToArray();
        Assert.Equal(2, sources.Length);
        Assert.Contains(PublicFeed, sources);
        var localFeed = Assert.Single(sources, source => source != PublicFeed);
        Assert.Equal(CanonicalDirectory(feed), CanonicalDirectory(localFeed), PathComparer);

        var libraries = root.GetProperty("libraries");
        foreach (var (id, hash) in hashes)
        {
            var library = libraries.GetProperty($"{id}/{version}");
            Assert.Equal("package", library.GetProperty("type").GetString());
            Assert.Equal(hash, library.GetProperty("sha512").GetString());
            var cachedHash = TestPathUtils.PathUnder(packages, id.ToLowerInvariant(), version,
                $"{id.ToLowerInvariant()}.{version}.nupkg.sha512");
            Assert.Equal(hash, File.ReadAllText(cachedHash).Trim());
        }

        foreach (var library in libraries.EnumerateObject().Where(library => library.Value.GetProperty("type").GetString() == "project"))
        {
            // The driver may reference the consumer's Web project, which lives beside it.
            Assert.StartsWith("AuthReloadConsumer/", library.Name, StringComparison.Ordinal);
            var project = library.Value.GetProperty("msbuildProject").GetString()
                ?? throw new InvalidOperationException("The consumer project reference has no path.");
            var expected = Path.GetRelativePath(CanonicalDirectory(directory),
                TestPathUtils.PathUnder(CanonicalDirectory(webDirectory), "AuthReloadConsumer.csproj"));
            Assert.True(PathComparer.Equals(expected.Replace('\\', '/'), project.Replace('\\', '/')),
                $"Unexpected project reference '{project}'.");
        }
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static string CanonicalDirectory(string directory)
    {
        // NuGet may resolve /var to /private/var on macOS. Resolve each existing directory
        // segment so that aliases compare equal while distinct locations remain distinct.
        var fullPath = Path.GetFullPath(directory);
        var current = Path.GetPathRoot(fullPath)
            ?? throw new InvalidOperationException($"Expected an absolute directory, received '{directory}'.");
        foreach (var segment in fullPath[current.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            var child = TestPathUtils.PathUnder(current, segment);
            current = new DirectoryInfo(child).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? child;
        }

        return Path.TrimEndingDirectorySeparator(current);
    }

    private async Task<string> RunAsync(
        string executable, string directory, IReadOnlyList<string> arguments, string stage,
        Stopwatch budget, TimeSpan stageTimeout, IReadOnlyDictionary<string, string> environment,
        bool clearReloadSettings = false)
    {
        var remaining = TimeSpan.FromMinutes(8) - budget.Elapsed;
        if (remaining <= TimeSpan.Zero) throw new TimeoutException($"The packed proof exceeded its budget before {stage}.");
        var timeout = remaining < stageTimeout ? remaining : stageTimeout;
        var childEnvironment = new Dictionary<string, string?>(StringComparer.Ordinal);
        childEnvironment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        childEnvironment["MSBUILDDISABLENODEREUSE"] = "1";
        if (clearReloadSettings)
        {
            foreach (string key in Environment.GetEnvironmentVariables().Keys)
            {
                var normalized = key.Replace("__", ":", StringComparison.Ordinal);
                if (normalized.Equals("DOTNET_HOSTBUILDER:RELOADCONFIGONCHANGE", StringComparison.OrdinalIgnoreCase)
                    || normalized.Equals("ASPNETCORE_HOSTBUILDER:RELOADCONFIGONCHANGE", StringComparison.OrdinalIgnoreCase)
                    || normalized.Equals("DOTNET_USE_POLLING_FILE_WATCHER", StringComparison.OrdinalIgnoreCase))
                {
                    childEnvironment[key] = null;
                }
            }
        }

        // Apply the requested values after removing inherited spellings, including the same key.
        foreach (var (key, value) in environment) childEnvironment[key] = value;
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var command = Cli.Wrap(executable)
            .WithWorkingDirectory(directory)
            .WithArguments(arguments)
            .WithEnvironmentVariables(childEnvironment)
            .WithValidation(CommandResultValidation.None)
            .WithStandardOutputPipe(PipeTarget.ToStringBuilder(stdout, Encoding.UTF8))
            .WithStandardErrorPipe(PipeTarget.ToStringBuilder(stderr, Encoding.UTF8));
        using var deadline = new CancellationTokenSource(timeout);
        CommandResult result;
        try
        {
            result = await command.ExecuteAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"The {stage} child exceeded {timeout}.{Environment.NewLine}{stdout}{Environment.NewLine}{stderr}");
        }

        Assert.True(result.ExitCode == 0,
            $"{stage} exited {result.ExitCode}.{Environment.NewLine}{stdout}{Environment.NewLine}{stderr}");
        output.WriteLine($"{stage} completed at {budget.Elapsed}.");
        return stdout.ToString();
    }
}
