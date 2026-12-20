using System.Net;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

public sealed class AppSurfaceKeycloakRealmReadyTests
{
    [Fact]
    public async Task RealmReady_CachesOneExecutableGateWithSafeEnvironmentAndHealthyDependency()
    {
        using var directory = new TempDirectory();
        var builder = CreateLocalBuilder();
        var (keycloak, _) = AddWithAvailablePorts(builder, directory.Path);

        var first = keycloak.RealmReady();
        var second = keycloak.RealmReady();

        Assert.Same(first, second);
        Assert.Equal("keycloak-proof-realm-ready", first.Resource.Resource.Name);
        var worker = AppSurfaceKeycloakRealmReadyWorker.Resolve();
        Assert.Equal("dotnet", first.Resource.Resource.Command);
        Assert.Equal(worker.Directory, first.Resource.Resource.WorkingDirectory);
        var commandArguments = new List<object>();
        var commandContext = new CommandLineArgsCallbackContext(commandArguments, first.Resource.Resource, CancellationToken.None);
        foreach (var annotation in first.Resource.Resource.Annotations.OfType<CommandLineArgsCallbackAnnotation>())
        {
            await annotation.Callback(commandContext);
        }
        Assert.Equal(
            ["exec", "--runtimeconfig", worker.RuntimeConfigPath, "--depsfile", worker.DependencyManifestPath,
                worker.AssemblyPath, "--appsurface-keycloak-realm-ready"],
            commandArguments.Cast<string>());

        var wait = Assert.Single(first.Resource.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.Equal(keycloak.Resource.Resource.Name, wait.Resource.Name);
        Assert.Equal(WaitType.WaitUntilHealthy, wait.WaitType);
        Assert.True(first.Resource.Resource.TryGetEnvironmentVariables(out var annotations));

        var environment = new Dictionary<string, object>(StringComparer.Ordinal);
        var context = new EnvironmentCallbackContext(
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run),
            environment,
            CancellationToken.None);
        foreach (var annotation in annotations)
        {
            await annotation.Callback(context);
        }

        Assert.Equal(keycloak.Configuration.Authority, environment["APPSURFACE_KEYCLOAK_REALM_READY_AUTHORITY"]);
        Assert.Equal(keycloak.Configuration.ClientId, environment["APPSURFACE_KEYCLOAK_REALM_READY_CLIENT_ID"]);
        Assert.Equal("admin;viewer", environment["APPSURFACE_KEYCLOAK_REALM_READY_SEEDED_USER_NAMES"]);
        Assert.DoesNotContain(
            environment.Values.OfType<string>(),
            value => value.Contains("appsurface-admin-local-only", StringComparison.Ordinal)
                || value.Contains("appsurface-viewer-local-only", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RealmReady_WhenAThemeIsConfigured_ProjectsOnlyItsNameToTheExecutableGate()
    {
        using var directory = new TempDirectory();
        var themeDirectory = TestPathUtils.PathUnder(directory.Path, "theme");
        Directory.CreateDirectory(TestPathUtils.PathUnder(themeDirectory, "login", "resources"));
        File.WriteAllText(TestPathUtils.PathUnder(themeDirectory, "login", "theme.properties"), "parent=keycloak\n");
        var builder = CreateLocalBuilder();
        var (keycloak, _) = AddWithAvailablePorts(
            builder,
            directory.Path,
            options => options.LoginTheme = AppSurfaceKeycloakThemeOptions.Login(
                "application",
                themeDirectory,
                AppSurfaceKeycloakImageReference.Parse($"quay.io/keycloak/keycloak:26.6@sha256:{new string('a', 64)}")));
        var realmReady = keycloak.RealmReady();
        Assert.True(realmReady.Resource.Resource.TryGetEnvironmentVariables(out var annotations));
        var environment = new Dictionary<string, object>(StringComparer.Ordinal);
        var context = new EnvironmentCallbackContext(
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run),
            environment,
            CancellationToken.None);

        foreach (var annotation in annotations)
        {
            await annotation.Callback(context);
        }

        Assert.Equal("application", environment["APPSURFACE_KEYCLOAK_REALM_READY_LOGIN_THEME_NAME"]);
    }

    [Fact]
    public void RealmReady_WhenTheWrapperWasNotCreatedByTheHostingExtension_FailsWithTheStableWorkerDiagnostic()
    {
        var builder = CreateLocalBuilder();
        var resource = builder.AddKeycloak("external-keycloak", GetAvailablePort());
        var wrapper = new AppSurfaceKeycloakResource(
            resource,
            new AppSurfaceKeycloakOptions().CreateConfigurationProjection(),
            new AppSurfaceKeycloakReadinessProbe(new AppSurfaceKeycloakOptions()),
            "/tmp/appsurface-dev-realm.json");

        var exception = Assert.Throws<AppSurfaceKeycloakException>(wrapper.RealmReady);

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.RealmReadyWorkerUnavailable, exception.Code);
        Assert.DoesNotContain("/tmp", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WorkerResolver_FindsTheDedicatedProjectReferenceOutput()
    {
        var worker = AppSurfaceKeycloakRealmReadyWorker.Resolve();
        var dedicatedOutput = TestPathUtils.PathUnder(AppContext.BaseDirectory, "appsurface-keycloak-realm-ready");

        var assemblyName = AppSurfaceKeycloakRealmReadyWorker.WorkerAssemblyName;
        Assert.Equal(dedicatedOutput, worker.Directory);
        Assert.Equal(dedicatedOutput, AppSurfaceKeycloakRealmReadyWorker.ResolveSupervisedDirectory());
        Assert.Equal(TestPathUtils.PathUnder(worker.Directory, $"{assemblyName}.dll"), worker.AssemblyPath);
        Assert.Equal(TestPathUtils.PathUnder(worker.Directory, $"{assemblyName}.runtimeconfig.json"), worker.RuntimeConfigPath);
        Assert.Equal(TestPathUtils.PathUnder(worker.Directory, $"{assemblyName}.deps.json"), worker.DependencyManifestPath);
    }

    [Fact]
    public void WorkerResolver_AcceptsFlatOutputOnlyForLegacyReadiness()
    {
        using var directory = new TempDirectory();
        var output = TestPathUtils.PathUnder(directory.Path, "bin");
        WriteWorkerPayload(output);
        var adapterPath = TestPathUtils.PathUnder(output, "Adapter.dll");
        File.WriteAllText(adapterPath, string.Empty);

        Assert.Equal(output, AppSurfaceKeycloakRealmReadyWorker.Resolve(adapterPath).Directory);
        var error = Assert.Throws<AppSurfaceKeycloakException>(() => AppSurfaceKeycloakRealmReadyWorker.ResolveSupervisedDirectory(adapterPath));
        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.RealmReadyWorkerUnavailable, error.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkerResolver_FindsThePayloadInConsumerOutputOrDirectlyInThePackage(bool installedPackage)
    {
        using var directory = new TempDirectory();
        var assemblyName = typeof(AppSurfaceKeycloakRealmReadyWorker).Assembly.GetName().Name!;
        var workerAssemblyName = AppSurfaceKeycloakRealmReadyWorker.WorkerAssemblyName;
        var outputDirectory = installedPackage
            ? TestPathUtils.PathUnder(directory.Path, "lib", "net10.0")
            : TestPathUtils.PathUnder(directory.Path, "consumer", "bin");
        var workerDirectory = installedPackage
            ? TestPathUtils.PathUnder(directory.Path, "tools", "net10.0", "any", "realm-ready")
            : TestPathUtils.PathUnder(outputDirectory, "appsurface-keycloak-realm-ready");
        Directory.CreateDirectory(outputDirectory);
        WriteWorkerPayload(workerDirectory);
        var assemblyPath = TestPathUtils.PathUnder(outputDirectory, $"{assemblyName}.dll");
        File.WriteAllText(assemblyPath, string.Empty);

        var worker = AppSurfaceKeycloakRealmReadyWorker.Resolve(assemblyPath);

        Assert.Equal(workerDirectory, worker.Directory);
        Assert.Equal(workerDirectory, AppSurfaceKeycloakRealmReadyWorker.ResolveSupervisedDirectory(assemblyPath));
        Assert.Equal(TestPathUtils.PathUnder(workerDirectory, $"{workerAssemblyName}.dll"), worker.AssemblyPath);
    }

    [Theory]
    [InlineData("consumer", "bin", true)]
    [InlineData("consumer", "bin", false)]
    [InlineData("lib", "net10.0", true)]
    [InlineData("lib", "net9.0", false)]
    public void WorkerResolver_PrefersTheColocatedWorkerAndQualifiesPackageFallback(
        string parent, string output, bool colocatedPayload)
    {
        using var directory = new TempDirectory();
        var adapterDirectory = TestPathUtils.PathUnder(directory.Path, parent, output);
        Directory.CreateDirectory(adapterDirectory);
        var adapter = TestPathUtils.PathUnder(adapterDirectory, "Adapter.dll");
        File.WriteAllText(adapter, string.Empty);
        WriteWorkerPayload(TestPathUtils.PathUnder(directory.Path, "tools", "net10.0", "any", "realm-ready"));

        if (colocatedPayload)
        {
            var workerDirectory = TestPathUtils.PathUnder(adapterDirectory, "appsurface-keycloak-realm-ready");
            WriteWorkerPayload(workerDirectory);
            Assert.Equal(workerDirectory, AppSurfaceKeycloakRealmReadyWorker.Resolve(adapter).Directory);
            Assert.Equal(workerDirectory, AppSurfaceKeycloakRealmReadyWorker.ResolveSupervisedDirectory(adapter));
        }
        else
        {
            var error = Assert.Throws<AppSurfaceKeycloakException>(() => AppSurfaceKeycloakRealmReadyWorker.Resolve(adapter));
            Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.RealmReadyWorkerUnavailable, error.Code);
            error = Assert.Throws<AppSurfaceKeycloakException>(() => AppSurfaceKeycloakRealmReadyWorker.ResolveSupervisedDirectory(adapter));
            Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.RealmReadyWorkerUnavailable, error.Code);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("dll")]
    [InlineData("deps.json")]
    [InlineData("runtimeconfig.json")]
    public void WorkerResolver_BundledAppRequiresTheExternalWorkerFiles(string? missingExtension)
    {
        using var directory = new TempDirectory();
        var workerDirectory = TestPathUtils.PathUnder(directory.Path, "appsurface-keycloak-realm-ready");
        WriteWorkerPayload(workerDirectory, missingExtension);
        var assemblyName = AppSurfaceKeycloakRealmReadyWorker.WorkerAssemblyName;

        if (missingExtension is not null)
        {
            var error = Assert.Throws<AppSurfaceKeycloakException>(
                () => AppSurfaceKeycloakRealmReadyWorker.ResolveBundled(directory.Path));
            Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.RealmReadyWorkerUnavailable, error.Code);
            return;
        }

        var worker = AppSurfaceKeycloakRealmReadyWorker.ResolveBundled(directory.Path);
        Assert.Equal(workerDirectory, worker.Directory);
        Assert.Equal(TestPathUtils.PathUnder(workerDirectory, $"{assemblyName}.dll"), worker.AssemblyPath);
    }

    [Fact]
    public void WorkerResolver_DistinguishesDotnetNamedAppHostFromSharedMuxerWithUnrelatedHostFxrDirectory()
    {
        using var directory = new TempDirectory();
        var executable = TestPathUtils.PathUnder(directory.Path, "dotnet");
        var unrelatedHostFxr = TestPathUtils.PathUnder(directory.Path, "host", "fxr");
        Directory.CreateDirectory(unrelatedHostFxr);
        File.WriteAllText(executable, "fixture apphost");
        var workerDirectory = TestPathUtils.PathUnder(directory.Path, "appsurface-keycloak-realm-ready");
        WriteWorkerPayload(workerDirectory);

        var worker = AppSurfaceKeycloakRealmReadyWorker.ResolveBundledFromAppHost(executable, executable);

        Assert.Equal(workerDirectory, worker.Directory);
        var error = Assert.Throws<AppSurfaceKeycloakException>(() => AppSurfaceKeycloakRealmReadyWorker.ResolveBundledFromAppHost(
            executable,
            TestPathUtils.PathUnder(directory.Path, "application.dll")));
        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.RealmReadyWorkerUnavailable, error.Code);
    }

    [Fact]
    public async Task RealmReady_WhenCalledConcurrently_CachesOneWorkerResource()
    {
        using var directory = new TempDirectory();
        var builder = CreateLocalBuilder();
        var (keycloak, _) = AddWithAvailablePorts(builder, directory.Path);

        var workers = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => Task.Run(keycloak.RealmReady)));

