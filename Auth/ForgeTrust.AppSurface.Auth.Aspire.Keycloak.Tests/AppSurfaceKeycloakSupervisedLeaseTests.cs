using System.Runtime.InteropServices;
using System.Text;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

public sealed class AppSurfaceKeycloakSupervisedLeaseTests
{
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void AcquireRejectsInvalidDaemonMetadataBeforePlatformAccess(string daemonId)
    {
        var path = NonexistentRoot();

        var failure = Assert.Throws<QualifiedOwnershipFailure>(() =>
            SupervisedVolumeLease.Acquire(path, daemonId, "volume"));

        Assert.Equal("DaemonIdentityUnavailable", failure.Kind);
        Assert.False(Directory.Exists(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".volume")]
    [InlineData("_volume")]
    [InlineData("volume/name")]
    [InlineData("volumé")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void AcquireRejectsInvalidVolumeNamesBeforePlatformAccess(string volumeName)
    {
        var path = NonexistentRoot();

        var failure = Assert.Throws<QualifiedOwnershipFailure>(() =>
            SupervisedVolumeLease.Acquire(path, "daemon", volumeName));

        Assert.Equal("InvalidVolumeName", failure.Kind);
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void AcquireRejectsOversizedDaemonMetadataBeforePlatformAccess()
    {
        var path = NonexistentRoot();
        var daemonId = new string('d', 1025);

        var failure = Assert.Throws<QualifiedOwnershipFailure>(() =>
            SupervisedVolumeLease.Acquire(path, daemonId, "volume"));

        Assert.Equal("DaemonIdentityUnavailable", failure.Kind);
        Assert.False(Directory.Exists(path));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    [InlineData("0", false)]
    [InlineData(null, false)]
    public void FileLockingDisabledSettingIsRecognizedWithoutPlatformAccess(string? value, bool expected)
    {
        Assert.Equal(expected, SupervisedVolumeLease.IsFileLockingDisabled(value));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65_537)]
    public void MarkerValidationRejectsEmptyShortAndUnboundedCopies(int length)
    {
        var failure = Assert.Throws<QualifiedOwnershipFailure>(() =>
            SupervisedVolumeLease.ValidateMarkerBytes(new byte[length]));

        Assert.Equal("InvalidMarker", failure.Kind);
    }

    [Fact]
    public void MarkerValidationAcceptsTheMaximumBoundedCopy()
    {
        SupervisedVolumeLease.ValidateMarkerBytes(new byte[65_536]);
    }

    [Fact]
    public void RetentionReportsPresentAndUnverifiableMarkersWhileTheLeaseIsHeld()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        using var lease = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        Assert.False(lease.HasRetainedActiveMarker());

        lease.WriteNewActive("{}"u8.ToArray());
        Assert.True(lease.HasRetainedActiveMarker());
        using var deadline = new SupervisedKeycloakStopDeadline();
        lease.ClearActive(deadline);
        Assert.False(lease.HasRetainedActiveMarker());

        var markerPath = TestPathUtils.PathUnder(lease.Path, "active.json");
        File.CreateSymbolicLink(markerPath, TestPathUtils.PathUnder(lease.Path, "missing.json"));
        Assert.Throws<QualifiedOwnershipFailure>(() => lease.ReadActive());
        Assert.True(lease.HasRetainedActiveMarker());
    }

    [Fact]
    public void MaximumMarkerRoundTripsAcrossLeasesAndAnOversizedReplacementPreservesIt()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        var marker = new byte[65_536];
        Array.Fill(marker, (byte)' ');
        marker[0] = (byte)'{';
        marker[^1] = (byte)'}';

        using (var original = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume"))
        {
            original.WriteNewActive(marker);
        }

        using var recovery = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        Assert.Equal(marker, recovery.ReadActive());

        var error = Assert.Throws<QualifiedOwnershipFailure>(() => recovery.ReplaceActive(new byte[65_537]));

        Assert.Equal("InvalidMarker", error.Kind);
        Assert.Equal(marker, File.ReadAllBytes(TestPathUtils.PathUnder(recovery.Path, "active.json")));
        Assert.Equal(marker, recovery.ReadActive());
    }

    [Fact]
    public void NativeLeaseSerializesSameDaemonVolumeAndExposesExistingMarkerForRecovery()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        var marker = "{\"OwnerId\":\"owner\",\"Daemon\":\"daemon\",\"VolumeStamp\":{\"RunRoot\":\"/tmp/run\"}}"u8.ToArray();
        var folderPath = folder.Path;

        using (var first = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume"))
        {
            Assert.False(first.HasActive);
            first.WriteNewActive(marker);
            Assert.True(first.HasActive);

            var contention = Assert.Throws<QualifiedOwnershipFailure>(() =>
                SupervisedVolumeLease.Acquire(folderPath, "daemon", "volume"));
            Assert.Equal("Contention", contention.Kind);
        }

        using var recovery = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        Assert.True(recovery.HasActive);
        Assert.Equal(marker, recovery.ReadActive());
        Assert.Equal(TestPathUtils.PathUnder(folder.Path, MarkerKey("daemon", "volume")), recovery.Path);
    }

    [Fact]
    public void OwnershipRequiresExplicitReservationAndPreservesAnObservedOwner()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        using var lease = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        const string newOwner = "0123456789abcdef0123456789abcdef";
        var reservation = SupervisedKeycloakOwnership.ActiveRecord.CreateReservation(
            newOwner, "daemon", "volume", TestPathUtils.PathUnder(folder.Path, newOwner), 42, 1234);
        var docker = new SupervisedDocker("unix:///var/run/docker.sock",
            (_, _) => throw new InvalidOperationException("Marker writes must not call Docker."));
        var ownership = new SupervisedKeycloakOwnership(docker, "fixture-runtime", lease, reservation);

        var update = Assert.Throws<QualifiedOwnershipFailure>(ownership.MarkStagingComplete);
        Assert.Equal("MarkerChanged", update.Kind);
        Assert.False(lease.HasActive);
        Assert.False(ownership.Active.StagingComplete);

        var original = """{"OwnerId":"existing-owner"}"""u8.ToArray();
        lease.WriteNewActive(original);
        Assert.Equal(original, lease.ReadActive());

        var reserve = Assert.Throws<QualifiedOwnershipFailure>(ownership.Reserve);
        Assert.Equal("QualifiedActiveOwner", reserve.Kind);
        Assert.Equal(original, lease.ReadActive());
    }

    [Theory]
    [InlineData(SupervisedKeycloakOwnership.AnchorRole)]
    [InlineData(SupervisedKeycloakOwnership.ServerRole)]
    [InlineData(SupervisedKeycloakOwnership.VolumeObservationRole)]
    [InlineData(SupervisedKeycloakOwnership.VolumeInitializationRole)]
    public async Task MemberStartRejectsInfrastructureRolesBeforeDockerOrReservation(string role)
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        using var lease = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        var reservation = SupervisedKeycloakOwnership.ActiveRecord.CreateReservation(
            "0123456789abcdef0123456789abcdef", "daemon", "volume", TestPathUtils.PathUnder(folder.Path, "run"), 42, 1234);
        var dockerCalls = 0;
        var docker = new SupervisedDocker("unix:///var/run/docker.sock", (_, _) =>
        {
            Interlocked.Increment(ref dockerCalls);
            throw new InvalidOperationException("Rejected member roles must not call Docker.");
        });
        var ownership = new SupervisedKeycloakOwnership(docker, "fixture-runtime", lease, reservation);

        var failure = await Assert.ThrowsAsync<QualifiedOwnershipFailure>(() => ownership.StartMemberAsync(
            "fixture-anchor", role, [], [], [], CancellationToken.None));

        Assert.Equal("StoppedInventoryUnverified", failure.Kind);
        Assert.Equal(0, dockerCalls);
        Assert.False(lease.HasActive);
    }

