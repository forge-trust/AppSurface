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
    "None": SLOT, "N04": SLOT, "N05": SLOT, "N06": SLOT, "N07": SLOT, "N08": SLOT, "N09": SLOT,
    "N10": SLOT, "N11": SLOT, "N12": SLOT,
    "N13": SLOT, "N14": SLOT, "N15": SLOT, "N16": SLOT,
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
