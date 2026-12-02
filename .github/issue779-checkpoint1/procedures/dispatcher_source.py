"""Reassemble fixed native dispatchers from captured source bytes."""

import hashlib


PREFIX = "procedures/fragments/dispatcher-prefix.sh"
PREFIX_MARKER = b"@DISPATCH_PREFIX@"
MAX_DISPATCH = 131072

SLOT = (
    "procedures/slot/dispatch.sh.in",
    "b9c94b96ab6fe54ceeaa425e24e77ed2f270506eed2be222b7fd0dd527e6fade",
)
DISPATCHERS = {
    "None": SLOT,
    "N04": SLOT,
    "N05": SLOT,
    "N06": SLOT,
    "N07": SLOT,
    "N08": SLOT,
    "N09": (
        "procedures/n09/dispatch.sh.in",
        "d1105a7fc48b21c984f5156a7a134f5c489d705d5da9e25a48400ce9273400fe",
    ),
    "N10": (
        "procedures/n10/dispatch.sh.in",
        "529606af45fa486d0bbc2fd7fcc0de7a28bb34d5e96914e6fb35b48969feff9f",
    ),
    "N11": (
        "procedures/n11/dispatch.sh.in",
        "61642b17a01cfe5f48714ba6476313aed8e51ae261a16635a5a777b02768ebe7",
    ),
    "N12": (
        "procedures/n12/dispatch.sh.in",
        "9909a73fe7bc4ce37cb74273c6c1a23119c1753e52e23030576266c885c14294",
    ),
    "N15": (
        "procedures/n15/dispatch.sh.in",
        "8a44ace4c3b37a68f9c8c41ac94b9f04e6c903670024dc4aa22bf406658eae8f",
    ),
    "N16": (
        "procedures/n16/dispatch.sh.in",
        "42598ea4af8a741361bcd8020897914cb2eefdf6e2e995d7e3d47c86ae7aebe3",
    ),
}


def materialize(case, read_pinned_source):
    """Return the exact original program for the fixed case using the caller's capture reader."""
    if type(case) is not str or case not in DISPATCHERS:
        raise ValueError("dispatcher-selector")
    template_path, expected = DISPATCHERS[case]
    template = read_pinned_source(template_path)
    prefix = read_pinned_source(PREFIX)
    if type(template) is not bytes or type(prefix) is not bytes:
        raise ValueError("dispatcher-source-bytes")

    marker_line = PREFIX_MARKER + b"\n"
    if not template.startswith(marker_line) or template.count(PREFIX_MARKER) != 1 or PREFIX_MARKER in prefix:
        raise ValueError("dispatcher-prefix-marker")
    script = prefix + template[len(marker_line):]
    if len(script) > MAX_DISPATCH or hashlib.sha256(script).hexdigest() != expected:
        raise ValueError("dispatcher-output")
    return script
