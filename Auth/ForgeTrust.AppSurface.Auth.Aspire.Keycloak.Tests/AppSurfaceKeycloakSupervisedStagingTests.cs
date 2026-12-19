using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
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

    [QualifiedStagingTheory]
    [SupportedOSPlatform("macos")]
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

    [NonWindowsFact]
    public async Task PayloadSourceDirectoryLinkIsRejectedBeforeCopy()
    {
        using var folder = new TempDirectory();
        var target = TestPathUtils.PathUnder(folder.Path, "target");
        var source = TestPathUtils.PathUnder(folder.Path, "source");
        var destination = TestPathUtils.PathUnder(folder.Path, "destination");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(destination);
        File.WriteAllText(TestPathUtils.PathUnder(target, "private"), "must-not-copy");
        Directory.CreateSymbolicLink(source, target);

        await Assert.ThrowsAsync<IOException>(() =>
            SupervisedKeycloakRunStager.CopyPayloadAsync(source, destination, CancellationToken.None));

        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
        Assert.Equal("must-not-copy", File.ReadAllText(TestPathUtils.PathUnder(target, "private")));
    }

    [QualifiedStagingFact]
    public async Task ReservationFailureRetainsMarkerWithoutResolvingInputs()
    {
        using var fixture = new StagingFixture();
        fixture.FailAt("reserved");

        await fixture.AssertFailureAsync("ASKEYC034", 0, ["reserved"], retainMarker: true);

        Assert.False(Directory.Exists(fixture.Run.RunDirectory));
    }

    [QualifiedStagingFact]
    public async Task CancellationBeforeWorkerCopyLeavesPayloadAndPrivateInputsUnwritten()
    {
        using var fixture = new StagingFixture();
        fixture.AtStage("reserved", _ => fixture.Cancellation.Cancel());
        fixture.BeforeClean = () =>
        {
            fixture.AssertInputsUnwritten();
            Assert.Empty(Directory.EnumerateFileSystemEntries(
                SupervisedKeycloakRunLayout.Worker.HostPath(fixture.Run.RunDirectory)));
        };

        await fixture.AssertFailureAsync("ASKEYC032", 0, ["reserved"]);
    }

    [QualifiedStagingFact]
    public async Task CancellationAfterStagingCleansOnlyAfterStop()
    {
        using var fixture = new StagingFixture();
        fixture.AtStage("staged", token =>
        {
            fixture.AssertStagedInputs();
            fixture.Cancellation.Cancel();
            token.ThrowIfCancellationRequested();
        });

        await fixture.AssertFailureAsync("ASKEYC032", 3, ["reserved", "staged"]);
    }

    [QualifiedStagingFact]
    public async Task StagingUsesThePublicInputSnapshotAndCopiesTheExactWorkerClosure()
    {
        using var fixture = new StagingFixture();
        var publicInputs = new Dictionary<string, string> { ["mIxEdConsumerLabel"] = "fixture-original-public-value" };
        fixture.Run.WithPublicInputs(publicInputs);
        publicInputs["mIxEdConsumerLabel"] = "fixture-mutated-public-value";
        fixture.FailAt("staged", () =>
        {
            fixture.AssertStagedInputs();
            using var document = JsonDocument.Parse(fixture.PublicConfig);
            Assert.Equal("fixture-original-public-value",
                document.RootElement.GetProperty("mIxEdConsumerLabel").GetString());
            Assert.DoesNotContain("fixture-mutated-public-value", fixture.PublicConfig, StringComparison.Ordinal);
        });

        await fixture.AssertFailureAsync("ASKEYC028", 3, ["reserved", "staged"]);

        const string aspireAssembly = "Aspire.Hosting.dll";
        Assert.True(File.Exists(TestPathUtils.PathUnder(AppContext.BaseDirectory, aspireAssembly)));
        var published = TestPathUtils.PathUnder(AppContext.BaseDirectory, "appsurface-keycloak-realm-ready");
        var staged = SupervisedKeycloakRunLayout.Worker.HostPath(fixture.Run.RunDirectory);
        var publishedFiles = Directory.GetFiles(published, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(published, path)).Order(StringComparer.Ordinal).ToArray();
        var stagedFiles = Directory.GetFiles(staged, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(staged, path)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(publishedFiles, stagedFiles);
        Assert.DoesNotContain(aspireAssembly, stagedFiles);
        foreach (var file in stagedFiles)
            Assert.Equal(File.ReadAllBytes(TestPathUtils.PathUnder(published, file)),
                File.ReadAllBytes(TestPathUtils.PathUnder(staged, file)));
    }

    [QualifiedStagingFact]
    public async Task StagingResolvesRepeatedSeedBindingOnlyOnce()
    {
        using var fixture = new StagingFixture(reuseSeedBinding: true);
        fixture.FailAt("staged", () => fixture.AssertStagedInputs(reusedBinding: true));

        await fixture.AssertFailureAsync("ASKEYC028", 3, ["reserved", "staged"]);
    }

    [QualifiedStagingTheory]
    [InlineData("Missing.dll", false)]
    [InlineData("Fixture.dll", true)]
    public async Task InvalidSeedPayloadFailsBeforeStagingCompletes(string assemblyName, bool driftedCore)
    {
        using var fixture = new StagingFixture(seedAssembly: assemblyName);
        if (driftedCore)
            File.WriteAllText(TestPathUtils.PathUnder(fixture.Payload, SupervisedKeycloakRunLayout.WorkerCoreAssembly.Name),
                "drifted assembly");

        await fixture.AssertFailureAsync("ASKEYC028", 3, ["reserved"]);
    }

    [QualifiedStagingFact]
    public async Task PublicInputWithSeedSecretIsRejectedBeforeInputsAreWritten()
    {
        using var fixture = new StagingFixture();
        fixture.Run.WithPublicInputs(new Dictionary<string, string> { ["DeclaredPublic"] = StagingFixture.SeedSecret });
        fixture.AtStage("public-input-rejected", _ => fixture.AssertInputsUnwritten());
        fixture.BeforeClean = fixture.AssertInputsUnwritten;

        await fixture.AssertFailureAsync("ASKEYC028", 3, ["reserved", "public-input-rejected"]);
    }

    [QualifiedStagingFact]
    public async Task InvalidSeedBindingFailsBeforeInputsAreWritten()
    {
        using var fixture = new StagingFixture(seedSecret: "fixture\nseed");
        fixture.BeforeClean = fixture.AssertInputsUnwritten;

        await fixture.AssertFailureAsync("ASKEYC028", 3, ["reserved"]);
    }

    [QualifiedStagingFact]
    public async Task OverlongUsernameFailsBeforeResolvingOtherParameters()
    {
        using var fixture = new StagingFixture(username: new string('u', KeycloakWorkerProtocol.MaximumAdminUsernameCharacters + 1));

        await fixture.AssertFailureAsync("ASKEYC028", 1, ["reserved"]);
    }

    [QualifiedStagingTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidClientCredentialFailsBeforeWritingTheAnchorInput(bool malformedUtf8)
    {
        var secret = malformedUtf8 ? new string('\uD800', 1) : new string('é', KeycloakClientCredentialText.MaximumBytes / 2 + 1);
        using var fixture = new StagingFixture(clientSecret: secret);
        fixture.BeforeClean = () =>
            Assert.False(File.Exists(SupervisedKeycloakRunLayout.AnchorInput.HostPath(fixture.Run.RunDirectory)));

        await fixture.AssertFailureAsync("ASKEYC028", 3, ["reserved"]);
    }

    [QualifiedStagingFact]
    public async Task RunDirectoryCollisionPreservesTheUnownedDirectoryAndClearsTheMarker()
    {
        using var fixture = new StagingFixture();
        fixture.AtStage("reserved", _ => fixture.CreateUnownedRunDirectory());

        await fixture.AssertFailureAsync("ASKEYC028", 0, ["reserved"], unownedRunDirectory: true);

        fixture.AssertUnownedFilePreserved();
    }

    [QualifiedStagingFact]
    public async Task RunDirectoryReplacementPreservesBothDirectoriesAndRetainsTheMarker()
    {
        using var fixture = new StagingFixture();
        var stagedOriginal = TestPathUtils.PathUnder(fixture.Root, "staged-original");
        fixture.FailAt("staged", () => fixture.AssertStagedInputs());
        fixture.BeforeClean = () =>
        {
            Directory.Move(fixture.Run.RunDirectory, stagedOriginal);
            fixture.CreateUnownedRunDirectory();
        };

        await fixture.AssertFailureAsync("ASKEYC034", 3, ["reserved", "staged"], retainMarker: true);

        fixture.AssertUnownedFilePreserved();
        Assert.True(File.Exists(TestPathUtils.PathUnder(stagedOriginal, "private-workloads", "required-seed", "input.json")));
    }

    private static bool IsQualifiedStagingHost =>
        OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    private const string StagingSkipReason = "Requires a macOS ARM64 process for supervised staging.";

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class QualifiedStagingFactAttribute : FactAttribute
    {
        public QualifiedStagingFactAttribute()
        {
            if (!IsQualifiedStagingHost) Skip = StagingSkipReason;
        }
    }

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class QualifiedStagingTheoryAttribute : TheoryAttribute
    {
        public QualifiedStagingTheoryAttribute()
        {
            if (!IsQualifiedStagingHost) Skip = StagingSkipReason;
        }
    }

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class NonWindowsFactAttribute : FactAttribute
    {
        public NonWindowsFactAttribute()
        {
            if (OperatingSystem.IsWindows()) Skip = "Requires a non-Windows host for the directory symlink fixture.";
        }
    }

    private sealed class StagingFixture : IDisposable
    {
        internal const string SeedSecret = "fixture-seed-token";
        private const string Password = "fixture-password";
        private const string UnownedContents = "must survive failed ownership verification";
        private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

        private readonly IDistributedApplicationBuilder _builder;
        private readonly string _leaseRoot;
        private readonly string _runRoot;
        private readonly ReadOnlyMemory<byte> _registeredDesiredJson;
        private readonly Dictionary<string, Action<CancellationToken>> _stageActions = new(StringComparer.Ordinal);
        private readonly List<string[]> _commands = [];
        private int _registrations;
        private Exception? _observationFailure;

        internal StagingFixture(string username = "fixture-admin", string? clientSecret = null,
            string seedSecret = SeedSecret, string seedAssembly = "Fixture.dll", bool reuseSeedBinding = false)
        {
            if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();

            Root = TestPathUtils.PathUnder("/private/tmp", "issue888-stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root, PrivateMode);
            Payload = TestPathUtils.PathUnder(Root, "payload");
            Directory.CreateDirectory(Payload, PrivateMode);
            File.WriteAllText(TestPathUtils.PathUnder(Payload, "Fixture.dll"), "staging-only payload");
            _leaseRoot = TestPathUtils.PathUnder(Root, "leases");
            _runRoot = TestPathUtils.PathUnder(Root, "runs");

            _builder = CreateBuilder(Root);
            var admin = _builder.AddParameter("test-admin", () => Resolve(username));
            var password = _builder.AddParameter("test-password", () => Resolve(Password), secret: true);
            var seed = _builder.AddParameter("test-seed", () => Resolve(seedSecret), secret: true);
            var client = clientSecret is null ? null
                : _builder.AddParameter("test-client-secret", () => Resolve(clientSecret), secret: true);
            var options = new AppSurfaceKeycloakOptions
            {
                KeycloakPort = ReservePort(),
                WebProofPort = ReservePort(),
                RequireIdentitySeed = true,
                ClientMode = client is null ? KeycloakClientMode.Public : KeycloakClientMode.Confidential,
                SupervisedExecution = new() { LeaseRoot = _leaseRoot, RunRoot = _runRoot }
            };
            options.SeededUsers.Clear();

            var docker = new SupervisedDocker("unix:///var/run/docker.sock", (_, args) => Inspect(args));
            var registration = options.CreateRegistrationSnapshot();
            _registeredDesiredJson = registration.DesiredJson;
            var declared = new AppSurfaceKeycloakCredentialBindings { ClientSecret = client };
            var bindings = declared.CreateSnapshot(_builder, registration.Desired, admin, password);
            var wrapper = AppSurfaceKeycloakSupervisedRun.Register(_builder, "identity", registration, bindings, docker);
            Run = Assert.IsType<AppSurfaceKeycloakSupervisedRun>(wrapper.SupervisedRun);

            var inputs = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty.Add("SeedToken", seed);
            if (reuseSeedBinding) inputs = inputs.Add("RepeatedToken", seed);
            Run.WithSeed(new("required-seed", Payload, seedAssembly, []) { PrivateInputs = inputs });
            Run.WithWeb(new("fixture-web", Payload, "Fixture.dll", []));
        }

        internal string Root { get; }
        internal string Payload { get; }
        internal AppSurfaceKeycloakSupervisedRun Run { get; }
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Action? BeforeClean { get; set; }

        private string UnownedFile => TestPathUtils.PathUnder(Run.RunDirectory, "private-workloads", "unowned.txt");
        private string DesiredPath => SupervisedKeycloakRunLayout.Desired.HostPath(Run.RunDirectory);
        internal string PublicConfig => File.ReadAllText(SupervisedKeycloakRunLayout.PublicConfig.HostPath(Run.RunDirectory));

        internal void AtStage(string stage, Action<CancellationToken> action) => _stageActions.Add(stage, action);

        internal void FailAt(string stage, Action? inspect = null) => AtStage(stage, _ =>
        {
            VerifyObservation(inspect);
            throw new InvalidOperationException("synthetic staging failure");
        });

        internal async Task AssertFailureAsync(string code, int resolutions, string[] expectedObservations,
            bool retainMarker = false, bool unownedRunDirectory = false)
        {
            var observations = new List<string>();
            Run.LifecycleObservation = (stage, token) =>
            {
                observations.Add(stage);
                VerifyObservation(() =>
                {
                    Assert.Single(Markers());
                    if (stage == "reserved")
                    {
                        Assert.Equal(0, _registrations);
                        Assert.False(Directory.Exists(Run.RunDirectory));
                    }
                    if (stage == "staged") Assert.Equal(3, _registrations);
                });
                if (_stageActions.TryGetValue(stage, out var action))
                {
                    try { action(token); }
                    catch (Xunit.Sdk.XunitException error)
                    {
                        _observationFailure ??= error;
                        throw;
                    }
                }
                return Task.CompletedTask;
            };
            var beforeClean = false;
            Run.BeforeCleanObservation = _ =>
            {
                VerifyObservation(() =>
                {
                    Assert.Single(Markers());
                    BeforeClean?.Invoke();
                });
                beforeClean = true;
                return Task.CompletedTask;
            };

            var result = await Run.RunAsync(_builder.Build(), Cancellation.Token);

            Assert.Null(_observationFailure);
            Assert.Equal(1, result.ExitCode);
            Assert.Equal(code, result.Code);
            Assert.Equal(code, Run.DiagnosticCode);
            Assert.Equal(retainMarker, result.ActiveRetained);
            Assert.InRange(result.StopSeconds, 0, 30);
            Assert.Equal(resolutions, _registrations);
            Assert.Equal(expectedObservations, observations);
            Assert.True(beforeClean);
            Assert.Single(_commands, command => command is ["info", ..]);
            Assert.Equal(2, _commands.Count(command => command is ["image", "inspect", ..]));
            Assert.All(_commands, command => Assert.True(command is ["info", ..] or ["image", "inspect", ..]));
            if (retainMarker) Assert.Single(Markers());
            else Assert.Empty(Markers());
            if (!retainMarker && !unownedRunDirectory)
                Assert.Empty(Directory.GetDirectories(Run.RunDirectory, "private-*"));
        }

        internal void AssertStagedInputs(bool reusedBinding = false) => VerifyObservation(() =>
        {
            Assert.Equal(_registeredDesiredJson.ToArray(), File.ReadAllBytes(DesiredPath));
            var publicConfig = PublicConfig;
            Assert.DoesNotContain(SeedSecret, publicConfig, StringComparison.Ordinal);
            Assert.DoesNotContain(Password, publicConfig, StringComparison.Ordinal);
            using var seedInput = JsonDocument.Parse(File.ReadAllText(
                TestPathUtils.PathUnder(Run.RunDirectory, "private-workloads", "required-seed", "input.json")));
            Assert.Equal(SeedSecret, seedInput.RootElement.GetProperty("SeedToken").GetString());
            if (reusedBinding) Assert.Equal(SeedSecret, seedInput.RootElement.GetProperty("RepeatedToken").GetString());
        });

        internal void AssertInputsUnwritten()
        {
            Assert.False(File.Exists(DesiredPath));
            Assert.False(File.Exists(SupervisedKeycloakRunLayout.AnchorInput.HostPath(Run.RunDirectory)));
            Assert.False(File.Exists(SupervisedKeycloakRunLayout.Bootstrap.HostPath(Run.RunDirectory)));
            Assert.False(File.Exists(SupervisedKeycloakRunLayout.ServerKey.HostPath(Run.RunDirectory)));
            Assert.False(File.Exists(SupervisedKeycloakRunLayout.WorkerBindings.HostPath(Run.RunDirectory)));
            Assert.False(File.Exists(SupervisedKeycloakRunLayout.PublicConfig.HostPath(Run.RunDirectory)));
        }

        internal void CreateUnownedRunDirectory()
        {
            if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
            Directory.CreateDirectory(_runRoot, PrivateMode);
            Directory.CreateDirectory(Run.RunDirectory, PrivateMode);
            Directory.CreateDirectory(Path.GetDirectoryName(UnownedFile)!, PrivateMode);
            File.WriteAllText(UnownedFile, UnownedContents);
        }

        internal void AssertUnownedFilePreserved() => Assert.Equal(UnownedContents, File.ReadAllText(UnownedFile));

        private IEnumerable<string> Markers() => Directory.EnumerateFiles(_leaseRoot, "active.json", SearchOption.AllDirectories);

        private string Resolve(string value)
        {
            _registrations++;
            return value;
        }

        private Task<string> Inspect(string[] args)
        {
            _commands.Add(args);
            if (args is ["info", ..]) return Task.FromResult("fixture-daemon");
            if (args is ["image", "inspect", var image]
                && image is AppSurfaceKeycloakSupervisedOptions.TaggedQualifiedKeycloakImage
                    or "mcr.microsoft.com/dotnet/sdk@sha256:de4fe90a98845d75910b9769662465c84de1a934665c431279d1382b2bddc02b")
                return Task.FromResult("[{\"Id\":\"fixture-image\"}]");
            throw new InvalidOperationException("A staging failure must not reach a Docker mutation");
        }

        private void VerifyObservation(Action? verify)
        {
            try { verify?.Invoke(); }
            catch (Exception error)
            {
                _observationFailure ??= error;
                throw;
            }
        }

        public void Dispose()
        {
            Cancellation.Dispose();
            Directory.Delete(Root, recursive: true);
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
