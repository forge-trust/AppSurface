# N01–N03 slot and peer fixture bridge

This prototype supports the ordinary `None` selector only. Its fixed dispatcher
uses `execute_case(context, *, deadline)` for the existing N01/N02/N03 native
fixture and returns those three case rows after the actual run and retained-byte
checks complete. It keeps the original Linux root and platform checks, source
and build receipts, owned process joins, worker/peer protocol, original deadline,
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
remain the only published native helper. The generated workflow selects `None`
without a selector matrix or selector input.

Execution and `verify_packet(context, *, deadline)` independently use the captured
[archive reader](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/parsers/inspect_retained_archive.py). It checks the fixed
inventory, order, file metadata and size limits. The counts of present and missing
files and the total data bytes must match the archive. The [retainer](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/retain-none.sh.in)
excludes `retention-selection.json` itself from all three counts.

Each case file holds a copy of the same canonical packet. After the dispatcher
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

The baseline retains only the `None` fixture definition and N01/N02/N03
procedures. The full N01–N16 contract remains in the separate draft #965/#850
work, outside this local baseline workflow.
