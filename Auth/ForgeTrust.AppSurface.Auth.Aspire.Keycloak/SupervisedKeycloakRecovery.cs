using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;
using ForgeTrust.AppSurface.Core;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.AppSurfaceKeycloakDiagnosticCodes;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakOwnership;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Verifies a stopped owner under the native lease and clears only the unchanged active marker.</summary>
internal static class SupervisedKeycloakRecovery
{
    /// <summary>Verifies the expected stopped owner and clears its marker under the shared stop deadline.</summary>
    /// <remarks>The optional observation runs inside the lease immediately before the final compare-and-clear.</remarks>
    internal static async Task<AppSurfaceKeycloakSupervisedRecoveryResult> VerifyStoppedAndClearAsync(
        AppSurfaceKeycloakSupervisedOptions execution, string volumeName, string expectedOwnerId,
        Func<CancellationToken, Task>? beforeClear, CancellationToken cancellationToken = default, SupervisedDocker? docker = null)
    {
        ArgumentNullException.ThrowIfNull(execution);
        if (!KeycloakWorkerProtocol.IsOwnerId(expectedOwnerId)) throw new ArgumentException("Invalid expected owner.", nameof(expectedOwnerId));
        var settings = execution.SnapshotOwnership();
        docker ??= new SupervisedDocker(settings.DockerEndpoint);
        using var deadline = new SupervisedKeycloakStopDeadline(cancellationToken);
        try
        {
            var daemon = await docker.DaemonAsync(deadline.Token);
            using var lease = SupervisedVolumeLease.Acquire(settings.LeaseRoot, daemon, volumeName);
            if (!lease.HasActive) throw RecoveryUnverified("NoActiveMarker");
            var marker = RecoveryMarker.Read(lease);
            if (marker is null || !marker.Owner.IsEligibleForRecovery()) throw RecoveryUnverified("IneligibleMarker");
            var active = marker.Owner;
            if (active.OwnerId != expectedOwnerId || active.DaemonId != daemon || active.VolumeName != volumeName
                || active.RunRoot != PathUtils.PathUnder(settings.RunRoot, expectedOwnerId))
                throw RecoveryUnverified("OwnerMismatch");
            if (!QualifiedProcessIdentity.Stopped(active.OwnerProcess)) throw RecoveryUnverified("OwnerStillRunning");
            QualifiedLeaseDirectory.ValidatePrivateDirectory(active.RunRoot);
            await marker.VerifyStoppedAndClearAsync(docker, settings.RuntimeImage, deadline, beforeClear);
        }
        catch (QualifiedOwnershipFailure error)
        {
            throw RecoveryUnverified(error.Kind);
        }
        catch (JsonException)
        {
            throw RecoveryUnverified("MalformedMetadata");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            throw RecoveryUnverified("InventoryUnavailable");
        }
        System.Console.Error.WriteLine("AppSurface Keycloak recovery-only completed; workloads_started=false; remove request then rerun.");
        return new("RecoveryOnlyCompleted", false, true);
    }

    // Reasons come from fixed verification labels and QualifiedOwnershipFailure.Kind, never exception messages.
    private static AppSurfaceKeycloakException RecoveryUnverified(string reason) =>
        new(RecoveryRejected, $"Guarded Keycloak recovery refused to clear the active marker. Reason: {reason}. Workloads started: false.");
}
