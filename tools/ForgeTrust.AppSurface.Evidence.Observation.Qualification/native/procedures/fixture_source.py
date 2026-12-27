"""Reassemble fixed checkpoint scripts from captured, bounded source files."""

import hashlib
import json
import re


# Only these compile-selected cases can substitute values into the private result writer.
PRIVATE_CASES = {
    "N04": ("broker", "quarantined"),
    "N05": ("collision", "quarantined"),
    "N06": ("collision", "quarantined"),
    "N07": ("lifecycle", "quarantined"),
    "N08": ("lifecycle", "removed"),
    "N09": ("lifecycle", "removed"),
}
SELECTORS = ("None", *PRIVATE_CASES)
TEMPLATE = "procedures/slot/checkpoint-none.sh.in"
MANIFEST = "procedures/checkpoint-fixtures.json"
N03_RUN_BODY = "procedures/fragments/n03-run-body.sh.in"
N03_RUN_BODY_MARKER = b"@N03_RUN_BODY@\n"
NORMAL_EXIT_FRAGMENTS = (
    (b"@NORMAL_EXIT_PREFLIGHT@\n", "procedures/fragments/normal-exit-preflight.sh.in"),
    (b"@NORMAL_EXIT_STAGING@\n", "procedures/fragments/normal-exit-staging.sh"),
    (b"@ORDINARY_OS_AUDIT_DEFINITIONS@\n", "procedures/fragments/ordinary-os-audit-definitions.sh"),
    (b"@ORDINARY_OS_AUDIT_INPUT@\n", "procedures/fragments/ordinary-os-audit-input.sh"),
    (b"@N03_N01_RUN@\n", "procedures/fragments/n03-n01-run.sh"),
)
WORKER_LIVE_OBSERVER_MARKER = b"@WORKER_LIVE_OBSERVER_START@\n"
WORKER_LIVE_OBSERVER = "procedures/fragments/worker-live-observer-start.sh"
BOUNDED_FAILURE_REPORTING_MARKER = b"@BOUNDED_FAILURE_REPORTING@\n"

# Expand containers before the fragments whose markers they introduce.
FRAGMENTS_BEFORE_MANIFEST = (
    *NORMAL_EXIT_FRAGMENTS,
    (WORKER_LIVE_OBSERVER_MARKER, WORKER_LIVE_OBSERVER),
    (N03_RUN_BODY_MARKER, N03_RUN_BODY),
    (b"@RUNTIME_ELF_CLOSURE@\n", "procedures/fragments/runtime-elf-closure.sh"),
    (b"@OBSERVATION_REQUEST_PREPARATION@\n", "procedures/fragments/observation-request-preparation.sh"),
    (b"@N02_OBSERVATION@\n", "procedures/fragments/n02-observation.sh"),
    (b"@ORDINARY_OS_BATCH_LOOKUPS@\n", "procedures/fragments/ordinary-os-batch-lookups.sh"),
    (b"@ORDINARY_OS_BATCH_PARSE_SNAPSHOT@\n", "procedures/fragments/ordinary-os-batch-parse-snapshot.sh"),
    (BOUNDED_FAILURE_REPORTING_MARKER, "procedures/fragments/bounded-failure-reporting.sh.in"),
    (b"@OBSERVATION_POLICY_STAGING@\n", "procedures/fragments/observation-policy-staging.sh"),
)
FRAGMENTS_AFTER_MANIFEST = (
    (b"@VERIFY_TREE_UNBATCHED@\n", "procedures/fragments/verify-tree-unbatched.sh"),
    (b"@VERIFY_TREE@\n", "procedures/fragments/verify-tree.sh"),
    (b"@VALIDATE_NODE_INVENTORY@\n", "procedures/fragments/validate-node-inventory.sh"),
    (b"@BATCH_PARSE_SNAPSHOT@\n", "procedures/fragments/batch-parse-snapshot.sh"),
    (b"@ORDINARY_OS_BATCH_FULL_PASS@\n", "procedures/fragments/ordinary-os-batch-full-pass.sh"),
    (b"@OWNED_PROCESS_GROUPS@\n", "procedures/fragments/owned-process-groups.sh"),
    (b"@OS_AUDIT_SCHEMA@\n", "procedures/fragments/os-audit-schema.sh"),
    (b"@FIXTURE_ROOT_PREFLIGHT@\n", "procedures/fragments/fixture-root-preflight.sh"),
    (b"@FIXTURE_WORKSPACE_LAYOUT@\n", "procedures/fragments/fixture-workspace-layout.sh"),
    (b"@BATCH_SCRATCH_SNAPSHOT@\n", "procedures/fragments/batch-scratch-snapshot.sh"),
    (b"@STAGE_COPY_TREE@\n", "procedures/fragments/stage-copy-tree.sh"),
)
MAX_PROCEDURE = 131072


def _need(condition, code):
    if not condition:
        raise ValueError(code)


def _unique(pairs):
    result = {}
    for name, value in pairs:
        _need(name not in result, "checkpoint-template-duplicate")
        result[name] = value
    return result


