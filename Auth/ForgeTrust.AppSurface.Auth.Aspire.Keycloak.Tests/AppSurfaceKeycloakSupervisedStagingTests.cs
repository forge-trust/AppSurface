using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Keycloak;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

public sealed class AppSurfaceKeycloakSupervisedStagingTests
{
    [Theory]
    [InlineData(KeycloakClientMode.Public, null)]
    [InlineData(KeycloakClientMode.Confidential, "/proof/state/client-reference.json")]
    public void PublicConfigurationCarriesTheRegisteredWebIdentityAndMode(KeycloakClientMode clientMode, string? referencePath)
    {
        using var folder = new TempDirectory();
        var options = new AppSurfaceKeycloakOptions
        {
            Realm = "appsurface-test",
            Authority = new Uri("https://identity.example.test/realms/appsurface-test"),
            ClientId = "fixture-web-client",
            ClientMode = clientMode,
            CallbackPath = "/auth/signed-in",
            SignedOutCallbackPath = "/auth/signed-out",
        };
        options.ApprovedHttpsOrigins.Add(new Uri("https://identity.example.test"));
        var registration = options.CreateRegistrationSnapshot();
        var stager = new SupervisedKeycloakRunStager(folder.Path, Guid.NewGuid().ToString("N"), registration);

        var config = stager.PreflightPublicConfiguration(ImmutableDictionary<string, string>.Empty).ToDocument();

        Assert.Equal(registration.Projection.Authority, config["Authority"]);
        Assert.Equal(registration.Projection.ClientId, config["ClientId"]);
        Assert.Equal(registration.Projection.CallbackPath, config["CallbackPath"]);
        Assert.Equal(registration.Projection.SignedOutCallbackPath, config["SignedOutCallbackPath"]);
        Assert.Equal(clientMode.ToString(), config["ClientMode"]);
        Assert.Equal(referencePath, config["ReferencePath"]);
    }

