namespace ForgeTrust.AppSurface.Evidence.Contracts;

/// <summary>Explicitly selects the authority and capabilities of an evidence execution.</summary>
internal enum EvidenceExecutionMode
{
    /// <summary>Uses a declared dependency-free, secret-free profile and can issue only informational evidence.</summary>
    Observation,
}

/// <summary>A single-use runtime capability issued by the supervised host for one immutable plan.</summary>
/// <remarks>
/// The worker consumes this capability only after ownership settles and cleanup completes. The caller
/// then builds an informational manifest and verifies the bytes it writes through the retained output handle.
/// </remarks>
internal sealed class EvidenceAdmissionResult
{
    private readonly object _sync = new();
    private readonly EvidencePlan _snapshot;
    private AdmissionState _state;
    private bool _terminalFailure;

    private EvidenceAdmissionResult(EvidencePlan snapshot)
    {
        _snapshot = snapshot;
    }

    /// <summary>Binds an empty plan to the independently authenticated worker before output allocation.</summary>
    internal static EvidenceAdmissionResult AdmitObservation(EvidencePlan plan, EvidenceLinuxWorkerSupervisor worker,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var descriptor = worker.Descriptor;
        if (!worker.IsArmed || string.IsNullOrWhiteSpace(descriptor.RunId))
            throw new EvidenceAdmissionException("ASEVD402", "Matching independent supervision is not armed.");

        var snapshot = SnapshotObservationPlan(plan, descriptor);
        cancellationToken.ThrowIfCancellationRequested();
        return new EvidenceAdmissionResult(snapshot);
    }

    /// <summary>Copies the plan and verifies its digests and empty profile against the descriptor data.</summary>
    /// <param name="plan">The resolved Observation plan, including its policy snapshot.</param>
    /// <param name="descriptor">The worker descriptor data used to select the permitted profile.</param>
    /// <returns>A detached plan snapshot for the authenticated caller to retain.</returns>
    /// <remarks>Only <see cref="AdmitObservation"/> checks the live worker and issues the admission capability.</remarks>
    internal static EvidencePlan SnapshotObservationPlan(EvidencePlan plan, EvidenceLinuxWorkerDescriptor descriptor)
    {
        var snapshot = EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(plan));
        if (snapshot.PolicySnapshot is null
            || snapshot.PolicyDigest != EvidenceDigest.CanonicalSha256(snapshot.PolicySnapshot)
            || snapshot.DiffDigest != EvidenceDigest.CanonicalSha256(snapshot.ChangedPaths)
            || snapshot.PlanDigest != EvidenceDigest.CanonicalSha256(snapshot with { PlanDigest = string.Empty }))
            throw new EvidenceAdmissionException("ASEVD403", "Protected policy, diff or resolved plan binding failed.");

        var profile = snapshot.Profile;
        if (descriptor.Mode != "observation" || descriptor.ProofDigest.Length != 0
            || profile.Scope != EvidenceProfileScope.Targeted || profile.Id == snapshot.PolicySnapshot.ConservativeProfileId
            || profile.Resources.Count != 0 || profile.Producers.Count != 0 || profile.Obligations.Count != 0
            || descriptor.ObservationProducerIds.Count != 0 || descriptor.Solution is not null
            || !descriptor.ObservationProfileIds.Contains(profile.Id, StringComparer.Ordinal))
            throw new EvidenceAdmissionException("ASEVD406", "The protected worker requires a declared empty Observation profile.");

        return snapshot;
    }

    /// <summary>Activates once after exclusive output allocation binds the actual retained handle identity.</summary>
    internal void Activate(string outputIdentity)
    {
        lock (_sync)
        {
            if (_state != AdmissionState.Admitted || _terminalFailure || string.IsNullOrWhiteSpace(outputIdentity))
            {
                throw new EvidenceAdmissionException("ASEVD409", "Output activation is unavailable.");
            }

            _state = AdmissionState.Running;
        }
    }

    /// <summary>Irreversibly removes claim eligibility before cancellation/stop requests.</summary>
    internal void LatchFailure()
    {
        lock (_sync)
        {
            _terminalFailure = true;
        }
    }

    /// <summary>Records stopped work and the cleanup outcome before the worker collects its result.</summary>
    internal void Complete(bool ownedWorkStopped, bool cleanupCompleted)
    {
        lock (_sync)
        {
            if (_state != AdmissionState.Running || !ownedWorkStopped)
            {
                throw new EvidenceAdmissionException("ASEVD410", "Owned work has not stopped; finalization is forbidden.");
            }

            _terminalFailure |= !cleanupCompleted;
            _state = AdmissionState.Completed;
        }
    }

    /// <summary>Consumes the completed capability once, comparing the entire plan to its admission snapshot.</summary>
    internal bool Consume(EvidencePlan plan)
    {
        lock (_sync)
        {
            if (_state != AdmissionState.Completed
                || !EvidenceCanonicalJson.Serialize(_snapshot).AsSpan().SequenceEqual(EvidenceCanonicalJson.Serialize(plan)))
            {
                throw new EvidenceAdmissionException("ASEVD411", "A completed admission for this exact plan is required.");
            }

            _state = AdmissionState.Consumed;
            return !_terminalFailure;
        }
    }

    private enum AdmissionState { Admitted, Running, Completed, Consumed }
}

/// <summary>Reports a bounded admission failure without echoing supplied values or exception text.</summary>
internal sealed class EvidenceAdmissionException : InvalidOperationException
{
    /// <summary>Creates a stable failure with the common migration/recovery reference.</summary>
    /// <param name="code">Stable host-selected diagnostic code.</param>
    /// <param name="problem">Host-selected description containing no supplied values.</param>
    internal EvidenceAdmissionException(string code, string problem)
        : base($"{code}: {problem} Fix: use an explicit mode and supported protected worker. See start-here/evidencehost.md.")
    {
        Code = code;
    }

    /// <summary>Gets the stable diagnostic code.</summary>
    public string Code { get; }
}

/// <summary>Lease facts supplied by the independent protected launcher, never by an environment Boolean.</summary>
internal interface IEvidenceArmedWorker
{
    /// <summary>Gets whether the independent watchdog is armed and its worker is still usable.</summary>
    bool IsArmed { get; }
    /// <summary>Gets the exact run/attempt identity.</summary>
    string RunId { get; }
}
