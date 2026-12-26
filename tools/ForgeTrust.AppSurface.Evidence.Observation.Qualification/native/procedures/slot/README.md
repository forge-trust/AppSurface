# Protected slot and peer fixtures

The dispatcher runs the ordinary N01–N03 procedure with `None`. Each private build
runs one broker replacement, collision, or allocation lifecycle case with the same entry and peer prerequisites. The bridge returns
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
