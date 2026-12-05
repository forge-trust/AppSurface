"""Reassemble fixed checkpoint scripts from captured, bounded source files."""

import hashlib
import json
import re


TEMPLATES = {
    "None": "procedures/slot/checkpoint-none.sh.in",
    "N04": "procedures/slot/checkpoint-n04.sh.in",
    "N05": "procedures/slot/checkpoint-n05-n06.sh.in",
    "N06": "procedures/slot/checkpoint-n05-n06.sh.in",
    "N07": "procedures/slot/checkpoint-n07.sh.in",
    "N08": "procedures/slot/checkpoint-n08.sh.in",
    "N09": "procedures/n09/checkpoint-n09-retained-slot.sh.in",
    "N10": "procedures/n10/checkpoint-n10-pending-start.sh.in",
    "N11": "procedures/n11/checkpoint-n11.sh.in",
    "N12": "procedures/n12/checkpoint-n12-data-integration.sh.in",
    "N16": "procedures/n16/checkpoint-n16-accepted-work.sh.in",
}
MANIFEST = "procedures/checkpoint-fixtures.json"
ALL_CASES = tuple(TEMPLATES)
PREFLIGHT_CASES = ("N04", "N08", "N09", "N10", "N11", "N16")
PREFLIGHT = "procedures/fragments/checkpoint-preflight.sh.in"
PREFLIGHT_MARKER = b"@CHECKPOINT_PREFLIGHT@\n"
NEGATIVE_OS_DECLARATION_CASES = (*PREFLIGHT_CASES, "N05", "N06", "N07")
NEGATIVE_OS_DECLARATION_FRAGMENTS = (
    (b"@NEGATIVE_OS_ALIAS_DECLARATIONS@\n", "procedures/fragments/negative-os-alias-declarations.sh"),
    (b"@NEGATIVE_OS_CACHE_INITIALIZE@\n", "procedures/fragments/negative-os-cache-initialize.sh"),
)
N03_PREREQUISITE_CASES = ("N04", "N05", "N06", "N07", "N08", "N11")
N03_PREREQUISITE = "procedures/fragments/n03-prerequisite.sh"
N03_PREREQUISITE_MARKER = b"@N03_PREREQUISITE@\n"
NORMAL_EXIT_CASES = ("None", "N12")
N03_RUN_BODY_CASES = (*N03_PREREQUISITE_CASES, *NORMAL_EXIT_CASES)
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
WORKER_LIVE_OBSERVER_CASES = ("None", "N09", "N12")
WORKER_LIVE_OBSERVER = "procedures/fragments/worker-live-observer-start.sh"
REQUEST_PREPARATION_CASES = ("None", "N04", "N05", "N06", "N07", "N08", "N09", "N12")
ORDINARY_OS_BATCH_CASES = (*PREFLIGHT_CASES, *NORMAL_EXIT_CASES, "N05", "N06")
BOUNDED_FAILURE_REPORTING_MARKER = b"@BOUNDED_FAILURE_REPORTING@\n"
PYTHON_TRUST_STAGE_CASES = ("N08", "N10", "N16")