def _replace(template, marker, replacement):
    _need(template.count(marker) == 1, "checkpoint-template-markers")
    return template.replace(marker, replacement)


def _expand_fragments(template, fragments, read_pinned_source):
    for marker, path in fragments:
        body = read_pinned_source(path)
        if marker == N03_RUN_BODY_MARKER:
            # The detached parser checks the original bytes, including the terminal LF.
            body = _replace(body, b"@N03_RESULT_JQ_FLAGS@", b"-cS")
        elif marker == BOUNDED_FAILURE_REPORTING_MARKER:
            body = _replace(body, b"@PYTHON_TRUST_STAGE@", b"")
        template = _replace(template, marker, body)
    return template


def _slot_fragments(case, read_pinned_source):
    if case == "None":
        return (read_pinned_source("procedures/slot/result-none.sh"),
                read_pinned_source("procedures/slot/verify-none.sh"),
                "N01_N02_N03_TERMINAL:ONLY_ACTUAL_THREE_CASES")

    family, disposition = PRIVATE_CASES[case]
    result = read_pinned_source("procedures/slot/result-allocation.sh")
    result = _replace(result, b"@SLOT_CASE@", case.encode("ascii"))
    result = _replace(result, b"@SLOT_FAMILY@", family.encode("ascii"))
    result = _replace(result, b"@SLOT_ACCOUNT_DISPOSITION@", disposition.encode("ascii"))

    verify = read_pinned_source("procedures/slot/verify-outcome.sh")
    if disposition == "quarantined":
        quarantine = read_pinned_source("procedures/slot/verify-collision.sh")
        verify = _replace(quarantine, b"@SLOT_OUTCOME@\n", verify)
    if family == "broker":
        verify += read_pinned_source("procedures/slot/verify-broker.sh")
    elif family == "lifecycle":
        lifecycle = read_pinned_source("procedures/slot/verify-lifecycle.sh")
        lifecycle = _replace(lifecycle, b"@LIFECYCLE_CASE@", case.encode("ascii"))
        verify = _replace(lifecycle, b"@SLOT_PRECHECKS@\n", verify)
    return result, verify, f"{case}_SLOT_{family.upper()}_TERMINAL"


def _broker_observer(case, read_pinned_source):
    """Run the fixed N04 peer inside the observer's already timed and joined process group."""
    if case != "N04":
        return b""
    # The live observer runs inside a single-quoted bash -c command. Quote the
    # fixed source for that outer shell and disable expansion in its here-document.
    source = read_pinned_source("procedures/slot/observe-broker.py")
    _need(source.endswith(b"\n") and b"\nN04_PEER\n" not in source, "checkpoint-broker-source")
    return (b'   left >/dev/null\n'
            b'   /usr/bin/python3.12 -I -S -B - "$control" "$pid" "${us[0]}" "${gs[0]}" <<\\N04_PEER\n'
            + source.replace(b"'", b"'\\''") + b"N04_PEER\n")


def materialize(case, read_pinned_source):
    """Return the original installed bytes using only the fixed selector's captured inputs.

    The caller supplies its bounded, deadline-aware capture reader. The manifest
    supplies data and the full rendered SHA-256. The paths and markers are fixed
    here, so manifest values cannot choose which source files to load.
    """
    _need(case in SELECTORS, "checkpoint-template-selector")
    # The shared launcher never receives a case argument. Pin the case and expected
    # exit in its rendered bytes and use the corresponding compile-selected image.
    template = read_pinned_source(TEMPLATE)
    result, verify, terminal = _slot_fragments(case, read_pinned_source)
    template = _replace(template, b"@SLOT_RESULT@\n", result)
    template = _replace(template, b"@SLOT_VERIFY@\n", verify)
    template = _replace(template, b"@SLOT_TERMINAL@", terminal.encode("ascii"))
    template = _replace(template, b"@SLOT_SELECTOR@", case.encode("ascii"))
    template = _expand_fragments(template, FRAGMENTS_BEFORE_MANIFEST, read_pinned_source)
    template = _replace(template, b"@N04_OBSERVER@\n", _broker_observer(case, read_pinned_source))
    template = _replace(template, b"@SLOT_EXIT@", b"0" if case == "None" else b"1")
    cases = json.loads(read_pinned_source(MANIFEST).decode("utf-8"), object_pairs_hook=_unique)
    _need(type(cases) is dict and set(cases) == set(SELECTORS), "checkpoint-template-cases")
    data = cases[case]
    _need(type(data) is dict and set(data) == {"scriptSha256"}, "checkpoint-template-fields")
    _need(type(data["scriptSha256"]) is str and re.fullmatch("[0-9a-f]{64}", data["scriptSha256"]),
          "checkpoint-template-hash")

    template = _expand_fragments(template, FRAGMENTS_AFTER_MANIFEST, read_pinned_source)

    _need(len(template) <= MAX_PROCEDURE and hashlib.sha256(template).hexdigest() == data["scriptSha256"],
          "checkpoint-template-output")
    return template
