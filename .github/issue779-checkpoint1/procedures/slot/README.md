# N01–N03 slot and peer fixture bridge

This prototype supports the ordinary `None` selector only. Its fixed dispatcher
uses `execute_case(context, *, deadline)` for the existing N01/N02/N03 native
fixture and returns those three case rows after the actual run and retained-byte
checks complete. It keeps the original Linux root and platform checks, source
and build receipts, owned process joins, worker/peer protocol, original deadline,
and post-run physical rechecks intact.

The bridge stages current source plus the verified CLI, runtime, and peer helper
images, performs the same-host OS and ELF audit, materializes the captured
`checkpoint-none.sh.in` from its pinned fragments, and executes it under the
existing protected owner. The N03 peer helper and its source-bound build files
remain the only published native helper. The generated workflow selects `None`
without a selector matrix or selector input.

`verify_packet(context, *, deadline)` rereads the original private archive,
selects its actual retained members, and verifies the packet digest, command
receipts, and complete stdout/stderr files, including empty streams. It loads the
current captured N03 parser and the fixed retained-archive reader. Reconstructed
JSON or a different archive cannot substitute for the actual bytes. These checks
validate retained data; only the original protected native execution can produce
the native result.

If that fixture fails and the fixed retainer returns its archive, `execute_case`
saves those unchanged bytes to the exclusive `native-private.tar` output before
rethrowing the original failure. Save expiry, an occupied destination, or an I/O
error cannot replace the original failure or produce a passing result.

The baseline retains only the `None` fixture definition and N01/N02/N03
procedures. The full N01–N16 contract remains in the separate draft #965/#850
work, outside this local baseline workflow.
