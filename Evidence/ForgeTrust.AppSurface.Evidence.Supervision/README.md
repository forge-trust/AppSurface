# Evidence.Supervision

`ForgeTrust.AppSurface.Evidence.Supervision` is an internal runtime library for the protected AppSurface
EvidenceHost. It owns Linux process supervision, authenticated worker control, and final filesystem custody.
It is not a separately supported or packable API and it does not load Coverage or Aspire.

The Linux workflow runs the empty Observation worker for N01–N03. A separate private job checks the
post-READY broker replacement in N04. Other private jobs check occupied and symlinked artifact slots
in N05 and N06, parent substitution in N07, and cancellation before allocation or activation in N08 and N09.
[N10–N12](#protected-worker-shutdown) check startup cancellation, callback timeout and descendant cleanup.
[N13–N15](#protected-owner-lifecycle) check worker shutdown after owner loss or suspension.
[N16](#protected-accepted-work) checks that STOP joins work already in progress before WAIT can succeed.
Only the empty Observation plan is allowed. A successful worker run is informational. The [worker acceptance matrix](#worker-acceptance-matrix)
maps N01–N16 to their portable regressions and protected checks. Consult the in-tree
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

The library and qualifier import [ObservationQualification.props](../../tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/ObservationQualification.props).
The default `EvidencePrivateQualification=None` builds the N01–N03 workload. Private build `N04` compiles the
[broker replacement case](#protected-broker-replacement). Private builds `N05` and `N06` each compile the
[slot collision fixture](LinuxRunWorkspace.SlotNegative.cs). Private builds `N07` through `N09` compile the
[allocation checkpoint fixture](LinuxRunWorkspace.AllocationCheckpoint.cs). Private builds `N10` through `N12`
compile the [worker shutdown observations](LinuxWorkerProcess.Shutdown.cs). Private builds `N13` through `N15`
compile the [owner lifecycle observations](LinuxWorkerProcess.Owner.cs). Private build `N16` compiles
the [accepted request](LinuxAcceptedWorkObservation.cs) and uses the same shutdown observations as N12.
Workers that reach allocation use the usual [allocator](Worker/EvidenceLinuxArtifactRoot.cs). A request cannot select a fixture.
Only the ordinary build supplies coverage replays when Build selects solution coverage. Neither project is packable.

Portable Supervision tests exercise data parsing, exact receipt shapes, planner checks, lifecycle ordering and
cleanup guards. They do not establish Linux peer authentication, process containment, root custody, or native
checkpoint acceptance.

## Worker acceptance matrix

Use this matrix to identify the regression to run and the protected evidence to
inspect for the empty Observation worker in [#779](https://github.com/forge-trust/AppSurface/issues/779).
The [Linux qualification workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/observation-worker.yml)
runs **N01–N16** in fourteen independent jobs. The `None` baseline runs N01–N03 and is the only job that supplies a coverage replay.
Each private build from N04 through N16 runs its fixed case in one dedicated job. For a particular revision, check the
[source-bound case rows and retained evidence](../../tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/README.md)
from that run. Verify source-bound retained records for the exact revision before claiming a protected result.

### What the worker can claim

The root supervisor owns the request, the original deadlines, the worker identity
and the output directory. A changed path, a replacement process or a receipt
supplied by the subject cannot take over any of these roles. The [plan checks](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceEmptyObservationPlanTests.cs)
reject extra producers and solution dispatch. The [file checks](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceEmptyObservationFilesTests.cs)
reject a changed claim even when its manifest has been rehashed.

A successful run produces informational evidence. It cannot authorize a release
or attest to a sandbox. Trusted execution requires a separate review of the
registered base-owned verifier and its envelope under the [EvidenceHost contract](../../docs/designs/appsurface-evidencehost-contract-first.md).

### Protected baseline

| Case | Regression to run | What to check in the protected run |
| --- | --- | --- |
| N01 · Empty plan | [Verify the plan, manifest and summary](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceEmptyObservationFilesTests.cs) | The authenticated nonroot worker exits successfully. The supervisor joins output, verifies the files under root custody and reports informational evidence. |
| N02 · Nonroot supervisor | [Reject an unprivileged entry](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceProcessEntryPointTests.cs) | The supervisor returns exit 1 and `ASEVD402` before protected I/O, with empty stdout and no request path in the diagnostic. |
| N03 · Wrong initial broker | [Reject an unprivileged socket peer](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceWorkerNativeHandshakeTests.cs) | The worker rejects the peer before READY. The independently observed connection carries zero request and response bytes. Both process groups drain. |

### Protected broker replacement

After real READY, the private N04 worker connects for STOP to a passive test peer at `n04.sock` beside the unchanged
`control.sock`. The worker retains the original broker PID and rejects the changed peer before writing any STOP bytes.
The [source-bound N04 procedure](../../tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/README.md#protected-broker-replacement)
checks the independent observer, socket identities, original joins and quarantined accounts.

| Case | Regression to run | What to check in the protected run |
| --- | --- | --- |
| N04 · Broker replacement | [Recheck buffered frames and each control write](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceWorkerHandshakeFramingTests.cs) | The worker rejects the changed PID with `ASEVD402`. Matching identities, zero bytes and EOF are verified, with empty output and quarantined accounts. |

### Protected artifact allocation failures

The root supervisor prepares one collision before starting the isolated worker.
After the original server, worker and output streams join, it compares the retained
filesystem objects with their original names and contents. The [receipt checks](../../tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/README.md)
require `CreateSlot` to fail with Linux `EEXIST` before activation. They bind that
failure to the authenticated process, its sealed descriptor and the empty worker group.
The supervisor rejects the run and leaves the accounts quarantined. The qualification
job passes only when it verifies that rejection and finds no published claim.

| Case | Regression to run | What to check in the protected run |
| --- | --- | --- |
| N05 · Occupied slot | [Reject an existing directory](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceLinuxArtifactRootTests.cs) | Allocation fails without adopting the occupied slot or modifying its contents. |
| N06 · Symlink at the slot | [Preserve the link and target](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceLinuxArtifactRootTests.cs) | The worker rejects the collision without following the link or writing through it. |

### Protected allocation lifecycle checks

The private N07–N09 jobs retain the original source, admission, process join and
root custody gates. They publish no claim. N07 quarantines its accounts after
parent substitution. N08 and N09 verify root custody and account deletion after
the original caller cancellation has joined.

| Case | Regression to run | What to check in the protected run |
| --- | --- | --- |
| N07 · Parent substitution | [Replace the selected parent](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceLinuxArtifactRootTests.cs) | After sealing the descriptor, the root exchanges the output parent before the authenticated READY response reaches the worker. The worker fails `CheckParentIdentity` with an I/O error. Both retained empty parent identities are checked at exchange and after join. The accounts remain quarantined. |
| N08 · Cancellation before allocation | [Cancel before the allocator runs](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceLinuxArtifactRootTests.cs) | After READY commits, the supervisor waits for the exact pre-allocation phase in the original worker stderr, retains the empty output parent, and sends SIGINT to the worker through an identity-checked pidfd so its original cancellation handler runs. The original callback stops, and the same empty parent is verified after join and root custody. |
| N09 · Cancellation before activation | [Cancel after allocation](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceLinuxArtifactRootTests.cs) | After READY commits, the supervisor waits for the exact pre-activation phase in the original worker stderr, retains the empty slot, and sends SIGINT to the worker through an identity-checked pidfd so its original cancellation handler runs. The original callback stops, the retained slot handle is disposed, and the same empty slot is verified after join, root custody and account deletion. |

### Protected worker shutdown

Each [shutdown job](../../tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/README.md#protected-worker-shutdown)
checks the original worker identity, both stop attempts, the final empty process group and both output streams.
N10 and N11 require a specific failure, empty output directories and quarantined accounts. N12 requires
the ordinary informational result, verified files and account deletion.

| Case | Regression to run | What to check in the protected run |
| --- | --- | --- |
| N10 · Pending start | [Join a late reply](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/SupervisionPendingStartTests.cs) and [check recovery](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/LinuxWorkerUnitRecoveryTests.cs) | The supervisor holds the real systemd reply until the first stop completes. The cancelled start rejects that reply and joins the second stop without publishing a descriptor. |
| N11 · Stalled callback | [Block before or after the first await](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceWorkerExecutionPortableTests.cs) | The input callback stays active through STOP and WAIT. The original stopping grace expires and terminates the worker before any disposer runs. |
| N12 · Surviving descendant | [Check the process group](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/LinuxWorkerUnitTests.cs) and [join output](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/LinuxWorkerResourceCloseTests.cs) | A child holds the original output pipes open after the leader exits. The supervisor observes it alive in the worker unit, stops the unit, then verifies EOF and an empty group. |

### Protected owner lifecycle

The [independent observer](../../tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/README.md#protected-owner-lifecycle)
checks both original process identities and their systemd units. Each job requires empty process groups,
quarantined accounts and no published evidence.

| Case | Regression to run | What the protected procedure checks |
| --- | --- | --- |
| N13 · Owner killed | [Reject a dead owner](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/LinuxProcessIdentityTests.cs) and [detect PID reuse](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/LinuxWorkerUnitRecoveryTests.cs) | The worker has activated an empty output slot. Terminating the owner stops that worker. |
| N14 · Owner suspended | [Check the runtime and stop reserve](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/LinuxOwnerActivationDeadlineTests.cs) | Systemd enforces the original runtime on the suspended owner. Both units stop within the original deadline and stop reserve. |
| N15 · Owner lost during start | [Reject a changed marker](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/LinuxOwnerActivationTests.cs) and [reject a second start](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/LinuxWorkerResourceCloseTests.cs) | The owner exits before descriptor publication. Systemd rechecks the consumed guard on retry and starts neither process. |

### Protected accepted work

The [private fixture](../../tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/README.md#protected-accepted-work)
holds a single process-local task on the original authenticated connection. It accepts no command
or payload and starts no descendants. The worker and its output pipes still require independent native joins.

| Case | Regression to run | What the protected procedure checks |
| --- | --- | --- |
| N16 · Work accepted before STOP | [Drain work and controls](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/SupervisionControlSequenceTests.cs) and [handle a failed close](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/LinuxEmptyObservationControlServerFailureTests.cs) | An authenticated request overlaps STOP and WAIT. WAIT can succeed only after STOP joins pending starts, accepted work and output. All handlers must drain before final custody. |

Run the [Supervision tests](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/ForgeTrust.AppSurface.Evidence.Supervision.Tests.csproj)
from the repository root with `dotnet test Evidence/ForgeTrust.AppSurface.Evidence.Supervision.Tests --configuration Release`.
Check skips when comparing hosts. Add `-p:EvidencePrivateQualification=N16` to exercise
the [private overlap and drain tests](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/LinuxAcceptedWorkObservationTests.cs).
The [ordinary protocol](../ForgeTrust.AppSurface.Evidence.Supervision.Tests/EvidenceControlProtocolTests.cs)
continues to reject the private accepted-work operation.
