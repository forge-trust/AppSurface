using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using ForgeTrust.AppSurface.Auth.Keycloak;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

/// <summary>Exercises the supervised owner through the real AppHost lifecycle with a deterministic Docker transport.</summary>
public sealed class AppSurfaceKeycloakSupervisedRuntimeTests
{
    private const string ContainerId = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ImageId = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    public enum AnchorLaunch
    {
        Acknowledged,
        StartAcknowledgementLost,
        MarkerSaveRefused,
        AbsentAtVerification,
        MarkerReplacedAfterCreateAcknowledgement,
        MarkerReplacedAfterCreatedUnrecorded,
        MarkerReplacedBeforeCleanup,
        MarkerReplacedDuringStoppedRecheck
    }

    [Theory]
    [InlineData(AnchorLaunch.StartAcknowledgementLost)]
    [InlineData(AnchorLaunch.Acknowledged)]
    [InlineData(AnchorLaunch.MarkerSaveRefused)]
    [InlineData(AnchorLaunch.AbsentAtVerification)]
    [InlineData(AnchorLaunch.MarkerReplacedAfterCreateAcknowledgement)]
    [InlineData(AnchorLaunch.MarkerReplacedAfterCreatedUnrecorded)]
    [InlineData(AnchorLaunch.MarkerReplacedBeforeCleanup)]
    [InlineData(AnchorLaunch.MarkerReplacedDuringStoppedRecheck)]
    public async Task RunAsyncSettlesAnchorLaunchAndCleansOnlyAfterVerifiedStop(AnchorLaunch launch)
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64) return;

        var uncertain = launch == AnchorLaunch.StartAcknowledgementLost;
        var refuseMarkerSave = launch == AnchorLaunch.MarkerSaveRefused;
        var absent = launch == AnchorLaunch.AbsentAtVerification;
        var markerReplacedAfterCreateAcknowledgement = launch == AnchorLaunch.MarkerReplacedAfterCreateAcknowledgement;
        var markerReplacedAfterCreatedUnrecorded = launch == AnchorLaunch.MarkerReplacedAfterCreatedUnrecorded;
        var markerReplacedBeforeCleanup = launch == AnchorLaunch.MarkerReplacedBeforeCleanup;
        var markerReplacedDuringStoppedRecheck = launch == AnchorLaunch.MarkerReplacedDuringStoppedRecheck;
        var markerReplacedDuringCleanup = markerReplacedBeforeCleanup || markerReplacedDuringStoppedRecheck;
        var markerReplaced = markerReplacedAfterCreateAcknowledgement || markerReplacedAfterCreatedUnrecorded
            || markerReplacedDuringCleanup;
        using var directory = new TempDirectory();
        var physicalRoot = Directory.ResolveLinkTarget("/var", returnFinalTarget: true) is { } varDirectory
            && directory.Path.StartsWith("/var/", StringComparison.Ordinal)
            ? varDirectory.FullName + directory.Path["/var".Length..]
            : directory.Path;
        var payload = TestPathUtils.PathUnder(physicalRoot, "payload");
        Directory.CreateDirectory(payload);
        File.WriteAllText(TestPathUtils.PathUnder(payload, "App.dll"), "synthetic workload payload");

        var commands = new ConcurrentQueue<string[]>();
        string? ownerId = null;
        string? nativeName = null;
        string? createdName = null;
        SyntheticDockerCreateProjection? createProjection = null;
        var nativeStatus = "created";
        Action? onNextInspect = null;
        var docker = new SupervisedDocker(DockerEndpoint(), (ct, args) =>
        {
            ct.ThrowIfCancellationRequested();
            commands.Enqueue(args);
            if (args[0] == "info") return Task.FromResult("synthetic-daemon");
            if (args[0] == "image" && args[1] == "inspect") return Task.FromResult(JsonSerializer.Serialize(new[] { new { Id = ImageId } }));
            if (args[0] == "create")
            {
                ownerId = args.Single(a => a.StartsWith("appsurface.run=", StringComparison.Ordinal))["appsurface.run=".Length..];
                createProjection = SyntheticDockerCreateProjection.FromArguments(ContainerId, ImageId, args);
                nativeName = createProjection.Name;
                createdName = nativeName;
                return Task.FromResult(ContainerId);
            }
            if (args[0] == "ps")
            {
                var filter = ValueAfter(args, "--filter");
                if (markerReplacedAfterCreateAcknowledgement && filter == "id=" + ContainerId)
                    return Task.FromResult(ContainerId);
                return Task.FromResult(nativeName is null ? string.Empty : ContainerId);
            }
            if (args[0] == "inspect" && args[1] == ContainerId)
            {
                var inspectObserver = onNextInspect;
                onNextInspect = null;
                inspectObserver?.Invoke();
                return Task.FromResult(createProjection!.InspectJson(nativeStatus, exitCode: 0, runningPid: 100));
            }
            if (args[0] == "start" && args[1] == ContainerId)
            {
                if (nativeName is null) throw new IOException("Synthetic container is absent.");
                if (uncertain) throw new IOException("Synthetic start acknowledgement was lost.");
                if (refuseMarkerSave) nativeStatus = "running";
                return Task.FromResult(ContainerId);
            }
            if (args[0] == "stop" && args[^1] == ContainerId && nativeStatus == "running")
            {
                nativeStatus = "exited";
                return Task.FromResult(ContainerId);
            }
            if (args[0] == "rm" && args[1] == ContainerId)
            {
                nativeName = null;
                return Task.FromResult(ContainerId);
            }
            throw new InvalidOperationException("Unexpected synthetic Docker command.");
        });

        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = ["--environment", "Testing"],
            DisableDashboard = true
        });
        builder.Configuration["ASPIRE_ALLOW_UNSECURED_TRANSPORT"] = "true";
        builder.Configuration["DcpPublisher:CliPath"] = TestPathUtils.PathUnder(physicalRoot, "unused-dcp");
        builder.Configuration["DcpPublisher:DashboardPath"] = TestPathUtils.PathUnder(physicalRoot, "unused-dashboard");
        builder.Services.RemoveAll<IHostedService>();
        builder.Services.AddSingleton<IHostedService, PublishAfterResourcesCreatedHostedService>();
        builder.Services.AddSingleton<IHostLifetime, RuntimeLifetime>();

        var username = builder.AddParameter("test-user", () => "test-user");
        var password = builder.AddParameter("test-password", () => "test-password", secret: true);
        var execution = new AppSurfaceKeycloakSupervisedOptions
        {
            LeaseRoot = TestPathUtils.PathUnder(physicalRoot, "leases"),
            RunRoot = TestPathUtils.PathUnder(physicalRoot, "runs"),
            DockerEndpoint = DockerEndpoint()
        };
        var options = new AppSurfaceKeycloakOptions
        {
            KeycloakPort = FreePort(),
            WebProofPort = FreePort(),
            ClientMode = KeycloakClientMode.Public,
            RequireIdentitySeed = true,
            SupervisedExecution = execution
        };
        options.SeededUsers.Clear();
        var registration = options.CreateRegistrationSnapshot();
        var bindings = new AppSurfaceKeycloakCredentialBindings().CreateSnapshot(
            builder, registration.Desired, username, password);
        var resource = AppSurfaceKeycloakSupervisedRun.Register(builder, "identity", registration, bindings, docker);
        var run = Assert.IsType<AppSurfaceKeycloakSupervisedRun>(resource.SupervisedRun);
        const string privateInputValue = "synthetic-private-input-value";
        var seed = new AppSurfaceKeycloakSupervisedWorkload("seed-workload", payload, "App.dll", []);
        if (markerReplaced)
        {
            var seedCredential = builder.AddParameter("seed-credential", () => privateInputValue, secret: true);
            seed = seed with { PrivateInputs = seed.PrivateInputs.Add("SeedCredential", seedCredential) };
        }
        run.WithSeed(seed);
        run.WithWeb(new("web-workload", payload, "App.dll", []));

        var leaseKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-daemon\ndisposable-" + run.OwnerId))).ToLowerInvariant();
        var leaseDirectory = TestPathUtils.PathUnder(execution.LeaseRoot, leaseKey);
        var markerPath = TestPathUtils.PathUnder(leaseDirectory, "active.json");
        UnixFileMode? originalLeaseMode = null;
        byte[]? markerBytesAtReplacement = null;
        run.LifecycleObservation = (phase, _) =>
        {
            if (absent && phase == "anchor-created")
                nativeName = null;
            if (markerReplacedAfterCreateAcknowledgement && phase == "anchor-create-ack")
            {
                ReplaceMarkerWithSameBytesAtNewInode();
                nativeName = null;
            }
            if (markerReplacedAfterCreatedUnrecorded && phase == "anchor-created-unrecorded")
            {
                ReplaceMarkerWithSameBytesAtNewInode();
                // Model the exact acknowledged anchor as already stopped before its ID reaches the marker.
                nativeStatus = "exited";
            }
            if (refuseMarkerSave && phase == "anchor-start-ack")
            {
                if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
                originalLeaseMode = File.GetUnixFileMode(leaseDirectory);
                // Refuse the post-acknowledgement save while leaving the previously written record intact.
                File.SetUnixFileMode(leaseDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            return phase == "anchor-started"
                ? Task.FromException(new IOException("Synthetic loss after acknowledged start."))
                : Task.CompletedTask;
        };
        var beforeClean = false;
        run.BeforeCleanObservation = _ =>
        {
            beforeClean = true;
            Assert.DoesNotContain(commands, command => command[0] == "rm");
            if (markerReplacedBeforeCleanup)
                ReplaceMarkerWithSameBytesAtNewInode();
            if (markerReplacedDuringStoppedRecheck)
                onNextInspect = ReplaceMarkerWithSameBytesAtNewInode;
            if (absent)
            {
                using var marker = JsonDocument.Parse(File.ReadAllText(markerPath));
                Assert.False(marker.RootElement.GetProperty("LaunchUncertain").GetBoolean());
            }
            return Task.CompletedTask;
        };
        var app = builder.Build();
        AppSurfaceKeycloakSupervisedResult result;
        try { result = await run.RunAsync(app); }
        finally
        {
            if (originalLeaseMode is { } mode) File.SetUnixFileMode(leaseDirectory, mode);
        }

        var retained = uncertain || refuseMarkerSave || markerReplaced;
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(retained ? "ASKEYC034" : "ASKEYC031", result.Code);
        Assert.Equal(retained, result.ActiveRetained);
        Assert.Equal(!retained || markerReplacedDuringCleanup, beforeClean);
        Assert.InRange(result.StopSeconds, 0, 30);
        Assert.True(Guid.TryParseExact(ownerId, "N", out _));
        Assert.Equal(ownerId, run.OwnerId);
        Assert.Equal(retained && !markerReplacedAfterCreateAcknowledgement ? "appsurface-owned-" + ownerId + "-anchor" : null,
            nativeName);
        Assert.NotNull(createProjection);
        Assert.Equal(execution.RuntimeImage, createProjection.Image);
        Assert.Equal(createProjection.RunLabel, ownerId);

        var observed = commands.ToArray();
        Assert.Contains(observed, command => command[0] == "info");
        Assert.Contains(observed, command => command[0] == "create" && command.Contains("appsurface.run=" + ownerId, StringComparer.Ordinal)
            && command.Contains("appsurface.supervised=1", StringComparer.Ordinal));
        if (absent || markerReplacedAfterCreateAcknowledgement)
        {
            Assert.NotNull(createdName);
            Assert.Contains(observed, command => command.SequenceEqual(
                ["ps", "-aq", "--no-trunc", "--filter", "name=^/" + createdName + "$"]));
            Assert.Contains(observed, command => command.SequenceEqual(["ps", "-aq", "--no-trunc", "--filter", "id=" + ContainerId]));
            Assert.DoesNotContain(observed, command => command[0] is "inspect" or "start");
        }
        else if (markerReplacedAfterCreatedUnrecorded)
        {
            Assert.NotNull(createdName);
            Assert.Contains(observed, command => command.SequenceEqual(
                ["ps", "-aq", "--no-trunc", "--filter", "name=^/" + createdName + "$"]));
            Assert.Single(observed, command => command.SequenceEqual(["inspect", ContainerId]));
            Assert.DoesNotContain(observed, command => command[0] == "start");
        }
        else
        {
            Assert.Contains(observed, command => command.SequenceEqual(["inspect", ContainerId]));
            Assert.Contains(observed, command => command.SequenceEqual(["start", ContainerId]));
        }
        if (refuseMarkerSave) Assert.Contains(observed, command => command.SequenceEqual(["stop", "--time", "1", ContainerId]));
        else Assert.DoesNotContain(observed, command => command[0] == "stop");
        if (retained || absent) Assert.DoesNotContain(observed, command => command[0] == "rm");
        else Assert.Equal(["rm", ContainerId], observed[^1]);
        Assert.Equal(1, observed.Count(command => command[0] == "create"));
        Assert.Equal(retained, File.Exists(markerPath));
        if (retained)
        {
            using var marker = JsonDocument.Parse(File.ReadAllText(markerPath));
            Assert.Equal(!markerReplacedAfterCreatedUnrecorded && !markerReplacedDuringCleanup,
                marker.RootElement.GetProperty("LaunchUncertain").GetBoolean());
            if (markerReplaced)
            {
                Assert.NotNull(markerBytesAtReplacement);
                Assert.Equal(markerBytesAtReplacement, File.ReadAllBytes(markerPath));
                var privateInputPath = TestPathUtils.PathUnder(run.RunDirectory, "private-workloads", "seed-workload", "input.json");
                Assert.True(File.Exists(privateInputPath));
                using var privateInput = JsonDocument.Parse(File.ReadAllText(privateInputPath));
                Assert.Equal(privateInputValue, privateInput.RootElement.GetProperty("SeedCredential").GetString());
                var anchor = Assert.Single(marker.RootElement.GetProperty("Containers").EnumerateArray());
                Assert.Equal(markerReplacedDuringCleanup ? ContainerId : null, anchor.GetProperty("Id").GetString());
            }
        }

        void ReplaceMarkerWithSameBytesAtNewInode()
        {
            if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
            markerBytesAtReplacement = File.ReadAllBytes(markerPath);
            var replacementPath = TestPathUtils.PathUnder(leaseDirectory, "active-replacement.json");
            File.WriteAllBytes(replacementPath, markerBytesAtReplacement);
            File.SetUnixFileMode(replacementPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            // A same-directory rename replaces the marker with a separate inode carrying the same bytes.
            File.Move(replacementPath, markerPath, overwrite: true);
            Assert.Equal(markerBytesAtReplacement, File.ReadAllBytes(markerPath));
        }
    }

    private sealed class RuntimeLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string DockerEndpoint()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return "unix://" + Path.GetFullPath(TestPathUtils.PathUnder(home, ".docker", "run", "docker.sock")).Replace('\\', '/');
    }

    private static string ValueAfter(string[] arguments, string flag) => arguments[Array.IndexOf(arguments, flag) + 1];

    private sealed class PublishAfterResourcesCreatedHostedService(IServiceProvider services) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => services.GetRequiredService<IDistributedApplicationEventing>()
            .PublishAsync(new AfterResourcesCreatedEvent(services, services.GetRequiredService<DistributedApplicationModel>()), cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
