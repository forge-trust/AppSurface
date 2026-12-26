using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

public sealed class AppSurfaceKeycloakSupervisedRecoveryTests
{
    [Fact]
    public void ReservationSerializesTheSchemaThreeMarker()
    {
        var reservation = SupervisedKeycloakOwnership.ActiveRecord.CreateReservation(
            "0123456789abcdef0123456789abcdef", "fixture-daemon", "historical-volume", "/fixture/run", 42, 1234);
        using var expected = JsonDocument.Parse("""
            {
                "Schema": 3,
                "OwnerId": "0123456789abcdef0123456789abcdef",
                "DaemonId": "fixture-daemon",
                "VolumeName": "historical-volume",
                "Volume": null,
                "RunRoot": "/fixture/run",
                "OwnerProcess": { "Role": "apphost", "Pid": 42, "StartTimeUtcTicks": 1234 },
                "Containers": [],
                "StagingComplete": false,
                "OwnerFenceEstablished": false,
                "LaunchUncertain": false
            }
            """);
        var actual = JsonSerializer.SerializeToElement(reservation);

        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual), $"Unexpected reservation marker {actual}");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("0000000000000000000000000000000z")]
    [InlineData(" 0123456789abcdef0123456789abcdef ")]
    public async Task RecoveryRejectsMalformedExpectedOwnerBeforeInventory(string expectedOwner)
    {
        using var folder = new TempDirectory();
        var options = new AppSurfaceKeycloakSupervisedOptions
        {
            LeaseRoot = TestPathUtils.PathUnder(folder.Path, "leases"),
            RunRoot = TestPathUtils.PathUnder(folder.Path, "runs")
        };
        var docker = new SupervisedDocker("unix:///var/run/docker.sock",
            (_, _) => throw new InvalidOperationException("Invalid input must be rejected before inventory."));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            AppSurfaceKeycloakSupervisedRun.VerifyStoppedAndClearAsync(options, "appsurface-volume", expectedOwner,
                beforeClear: null, docker: docker));
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Path));
    }

    [Fact]
    public async Task RecoveryRejectsUnsupportedInventoryEndpointWithoutStartingDocker()
    {
        using var folder = new TempDirectory();
        var options = new AppSurfaceKeycloakSupervisedOptions
        {
            LeaseRoot = TestPathUtils.PathUnder(folder.Path, "leases"),
            RunRoot = TestPathUtils.PathUnder(folder.Path, "runs"),
            DockerEndpoint = "tcp://127.0.0.1:2375"
        };

        await AssertRecoveryRejectedAsync(() => AppSurfaceKeycloakSupervisedRun.VerifyStoppedAndClearAsync(
            options, "appsurface-volume", Guid.NewGuid().ToString("N")), "InventoryUnavailable");
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Path));
    }

    [Theory]
    [InlineData("lease-root", nameof(AppSurfaceKeycloakSupervisedOptions.LeaseRoot))]
    [InlineData("run-root", nameof(AppSurfaceKeycloakSupervisedOptions.RunRoot))]
    [InlineData("runtime-image", nameof(AppSurfaceKeycloakSupervisedOptions.RuntimeImage))]
    public async Task RecoveryRejectsInvalidRetainedSettingsBeforeDockerInventory(string setting, string optionName)
    {
        using var folder = new TempDirectory();
        var options = new AppSurfaceKeycloakSupervisedOptions
        {
            LeaseRoot = TestPathUtils.PathUnder(folder.Path, "leases"),
            RunRoot = TestPathUtils.PathUnder(folder.Path, "runs")
        };
        switch (setting)
        {
            case "lease-root": options.LeaseRoot = "leases"; break;
            case "run-root": options.RunRoot = "runs"; break;
            case "runtime-image": options.RuntimeImage = "registry.invalid/runtime:latest"; break;
            default: throw new ArgumentOutOfRangeException(nameof(setting));
        }

        var inventory = new List<string>();
        var docker = new SupervisedDocker("unix:///var/run/docker.sock", (_, args) =>
        {
            inventory.Add(args[0]);
            throw new InvalidOperationException("Invalid retained settings must be rejected before Docker inventory.");
        });
        var error = await Assert.ThrowsAsync<AppSurfaceKeycloakException>(() =>
            AppSurfaceKeycloakSupervisedRun.VerifyStoppedAndClearAsync(
                options, "appsurface-volume", Guid.NewGuid().ToString("N"), beforeClear: null, docker: docker));

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding, error.Code);
        Assert.Contains($"SupervisedExecution.{optionName} is invalid", error.Message, StringComparison.Ordinal);
        Assert.Empty(inventory);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Path));
    }

    [MacOSArm64Theory]
    [SupportedOSPlatform("macos")]
    [InlineData("missing", "NoActiveMarker")]
    [InlineData("owner-mismatch", "OwnerMismatch")]
    [InlineData("launch-uncertain", "IneligibleMarker")]
    [InlineData("missing-launch-uncertain", "MalformedMetadata")]
    [InlineData("duplicate-launch-uncertain", "MalformedMetadata")]
    [InlineData("owner-alive", "OwnerStillRunning")]
    [InlineData("owner-invalid-pid", "IneligibleMarker")]
    [InlineData("owner-invalid-birth", "IneligibleMarker")]
    [InlineData("owner-invalid-role", "IneligibleMarker")]
    [InlineData("marker-invalid-json", "MalformedMetadata")]
    [InlineData("missing-roster", "IneligibleMarker")]
    [InlineData("incomplete-roster", "IneligibleMarker")]
    [InlineData("anchor-without-fence", "IneligibleMarker")]
    [InlineData("invalid-container-init-flag", "IneligibleMarker")]
    [InlineData("invalid-container-server-flag", "IneligibleMarker")]
    [InlineData("invalid-container-historical-user", "IneligibleMarker")]
    [InlineData("null-container-mounts", "IneligibleMarker")]
    [InlineData("null-container-ports", "IneligibleMarker")]
    [InlineData("wrong-run-root", "OwnerMismatch")]
    [InlineData("volume-missing", "VolumeMissing")]
    [InlineData("volume-unrecorded", "IneligibleMarker")]
    [InlineData("staging-incomplete", "IneligibleMarker")]
    public async Task RecoveryRejectsStaleOrUnsafeRecordsWithoutWorkloadsOrClear(string condition, string expectedReason)
    {
        const string volume = "historical-volume";
        const string daemon = "fixture-daemon";
        var owner = Guid.NewGuid().ToString("N");
        var root = TestPathUtils.PathUnder("/private/tmp", "issue888-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var options = new AppSurfaceKeycloakSupervisedOptions
            {
                LeaseRoot = TestPathUtils.PathUnder(root, "leases"),
                RunRoot = root
            };
            var runPath = TestPathUtils.PathUnder(root, owner);
            Directory.CreateDirectory(runPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var process = Process.GetCurrentProcess();
            var started = process.StartTime.ToUniversalTime().Ticks;
            var completeRecord = RecoveryMarkerFixture.Create(
                owner, daemon, volume, runPath, process.Id, started - TimeSpan.TicksPerSecond,
                "/vol/data", new KeycloakVolumeIncarnation(0, 17, 123, 456, 789));
            var record = completeRecord with
            {
                Volume = condition == "volume-unrecorded" ? null : completeRecord.Volume,
                OwnerId = condition == "owner-mismatch" ? Guid.NewGuid().ToString("N") : owner,
                RunRoot = condition == "wrong-run-root" ? TestPathUtils.PathUnder(root, "wrong") : runPath,
                OwnerProcess = new QualifiedOwnedProcess(
                    condition == "owner-invalid-role" ? "other" : "apphost",
                    condition == "owner-invalid-pid" ? 0 : process.Id,
                    condition switch
                    {
                        "owner-alive" => started,
                        "owner-invalid-birth" => 0,
                        _ => started - TimeSpan.TicksPerSecond
                    }),
                Containers = condition switch
                {
                    "missing-roster" => null,
                    "incomplete-roster" => [null],
                    "anchor-without-fence" =>
                    [
                        new SupervisedKeycloakOwnership.OwnedContainer(
                            "anchor", "fixture-anchor", "fixture-anchor-id", "fixture-image", "fixture-image-id", null,
                            Init: true, Server: false, [], [])
                    ],
                    "invalid-container-init-flag" or "invalid-container-server-flag" or "invalid-container-historical-user"
                        or "null-container-mounts" or "null-container-ports" =>
                    [new SupervisedKeycloakOwnership.OwnedContainer(
                        "required-seed", "fixture-seed", null, "fixture-image", "fixture-image-id", "fixture-anchor",
                        Init: condition == "invalid-container-init-flag",
                        Server: condition == "invalid-container-server-flag",
                        Mounts: condition == "null-container-mounts" ? null! : [],
                        Ports: condition == "null-container-ports" ? null! : [])
                    {
                        HistoricalServerUser = condition == "invalid-container-historical-user"
                    }],
                    _ => []
                },
                StagingComplete = condition != "staging-incomplete",
                OwnerFenceEstablished = false,
                LaunchUncertain = condition == "launch-uncertain"
            };
            var recordedBytes = condition switch
            {
                "marker-invalid-json" => "{ invalid"u8.ToArray(),
                "missing-launch-uncertain" => WriteMalformedLaunchState(JsonSerializer.SerializeToElement(record), duplicate: false),
                "duplicate-launch-uncertain" => WriteMalformedLaunchState(JsonSerializer.SerializeToElement(record), duplicate: true),
                _ => JsonSerializer.SerializeToUtf8Bytes(record)
            };
            if (condition != "missing")
            {
                using var lease = SupervisedVolumeLease.Acquire(options.LeaseRoot, daemon, volume);
                lease.WriteNewActive(recordedBytes);
            }

            var commands = new List<string>();
            var docker = new SupervisedDocker("unix:///var/run/docker.sock", (_, args) =>
            {
                commands.Add(args.Length > 1 ? args[0] + " " + args[1] : args[0]);
                return Task.FromResult(args[0] == "info" ? daemon : string.Empty);
            });

            await AssertRecoveryRejectedAsync(() =>
                AppSurfaceKeycloakSupervisedRun.VerifyStoppedAndClearAsync(options, volume, owner, beforeClear: null, docker: docker),
                expectedReason);
            Assert.Equal(condition == "volume-missing" ? ["info --format", "volume ls"] : ["info --format"], commands);

            using var retained = SupervisedVolumeLease.Acquire(options.LeaseRoot, daemon, volume);
            if (condition == "missing") Assert.False(retained.HasActive);
            else Assert.Equal(recordedBytes, retained.ReadActive());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static byte[] WriteMalformedLaunchState(JsonElement record, bool duplicate)
    {
        const string launchFlag = nameof(SupervisedKeycloakOwnership.ActiveRecord.LaunchUncertain);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (duplicate) writer.WriteBoolean(launchFlag, true);
            foreach (var property in record.EnumerateObject().Where(property => duplicate || !property.NameEquals(launchFlag)))
                property.WriteTo(writer);
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    [MacOSArm64Theory]
    [SupportedOSPlatform("macos")]
    [InlineData("verified")]
    [InlineData("verified-with-invalid-startup-settings")]
    [InlineData("postgres-verified")]
    [InlineData("postgres-attached")]
    [InlineData("postgres-changed")]
    [InlineData("postgres-socket")]
    [InlineData("postgres-intent")]
    [InlineData("postgres-intent-extra")]
    [InlineData("postgres-intent-unrelated")]
    [InlineData("postgres-intent-absent")]
    [InlineData("changed-root")]
    [InlineData("foreign-attachment")]
    [InlineData("observer-nonzero")]
    [InlineData("helper-final-created")]
    [InlineData("helper-final-exit-missing")]
    [InlineData("helper-final-exit-nonzero")]
    [InlineData("observer-empty-metadata")]
    [InlineData("observer-malformed-metadata")]
    [InlineData("observer-missing-birth-nanoseconds")]
    [InlineData("observer-duplicate-inode")]
    [InlineData("observer-absent-before-remove")]
    [InlineData("observer-remove-unacknowledged")]
    [InlineData("changed-volume-during-observation")]
    [InlineData("marker-changed-before-clear")]
    [InlineData("cancelled-before-clear")]
    public async Task RecoveryReadsOnlyPhysicalVolumeMetadataBeforeClearingTheExactStoppedOwner(string variant)
    {
        const string volume = "historical-volume";
        const string daemon = "fixture-daemon";
        const string mountpoint = "/fixture/volumes/historical-volume/data";
        const string imageId = "sha256:fixture-runtime";
        var containerId = new string('a', 64);
        var owner = Guid.NewGuid().ToString("N");
        var root = TestPathUtils.PathUnder("/private/tmp", "issue888-observed-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var options = new AppSurfaceKeycloakSupervisedOptions
            {
                LeaseRoot = TestPathUtils.PathUnder(root, "leases"),
                RunRoot = root
            };
            if (variant == "verified-with-invalid-startup-settings")
            {
                options.KeycloakImage = "unqualified-startup-image";
                options.TransportReadyTimeout = TimeSpan.Zero;
                options.LocalSeedTimeout = TimeSpan.FromMinutes(11);
            }
            var runPath = TestPathUtils.PathUnder(root, owner);
            Directory.CreateDirectory(runPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var process = Process.GetCurrentProcess();
            var record = RecoveryMarkerFixture.Create(
                owner, daemon, volume, runPath, process.Id,
                process.StartTime.ToUniversalTime().Ticks - TimeSpan.TicksPerSecond,
                mountpoint, new KeycloakVolumeIncarnation(1, 2, 3, 4, 5));
            const string data = "school-portal-data";
            var binding = $"v1:{volume}:{data}:school_portal:{owner}";
            var socket = SupervisedPostgresDependency.SocketVolume(owner);
            var consumerId = new string('c', 64);
            var consumerName = $"appsurface-owned-{owner}-migration";
            var mountName = variant == "postgres-intent-unrelated" ? "other-socket" : socket;
            var consumer = new SupervisedKeycloakOwnership.OwnedContainer("migration", consumerName,
                variant == "postgres-intent-absent" ? consumerId : null, options.RuntimeImage, imageId,
                new string('d', 64), false, false, [new(mountName, "/var/run/postgresql", false, true)], []);
            var hasConsumer = variant.StartsWith("postgres-intent", StringComparison.Ordinal);
            if (variant.StartsWith("postgres-", StringComparison.Ordinal))
                record = record with
                {
                    Schema = 5,
                    Containers = hasConsumer ? [consumer] : [],
                    Postgres = new(data, "local", "local", "created", "/fixture/pg") { PostgresBinding = binding }
                };
            var recordBytes = JsonSerializer.SerializeToUtf8Bytes(record);
            // A fresh serialization loses this whitespace. Recovery must restore the bytes it read.
            byte[] original = [.. " \n"u8, .. recordBytes, .. "\n "u8];
            string activeMarkerPath;
            using (var lease = SupervisedVolumeLease.Acquire(options.LeaseRoot, daemon, volume))
            {
                activeMarkerPath = TestPathUtils.PathUnder(lease.Path, "active.json");
                lease.WriteNewActive(original);
            }
            var replacementMarker = "{\"Phase\":\"newer-owner\"}"u8.ToArray();

            var actions = new List<string>();
            var waitResults = new List<string>();
            string? observedName = null;
            var observedStatus = "created";
            var inspectVolumeCount = 0;
            string ListContainers(string filter)
            {
                if (filter == $"name=^/{consumerName}$")
                    return variant == "postgres-intent-absent" ? "" : consumerId;
                if (hasConsumer && filter == "volume=" + socket)
                    return variant == "postgres-intent-extra" ? consumerId + "\n" + new string('b', 64) : consumerId;
                if (filter.StartsWith("name=", StringComparison.Ordinal))
                    return observedName is null ? string.Empty : containerId;
                if (filter == "volume=" + volume)
                    Assert.Equal(original, File.ReadAllBytes(activeMarkerPath));
                if (filter == "volume=" + data && variant == "postgres-attached"
                    || filter == "volume=mixed-socket-" + owner && variant == "postgres-socket")
                    return new string('b', 64);
                return variant == "foreign-attachment" ? new string('b', 64) : string.Empty;
            }
            string Inspect(bool isConsumer)
            {
                var shared = "container:" + consumer.AnchorId;
                var state = new Dictionary<string, object?>
                {
                    ["Running"] = false,
                    ["Paused"] = false,
                    ["Restarting"] = false,
                    ["Pid"] = 0,
                    ["Status"] = isConsumer ? "created" : observedStatus
                };
                if (variant != "helper-final-exit-missing")
                    state["ExitCode"] = variant == "helper-final-exit-nonzero" ? 17 : 0;

                return JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        Id = isConsumer ? consumerId : containerId,
                        Name = "/" + (isConsumer ? consumerName : observedName),
                        Image = imageId,
                        Config = new
                        {
                            Image = options.RuntimeImage,
                            User = isConsumer ? new SupervisedKeycloakContainerProfile(consumer).User : "0:0",
                            Labels = new Dictionary<string, string> { ["appsurface.run"] = owner }
                        },
                        HostConfig = new
                        {
                            PidMode = isConsumer ? shared : "private", NetworkMode = isConsumer ? shared : "none", Init = !isConsumer,
                            RestartPolicy = new { Name = "no" }, Privileged = false, ReadonlyRootfs = true,
                            CapAdd = Array.Empty<string>(), CapDrop = new[] { "ALL" }, SecurityOpt = new[] { "no-new-privileges" },
                            PidsLimit = 256, Memory = 512L * 1024 * 1024, Devices = Array.Empty<string>(), PortBindings = (object?)null
                        },
                        State = state,
                        Mounts = isConsumer ? new object[]
                        {
                            new { Type = "volume", Name = mountName, Destination = "/var/run/postgresql", RW = false }
                        } : new object[]
                        {
                            new { Type = "bind", Source = TestPathUtils.PathUnder(runPath, "worker"), Destination = "/proof/code", RW = false },
                            new { Type = "bind", Source = mountpoint, Destination = "/volume", RW = false }
                        }
                    }
                });
            }
            var docker = new SupervisedDocker("unix:///var/run/docker.sock", (_, args) =>
            {
                actions.Add(args[0]);
                switch (args[0])
                {
                    case "info": return Task.FromResult(daemon);
                    case "volume" when args[1] == "ls": return Task.FromResult(volume + "\n" + data);
                    case "volume" when args is [_, "inspect", data]:
                        return Task.FromResult(SyntheticDockerVolumeInspection.Serialize(data, "/fixture/pg",
                            variant == "postgres-changed" ? "replacement" : "created", binding));
                    case "volume" when args[1] == "inspect":
                        var changed = variant == "changed-volume-during-observation" && ++inspectVolumeCount > 1;
                        return Task.FromResult(SyntheticDockerVolumeInspection.Serialize(
                            volume, mountpoint, changed ? "replacement" : "created"));
                    case "image": return Task.FromResult(JsonSerializer.Serialize(new[] { new { Id = imageId } }));
                    case "create":
                        observedName = args[2];
                        Assert.StartsWith("appsurface-owned-" + owner + "-observe-", observedName, StringComparison.Ordinal);
                        Assert.Contains("type=bind,source=" + mountpoint + ",target=/volume,readonly", args);
                        Assert.Equal(KeycloakWorkerProtocol.VolumeIncarnation, args[^1]);
                        return Task.FromResult(containerId);
                    case "ps": return Task.FromResult(ListContainers(args[^1]));
                    case "inspect": return Task.FromResult(Inspect(args[^1] == consumerId));
                    case "start": return Task.FromResult(containerId);
                    case "wait":
                        observedStatus = variant == "helper-final-created" ? "created" : "exited";
                        var waitResult = variant == "observer-nonzero" ? "1" : "0";
                        waitResults.Add(waitResult);
                        return Task.FromResult(waitResult);
                    case "logs":
                        if (variant == "observer-empty-metadata") return Task.FromResult("null");
                        if (variant == "observer-malformed-metadata") return Task.FromResult("{");
                        if (variant == "observer-missing-birth-nanoseconds")
                            return Task.FromResult("""{"DeviceMajor":1,"DeviceMinor":2,"Inode":3,"BirthSeconds":4}""");
                        if (variant == "observer-duplicate-inode")
                            return Task.FromResult("""{"DeviceMajor":1,"DeviceMinor":2,"Inode":3,"Inode":3,"BirthSeconds":4,"BirthNanoseconds":5}""");
                        if (variant == "observer-absent-before-remove") observedName = null;
                        return Task.FromResult(JsonSerializer.Serialize(new
                        {
                            DeviceMajor = 1,
                            DeviceMinor = 2,
                            Inode = variant == "changed-root" ? 17 : 3,
                            BirthSeconds = 4,
                            BirthNanoseconds = 5
                        }));
                    case "rm":
                        Assert.Equal(containerId, args[^1]);
                        Assert.Equal("exited", observedStatus);
                        observedName = null;
                        if (variant == "observer-remove-unacknowledged")
                            throw new IOException("The fixture loses the removal acknowledgement after removing the observer.");
                        return Task.FromResult(containerId);
                    default:
                        throw new InvalidOperationException("Unexpected recovery command.");
                }
            });

            using var callerCancellation = new CancellationTokenSource();
            var recovered = false;
            async Task Recover()
            {
                Func<CancellationToken, Task>? beforeClear = null;
                if (variant == "marker-changed-before-clear")
                    beforeClear = _ =>
                    {
                        File.WriteAllBytes(activeMarkerPath, replacementMarker);
                        return Task.CompletedTask;
                    };
                if (variant == "cancelled-before-clear")
                    beforeClear = _ =>
                    {
                        callerCancellation.Cancel();
                        return Task.CompletedTask;
                    };
                var result = await AppSurfaceKeycloakSupervisedRun.VerifyStoppedAndClearAsync(
                    options, volume, owner, beforeClear, callerCancellation.Token, docker);
                Assert.Equal(new AppSurfaceKeycloakSupervisedRecoveryResult("RecoveryOnlyCompleted", false, true), result);
                recovered = true;
            }
            var shouldRecover = variant is "verified" or "verified-with-invalid-startup-settings" or "postgres-verified" or "postgres-intent";
            if (shouldRecover) await Recover();
            else if (variant == "cancelled-before-clear") await Assert.ThrowsAnyAsync<OperationCanceledException>(Recover);
            else await AssertRecoveryRejectedAsync(Recover, variant switch
            {
                "changed-root" => "VolumeChanged",
                "postgres-attached" or "postgres-changed" => "PostgresVolumeChangedOrAttached",
                "postgres-socket" or "postgres-intent-extra" or "postgres-intent-unrelated" or "postgres-intent-absent" => "PostgresSocketAttached",
                "marker-changed-before-clear" => "MarkerChanged",
                "observer-remove-unacknowledged" => "InventoryUnavailable",
                "observer-malformed-metadata" or "observer-missing-birth-nanoseconds" or "observer-duplicate-inode" => "MalformedMetadata",
                "helper-final-created" or "helper-final-exit-missing" or "helper-final-exit-nonzero" => "StoppedInventoryUnverified",
                _ => "StoppedInventoryUnverified"
            });

            Assert.Equal(shouldRecover, recovered);
            Assert.Single(actions, verb => verb == "create");
            Assert.Single(actions, verb => verb == "start");
            if (variant is "helper-final-created" or "helper-final-exit-missing" or "helper-final-exit-nonzero")
            {
                Assert.Equal("0", Assert.Single(waitResults));
                Assert.True(actions.IndexOf("wait") < actions.LastIndexOf("inspect"));
            }
            var observerFailedBeforeRemoval = variant is "observer-nonzero" or "observer-empty-metadata"
                or "observer-malformed-metadata" or "observer-missing-birth-nanoseconds" or "observer-duplicate-inode"
                or "observer-absent-before-remove" or "changed-volume-during-observation"
                or "helper-final-created" or "helper-final-exit-missing" or "helper-final-exit-nonzero";
            if (observerFailedBeforeRemoval) Assert.DoesNotContain("rm", actions);
            else
            {
                Assert.Single(actions, verb => verb == "rm");
                Assert.True(actions.IndexOf("wait") < actions.IndexOf("rm"));
                Assert.True(actions.LastIndexOf("inspect") < actions.IndexOf("rm"));
            }
            Assert.DoesNotContain("stop", actions);
            Assert.DoesNotContain("kill", actions);
            using var after = SupervisedVolumeLease.Acquire(options.LeaseRoot, daemon, volume);
            if (recovered) Assert.False(after.HasActive);
            else if (observerFailedBeforeRemoval || variant == "observer-remove-unacknowledged")
            {
                using var current = JsonDocument.Parse(after.ReadActive());
                var retained = Assert.Single(current.RootElement.GetProperty("Containers").EnumerateArray());
                Assert.Equal(containerId, retained.GetProperty("Id").GetString());
                Assert.Equal("observation", retained.GetProperty("Role").GetString());
                Assert.Equal(owner, current.RootElement.GetProperty("OwnerId").GetString());
                Assert.False(current.RootElement.GetProperty("LaunchUncertain").GetBoolean());
            }
            else if (variant == "marker-changed-before-clear") Assert.Equal(replacementMarker, after.ReadActive());
            else Assert.Equal(original, after.ReadActive());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task AssertRecoveryRejectedAsync(Func<Task> recover, string? reason)
    {
        var error = await Assert.ThrowsAsync<AppSurfaceKeycloakException>(recover);
        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.RecoveryRejected, error.Code);
        if (reason is not null) Assert.Contains($"Reason: {reason}.", error.Message, StringComparison.Ordinal);
        Assert.Contains("workloads started: false", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fixture loses", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record RecoveryMarkerFixture(
        int Schema,
        string OwnerId,
        string DaemonId,
        string VolumeName,
        RecoveryVolumeFixture? Volume,
        string RunRoot,
        QualifiedOwnedProcess OwnerProcess,
        SupervisedKeycloakOwnership.OwnedContainer?[]? Containers,
        bool StagingComplete,
        bool OwnerFenceEstablished,
        bool LaunchUncertain)
    {
        public SupervisedVolume? Postgres { get; init; }

        internal static RecoveryMarkerFixture Create(
            string ownerId,
            string daemonId,
            string volumeName,
            string runRoot,
            int ownerPid,
            long ownerStartTimeUtcTicks,
            string mountpoint,
            KeycloakVolumeIncarnation root) => new(
                Schema: 3,
                OwnerId: ownerId,
                DaemonId: daemonId,
                VolumeName: volumeName,
                Volume: new(volumeName, "created", mountpoint, root),
                RunRoot: runRoot,
                OwnerProcess: new("apphost", ownerPid, ownerStartTimeUtcTicks),
                Containers: [],
                StagingComplete: true,
                OwnerFenceEstablished: false,
                LaunchUncertain: false);
    }

    private sealed record RecoveryVolumeFixture(
        string Name,
        string CreatedAt,
        string Mountpoint,
        KeycloakVolumeIncarnation Root);
}