# Expand containers before the fragments whose markers they introduce.
FRAGMENTS_BEFORE_MANIFEST = (
    (PREFLIGHT_MARKER, PREFLIGHT, PREFLIGHT_CASES),
    *((marker, path, NEGATIVE_OS_DECLARATION_CASES)
      for marker, path in NEGATIVE_OS_DECLARATION_FRAGMENTS),
    (N03_PREREQUISITE_MARKER, N03_PREREQUISITE, N03_PREREQUISITE_CASES),
    *((marker, path, NORMAL_EXIT_CASES) for marker, path in NORMAL_EXIT_FRAGMENTS),
    (WORKER_LIVE_OBSERVER_MARKER, WORKER_LIVE_OBSERVER, WORKER_LIVE_OBSERVER_CASES),
    (N03_RUN_BODY_MARKER, N03_RUN_BODY, N03_RUN_BODY_CASES),
    (b"@RUNTIME_ELF_CLOSURE@\n", "procedures/fragments/runtime-elf-closure.sh",
     ("None", "N04", "N07", "N08", "N09", "N10", "N11", "N12", "N16")),
    (b"@OBSERVATION_REQUEST_PREPARATION@\n", "procedures/fragments/observation-request-preparation.sh",
     REQUEST_PREPARATION_CASES),
    (b"@N02_OBSERVATION@\n", "procedures/fragments/n02-observation.sh",
     (*REQUEST_PREPARATION_CASES, "N11")),
    (b"@PYTHON_STDLIB_INITIAL_INVENTORY@\n", "procedures/fragments/python-stdlib-initial-inventory.sh",
     ("N04", "N05", "N06", "N07", "N08", "N09", "N10", "N11", "N16")),
    (b"@ORDINARY_OS_BATCH_LOOKUPS@\n", "procedures/fragments/ordinary-os-batch-lookups.sh",
     ORDINARY_OS_BATCH_CASES),
    (b"@ORDINARY_OS_BATCH_PARSE_SNAPSHOT@\n", "procedures/fragments/ordinary-os-batch-parse-snapshot.sh",
     ORDINARY_OS_BATCH_CASES),
    (BOUNDED_FAILURE_REPORTING_MARKER, "procedures/fragments/bounded-failure-reporting.sh.in", ALL_CASES),
    (b"@JOIN_OWNED_PROCESS_GROUP@\n", "procedures/fragments/join-owned-process-group.sh",
     ("N08", "N10", "N11", "N12", "N16")),
    (b"@JOIN_OWNED_PROCESS_GROUP_RECHECK@\n", "procedures/fragments/join-owned-process-group-recheck.sh",
     ("N05", "N06", "N09")),
    (b"@SEALED_INPUT_PINS@\n", "procedures/fragments/sealed-input-pins.sh", PREFLIGHT_CASES),
    (b"@POST_RUN_PYTHON_CLOSURE@\n", "procedures/fragments/post-run-python-closure.sh.in",
     PYTHON_TRUST_STAGE_CASES),
    (b"@OBSERVATION_POLICY_STAGING@\n", "procedures/fragments/observation-policy-staging.sh", ALL_CASES),
)
FRAGMENTS_AFTER_MANIFEST = (
    (b"@VERIFY_TREE_UNBATCHED@\n", "procedures/fragments/verify-tree-unbatched.sh", ALL_CASES),
    (b"@VERIFY_TREE@\n", "procedures/fragments/verify-tree.sh", ALL_CASES),
    (b"@VALIDATE_NODE_INVENTORY@\n", "procedures/fragments/validate-node-inventory.sh", ALL_CASES),
    (b"@BATCH_PARSE_SNAPSHOT@\n", "procedures/fragments/batch-parse-snapshot.sh", ALL_CASES),
    (b"@ORDINARY_OS_BATCH_FULL_PASS@\n", "procedures/fragments/ordinary-os-batch-full-pass.sh",
     ORDINARY_OS_BATCH_CASES),
    (b"@OWNED_PROCESS_GROUPS@\n", "procedures/fragments/owned-process-groups.sh", ALL_CASES),
    (b"@OS_AUDIT_SCHEMA@\n", "procedures/fragments/os-audit-schema.sh", ALL_CASES),
    (b"@FIXTURE_ROOT_PREFLIGHT@\n", "procedures/fragments/fixture-root-preflight.sh", ALL_CASES),
    (b"@FIXTURE_WORKSPACE_LAYOUT@\n", "procedures/fragments/fixture-workspace-layout.sh", ALL_CASES),
    (b"@BATCH_SCRATCH_SNAPSHOT@\n", "procedures/fragments/batch-scratch-snapshot.sh", ALL_CASES),
    (b"@STAGE_COPY_TREE@\n", "procedures/fragments/stage-copy-tree.sh", ALL_CASES),
)
INDEXED = ("N05", "N06")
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


def _replace(template, marker, replacement, count=1):
    _need(template.count(marker) == count, "checkpoint-template-markers")
    return template.replace(marker, replacement)


def _expand_fragments(template, case, fragments, read_pinned_source):
    for marker, path, applicable_cases in fragments:
        if case not in applicable_cases:
            _need(marker not in template, "checkpoint-template-markers")
            continue
        body = read_pinned_source(path)
        if marker == N03_RUN_BODY_MARKER:
            # Preserve the two original result encodings, including LF framing.
            flags = b"-jcS" if case in NORMAL_EXIT_CASES else b"-cS"
            body = _replace(body, b"@N03_RESULT_JQ_FLAGS@", flags)
        elif marker == BOUNDED_FAILURE_REPORTING_MARKER:
            label = b"|python-trust" if case in PYTHON_TRUST_STAGE_CASES else b""
            body = _replace(body, b"@PYTHON_TRUST_STAGE@", label)
        template = _replace(template, marker, body)
    return template


def materialize(case, read_pinned_source):
    """Return the original installed bytes using only the fixed selector's captured inputs.

    The caller supplies its bounded, deadline-aware capture reader. The manifest
    supplies data and the full rendered SHA-256. The paths and markers are fixed
    here, so manifest values cannot choose which source files to load.
    """
    _need(case in TEMPLATES, "checkpoint-template-selector")
    template = read_pinned_source(TEMPLATES[case])
    template = _expand_fragments(template, case, FRAGMENTS_BEFORE_MANIFEST, read_pinned_source)
    cases = json.loads(read_pinned_source(MANIFEST).decode("utf-8"), object_pairs_hook=_unique)
    _need(type(cases) is dict and set(cases) == set(TEMPLATES), "checkpoint-template-cases")
    data = cases[case]
    fields = {"scriptSha256", "payloadSha256", "payload"} if case in INDEXED else {"scriptSha256"}
    _need(type(data) is dict and set(data) == fields, "checkpoint-template-fields")
    _need(type(data["scriptSha256"]) is str and re.fullmatch("[0-9a-f]{64}", data["scriptSha256"]),
          "checkpoint-template-hash")

    template = _expand_fragments(template, case, FRAGMENTS_AFTER_MANIFEST, read_pinned_source)

    if case in INDEXED:
        payload_hash, payload = data["payloadSha256"], data["payload"]
        _need(type(payload_hash) is str and re.fullmatch("[0-9a-f]{64}", payload_hash), "checkpoint-template-hash")
        _need(type(payload) is str and re.fullmatch("[A-Za-z0-9+/]+={0,2}", payload), "checkpoint-template-payload")
        template = _replace(template, b"@SELECTOR@", case.encode("ascii"), count=2)
        template = _replace(template, b"@PAYLOAD_SHA256@", payload_hash.encode("ascii"))
        template = _replace(template, b"@PAYLOAD@", payload.encode("ascii"))

    _need(len(template) <= MAX_PROCEDURE and hashlib.sha256(template).hexdigest() == data["scriptSha256"],
          "checkpoint-template-output")
    return template
