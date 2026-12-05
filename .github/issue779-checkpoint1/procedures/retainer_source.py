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
LOCAL_PREFIX_CASES = ("N10", "N15")
MAX_RETAINER = 131072

NONE = (
    "procedures/slot/retain-none.sh.in",
    "30e643a42b4d0d65fb77d07f34a0efdd811328240d25f4f30b8c0d11714b909f",
)
N04 = (
    "procedures/slot/retain-n04.sh.in",
    "096b1f8672839560ded52dd18b0faa19123164b854c55aacec43352618ba6346",
)
N05_N06 = (
    "procedures/slot/retain-n05-n06.sh.in",
    "a6427331feee6fb9c065fa4f1e5461d7b5e2a3751bdbeb320840a63ac506fc3e",
)
N07 = (
    "procedures/slot/retain-n07.sh.in",
    "6d1abb54b5b6f518bda64de754a2b8ff5fdb7dd94124ddaadba75af27a904f01",
)
N08 = (
    "procedures/slot/retain-n08.sh.in",
    "f1e1851742b098c92c03adda7588593b9b9efb80198e928dbf68ffa918d3074a",
)
N09 = (
    "procedures/n09/retain-native.sh.in",
    "403703eaef7640dd6c93d33ad540e8a76dcda00670173f88529d335607f1f7ae",
)
N11 = (
    "procedures/n11/retain-native.sh.in",
    "fd0f4bf9160f0d60a60f18b66470b1bb499024b296fbcfa08d50381bada5005c",
)

RETAINERS = {
    "None": NONE,
    "N04": N04,
    "N05": N05_N06,
    "N06": N05_N06,
    "N07": N07,
    "N08": N08,
    "N09": N09,
    "N10": ("procedures/n10/retain-native.sh.in", "2f4defe92bb4dd97b51435d456b8cbfb10a6c5c90afca8bf782f8a6500144024"),
    "N11": N11,
    "N12": NONE,
    "N15": ("procedures/n15/retain-native.sh.in", "6ba3f76b69e95eb1084e22f4745da1f28dd93bcf7b7a59ac27fe47b8597d461c"),
}


def _need(condition, code):
    if not condition:
        raise ValueError(code)


def materialize(case, read_pinned_source):
    """Verify rendered bytes, expanding shared and case-local fragments."""
    _need(type(case) is str and case in RETAINERS, "retainer-selector")
    template_path, expected_sha256 = RETAINERS[case]
    template = read_pinned_source(template_path)
    prefix_count = 0 if case in LOCAL_PREFIX_CASES else 1
    prefix = read_pinned_source(PREFIX) if prefix_count else b""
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
    script = template.replace(prefix_marker_line, prefix)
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