        Assert.All(workers, worker => Assert.Same(workers[0], worker));
    }

    private static void WriteWorkerPayload(string path, string? missingExtension = null)
    {
        Directory.CreateDirectory(path);
        var assemblyName = AppSurfaceKeycloakRealmReadyWorker.WorkerAssemblyName;
        foreach (var extension in new[] { "dll", "deps.json", "runtimeconfig.json" })
        {
            if (extension != missingExtension)
                File.WriteAllText(TestPathUtils.PathUnder(path, $"{assemblyName}.{extension}"), string.Empty);
        }
    }

    private static IDistributedApplicationBuilder CreateLocalBuilder() =>
        DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(["--environment", "Development"]),
            DisableDashboard = true,
        });

    private static (AppSurfaceKeycloakResource Resource, int KeycloakPort) AddWithAvailablePorts(
        IDistributedApplicationBuilder builder,
        string realmImportDirectory,
        Action<AppSurfaceKeycloakOptions>? configureOptions = null)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var keycloakPort = GetAvailablePort();
            var webPort = GetAvailablePort();
            if (keycloakPort == webPort)
            {
                continue;
            }

            try
            {
                return (
                    builder.AddAppSurfaceKeycloak("keycloak-proof", options =>
                    {
                        options.KeycloakPort = keycloakPort;
                        options.WebProofPort = webPort;
                        options.RealmImportDirectory = realmImportDirectory;
                        configureOptions?.Invoke(options);
                    }),
                    keycloakPort);
            }
            catch (AppSurfaceKeycloakException exception)
                when (exception.Code == AppSurfaceKeycloakDiagnosticCodes.PortOccupied && attempt < 4)
            {
                // Retry after the ephemeral-port preflight race.
            }
        }

        throw new InvalidOperationException("Could not reserve ports for the realm-ready test.");
    }

    private static int GetAvailablePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
