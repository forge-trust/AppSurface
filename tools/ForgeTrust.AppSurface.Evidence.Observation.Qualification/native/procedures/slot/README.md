# Protected slot and peer fixtures

The dispatcher runs the ordinary N01–N03 procedure with `None`. Each private build
runs one broker replacement, collision, allocation, shutdown or owner lifecycle case with the same entry and peer prerequisites. The bridge returns
only the selected rows after execution and retained-byte verification. It keeps the
original Linux root and platform checks, source and build receipts, owned process joins, worker/peer protocol, original deadline,
and post-run physical rechecks intact.

The [dispatcher](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/run-native.py) passes [`binding.read`](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/binding.py) and
the original monotonic deadline to the [adapter](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/adapter.py). Both `execute`
and `verify_retained_evidence` independently reread and verify the capture
(8 MiB maximum) and bridge (128 KiB maximum). The reader rejects links and
nonregular files. The adapter compiles only the bridge bytes it verified.

The bridge stages current source plus the verified CLI, runtime, and peer helper
images, performs the same-host OS and ELF audit, materializes the captured
`checkpoint-none.sh.in` from its pinned fragments, and executes it under the
existing protected owner. The N03 peer helper and its source-bound build files
remain the only published native helper. The workflow fixes each selector at build time.

Execution and `verify_packet(context, *, deadline)` independently use the captured
[archive reader](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/parsers/inspect_retained_archive.py). It checks the fixed
inventory, order, file metadata and size limits. The counts of present and missing
files and the total data bytes must match the archive. The [retainer](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/retain-none.sh.in)
excludes `retention-selection.json` itself from all three counts.

Each baseline case file holds a copy of the same canonical packet. After the dispatcher
checks each digest, [readback](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/bridge.py) independently rereads all three files
under the original deadline and the 8 MiB per-file limit. All three copies must
match each other and the canonical JSON bytes used for the result digest.
Removing the final newline from all three files still fails verification.

Readback also verifies command receipts, complete stdout/stderr
files (including empty streams), and byte equality between the original archive
and the saved members. The [receipt checks](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/records-none.py) take the source
revision, base revision and input generation separately for each call. They bind
the [N03 result](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/parsers/check_n03_result.py) to its original bytes, including
the final newline, and compare the live worker and broker identities. Only the
original protected execution can produce the native result.

After reading the dispatcher, the worker starts a fixture only if the deadline
is strictly later than the current monotonic time plus 665 seconds. This allows
630 seconds for the fixture, 30 for retention and 5 for finalization. Comparing
absolute deadlines keeps rounding from admitting a fixture at the cutoff.

If that fixture fails and the fixed retainer returns its archive, `execute_case`
saves those unchanged bytes to the exclusive `native-private.tar` output before
rethrowing the original failure. Save expiry, an occupied destination, or an I/O
error cannot replace the original failure or produce a passing result.

## Protected broker replacement

The private N04 build uses the original supervisor, worker handshake, root identity checks, process joins, and
protected deadline. The worker completes the real READY exchange with the original broker and keeps that broker PID
pinned. To make its next STOP request, it connects to the passive local test peer at `n04.sock`, created beside the
unchanged `control.sock` in the isolated broker directory. The test peer is selected only by the compile-fixed N04
case. No runtime endpoint option is added, and the original socket is not swapped or replaced.

An independent observer creates `n04.sock` exclusively, records both socket inode identities, and accepts the
worker's connection. It compares the connection credentials with the worker's independently captured PID, UID, and
GID. The worker's actual same-socket peer check detects the changed PID and returns `ASEVD402` before writing any
request bytes. No STOP command goes through. The observer reads immediate EOF without sending a response. The retained
receipt binds the worker's `ASEVD402` stderr, worker and peer PIDs, both socket identities, zero request bytes, zero
response bytes, and EOF.

