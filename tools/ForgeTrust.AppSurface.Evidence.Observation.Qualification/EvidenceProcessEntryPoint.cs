using System.Text;
using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Observation.Qualification;

/// <summary>Runs reserved Evidence roles without ordinary CLI discovery or service configuration.</summary>
/// <remarks>
/// Role parsing is data only. The worker still authenticates the root peer and exact runtime binding.
/// Supervisor execution invokes the internal guarded empty Observation composition, without a supplied
/// owner, backend or service graph. Actual root Linux, protected deployment, OS bootstrap and native
/// owner checks remain mandatory. Wiring this checkpoint candidate establishes no native acceptance
/// or Trusted qualification, and there is no Python fallback.
/// </remarks>
internal static class EvidenceProcessEntryPoint
{
    /// <summary>Dispatches fixed help, the authenticated worker or the guarded root checkpoint and returns its process outcome.</summary>
    /// <param name="arguments">Unmodified executable arguments.</param>
    /// <param name="console">Process console; tests may capture it without replacing runtime authority.</param>
    /// <returns>Zero for successful role work/help; one for a closed control or admission failure.</returns>
    /// <remarks>
    /// Supervisor success emits only canonical Mode, ClaimKind, Eligibility, ExecutionVerdict and
    /// CleanupCompleted fields from the actual returned manifest, after native execution and cleanup
    /// return. Root execution/cleanup rejection emits one closed four-field diagnostic on stderr, then
    /// the unchanged fixed ASEVD410 message. Unsupported/unprivileged entry and clean caller cancellation
    /// keep their original ASEVD402 behavior without this packet. Capturing this console cannot replace
    /// the protected execution or inject a positive result.
    /// </remarks>
    internal static async Task<int> RunAsync(string[] arguments, IConsole console)
    {
        ArgumentNullException.ThrowIfNull(console);
        var supervisorSelected = false;
        try
        {
            var selected = EvidenceProcessRoleParser.Parse(arguments);
            if (selected.Role == EvidenceProcessRole.OutputHolder)
            {
                await LinuxN12Descendant.HoldOutputAsync(selected.Path!, console.RegisterCancellationHandler()).ConfigureAwait(false);
                return 0;
            }
            if (selected.Help)
            {
                await console.Output.WriteLineAsync(selected.Role == EvidenceProcessRole.Worker
                    ? "Usage: ForgeTrust.AppSurface.Evidence.Observation.Qualification evidence worker --control <protected-unix-socket>"
                    : "Usage: ForgeTrust.AppSurface.Evidence.Observation.Qualification evidence supervise --request <protected-request-file>");
                return 0;
            }

            if (selected.Role == EvidenceProcessRole.Supervisor)
            {
                supervisorSelected = true;
                var manifest = await LinuxEmptyObservationExecution.RunAsync(selected.Path!,
                    console.RegisterCancellationHandler()).ConfigureAwait(false);
                await console.Output.WriteLineAsync(FormatSupervisorSummary(manifest));
                return 0;
            }

            await new EvidenceWorkerCommand { ControlChannel = selected.Path }.ExecuteAsync(console).ConfigureAwait(false);
            if (EvidenceNativeQualification.DescendantEnabled)
                await LinuxN12WorkerLaunch.StartAfterWorkerAsync(console.RegisterCancellationHandler()).ConfigureAwait(false);
            return 0;
        }
        catch (EvidenceNativeObservationException error) when (supervisorSelected)
        {
            await WriteSupervisorFailureAsync(console.Error, error).ConfigureAwait(false);
            return 1;
        }
        catch (EvidenceAdmissionException error)
        {
            await console.Error.WriteLineAsync(error.Message);
            return 1;
        }
        catch (CommandException error)
        {
            await console.Error.WriteLineAsync(error.Message);
            return 1;
        }
        catch (OperationCanceledException)
        {
            await console.Error.WriteLineAsync("ASEVD402: Protected process execution was cancelled.");
            return 1;
        }
    }

    /// <summary>Writes detached supervisor failure records followed by the fixed execution error.</summary>
    /// <param name="output">The caller-owned standard error writer.</param>
    /// <param name="error">Closed failure data from the protected supervisor.</param>
    /// <remarks>Diagnostic writes are best effort. A failed diagnostic write still attempts the fixed error.</remarks>
    internal static async Task WriteSupervisorFailureAsync(TextWriter output, EvidenceNativeObservationException error)
    {
        try
        {
            await output.WriteLineAsync(error.Failure.ToJson()).ConfigureAwait(false);
            if (error.RootCleanupJson is { } cleanup)
                await output.WriteLineAsync(cleanup).ConfigureAwait(false);
#if EVIDENCE_PRIVATE_N16
            if (error.N16ProgressSnapshot is { } progress)
                await output.WriteLineAsync(Encoding.UTF8.GetString(
                    LinuxN16ProgressDiagnostic.EncodeDetached(progress))).ConfigureAwait(false);
#endif
        }
        catch (Exception) { } // Diagnostic output cannot replace the original fixed negative outcome.
        await output.WriteLineAsync(error.Message).ConfigureAwait(false);
    }

    /// <summary>Formats the fixed, informational supervisor output fields in canonical order.</summary>
    /// <param name="manifest">The detached fields from the existing evidence manifest.</param>
    /// <returns>One JSON object without a trailing line break.</returns>
    /// <remarks>The caller emits this summary only after guarded execution returns its manifest.</remarks>
    internal static string FormatSupervisorSummary(EvidenceManifest manifest) =>
        Encoding.UTF8.GetString(EvidenceCanonicalJson.Serialize(new
        {
            Mode = EvidenceExecutionMode.Observation,
            manifest.ClaimKind,
            manifest.Eligibility,
            manifest.ExecutionVerdict,
            CleanupCompleted = manifest.Metrics.CleanupCompleted
        }));
}
