# Current slot and peer fixture bridge

The [C1 dispatcher](../../README.md#fixed-adapter-cli) selects this bridge for
ordinary `None` (N01/N02/N03) and N04–N08. It stages current source and genuine
CLI, runtime and helper images, performs the same-host OS/ELF audit, and runs the
fixed historical native procedures with their original clocks and predicates.
The C# executable remains the production supervisor and worker.

## JSON names and Linux inventory paths

`pairs(items)` and `decode(raw)` in the [bridge](bridge.py) reject duplicate
JSON member names by exact, case-sensitive comparison at every object depth.
They preserve distinct Linux inventory paths such as `Assets` and `assets`;
neither path is renamed, combined or discarded. JSON escape spellings that
decode to the same name still count as duplicates. Receipt, image and packet
schemas continue to require their exact closed field sets, so `Root` is not an
alias for `root`. All existing type, byte, hash, mode and native validations
still apply after decoding.

Source44's verified None publication contained both directory names and was
rejected before native staging by the old case-folding decoder. The
[focused controls](../../test_json_keys.py) retain a small projection of those
actual build-map rows, exercise both bridges, and reject exact duplicates and
outer schema aliases. These are parser/data controls, not a native result.

## Retained evidence API

`execute_case(context, *, deadline)` requires the dispatcher's exact existing
root 0700 output and five root 0600 inputs. `verify_packet(context, *, deadline)`
starts no process and rereads the original private archive, selected member
bytes, both actual command records and both streams for each command. The
internal `validate_packet` requires the actual `archive_raw` bytes and checks
their hash and member projection before applying the original data predicates.
Reconstructing a different archive from JSON is insufficient.

The slot and N11/N12 bridges load the [retained-archive reader](../parsers/inspect_retained_archive.py)
from the current capture. Its member reader returns raw member bytes using the
fixture's allowlist and the bridge's archive, member, and payload caps. The
per-case validators then apply their original record checks. N04–N08 and N11
also use this module to validate canonical USTAR bytes with their own caps,
as does the [N09 adapter](../n09/README.md).
The slot's archive validators for N04–N08 share the projection of the six
bounded JSON members and the digest of the original N03 result bytes.
N04 also decodes its own fixture records.
The [closed N03 result parser](../parsers/check_n03_result.py)
checks the result schema, source revision, and worker and broker continuity
for the slot, N11, and N12 cases. N04, N05/N06, and N08 share the
parser's binding of the raw result member and its digest. The
[v4 failure-record validator](../parsers/check_observation_failure.py)
checks the closed failure shape and allowed enum and diagnostic values for
N04, N05, and N06. The N07 native fixture and detached archive check use the
pinned standalone N07 parser. The archive check binds the validated failure
line to the retained member bytes. The bridges verify the parser bytes against
the capture before loading them.

`save_archive(path, raw, *, deadline)` accepts only the fixed
`native-private.tar` leaf under a caller-owned private directory. Its exclusive
no-follow 0600 write retains the opened FD through fsync and file identity/size
checks. The archive's 33,619,968-byte bound is separate from the 8 MiB bound for
an individual member or command log; an existing destination is never replaced.

If the fixture fails and the existing bounded retainer returns its actual archive,
`execute_case` saves those unchanged bytes as `native-private.tar` before
rethrowing the original fixture exception. This failure-only save uses the same
`retain_end` as the archive read; it creates no additional retention allowance.
Expiry, an occupied destination or an I/O error cannot replace the original
fixture failure. No successful evidence packet or case result is issued on this
path. The [failure-retention controls](../../test_failed_fixture_retention.py)
exercise the actual orchestration block and ordinary owned files, not native
execution or protected-owner authority.

`validate_commands(commands)` requires exactly two terminal command rows, each
with one ordinal-specific stdout row and one stderr row. Both rows carry typed,
bounded byte counts and SHA256 values. `verify_command_logs(output, commands,
*, deadline)` validates this complete shape before reopening metadata and both
files, including zero-byte streams. Missing, duplicated or partial log rows
cannot skip a file read. These APIs check data and file consistency; they do not
establish a native outcome independently of actual fixed procedure execution.

## N03 prerequisite schemas

The enclosing None and N07 fixture results contain `n03_result_sha256` and keep
that binding. N04, N05, N06 and N08 have different closed result schemas which
omit the field. Their N03 validators instead bind the actual retained
`logs/n03/result.json` bytes to their decoded projection and digest, while keeping
the original closed result, live image, credentials and continuity checks. The
original archive hash and member projection bind those bytes to the packet.

The [portable regressions](../../test_slot.py) cover the archive size boundary,
exclusive writes, exact stream completeness and all four negative fixture
shapes. Passing them supplies no Linux kernel, admission, Trusted or coverage
claim. Fresh current-source execution of every selected native procedure is
still required before whole-lane aggregation.

## Negative fixture source binding

N04–N08 snapshot `source_revision` into the readonly
`NEGATIVE_SOURCE_REVISION` variable immediately after the fixed current-source
root verification succeeds and before source-input diagnostics or the N03 guard.
The guard compares its live source argument against that snapshot, so later
source-variable changes or attempts to reassign the snapshot fail closed. The
[portable controls](../../test_negative_source_binding.py) extract that exact
comparison from each live script and exercise it with ordinary values under a
nonroot shell; they do not run the native procedure or claim an EUID/native pass.

### Shared fixture sources

All slot selectors use the same [dispatcher template](dispatch.sh.in). The
[dispatcher renderer](../dispatcher_source.py) verifies its captured template
and [shared output capture and join code](../fragments/dispatcher-prefix.sh),
then verifies the complete original digest before the bridge installs it.

The [retainer materializer](../retainer_source.py) verifies the captured template,
[shared prefix](../fragments/retainer-prefix.sh), and shared
[setup](../fragments/retainer-setup.sh), [exit handling](../fragments/retainer-exit.sh),
and [archive-writing suffix](../fragments/retainer-suffix.sh). It verifies the
full script digest before installing `retain-native.sh` with mode `0500`. N05 and
N06 share one retainer template. The `None` selector and N12 share another.

The [fixture materializer](../fixture_source.py) reads the pinned shell template,
[selector data](../checkpoint-fixtures.json), and the shared
[tree and OS checks](../fragments). The slot bridge and the N09, N10, N11, N12,
and N16 adapters use the same materializer.
All checkpoint templates share the [owned process-group helpers](../fragments/owned-process-groups.sh).
N08, N10–N12, and N16 also share their [process-group join](../fragments/join-owned-process-group.sh).
N05, N06, and N09 share a [join with an additional deadline check](../fragments/join-owned-process-group-recheck.sh)
after a failed process identity read.
All checkpoints share the [bounded failure reporter](../fragments/bounded-failure-reporting.sh.in).
The renderer preserves the original `python-trust` stage label for N08, N10,
and N16.
They share the [root preflight](../fragments/fixture-root-preflight.sh) and
[workspace layout](../fragments/fixture-workspace-layout.sh), with the N04 and
N07 coordinator names declared between those blocks in their templates.
The [batch scratch and snapshot helpers](../fragments/batch-scratch-snapshot.sh)
are inserted after the outer preflight fragments. The surrounding preflight
sets the deadline for each snapshot.
The [ordinary OS batch lookups](../fragments/ordinary-os-batch-lookups.sh)
and [ordinary OS snapshot parser](../fragments/ordinary-os-batch-parse-snapshot.sh)
are shared by the checkpoint preflight, the normal-exit fixtures, and N05/N06.
N07 keeps its own batch definitions in its template.
All checkpoint templates use the same [staging copier](../fragments/stage-copy-tree.sh)
when staging the tool, runtime, and subject trees.
They also share the [OS audit schema and pin checks](../fragments/os-audit-schema.sh).
The [ELF closure checks](../fragments/runtime-elf-closure.sh) are shared by
`None`, N04, N07–N12, and N16. N05 and N06 retain their own ELF dependency check
and phase samples in their [template](checkpoint-n05-n06.sh.in).
N04, N08, N09, N10, N11, and N16 also share the
[checkpoint preflight](../fragments/checkpoint-preflight.sh.in), which
the materializer expands before inserting the tree and OS checks.
The preflight and the N05, N06, and N07 templates share their
[OS alias declaration](../fragments/negative-os-alias-declarations.sh) and
[OS declaration cache initialization](../fragments/negative-os-cache-initialize.sh) functions.
N04, N05, N06, N07, N08, and N11 share the
[N03 prerequisite](../fragments/n03-prerequisite.sh). Calls and phase samples
stay in the selector templates.
The prerequisite and the normal-exit templates use the same
[N03 function body](../fragments/n03-run-body.sh.in). The renderer uses each
selector's original result framing. It emits a trailing LF in the prerequisite
paths and omits it for `None` and N12.
`None` and N12 share their [platform and tree preflight](../fragments/normal-exit-preflight.sh.in),
[staging and N03 event validation](../fragments/normal-exit-staging.sh), and
[N03 and N01 invocation and join code](../fragments/n03-n01-run.sh).
The materializer expands the normal-exit preflight before inserting the tree checks.
Each template supplies its own N03 entry guard and post-join assertions.
The [request preparation](../fragments/observation-request-preparation.sh) is
shared by `None`, N04–N09, and N12. Those selectors and N11 share the
[N02 observation checks](../fragments/n02-observation.sh). Per-selector unit
checks and phase transitions stay at their original call sites.
All checkpoints share [policy staging and tree verification](../fragments/observation-policy-staging.sh).
Each fixture keeps its original request and deadline calculations.
N04, N08–N11, and N16 share the [prelaunch input pins](../fragments/sealed-input-pins.sh).
N08, N10, and N16 share the [post-run Python and ELF checks](../fragments/post-run-python-closure.sh.in),
with parser custody checks in their respective templates.
N04–N11 and N16 share the [initial Python stdlib inventory](../fragments/python-stdlib-initial-inventory.sh).
Each template supplies its own per-file hash and ELF checks.
`None` and N12 also share their
[OS audit declarations and parsers](../fragments/ordinary-os-audit-definitions.sh)
and [OS and ELF input sequence](../fragments/ordinary-os-audit-input.sh).

The materializer expands the shared blocks in fixed order before and after
validating the selector data. Each block remains at its original position in
the rendered script, including the original deadline logic. The N05 and N06
data rows also supply the original payload and its SHA-256. The bridge fills the fixed slots in memory,
verifies the complete script hash, and installs those exact bytes at the
existing protected fixture path. Reconciliation derives the same hash from
the captured inputs. The fixture's self-check, invocation, deadlines, and
case assertions use the original script bytes.

When changing a fixture intentionally, update its rendered
hash along with the current-source inventory pins. The port manifest retains
the original source hashes separately from the materialized fixture hashes.
Its `source_inventory` reference points to the selector's current sources in
the [procedure inventory](../inventory.json). The `source_renderer` reference
identifies the renderer that selects the exact inputs for a checkpoint,
dispatcher, or retainer.
N05 and N06 share a [record validator](records-n05-n06.py). The bridge passes the
fixed selector to the validator so the result's control field and retained
archive contents are checked for that case. The affected slot record validators
and the N09 adapter use the same
[detached kernel-record parser](../parsers/check_kernel_record.py). The bridges
load or install it from the current capture under its existing parser name.
N08 and N09 also share the
[cancellation-record parser](../parsers/check_cancellation_records.py).
For N04, the bridge verifies the record module within its 64 KiB bound and
passes that module to the archive validator.

The slot and N11/N12 bridges load the same
[command-receipt validator](../command_receipts.py) from the current capture.
Each successful command must declare `failure: null` and both fixed stream
records. Readback uses the bridge's bounded reader and original deadline to
verify the command record and both retained files, including empty streams.

## N03 prerequisite record framing

The N04, N05, N06 and N08 publishers serialize the original closed N03 result
with `jq -cS`, which includes its terminal LF, before the existing deadline check
and atomic rename. `jq -j` suppressed that LF and made the retained bytes fail
these fixtures' strict data parsers after the native work. The parsers and their
identity, image, EOF and digest checks remain unchanged. The
[publisher regressions](../../test_n08_record_framing.py) exercise all four live
serialization blocks, their partial-write failure path and the strict parser's
missing-LF rejection. They test record framing only and issue no native credit.

## N08 stdlib declaration lookup

N08 reads each Python stdlib file's SHA256 from the immutable file declaration
cache built from its already validated, pinned OS audit. It still runs the
original physical `verify_os_path` check for every member, including fresh
symlink-chain and resolved-file checks, and performs the same ELF declaration
check, and compares the complete stdlib membership before and after the scan.
Only repeated JSON declaration lookup is removed; no filesystem observations are
cached. A missing cache row rejects as `negative-stdlib-file-unpinned`. This
bounded parsing optimization does not establish why an earlier N08 run reached
its original-root time guard. See the [N08 procedure template](checkpoint-n08.sh.in) and
[source-preparation contract](../../README.md#stdlib-declaration-lookup).

The [N08 declaration controls](../../test_n08_stdlib_declarations.py) exercise the
actual shell cache initialization and stdlib loop with detached physical-check
stubs, reject a malformed declared digest, and test the unchanged strict
240-second root interval against its 570-second work end. They do not run Linux
native work, change the 600/30-second fixture budget, or claim a native result.
When this wrapper or its directly bound port documentation changes, refresh its
current-source digest in both [the slot port manifest](port-manifest.json) and
[the procedure inventory](../inventory.json); the historical source digest stays
fixed.

## N04 joined-outcome diagnostic

N04 keeps its early lifetime-fit check and repeats the same predicate after the
complete Python stdlib audit, immediately before the owner launch. The original
work end must still have more than 246 seconds and the request's existing UTC
deadline more than 245 seconds. These reserves fit the unchanged 240-second
owner runtime and five-second stop allowance; the second sample never creates
a new deadline. Insufficient time rejects as `native-life-outside-fixture`
without launching an owner. The [prelaunch controls](../../test_n04_prelaunch_lifetime.py)
force each clock to cross its original boundary during the audit and exercise
the sufficient neighbor. They use detached clocks and establish no native
owner result. A later `OwnerActivation / ASEVD402` can also reflect metadata,
identity or guard failures; this check does not identify which predicate caused
an earlier native failure.

Before the unchanged `N04-owned-outcomes` rejection, the fixed shell now emits
`N04_JOINED_OUTCOMES` with the helper and root launch join statuses, whether each
registration was retired, and whether root stdout was empty. These are existing
numeric results and three Boolean values; no path or raw output is included.
The [diagnostic controls](../../test_n04_join_diagnostic.py) exercise the actual
guard's accepted tuple and each rejected neighbor. The diagnostic neither proves
the inner failure cause nor changes any native acceptance or cleanup condition.


`join_owned` also handles the exit transition between its liveness sample and
its retained start-identity read. An identity-read failure permits the original
exact-child `wait` only after the same deadline is rechecked and both the PID
name and its original process group are absent. A live identity mismatch,
missing registration, surviving group or expired deadline still rejects. The
actual child status is retained, including expected nonzero exits; registration
retirement follows another group/deadline check. No signal, identity substitute
or fresh allowance is added. The [join-order controls](../../test_n04_join_race.py)
force this ordering with detached process metadata and make no native-cause or
physical-settlement claim.

## Setup metadata queries

`pin_file(path, sha256, limit)` in None, N05 and N06 obtains size and link count from
the existing complete before sample, validates its seven typed fields, and keeps
the same file hash and complete after-sample comparison. `ancestor(path)` samples
UID and octal permissions together at every original component through `/`.
`alias_walk` in None, N05 and N06 likewise samples each ordinary component's UID and
permissions together. It retains both complete walks, every deadline check,
symlink metadata-before/readlink/metadata-after checks, and the resolved file's
hash and identity checks. The [N12 procedure](../n12/README.md#metadata-sampling-without-repeated-subprocesses)
uses the same consolidation.

The [metadata controls](../../test_metadata_sample_batching.py) exercise the live
functions with ordinary temporary paths and detached metadata. They check exact
command counts, all traversed components, malformed or unsafe fields, changed
link identity and expiry. The consolidation removes redundant subprocesses; it
does not extend the original 600/30-second fixture budget or change its prelaunch
reserve. Fresh Linux execution must establish whether setup finishes in time.

N05's existing six stage observations use only closed names and the original
elapsed/remaining clock values. They do not renew a deadline or change a guard.
The [stage controls](../../test_n05_stage_observation.py) cover the live helper's
schema, expiry/write failures and its placement around the unchanged commands.

### Bounded alias declaration lookup

None's `initialize_alias_declarations()` runs once after the complete typed OS
audit schema and unique-literal check. It projects at most 64 sorted alias rows
within 1 MiB, checks lexical paths, strict order and exact count, then seals the
indexed path/row arrays as readonly. Reinitialization rejects. The data remains
the validated declaration, including the original link metadata and target; no
filesystem result is cached. The [N12 shell](../n12/README.md#bounded-alias-declaration-lookup)
uses the identical lookup contract.

`lookup_alias_declaration(path)` requires initialization and the original
remaining allowance, clears its scratch index, then compares at most 64 exact
strings without `eval` or a subprocess. `verify_os_path` uses that row in place
of repeatedly parsing the whole audit for alias count and selection. An ordinary
path still takes its fresh ancestor walk and hash pin. An alias still requires
the declared digest, two fresh alias walks, its physical hash and complete
before/after identity samples. Both complete initial/final OS passes and the
audit's own hash pins remain mandatory. The
[declaration controls](../../test_alias_declaration_lookup.py) exercise real jq,
cache bounds/immutability, exact lookup and detached physical call ordering;
they grant no native authority or measured timing improvement.

### Initial positive fixture OS passes

The `None` selector runs the original N02/N03 prerequisites followed by N01.
Its `initialize_ordinary_os_declarations()` snapshots sorted file paths/digests
from the already validated OS audit, binds every alias literal to the same file
digest, then makes the indexed declaration arrays readonly. It rejects replay,
empty/oversized tables, duplicate paths and missing or inconsistent alias files.
It caches no filesystem observation.

`ordinary_os_batch_full_pass(initial|final)` uses the same implementation as the
[N06 fixture](#shared-fixture-sources). Every ordinary file and all its ancestors,
including `/`, appear in an exact ordered physical `stat` snapshot before and
after checking all file hashes. The snapshots require root ownership, no group
or other write bits, correct directory/file types, single-link regular files,
size bounds and unchanged device/inode/size/mode/link/owner/timestamps.
Generated root-only scratch files stay pinned by retained descriptors. Batches
contain at most 32 paths and 16 KiB of argument bytes; inventory, snapshot and
checksum files keep their existing finite bounds. Each alias still uses the
original two fresh physical walks, link metadata/target pins and resolved-file
hash check on both full passes. The ELF closure checks remain separate and
unchanged.

The shell requires both passes and the audit file hash before native dispatch.
It preserves the 600-second fixture clock, 30-second cleanup reserve and
prelaunch remaining-time guard. Five paired stage observations emit only closed
stage names and elapsed/remaining samples from that original clock, so a later
failure can identify which setup span consumed it. They cannot renew it.
[Portable controls](../../test_none_ordinary_os_batch.py) exercise declarations,
ordered stat data, drift rejection and observer data without granting root or
native authority. Fresh Linux execution is required to establish N01 completion.

### Fresh deadline sampling without a shell child

`left()` in the initial fixture, the [N05 and N06 fixtures](#shared-fixture-sources),
and [N12](../n12/README.md#complete-os-passes-and-fresh-clock-sampling)
reads `/proc/uptime` with the Bash `read` builtin, validates the same decimal
uptime grammar and truncates the fractional part exactly as `monotonic()` did.
The sample remains fresh on every call; work, cleanup and the nested N03
startup deadline still select the same minimum end time. A missing, malformed
or expired sample fails closed. The function returns the same original
remaining seconds and never resets a deadline. Keeping that read in the current
shell removes the former inner `now=$(monotonic)` subprocess from each audit
loop check; the actual kernel read and each check remain mandatory.
[Clock data controls](../../test_fixture_clock_sampling.py) use retained ordinary
FD samples for grammar and boundary checks. They make no kernel-clock or native
acceptance claim.