The root procedure joins the original worker, observer, control server, and output streams, then rechecks the original
`control.sock` and the added `n04.sock` against their recorded identities. The output and raw-results directories
must remain empty, and no evidence files or claim may be published. The failed run leaves its accounts quarantined.
The added socket remains in the disposable workspace so ordinary successful-run custody cannot admit the modified
inventory. The [supervision acceptance matrix](../../../../../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/README.md#protected-broker-replacement)
records the observable requirements.

## Protected collisions

The [N05 and N06 images](../../../ObservationQualification.props) use the existing
launcher, process observer, deadline and bounded retainer. The supervisor puts
a sentinel file in an existing slot for N05. For N06 it creates a symlink to
the sibling `raw-results` directory and places the sentinel there. The worker
receives the same empty Observation request in both cases.

The [collision reader](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/records-collision.py) verifies the original supervisor
stderr, including setup and post-join metadata, the exact joined worker bytes,
and the terminal failure. It requires a failed `CreateSlot` with Linux errno 17,
worker diagnostic `ASEVD409` and supervisor diagnostic `ASEVD410`. A different
failure, changed inode, changed sentinel, missing join or published manifest
fails the job. The [identity checks](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/parsers/check_slot_identity.py) compare
the live worker sample with the original monitor, the digest of the descriptor
from READY, and the complete output hashes.

[After the owner exits](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/verify-collision.sh), the fixture checks both directions
of the generated user and group lookups and retains the sealed descriptor and
numeric IDs. These collisions must leave the accounts quarantined on the
disposable runner. Never reuse that workspace or interpret the qualification
result as successful evidence. Each job credits only its own case and requires
a fresh run with its own build and input generation.

## Protected allocation lifecycle

The [N07–N09 images](../../../ObservationQualification.props) use separate
private builds under the existing source-bound procedure. Each case retains the
original entry, peer, process join, deadline, and root custody checks. The
procedure receipts establish only what the exact protected run observed.

For N07, the root seals the original output parent in the descriptor, then the
authenticated READY handler exchanges that parent with a second empty directory
before the READY response reaches the worker. The worker must fail
`CheckParentIdentity` with an I/O failure. The root records both retained empty
parent identities at the exchange and after the worker and output joins. The
case publishes no claim and leaves the accounts quarantined.

For N08, the READY handler waits for the exact `BeforeAllocation` phase in the
original worker stderr after READY commits. It verifies the empty output parent
and sends SIGINT to the worker through an identity-checked pidfd. For N09,
the handler waits for `BeforeActivation`, verifies the already-created empty
slot, and sends SIGINT to the worker through an identity-checked pidfd. That
signal invokes the worker's original cancellation handler in both cases. N08
has no output root handle to close. N09 requires disposal of the retained slot
handle. Both receipts must show that the original callback stopped and the
same parent or slot identity remained empty after join. They also require root
custody and account deletion. Neither case publishes a claim.

## Protected worker shutdown

Select one private image in [ObservationQualification.props](../../../ObservationQualification.props).
The [supervisor](../../../../../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/LinuxWorkerProcess.Shutdown.cs)
records the original worker PID and start ticks, the two completed stops, the stopped unit,
an empty process group and EOF on both output streams. [Readback](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/records-shutdown.py) compares
the record with the live worker sample, run and build identities, account IDs and terminal result.
A generic failure, an incomplete observation or a result from another build fails the job.

- **N10** holds the actual systemd start reply inside the pending start until the first stop returns.
  The original start must reject the late reply on its cancelled token, then join the second stop.
  Neither a published worker descriptor nor an output slot may exist.
- **N11** blocks the input callback before it returns a task. The worker must reach STOP and WAIT,
  exhaust its existing stopping grace and terminate with the callback still active. The supervisor
  checks the original worker diagnostic and termination status, rejects any disposer marker and
  measures the elapsed time from READY dispatch to terminal observation. Neither N10 nor N11 may
  publish a result. Both require empty output and raw results directories and quarantined accounts.
- **N12** starts a [fixed child](../../../EvidenceN12.cs) after successful collection and before EXIT.
  Its single announcement selects a candidate PID. After the leader exits successfully, the supervisor
  checks that the child is alive under the original worker identity in the same populated group and
  that output collection is still pending. Ordinary unit shutdown must close both pipes and empty the
  group. The case also requires the three verified Observation files, the informational summary and
  removal of the original accounts by name and numeric ID.

Use the [worker acceptance matrix](../../../../../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/README.md#worker-acceptance-matrix)
to pair these observations with portable regressions. Only the N01–N03 baseline contributes coverage.

## Protected owner lifecycle

A supervisor cannot record its own shutdown. The [private builds](../../../ObservationQualification.props)
emit a single [owner phase record](../../../../../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/LinuxWorkerProcess.Owner.cs).
The existing [Linux observer](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/observe-owner.py)
checks that record against both live processes, their start times, systemd units and the consumed guard.
It holds references to both units until it can check their terminal state.

- **N13** waits for authenticated READY and an activated, empty output slot. The observer terminates
  the owner and verifies that the original dependent worker stops and both process groups empty.
- **N14** suspends the owner at the same point. The observer checks that the owner is still suspended
  and the worker is still present in the last second of the original 120-second runtime. Systemd must
  report a timeout. Both groups must empty within the five-second stop reserve.
- **N15** holds the actual systemd start reply while the supervisor still has a pending start.
  The observer terminates the owner before descriptor publication or slot allocation. After both
  units stop, it requests the same owner unit once. Systemd must evaluate the missing armed marker
  again and skip the start. Neither unit may execute again. The observer never rearms the guard.

[Readback](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/records-owner.py)
matches the phase, live worker, source and build identities, terminal cause and timing.
For N13 and N15, the hosted `systemd-run` launcher can return `255` when the owner is killed.
The fixture retains that status and waits for the observer. Only an independent record of
SIGKILL and both empty groups can establish shutdown. N15 also requires the skipped retry.
All three cases require quarantined accounts and no published evidence. They produce no coverage
replay and grant no admission. See the [worker acceptance matrix](../../../../../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/README.md#protected-owner-lifecycle).

## Protected accepted work

In **N16**, the activated worker sends a fixed request with no arguments. The
[supervisor](../../../../../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/LinuxAcceptedWorkObservation.cs)
registers one process-local task before acknowledging acceptance. The worker keeps that connection open
and sends STOP and WAIT on separate authenticated connections under the original stopping deadline.
WAIT must join an already started STOP while the request is still blocked and all three handlers are live.
Only then can the task finish. STOP joins that task before WAIT can acknowledge owned exit.

The [shutdown reader](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/records-shutdown.py)
checks the overlap, committed replies, zero remaining tasks and handlers, successful worker exit and empty streams.
As in N12, the job requires normal file verification, a stopped unit, an empty group and removal
of the original accounts. The result remains informational.