    [Theory]
    [InlineData("seed-missing", "ASKEYC028", 0, 0)]
    [InlineData("web-missing", "ASKEYC028", 0, 0)]
    [InlineData("foreign-executable", "ASKEYC028", 0, 0)]
    [InlineData("public-input-collision", "ASKEYC028", 0, 0)]
    [InlineData("image-missing", "ASKEYC028", 1, 0)]
    [InlineData("duplicate-volume", "ASKEYC028", 1, 0)]
    [InlineData("legacy-name-missing", "ASKEYC028", 1, 0)]
    [InlineData("legacy-volume-missing", "ASKEYC028", 1, 1)]
    [InlineData("legacy-volume-vanished", "ASKEYC028", 1, 2)]
    [InlineData("existing-owner", "ASKEYC029", 1, 0)]
    [InlineData("already-attached", "ASKEYC034", 1, 2)]
    [InlineData("create-vanished", "ASKEYC034", 1, 3)]
    public async Task StartupRefusesInvalidGraphOrUnownedVolumeBeforeResolvingInputs(
        string scenario, string expectedCode, int expectedDaemonReads, int expectedVolumeLists)
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64) return;

        const string daemonId = "fixture-daemon";
        const string volumeName = "fixture-existing-data";
        const string dataTarget = "/opt/keycloak/data";
        var leaseOwner = "{\"owner\":\"prior-verified-fixture\"}"u8.ToArray();
        var reservationRetained = scenario is "already-attached" or "create-vanished";
        var root = TestPathUtils.PathUnder("/private/tmp", "issue888-prestart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var calls = new List<string[]>();
            var volumeLists = 0;
            var docker = new SupervisedDocker("unix:///var/run/docker.sock", (_, args) =>
            {
                calls.Add(args);
                return Task.FromResult(args switch
                {
                    ["info", ..] => daemonId,
                    ["image", "inspect", ..] when scenario == "image-missing" => "[]",
                    ["image", "inspect", var image] when image == AppSurfaceKeycloakSupervisedOptions.TaggedQualifiedKeycloakImage => "[{\"Id\":\"fixture-keycloak-image\"}]",
                    ["image", "inspect", "mcr.microsoft.com/dotnet/sdk@sha256:de4fe90a98845d75910b9769662465c84de1a934665c431279d1382b2bddc02b"] => "[{\"Id\":\"fixture-runtime-image\"}]",
                    ["volume", "ls", ..] => (++volumeLists == 1 && scenario == "legacy-volume-vanished") || scenario == "already-attached"
                        ? volumeName : "",
                    ["volume", "inspect", volumeName] => JsonSerializer.Serialize(new[]
                    {
                        new { Name = volumeName, Driver = "local", Scope = "local", CreatedAt = "created",
                            Mountpoint = "/fixture/volumes/fixture-existing-data/_data", Options = (object?)null, Labels = (object?)null }
                    }),
                    ["volume", "create", volumeName] when scenario == "create-vanished" => volumeName,
                    ["ps", ..] when scenario == "already-attached" => new string('a', 64),
                    _ => throw new InvalidOperationException("Unexpected Docker operation during startup refusal.")
                });
            });
            var builder = CreateBuilder(root);
            var resolved = 0;
            var username = builder.AddParameter("test-admin", () => { resolved++; return "fixture-admin"; });
            var password = builder.AddParameter("test-password", () => { resolved++; return "fixture-only-password"; }, secret: true);
            var legacy = scenario.StartsWith("legacy-", StringComparison.Ordinal);
            var leaseRoot = TestPathUtils.PathUnder(root, "leases");
            var options = new AppSurfaceKeycloakOptions
            {
                KeycloakPort = ReservePort(),
                WebProofPort = ReservePort(),
                RequireIdentitySeed = true,
                UsePersistentDataVolume = legacy,
                PersistentVolumeName = scenario is "existing-owner" or "public-input-collision" || reservationRetained ? volumeName : null,
                SupervisedExecution = new() { LeaseRoot = leaseRoot, RunRoot = TestPathUtils.PathUnder(root, "runs") }
            };
            options.SeededUsers.Clear();
            if (scenario == "existing-owner")
            {
                using var prior = SupervisedVolumeLease.Acquire(leaseRoot, daemonId, volumeName);
                prior.WriteNewActive(leaseOwner);
            }

            var registration = options.CreateRegistrationSnapshot();
            var bindings = new AppSurfaceKeycloakCredentialBindings().CreateSnapshot(builder, registration.Desired, username, password);
            var resource = AppSurfaceKeycloakSupervisedRun.Register(builder, "identity", registration, bindings, docker);
            if (legacy)
            {
                // Reproduce the mount Aspire has resolved before its BeforeStart event.
                var mount = Assert.Single(resource.Resource.Resource.Annotations.OfType<ContainerMountAnnotation>(), m => m.Target == dataTarget);
                resource.Resource.Resource.Annotations.Remove(mount);
                if (scenario != "legacy-name-missing") resource.Resource.WithVolume(volumeName, dataTarget);
            }
            if (scenario == "duplicate-volume")
            {
                resource.Resource.WithVolume(volumeName, dataTarget);
                resource.Resource.WithVolume("another-fixture-volume", dataTarget);
            }
            if (scenario == "foreign-executable") builder.AddExecutable("foreign", "/usr/bin/false", root);
            var run = Assert.IsType<AppSurfaceKeycloakSupervisedRun>(resource.SupervisedRun);
            if (scenario == "image-missing")
                run.WithPublicInputs(new Dictionary<string, string> { ["DeclaredPublic"] = "fixture-only-password" });
            if (scenario == "public-input-collision")
                run.WithPublicInputs(new Dictionary<string, string> { ["wEbBaSeAdDrEsS"] = "fixture-public-value" });
            if (scenario != "seed-missing") run.WithSeed(new("required-seed", root, "Fixture.dll", []));
            if (scenario is not ("seed-missing" or "web-missing")) run.WithWeb(new("fixture-web", root, "Fixture.dll", []));
            var observations = new List<string>();
            run.LifecycleObservation = (phase, _) =>
            {
                observations.Add(phase);
                return Task.CompletedTask;
            };
            var result = await run.RunAsync(builder.Build(), CancellationToken.None);

            Assert.Equal(1, result.ExitCode);
            Assert.Equal(expectedCode, result.Code);
            Assert.Equal(expectedCode, run.DiagnosticCode);
            Assert.Equal(reservationRetained, result.ActiveRetained);
            Assert.InRange(result.StopSeconds, 0, 30);
            Assert.Equal(0, resolved);
            Assert.DoesNotContain("public-input-rejected", observations);
            if (scenario == "public-input-collision")
            {
                Assert.Empty(calls);
                Assert.Empty(observations);
                Assert.False(Directory.Exists(leaseRoot));
            }
            Assert.Equal(reservationRetained, Directory.Exists(run.RunDirectory));
            Assert.Equal(expectedDaemonReads, calls.Count(call => call[0] == "info"));
            Assert.Equal(expectedVolumeLists, volumeLists);
            Assert.All(calls, call => Assert.True(call is ["info", ..] or ["image", "inspect", ..] or ["volume", "ls" or "inspect", ..]
                || scenario == "already-attached" && call is ["ps", ..]
                || scenario == "create-vanished" && call is ["volume", "create", volumeName]));
            Assert.Equal(scenario == "already-attached" ? 1 : 0, calls.Count(call => call[0] == "ps"));
            Assert.Equal(scenario == "create-vanished" ? 1 : 0, calls.Count(call => call is ["volume", "create", ..]));
            if (scenario == "existing-owner")
            {
                using var prior = SupervisedVolumeLease.Acquire(leaseRoot, daemonId, volumeName);
                Assert.Equal(leaseOwner, prior.ReadActive());
            }
            else if (reservationRetained)
            {
                using var retained = SupervisedVolumeLease.Acquire(leaseRoot, daemonId, volumeName);
                using var marker = JsonDocument.Parse(retained.ReadActive());
                Assert.Equal(run.OwnerId, marker.RootElement.GetProperty("OwnerId").GetString());
                Assert.False(marker.RootElement.GetProperty("StagingComplete").GetBoolean());
                Assert.Empty(marker.RootElement.GetProperty("Containers").EnumerateArray());
            }
            else
            {
                Assert.Empty(Directory.EnumerateFiles(root, "active.json", SearchOption.AllDirectories));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PayloadSourceDirectoryLinkIsRejectedBeforeCopy()
    {
        if (OperatingSystem.IsWindows()) return;

        using var folder = new TempDirectory();
        var target = TestPathUtils.PathUnder(folder.Path, "target");
        var source = TestPathUtils.PathUnder(folder.Path, "source");
        var destination = TestPathUtils.PathUnder(folder.Path, "destination");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(destination);
        File.WriteAllText(TestPathUtils.PathUnder(target, "private"), "must-not-copy");
        Directory.CreateSymbolicLink(source, target);

        Assert.Throws<IOException>(() => SupervisedKeycloakRunStager.CopyPayload(source, destination));

        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
        Assert.Equal("must-not-copy", File.ReadAllText(TestPathUtils.PathUnder(target, "private")));
    }

    [Theory]
    [InlineData("reserved", 0, true)]
    [InlineData("staged", 3, false)]
    [InlineData("staged-reused-binding", 3, false)]
    [InlineData("staged-cancellation", 3, false)]
    [InlineData("assembly-missing", 3, false)]
    [InlineData("assembly-drift", 3, false)]
    [InlineData("public-input-seed-secret", 3, false)]
    [InlineData("seed-binding-invalid", 3, false)]
    [InlineData("username-overlong", 1, false)]
    [InlineData("client-secret-utf8-overlong", 3, false)]
    [InlineData("client-secret-malformed-utf8", 3, false)]
    [InlineData("run-directory-collision", 0, false)]
    [InlineData("run-directory-replaced", 3, true)]
    public async Task StartFailureVerifiesOwnershipBeforeResolvingBindingsAndCleansOnlyAfterStop(string phase, int expectedResolutions, bool retained)
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64) return;

        using var folder = new TempDirectory();
        const string privateRoot = "/private/tmp";
        var root = TestPathUtils.PathUnder(privateRoot, "issue888-stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var registrations = 0;
            var builder = CreateBuilder(root);
            var username = builder.AddParameter("test-admin", () =>
            {
                registrations++;
                return phase == "username-overlong"
                    ? new string('u', KeycloakWorkerProtocol.MaximumAdminUsernameCharacters + 1)
                    : "fixture-admin";
            });
            var password = builder.AddParameter("test-password", () => { registrations++; return "fixture-password"; }, secret: true);
            var invalidClientSecret = phase switch
            {
                "client-secret-utf8-overlong" => new string('é', KeycloakClientCredentialText.MaximumBytes / 2 + 1),
                "client-secret-malformed-utf8" => new string('\uD800', 1),
                _ => string.Empty
            };
            var clientSecret = phase is "client-secret-utf8-overlong" or "client-secret-malformed-utf8"
                ? builder.AddParameter("test-client-secret", () =>
                {
                    registrations++;
                    return invalidClientSecret;
                }, secret: true)
                : null;
            var seedSecret = builder.AddParameter("test-seed", () =>
            {
                registrations++;
                return phase == "seed-binding-invalid" ? "fixture\nseed" : "fixture-seed-token";
            }, secret: true);
            var options = new AppSurfaceKeycloakOptions
            {
                KeycloakPort = ReservePort(),
                WebProofPort = ReservePort(),
                RequireIdentitySeed = true,
                ClientMode = clientSecret is null ? KeycloakClientMode.Public : KeycloakClientMode.Confidential,
                SupervisedExecution = new()
                {
                    LeaseRoot = TestPathUtils.PathUnder(root, "leases"),
                    RunRoot = TestPathUtils.PathUnder(root, "runs")
                }
            };
            options.SeededUsers.Clear();

            var commands = new List<string[]>();
            var docker = new SupervisedDocker("unix:///var/run/docker.sock", (_, args) =>
            {
                commands.Add(args);
                if (args[0] == "info") return Task.FromResult("fixture-daemon");
                if (args is ["image", "inspect", var image]
                    && image is AppSurfaceKeycloakSupervisedOptions.TaggedQualifiedKeycloakImage
                        or "mcr.microsoft.com/dotnet/sdk@sha256:de4fe90a98845d75910b9769662465c84de1a934665c431279d1382b2bddc02b")
                    return Task.FromResult("[{\"Id\":\"fixture-image\"}]");
                throw new InvalidOperationException("A staging failure must not reach a Docker mutation");
            });
            var declaredBindings = new AppSurfaceKeycloakCredentialBindings { ClientSecret = clientSecret };
            var registration = options.CreateRegistrationSnapshot();
            var bindings = declaredBindings.CreateSnapshot(builder, registration.Desired, username, password);
            var wrapper = AppSurfaceKeycloakSupervisedRun.Register(builder, "identity", registration, bindings, docker);
            var run = Assert.IsType<AppSurfaceKeycloakSupervisedRun>(wrapper.SupervisedRun);
            if (phase == "public-input-seed-secret")
                run.WithPublicInputs(new Dictionary<string, string> { ["DeclaredPublic"] = "fixture-seed-token" });
            if (phase == "staged")
            {
                var publicInputs = new Dictionary<string, string> { ["mIxEdConsumerLabel"] = "fixture-original-public-value" };
                run.WithPublicInputs(publicInputs);
                publicInputs["mIxEdConsumerLabel"] = "fixture-mutated-public-value";
            }
            File.WriteAllText(TestPathUtils.PathUnder(folder.Path, "Fixture.dll"), "staging-only payload");
            if (phase == "assembly-drift")
                File.WriteAllText(TestPathUtils.PathUnder(folder.Path, "ForgeTrust.AppSurface.Auth.Keycloak.dll"), "drifted assembly");
            var seedAssembly = phase == "assembly-missing" ? "Missing.dll" : "Fixture.dll";
            var privateInputs = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty.Add("SeedToken", seedSecret);
            if (phase == "staged-reused-binding") privateInputs = privateInputs.Add("RepeatedToken", seedSecret);
            run.WithSeed(new("required-seed", folder.Path, seedAssembly, []) { PrivateInputs = privateInputs });
            run.WithWeb(new("fixture-web", folder.Path, "Fixture.dll", []));
            var observations = new List<string>();
            var cancelDuringPreparation = phase == "staged-cancellation";
            var unownedRunDirectory = phase is "run-directory-collision" or "run-directory-replaced";
            var stagedOriginal = TestPathUtils.PathUnder(root, "staged-original");
            var unownedFile = TestPathUtils.PathUnder(run.RunDirectory, "private-workloads", "unowned.txt");
            string? stagedPublicConfig = null;
            string? stagedSeedToken = null;
            string? stagedRepeatedToken = null;
            void AssertSensitiveInputsUnwritten()
            {
                Assert.False(File.Exists(SupervisedKeycloakRunLayout.AnchorInput.HostPath(run.RunDirectory)));
                Assert.False(File.Exists(SupervisedKeycloakRunLayout.Bootstrap.HostPath(run.RunDirectory)));
                Assert.False(File.Exists(SupervisedKeycloakRunLayout.ServerKey.HostPath(run.RunDirectory)));
                Assert.False(File.Exists(SupervisedKeycloakRunLayout.WorkerBindings.HostPath(run.RunDirectory)));
                Assert.False(File.Exists(SupervisedKeycloakRunLayout.PublicConfig.HostPath(run.RunDirectory)));
            }
            void CreateUnownedRunDirectory()
            {
                if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
                const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                Directory.CreateDirectory(options.SupervisedExecution.RunRoot, privateMode);
                Directory.CreateDirectory(run.RunDirectory, privateMode);
                Directory.CreateDirectory(Path.GetDirectoryName(unownedFile)!, privateMode);
                File.WriteAllText(unownedFile, "must survive failed ownership verification");
            }
            using var callerCancellation = new CancellationTokenSource();
            run.LifecycleObservation = (stage, token) =>
            {
                observations.Add(stage);
                Assert.Single(Directory.EnumerateFiles(options.SupervisedExecution.LeaseRoot, "active.json", SearchOption.AllDirectories));
                if (stage == "reserved")
                {
                    Assert.Equal(0, registrations);
                    Assert.False(Directory.Exists(run.RunDirectory));
                    if (phase == "run-directory-collision") CreateUnownedRunDirectory();
                }
                if (stage == "public-input-rejected")
                {
                    Assert.Equal("public-input-seed-secret", phase);
                    AssertSensitiveInputsUnwritten();
                }
                if (stage == "staged")
                {
                    Assert.Equal(3, registrations);
                    stagedPublicConfig = File.ReadAllText(TestPathUtils.PathUnder(run.RunDirectory, "public", "config.json"));
                    using var seedInput = JsonDocument.Parse(File.ReadAllText(
                        TestPathUtils.PathUnder(run.RunDirectory, "private-workloads", "required-seed", "input.json")));
                    stagedSeedToken = seedInput.RootElement.GetProperty("SeedToken").GetString();
                    if (phase == "staged-reused-binding")
                        stagedRepeatedToken = seedInput.RootElement.GetProperty("RepeatedToken").GetString();
                    if (cancelDuringPreparation)
                    {
                        callerCancellation.Cancel();
                        token.ThrowIfCancellationRequested();
                    }
                }
                if (stage == phase || stage == "staged" && phase is ("run-directory-replaced" or "staged-reused-binding"))
                    throw new InvalidOperationException("synthetic staging failure");
                return Task.CompletedTask;
            };
            var beforeClean = false;
            run.BeforeCleanObservation = _ =>
            {
                Assert.Single(Directory.EnumerateFiles(options.SupervisedExecution.LeaseRoot, "active.json", SearchOption.AllDirectories));
                if (phase is "public-input-seed-secret" or "seed-binding-invalid")
                    AssertSensitiveInputsUnwritten();
                if (phase is "client-secret-utf8-overlong" or "client-secret-malformed-utf8")
                {
                    var anchorInput = SupervisedKeycloakRunLayout.AnchorInput.HostPath(run.RunDirectory);
                    Assert.False(File.Exists(anchorInput));
                }
                if (phase == "run-directory-replaced")
                {
                    Directory.Move(run.RunDirectory, stagedOriginal);
                    CreateUnownedRunDirectory();
                }
                beforeClean = true;
                return Task.CompletedTask;
            };
            var app = builder.Build();

            var result = await run.RunAsync(app, callerCancellation.Token);

            Assert.Equal(1, result.ExitCode);
            Assert.Equal(retained ? "ASKEYC034" : cancelDuringPreparation ? "ASKEYC032" : "ASKEYC028", result.Code);
            Assert.Equal(result.Code, run.DiagnosticCode);
            Assert.Equal(retained, result.ActiveRetained);
            Assert.InRange(result.StopSeconds, 0, 30);
            Assert.Equal(expectedResolutions, registrations);
            string[] expectedObservations = phase switch
            {
                "staged" or "staged-reused-binding" or "staged-cancellation" or "run-directory-replaced" => ["reserved", "staged"],
                "public-input-seed-secret" => ["reserved", "public-input-rejected"],
                _ => ["reserved"]
            };
            Assert.Equal(expectedObservations, observations);
            Assert.True(beforeClean);
            Assert.Single(commands, command => command is ["info", ..]);
            Assert.Equal(2, commands.Count(command => command is ["image", "inspect", ..]));
            Assert.All(commands, command => Assert.True(command is ["info", ..] or ["image", "inspect", ..]));
            if (expectedObservations.Contains("staged", StringComparer.Ordinal))
            {
                var publicConfig = Assert.IsType<string>(stagedPublicConfig);
                Assert.DoesNotContain("fixture-seed-token", publicConfig, StringComparison.Ordinal);
                Assert.DoesNotContain("fixture-password", publicConfig, StringComparison.Ordinal);
                Assert.Equal("fixture-seed-token", stagedSeedToken);
                if (phase == "staged")
                {
                    using var stagedInputs = JsonDocument.Parse(publicConfig);
                    Assert.Equal("fixture-original-public-value",
                        stagedInputs.RootElement.GetProperty("mIxEdConsumerLabel").GetString());
                    Assert.DoesNotContain("fixture-mutated-public-value", publicConfig, StringComparison.Ordinal);
                }
                if (phase == "staged-reused-binding")
                    Assert.Equal(stagedSeedToken, stagedRepeatedToken);
            }
            if (phase == "staged")
            {
                const string aspireAssembly = "Aspire.Hosting.dll";
                Assert.True(File.Exists(TestPathUtils.PathUnder(AppContext.BaseDirectory, aspireAssembly)));
                var workerOutput = TestPathUtils.PathUnder(AppContext.BaseDirectory, "appsurface-keycloak-realm-ready");
                var stagedWorker = SupervisedKeycloakRunLayout.Worker.HostPath(run.RunDirectory);
                var publishedFiles = Directory.GetFiles(workerOutput, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(workerOutput, path)).Order(StringComparer.Ordinal).ToArray();
                var stagedFiles = Directory.GetFiles(stagedWorker, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(stagedWorker, path)).Order(StringComparer.Ordinal).ToArray();
                Assert.Equal(publishedFiles, stagedFiles);
                Assert.DoesNotContain(aspireAssembly, stagedFiles);
                foreach (var file in stagedFiles)
                    Assert.Equal(File.ReadAllBytes(TestPathUtils.PathUnder(workerOutput, file)),
                        File.ReadAllBytes(TestPathUtils.PathUnder(stagedWorker, file)));
            }
            var markers = Directory.EnumerateFiles(options.SupervisedExecution.LeaseRoot, "active.json", SearchOption.AllDirectories);
            if (retained) Assert.Single(markers);
            else Assert.Empty(markers);

            if (unownedRunDirectory)
                Assert.Equal("must survive failed ownership verification", File.ReadAllText(unownedFile));
            else if (retained)
                Assert.False(Directory.Exists(run.RunDirectory));
            else
                Assert.Empty(Directory.GetDirectories(run.RunDirectory, "private-*"));

            if (phase == "run-directory-replaced")
                Assert.True(File.Exists(TestPathUtils.PathUnder(stagedOriginal, "private-workloads", "required-seed", "input.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static IDistributedApplicationBuilder CreateBuilder(string root)
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = ["--environment", "Testing"],
            DisableDashboard = true
        });
        builder.Configuration["ASPIRE_ALLOW_UNSECURED_TRANSPORT"] = "true";
        builder.Configuration["DcpPublisher:CliPath"] = TestPathUtils.PathUnder(root, "unused-dcp");
        builder.Configuration["DcpPublisher:DashboardPath"] = TestPathUtils.PathUnder(root, "unused-dashboard");
        builder.Services.AddSingleton<IHostLifetime, StagingLifetime>();
        return builder;
    }

    private sealed class StagingLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static int ReservePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