    [Fact]
    public void MarkerOperationsRequireUnchangedIdentityAndBytes()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        var marker = "{\"Phase\":\"reserved\"}"u8.ToArray();
        var replacement = "{\"Phase\":\"running\"}"u8.ToArray();
        using var lease = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");

        lease.WriteNewActive(marker);
        lease.ReplaceActive(replacement);
        Assert.Equal(replacement, lease.ReadActive());
        Assert.Throws<QualifiedOwnershipFailure>(() => lease.WriteNewActive(marker));

        using var deadline = new SupervisedKeycloakStopDeadline();
        lease.ClearActive(deadline);
        Assert.False(lease.HasActive);
        lease.WriteNewActive(marker);
        Assert.Equal(marker, lease.ReadActive());

        var activePath = TestPathUtils.PathUnder(lease.Path, "active.json");
        File.WriteAllBytes(activePath, replacement);
        Assert.Equal(replacement, File.ReadAllBytes(activePath));
        Assert.NotEqual(marker, File.ReadAllBytes(activePath));
        Assert.Throws<QualifiedOwnershipFailure>(() => lease.ReadActive());
        var changed = Assert.Throws<QualifiedOwnershipFailure>(() => lease.ReplaceActive(replacement));
        Assert.Equal("MarkerChanged", changed.Kind);
        Assert.Equal("MarkerChanged", Assert.Throws<QualifiedOwnershipFailure>(() => lease.ClearActive(deadline)).Kind);
        Assert.Equal(replacement, File.ReadAllBytes(activePath));
    }

    [Fact]
    public void MarkerOperationsRequireThisLeaseToObserveAnActiveRecordFirst()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        using var lease = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        var marker = """{"Phase":"reserved"}"""u8.ToArray();

        Assert.Equal("MarkerChanged", Assert.Throws<QualifiedOwnershipFailure>(() => lease.ReadActive()).Kind);
        Assert.Equal("MarkerChanged", Assert.Throws<QualifiedOwnershipFailure>(() => lease.ReplaceActive(marker)).Kind);
        using var deadline = new SupervisedKeycloakStopDeadline();
        Assert.Equal("MarkerChanged", Assert.Throws<QualifiedOwnershipFailure>(() => lease.ClearActive(deadline)).Kind);
        Assert.False(lease.HasActive);

        lease.WriteNewActive(marker);
        Assert.Equal(marker, lease.ReadActive());
    }

    [Fact]
    public void VerifiedMarkerClearRequiresExactBytesAndAnActiveStopBudget()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        using var lease = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        var marker = """{"Phase":"stopped"}"""u8.ToArray();
        var conflicting = """{"Phase":"replacement"}"""u8.ToArray();
        lease.WriteNewActive(marker);

        using var deadline = new SupervisedKeycloakStopDeadline();
        var mismatch = Assert.Throws<QualifiedOwnershipFailure>(() =>
            lease.ClearActive(deadline, conflicting));
        Assert.Equal("MarkerChanged", mismatch.Kind);
        Assert.Equal(marker, lease.ReadActive());

        using var cancelled = new CancellationTokenSource();
        using var cancelledDeadline = new SupervisedKeycloakStopDeadline(cancelled.Token);
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            lease.ClearActive(cancelledDeadline, marker));
        Assert.Equal(marker, lease.ReadActive());

        lease.ClearActive(deadline, marker);
        Assert.False(lease.HasActive);
    }

    [Fact]
    public void MarkerClearThatFinishesAtTheStopDeadlineRestoresTheExactOriginalBytes()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        using var lease = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        var marker = """{"Phase":"stopped","OwnerId":"original"}"""u8.ToArray();
        lease.WriteNewActive(marker);

        using var deadline = new SupervisedKeycloakStopDeadline(timeProvider: new MarkerClearClock(lease));
        Assert.Throws<TimeoutException>(() => lease.ClearActive(deadline, marker));

        Assert.True(lease.HasActive);
        Assert.Equal(marker, lease.ReadActive());
        Assert.Empty(Directory.GetFiles(lease.Path, ".staged-*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearAfterUnlinkWithFailedDirectorySyncRestoresOnlyAMissingMarker(bool hasReplacement)
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        using var lease = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        var marker = """{"OwnerId":"original"}"""u8.ToArray();
        var replacement = """{"OwnerId":"replacement"}"""u8.ToArray();
        var path = TestPathUtils.PathUnder(lease.Path, "active.json");
        var replacementPath = TestPathUtils.PathUnder(lease.Path, "replacement.json");
        if (hasReplacement)
        {
            File.WriteAllBytes(replacementPath, replacement);
            File.SetUnixFileMode(replacementPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        lease.WriteNewActive(marker);
        using var deadline = new SupervisedKeycloakStopDeadline();

        var failure = Assert.Throws<QualifiedOwnershipFailure>(() => lease.ClearActive(deadline, marker, syncDirectory: () =>
        {
            Assert.False(File.Exists(path));
            if (hasReplacement) File.Move(replacementPath, path);
            return false;
        }));

        Assert.Equal("ClearUncertain", failure.Kind);
        Assert.Equal(hasReplacement ? replacement : marker, File.ReadAllBytes(path));
        Assert.True(lease.HasRetainedActiveMarker());
        if (!hasReplacement) Assert.Equal(marker, lease.ReadActive());
    }

    [Fact]
    public void ClearAfterUnlinkWithFailedDirectorySyncDoesNotRestoreToAChangedLock()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        using var lease = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        var marker = """{"OwnerId":"original"}"""u8.ToArray();
        var replacementLock = TestPathUtils.PathUnder(lease.Path, "replacement.lock");
        File.WriteAllBytes(replacementLock, []);
        File.SetUnixFileMode(replacementLock, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        lease.WriteNewActive(marker);
        using var deadline = new SupervisedKeycloakStopDeadline();

        var failure = Assert.Throws<QualifiedOwnershipFailure>(() => lease.ClearActive(deadline, marker, syncDirectory: () =>
        {
            File.Move(replacementLock, TestPathUtils.PathUnder(lease.Path, "owner.lock"), overwrite: true);
            return false;
        }));

        Assert.Equal("LeaseAnchorChanged", failure.Kind);
        Assert.False(File.Exists(TestPathUtils.PathUnder(lease.Path, "active.json")));
        Assert.True(lease.HasRetainedActiveMarker());
    }

    [Fact]
    public void NativeLeaseRejectsLinkedOrWrongModeMarkersWithoutFollowingThem()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        using var lease = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        var activePath = TestPathUtils.PathUnder(lease.Path, "active.json");
        var target = TestPathUtils.PathUnder(folder.Path, "target.json");
        File.WriteAllText(target, "{}", Encoding.UTF8);
        File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        File.CreateSymbolicLink(activePath, target);
        Assert.Throws<QualifiedOwnershipFailure>(() => _ = lease.HasActive);
        File.Delete(activePath);

        lease.WriteNewActive("{}"u8.ToArray());
        File.SetUnixFileMode(activePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        Assert.Throws<QualifiedOwnershipFailure>(() => lease.ReadActive());
        Assert.Equal("{}", File.ReadAllText(target));
    }

    [Fact]
    public void FailedLeaseConstructionReleasesReservationForRetry()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        var leaseRoot = folder.Path;
        var leasePath = TestPathUtils.PathUnder(leaseRoot, MarkerKey("daemon", "volume"));
        Directory.CreateDirectory(leasePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var target = TestPathUtils.PathUnder(leaseRoot, "foreign-marker.json");
        File.WriteAllText(target, "foreign marker");
        File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var active = TestPathUtils.PathUnder(leasePath, "active.json");
        File.CreateSymbolicLink(active, target);

        var failure = Assert.Throws<QualifiedOwnershipFailure>(() =>
            SupervisedVolumeLease.Acquire(leaseRoot, "daemon", "volume"));

        Assert.Equal("UnsafeMarker", failure.Kind);
        Assert.Equal("foreign marker", File.ReadAllText(target));
        File.Delete(active);

        using var recovered = SupervisedVolumeLease.Acquire(leaseRoot, "daemon", "volume");
        Assert.False(recovered.HasActive);
    }

    [Fact]
    public void FailedConstructionOnOversizedNativeMarkerReleasesReservationForRetry()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        var root = folder.Path;
        var leasePath = TestPathUtils.PathUnder(root, MarkerKey("daemon", "volume"));
        Directory.CreateDirectory(leasePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var marker = TestPathUtils.PathUnder(leasePath, "active.json");
        File.WriteAllBytes(marker, new byte[65_537]);
        File.SetUnixFileMode(marker, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var failure = Assert.Throws<QualifiedOwnershipFailure>(() =>
            SupervisedVolumeLease.Acquire(root, "daemon", "volume"));

        Assert.Equal("InvalidMarker", failure.Kind);
        Assert.Equal(65_537, new FileInfo(marker).Length);
        File.Delete(marker);

        using var recovered = SupervisedVolumeLease.Acquire(root, "daemon", "volume");
        Assert.False(recovered.HasActive);
    }

    [Fact]
    public void NativeLeaseRejectsIdenticalBytesAtADifferentMarkerIncarnationBeforeClear()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        using var lease = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        var marker = "{\"Phase\":\"active\"}"u8.ToArray();
        lease.WriteNewActive(marker);
        var activePath = TestPathUtils.PathUnder(lease.Path, "active.json");
        var replacementPath = TestPathUtils.PathUnder(lease.Path, "replacement.json");
        File.WriteAllBytes(replacementPath, marker);
        File.SetUnixFileMode(replacementPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        File.Move(replacementPath, activePath, overwrite: true);

        using var deadline = new SupervisedKeycloakStopDeadline();
        Assert.Equal("MarkerChanged", Assert.Throws<QualifiedOwnershipFailure>(() => lease.ClearActive(deadline)).Kind);
        Assert.Equal(marker, File.ReadAllBytes(activePath));
    }

    [Fact]
    public void DisposeLeavesTheDurableMarkerAndReleasesLeaseForRecovery()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        var marker = "{\"Phase\":\"active\"}"u8.ToArray();
        var lease = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        lease.WriteNewActive(marker);
        var path = TestPathUtils.PathUnder(lease.Path, "active.json");

        lease.Dispose();
        Assert.True(File.Exists(path));
        Assert.Equal(marker, File.ReadAllBytes(path));

        using var recovery = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        Assert.Equal(marker, recovery.ReadActive());
    }

    [Fact]
    public void DisposedLeaseRejectsFurtherMarkerOperations()
    {
        if (!Supported()) return;
        using var folder = new PrivateFolder();
        var marker = "{\"Phase\":\"recovered\"}"u8.ToArray();
        var lease = SupervisedVolumeLease.Acquire(folder.Path, "daemon", "volume");
        lease.WriteNewActive(marker);

        lease.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = lease.HasActive);
        Assert.Throws<ObjectDisposedException>(() => lease.ReadActive());
        using var deadline = new SupervisedKeycloakStopDeadline();
        Assert.Throws<ObjectDisposedException>(() => lease.ClearActive(deadline));
        Assert.Equal(marker, File.ReadAllBytes(TestPathUtils.PathUnder(lease.Path, "active.json")));
    }

    [System.Runtime.Versioning.SupportedOSPlatformGuard("macos")]
    private static bool Supported() => OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    private static string MarkerKey(string daemonId, string volumeName) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(daemonId + "\n" + volumeName)))
            .ToLowerInvariant();

    private static string NonexistentRoot() => TestPathUtils.PathUnder("/private/tmp", "issue888-invalid-" + Guid.NewGuid().ToString("N"));

    private sealed class MarkerClearClock(SupervisedVolumeLease lease) : TimeProvider
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        // Reach the deadline as soon as the marker has been removed, before the cancellation timer runs.
        public override long GetTimestamp() => lease.HasActive ? 0 : TimeSpan.FromSeconds(30).Ticks;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private sealed class PrivateFolder : IDisposable
    {
        internal string Path { get; } = TestPathUtils.PathUnder("/private/tmp", "issue888-supervised-" + Guid.NewGuid().ToString("N"));

        internal PrivateFolder()
        {
            Directory.CreateDirectory(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
