# Evidence.Supervision

`ForgeTrust.AppSurface.Evidence.Supervision` is an internal runtime library for the protected AppSurface
EvidenceHost. It owns Linux process supervision, authenticated worker control, and final filesystem custody.
It is not a separately supported or packable API and it does not load Coverage or Aspire.

This source slice implements the checkpoint-one empty Observation worker. It does not enroll applications,
select producers, authorize Trusted execution, or establish consumer proof. Consult the in-tree
[checkpoint-one procedure reference](https://github.com/forge-trust/AppSurface/blob/main/.github/issue779-checkpoint1/README.md) and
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

## Worker receipt and causality

The worker connects to the root-owned Unix control socket and verifies the actual root peer. Its bounded
`evidence-worker-linux-v1` descriptor includes the pinned broker PID, descriptor path, worker and subject
identities, generated systemd unit and cgroup, protected input bindings, and timing limits. For this empty
Observation worker, `mode` is `observation`, `observation_producer_ids` is empty, `solution` is always null,
`diff_file` and `diff_sha256` are both null unless a protected diff was explicitly declared, and `proof_digest`
is empty. The READY response contains exactly `ok`, `descriptor`, and `job_remaining_seconds`; the allowance is frozen by the root
and includes connection time. Worker admission occurs only after peer, descriptor, runtime and deadline checks.

The worker re-reads and hashes the protected policy and optional diff, resolves them through the existing
Planner, and admits only the empty targeted Observation plan. The output allocator and producer registry do
not accept a caller-selected application or producer. The root retains the actual original server and worker
joins; a successful data record cannot substitute for their completion.

## Retained files and verification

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

`EvidenceEmptyObservationFiles.Verify` checks bounded copies and exact bytes; it grants no admission, native
custody, enrollment, or accepted consumer proof. `RootCustody.VerifyObservationFiles` first requires successful
original server completion and natural zero-status worker exit, independently resolves the protected plan,
then reads the final files under retained handles and rechecks the terminal tree. The C1 adapter receipt and
its causal ordering are documented with the [checkpoint-one workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/issue779-checkpoint1/README.md).

## Build and portable checks

Ordinary builds use `EvidencePrivateQualification=None`. A private qualification image selects one fixed
compile-time case through `EvidencePrivateQualification`; it is not a runtime argument or environment selector,
and qualification builds reject package creation. The project imports the shared
`ObservationQualification.props` so the same private selection is applied to the library and qualifier.

Portable Supervision tests exercise data parsing, exact receipt shapes, planner checks, lifecycle ordering and
cleanup guards. They do not establish Linux peer authentication, process containment, root custody, or native
checkpoint acceptance. Use the linked migration plan and acceptance map for those requirements and recorded
results.
