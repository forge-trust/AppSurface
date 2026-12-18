using Aspire.Hosting;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>Coordinates supervised shutdown, the decision to clean, and volume lease release.</summary>
internal static class SupervisedKeycloakShutdown
{
    private enum WorkloadStop
    {
        Verified,
        Unverified,
        WorkflowOwnsLease
    }

    /// <summary>Settles the workloads and host under one deadline, authorizing cleanup only after both verify.</summary>
    /// <param name="app">The Aspire application to stop and dispose.</param>
    /// <param name="deadline">The single stop budget shared by fencing, settlement, host shutdown, and cleanup.</param>
    /// <param name="ownership">The run's current workload ownership, if allocated.</param>
    /// <param name="lease">The current volume lease, released here or by the late workflow continuation.</param>
    /// <param name="settlement">The in-flight drain of workflow cancellation, completion, and heartbeat shutdown.</param>
    /// <param name="cleanVerifiedRun">The run-specific cleanup, including the final stopped recheck and marker clear.</param>
    /// <returns>Whether stop and cleanup were verified, and whether the active marker is retained or uncertain.</returns>
    internal static async Task<(bool StopVerified, bool ActiveRetained)> RunAsync(
        DistributedApplication app, SupervisedKeycloakStopDeadline deadline, SupervisedKeycloakOwnership? ownership,
        SupervisedVolumeLease? lease, Task settlement,
        Func<SupervisedKeycloakOwnership, SupervisedVolumeLease, SupervisedKeycloakStopDeadline, Task> cleanVerifiedRun)
    {
        var workloadStop = WorkloadStop.Unverified;
        var stopVerified = false;
        var activeRetained = false;
        try
        {
            workloadStop = await StopOwnedWorkloadsAsync(ownership, lease, settlement, deadline.Token);
            var hostStopped = await StopAspireHostAsync(app, deadline.Token);
            if (workloadStop == WorkloadStop.Verified && hostStopped)
            {
                deadline.ThrowIfExpired();
                if (ownership is null)
                    stopVerified = true;
                else if (lease is not null)
                {
                    await cleanVerifiedRun(ownership, lease, deadline);
                    stopVerified = true;
                }
            }
        }
        catch
        {
            // Failure to verify or clean keeps the run out of the successful shutdown path.
        }
        finally
        {
            if (ownership is not null)
            {
                try { activeRetained = lease is null || lease.HasRetainedActiveMarker(); }
                catch { activeRetained = true; }
            }
            if (workloadStop != WorkloadStop.WorkflowOwnsLease) lease?.Dispose();
        }
        return (stopVerified, activeRetained);
    }

    /// <summary>Fences the owner and settles the workflow before accepting stopped-state evidence.</summary>
    private static async Task<WorkloadStop> StopOwnedWorkloadsAsync(
        SupervisedKeycloakOwnership? ownership, SupervisedVolumeLease? lease, Task settlement, CancellationToken stop)
    {
        var fenced = true;
        try
        {
            if (ownership is not null) await ownership.FenceAsync(stop);
        }
        catch
        {
            // A lost stop acknowledgement bars cleanup even if the workflow and host settle.
            fenced = false;
        }

        try { await settlement.WaitAsync(stop); }
        catch
        {
            if (settlement.IsCompleted)
            {
                _ = settlement.Exception;
                return WorkloadStop.Unverified;
            }
            // Late workflow work can still write the marker. Keep the lock until it settles.
            _ = settlement.ContinueWith(task =>
            {
                _ = task.Exception;
                lease?.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return lease is null ? WorkloadStop.Unverified : WorkloadStop.WorkflowOwnsLease;
        }

        if (!fenced || ownership?.Active.LaunchUncertain == true) return WorkloadStop.Unverified;
        try
        {
            if (ownership is not null) await ownership.VerifyStoppedAsync(stop);
            return WorkloadStop.Verified;
        }
        catch { return WorkloadStop.Unverified; }
    }

    /// <summary>Waits for Aspire stop and disposal, in that order, under the shared deadline.</summary>
    private static async Task<bool> StopAspireHostAsync(DistributedApplication app, CancellationToken stop)
    {
        // Both calls can execute host callbacks synchronously before returning an awaitable.
        var shutdown = Task.Run(async () =>
        {
            var stopped = true;
            try { await app.StopAsync(stop); }
            catch { stopped = false; }
            try { await app.DisposeAsync(); }
            catch { return false; }
            return stopped;
        });
        try { return await shutdown.WaitAsync(stop); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return false; }
    }
}
