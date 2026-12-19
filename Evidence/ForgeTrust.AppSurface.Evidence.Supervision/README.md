# Evidence.Supervision

`ForgeTrust.AppSurface.Evidence.Supervision` is an internal runtime library for the protected AppSurface
EvidenceHost. It owns Linux process supervision, authenticated worker control, and final filesystem custody.
It is not a separately supported or packable API and it does not load Coverage or Aspire.

The checkpoint-one baseline runs the empty Observation worker for N01–N03. The protected worker accepts only the
empty Observation plan and produces an informational receipt. Full #779 qualification also requires N04–N16. Consult the in-tree
[native procedure reference](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/README.md) and
[qualification executable guide](../../tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/README.md)
for current workflow requirements. The previous implementation diary and its recorded results remain in
[PR #850](https://github.com/forge-trust/AppSurface/pull/850).

## Runtime boundary

The [supervisor request](EvidenceSupervisorRequest.cs) is a closed, bounded JSON input. It identifies the
protected tool and runtime, the subject root, source revisions, workflow identity, normalized changed paths,
empty Observation profile IDs, and the original job and stage limits. `solution` must be null. The optional
`diff_file` and `diff_sha256` must be both null or identify a protected tool-root file and its exact digest.
Solution dispatch is rejected by the empty Observation preflight.
Parsing records data only; the protected root owner independently checks filesystem identity, hashes and the
original deadline before execution.

The [supervisor time limits](SupervisionTimeLimits.cs) cap the original job remainder at one hour.
The request and worker descriptor independently enforce the same [stage limits](../ForgeTrust.AppSurface.Evidence.Contracts/EvidenceRunBudgets.cs).
The preparation frame uses milliseconds, READY uses seconds, and systemd uses microseconds.
Converting units never restarts a deadline or adds a second stopping reserve.

`EvidenceProcessRoleParser` reserves the `evidence supervise --request <path>` and
`evidence worker --control <path>` roles before ordinary CLI configuration. The dedicated
`ForgeTrust.AppSurface.Evidence.Observation.Qualification` executable is nonpackable and has no Trusted or
producer dispatch path. Internal access is granted to this executable and the focused Supervision tests; the
public CLI is not a friend assembly.

`LinuxEmptyObservationExecution.RunAsync` is the root composition. It requires supported Linux and root before
protected execution, resolves the empty plan before account creation, activates the original external owner,
starts the worker and authenticated control server, then joins the original server and worker tasks. It closes
all owned resources under root custody and returns only after terminal filesystem verification and the final
original-deadline check. Any uncertain join, cleanup, or custody check fails the run and preserves quarantine.

Before opening protected inputs, the root owner requires an open-file limit of at least **18,946**.
This covers two 8,192-node inventories, the longest request path including its root, a transient open and
512 reserved descriptors. The owner raises its process-wide soft limit only as needed. Its direct children
inherit that limit. A lower hard limit or an unverifiable change rejects launch. The hard limit and the
separate systemd worker settings stay unchanged.

The [worker recipe](LinuxWorkerUnit.cs) accepts generated worker and owner names only when their roles
and run identifiers match the expected pair. The [owner check](LinuxOwnerActivation.cs) independently
verifies the exact service name sampled from systemd and the live process identity.

The [NSS reader](LinuxRunAccountNss.cs) checks Linux user and group lookups in both directions.
The [account snapshot](LinuxRunAccounts.cs) checks for distinct nonroot UIDs and distinct nonroot GIDs
at creation, workspace setup and custody. UID and GID numbers may overlap across namespaces.

If preparation fails after reserving a name, the [account owner](LinuxRunAccounts.cs) waits for rollback
even when the caller cancels. The [account utility](LinuxAccountUtility.cs) finishes its stop, join and
resource cleanup attempts before reporting the outcome. The first [process-level fault](SupervisionCleanup.cs)
takes precedence over cancellation and later failures. The [systemd transport](LinuxSystemdBackend.cs)
joins the original call even if abort fails. When a start was reserved, the
[pending start](SupervisionPendingStart.cs) waits for the start and both stop attempts before reporting
the first process-level fault on the shared stop task. Recoverable errors retain their first closed diagnostic.

If worker startup loses its systemd connection, cleanup authenticates a separate connection and retains
the existing unit while checking its generated name, fixed command and owner dependency. The original
start and both stop attempts must join, both stops must succeed, and the final unit must have no pending
job and an empty kernel group. A failed start remains a failed run. A failed service with no main PID
can settle only when systemd reports a resource failure with no execution status or pending job and the
same joins and group checks succeed. These checks establish physical settlement only. A failed
startup without the original monitor and control server still leaves the accounts quarantined.

If beginning root teardown fails, the worker is marked unsettled and its workspace is quarantined.
The canceled cleanup deadline still joins the reserved start, and finalization cannot publish physical
settlement for a dispatched worker. No renewed cleanup allowance is created.

The owner creates the fixed workspace directories as root and retains them before assigning account IDs.
Setup, listener binding and custody use the same directory roles and independently verify the native objects.
If setup fails before a worker is reserved, cleanup checks every original handle, name and directory listing,
restores root-only ownership and permissions, then rechecks the tree throughout account deletion. If recovery
fails, the accounts stay quarantined. The [account close task](LinuxRunAccounts.cs) releases the setup
handles after cleanup and preserves the first diagnostic if both operations fail. A release failure alone
also fails the close and quarantines the accounts. A process-level fault stops further deletions. The close
task attempts workspace release, quarantines the accounts and rethrows the first such fault. A worker
reservation always requires the original server and worker joins and full root custody.

## Worker receipt and causality

The worker connects to the root-owned Unix control socket and verifies the actual root peer. Its bounded
`evidence-worker-linux-v1` descriptor includes the pinned broker PID, descriptor path, worker and subject
identities, generated systemd unit and cgroup, protected input bindings, and timing limits. For this empty
Observation worker, `mode` is `observation`, `observation_producer_ids` is empty, `solution` is always null,
`diff_file` and `diff_sha256` are both null unless a protected diff was explicitly declared, and `proof_digest`
is empty. The READY response contains exactly `ok`, `descriptor`, and `job_remaining_seconds`. At receipt of
the final phased response, the worker uses the smaller of the fresh broker remainder and the original
preparation allowance less all elapsed connection time. It measures subsequent work from that sample.
Single-response handshakes retain the original connection clock. Worker admission occurs only after peer,
descriptor, runtime and deadline checks.

The standalone descriptor is limited to 64 KiB. The READY line has a separate 64 KiB limit that includes
its final LF byte. For each later control request the worker authenticates the new socket's root peer and
compares its PID with the broker pinned at handshake before writing any request bytes.

The [control sequence](SupervisionControlSequence.cs) joins the original STOP callback and outstanding
work before replying. WAIT shares that join even when its own I/O deadline expires. A recoverable STOP
failure rejects with `ASEVD410`. The [first-failure diagnostic](EvidenceNativeObservationFailure.cs) retains
only the error family and any allowlisted code for the cause. A worker request uses the `Stop` stage.
If final cleanup initiates the stop, the stage is `DescendantsStop` and the request operation is null.
For a process-level fault, STOP and WAIT propagate the original exception after the workload drain.
The [control server](LinuxEmptyObservationControlServer.cs) finishes the control joins, and the
[root owner](LinuxEmptyObservationExecution.cs) attempts worker and resource cleanup before rethrowing.

The worker re-reads and hashes the protected policy and optional diff, resolves them through the existing
Planner, and admits only the empty targeted Observation plan. The output allocator and producer registry do
not accept a caller-selected application or producer. The root retains the actual original server and worker
joins; a successful data record cannot substitute for their completion.

## Retained files and verification

The [artifact writer and verifier](Worker/EvidenceLinuxArtifactRoot.cs) borrow the retained root for direct
children. For nested paths they open and check each directory relative to its parent, then release the
temporary directory handles on both success and failure. The root and completed files stay open until disposal.

After successful execution, the worker writes exactly these files to the protected output slot:

- `evidence-plan.json`
- `evidence-manifest.json`
- `evidence-summary.json`

The private manifest codec adds the fixed `Mode: Observation` marker to the canonical public
`EvidenceManifest` encoding. The public manifest digest still covers the public fields. The private verifier
requires exact canonical bytes, then calls the existing `EvidenceManifestBuilder.Verify`; it also requires
`Passed`, `ObservationOnly`, `Informational`, a `NotRequired` envelope, no resources, producers or obligations,
successful cleanup, and coherent empty-stage metrics. `VerifyForGate` continues to reject the result.

The canonical summary has exactly seven fields: `Mode`, `ClaimKind`, `Eligibility`, `ExecutionVerdict`,
`EnvelopeStatus`, `Procedure`, and `SandboxAttestation`. Its first five values match the private manifest;
`Procedure` is `registered-protected-producer` and `SandboxAttestation` is false. Only after original task
joins, terminal root custody and copied-file verification does the qualifier write its separate canonical
five-field stdout receipt: `Mode`, `ClaimKind`, `Eligibility`, `ExecutionVerdict`, and `CleanupCompleted`.
Failure emits a fixed diagnostic and no success receipt.

An output or raw-results directory fault closes work admission and prevents success. Authenticated stop and
wait still require independent checks of the owner, accounts, control path, peer and sealed descriptor.
If detached manifest validation fails, the run stays failed. Cleanup can still release accounts after
independently rechecking the original root custody. A native read failure or changed tree blocks release.
If allocation fails after creating the fixed output slot, root custody still discovers it under the
retained output parent and checks its ownership, mode and contents. An invalid slot or unexpected
name blocks account release. Failure before slot creation may leave the output parent empty.

`EvidenceEmptyObservationFiles.Verify` checks bounded copies and exact bytes; it grants no admission, native
custody, enrollment, or accepted consumer proof. `RootCustody.VerifyObservationFiles` first requires successful
original server completion and natural zero-status worker exit, independently resolves the protected plan,
then reads the final files under retained handles and rechecks the terminal tree. The C1 adapter receipt and
its causal ordering are documented with the [qualification workflow](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/README.md).

## Build and portable checks

The library and qualifier both import `ObservationQualification.props`. It accepts
`EvidencePrivateQualification=None` for the protected N01–N03 workload. The Linux workflow performs an
ordinary qualification run on every pull request. When Build selects solution coverage, the workflow also
replays the same workload to measure the supervisor and worker. Both projects are excluded from package publication.

Portable Supervision tests exercise data parsing, exact receipt shapes, planner checks, lifecycle ordering and
cleanup guards. They do not establish Linux peer authentication, process containment, root custody, or native
checkpoint acceptance. Use the linked migration plan and acceptance map for those requirements and recorded
results.
