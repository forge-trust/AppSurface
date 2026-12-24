"""Reassemble fixed native retainer scripts from captured source files."""

import hashlib
import os
from pathlib import Path


PREFIX = "procedures/fragments/retainer-prefix.sh"
SETUP = "procedures/fragments/retainer-setup.sh"
EXIT = "procedures/fragments/retainer-exit.sh"
SUFFIX = "procedures/fragments/retainer-suffix.sh"
RETAINER_PREFIX_MARKER = b"@RETAINER_PREFIX@"
RETAINER_SETUP_MARKER = b"@RETAINER_SETUP@"
RETAINER_EXIT_MARKER = b"@RETAINER_EXIT@"
RETAINER_SUFFIX_MARKER = b"@RETAINER_SUFFIX@"
MAX_RETAINER = 131072

NONE = (
    "procedures/slot/retain-none.sh.in",
    "f79052752e7b3bca37b2d7ed797ab88ccfa69da4b8779c7dd6b305eb310d2aab",
)
PRIVATE_ALLOCATION = (NONE[0], "f1283ace6b791125a575f2881a486ca12380031712818f98ccafe4623bdfb5ca")
RETAINERS = {
    "None": NONE,
    "N05": PRIVATE_ALLOCATION,
    "N06": PRIVATE_ALLOCATION,
    "N07": PRIVATE_ALLOCATION,
    "N08": PRIVATE_ALLOCATION,
    "N09": PRIVATE_ALLOCATION,
}


def _need(condition, code):
    if not condition:
        raise ValueError(code)


def materialize(case, read_pinned_source):
    """Verify rendered bytes, expanding shared and case-local fragments."""
    _need(type(case) is str and case in RETAINERS, "retainer-selector")
    template_path, expected_sha256 = RETAINERS[case]
    template = read_pinned_source(template_path)
    prefix_count = 1
    prefix = read_pinned_source(PREFIX)
    setup = read_pinned_source(SETUP)
    exit_fragment = read_pinned_source(EXIT)
    suffix = read_pinned_source(SUFFIX)
    _need(all(type(source) is bytes for source in
              (template, prefix, setup, exit_fragment, suffix)),
          "retainer-source-bytes")

    markers = (RETAINER_PREFIX_MARKER, RETAINER_SETUP_MARKER,
               RETAINER_EXIT_MARKER, RETAINER_SUFFIX_MARKER)
    prefix_marker_line = RETAINER_PREFIX_MARKER + b"\n"
    _need(template.count(RETAINER_PREFIX_MARKER) == prefix_count
          and template.count(prefix_marker_line) == prefix_count
          and all(RETAINER_PREFIX_MARKER not in fragment
                  for fragment in (prefix, setup, exit_fragment, suffix)),
          "retainer-prefix-marker")
    suffix_marker_line = RETAINER_SUFFIX_MARKER + b"\n"
    _need(template.count(RETAINER_SUFFIX_MARKER) == 1
          and template.count(suffix_marker_line) == 1
          and all(RETAINER_SUFFIX_MARKER not in fragment
                  for fragment in (prefix, setup, exit_fragment, suffix)),
          "retainer-suffix-marker")

    _need(not any(marker in fragment
                  for marker in markers
                  for fragment in (setup, exit_fragment, suffix)),
          "retainer-nested-fragment")
    _need(template.count(b"@SLOT_MEMBERS@") == 1, "retainer-slot-members")
    extra = b"" if case == "None" else b" negative-descriptor.json negative-account-ids.tsv"
    script = template.replace(b"@SLOT_MEMBERS@", extra).replace(prefix_marker_line, prefix)
    for marker, fragment, code in (
        (RETAINER_SETUP_MARKER, setup, "retainer-setup-marker"),
        (RETAINER_EXIT_MARKER, exit_fragment, "retainer-exit-marker"),
    ):
        marker_line = marker + b"\n"
        _need(script.count(marker) == 1 and script.count(marker_line) == 1
              and script.count(b"\n" + marker_line) == 1, code)
        script = script.replace(marker_line, fragment)
    script = script.replace(suffix_marker_line, suffix)
    _need(not any(marker in script for marker in markers),
          "retainer-unexpanded-marker")
    digest = hashlib.sha256(script).hexdigest()
    _need(len(script) <= MAX_RETAINER and digest == expected_sha256, "retainer-output")
    return script


def install(case, read_pinned_source, save, reviewed):
    """Exclusively install the verified original name and return its digest."""
    script = materialize(case, read_pinned_source)
    target = Path(reviewed) / "retain-native.sh"
    save(target, script)
    os.chmod(target, 0o500)
    return RETAINERS[case][1]
