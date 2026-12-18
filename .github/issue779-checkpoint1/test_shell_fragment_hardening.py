"""Exercise detached shell helpers with synthetic inputs only."""

from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parent
FRAGMENTS = ROOT / "procedures/fragments"


def extract_one(text, pattern, description, group=0):
    """Require one shell construct before copying it into a synthetic test."""
    matches = list(re.finditer(pattern, text, re.MULTILINE | re.DOTALL))
    if len(matches) != 1:
        raise AssertionError(f"expected one {description}, found {len(matches)}")
    return matches[0].group(group)


def shell_function(text, name):
    pattern = (
        r"^[ \t]*" + re.escape(name) + r"[ \t]*\(\)[ \t]*\{[ \t]*(?:#[^\n]*)?\n"
        r".*?^[ \t]*\}[ \t]*(?:#[^\n]*)?(?:\n|$)"
    )
    return extract_one(text, pattern, f"{name} function")


def jq_filter(text, argument):
    pattern = (
        r"^[ \t]*bounded[ \t]+(?:/usr/bin/)?jq[ \t]+-se[ \t]+--arg[ \t]+"
        + re.escape(argument) + r"\b[^\n']*'([^']*)'"
    )
    return extract_one(text, pattern, f"jq filter for {argument}", group=1)


ROOT_LOOP = (
    r"^[ \t]*for[ \t]+root[ \t]+in[ \t]+[^\n]*;[ \t]*do[ \t]*(?:#[^\n]*)?\n"
    r".*?^[ \t]*done[ \t]*(?:#[^\n]*)?(?:\n|$)"
)
CHECKSUM_CAP = (
    r"^[ \t]*checksum_cap[ \t]*=[^\n]*\n"
    r"(?:[ \t]*(?:#[^\n]*)?\n)*"
    r"[ \t]*if[ \t]+\(\(policy_extra\)\);[ \t]*then[ \t]*(?:#[^\n]*)?\n"
    r".*?^[ \t]*fi[ \t]*(?:#[^\n]*)?(?:\n|$)"
)


def run_shell(script, *args):
    return subprocess.run(
        ["/bin/bash", "--noprofile", "--norc", "-c", script, "fragment-test", *args],
        capture_output=True, timeout=5,
    )


class ShellFragmentHardeningTests(unittest.TestCase):
    def test_extraction_requires_one_matching_construct(self):
        function = "  example() {\n    :\n  }\n"
        loop = "  for root in a b; do\n    :\n  done\n"
        filter_command = "  bounded jq -se --arg root value 'length == 1' file\n"
        cap = "  checksum_cap=$value\n  if ((policy_extra)); then\n    :\n  fi\n"
        cases = (
            (function, lambda text: shell_function(text, "example"), function),
            (loop, lambda text: extract_one(text, ROOT_LOOP, "root loop"), loop),
            (filter_command, lambda text: jq_filter(text, "root"), "length == 1"),
            (cap, lambda text: extract_one(text, CHECKSUM_CAP, "checksum cap"), cap),
        )
        for source, extract, expected in cases:
            with self.subTest(source=source):
                self.assertEqual(expected, extract("# unrelated comment\n" + source))
                with self.assertRaisesRegex(AssertionError, "found 0"):
                    extract("# " + source.splitlines()[0] + "\n")
                with self.assertRaisesRegex(AssertionError, "found 2"):
                    extract(source + source)

    def test_ownership_scan_failure_and_mutable_output_reject(self):
        fragment = (FRAGMENTS / "fixture-root-preflight.sh").read_text()
        loop = extract_one(fragment, ROOT_LOOP, "root loop")
        script = """
set -euo pipefail
source_root=a; payload_root=b; runtime_root=c
behavior=$1
ancestor() { :; }
fail() { exit 77; }
bounded() { case "$behavior" in fail) return 1;; mutable) echo /mutable;; esac; }
find() { :; }
""" + loop
        for behavior, expected in (("empty", 0), ("fail", 77), ("mutable", 77)):
            with self.subTest(behavior=behavior):
                result = run_shell(script, behavior)
                self.assertEqual(expected, result.returncode, result.stderr)

    @unittest.skipUnless(shutil.which("jq"), "jq is required for the fragment's JSON checks")
    def test_marker_and_inventory_reject_multiple_documents(self):
        marker = (FRAGMENTS / "retainer-prefix.sh").read_text()
        marker_filter = jq_filter(marker, "g")
        inventory = (FRAGMENTS / "validate-node-inventory.sh").read_text()
        inventory_filter = jq_filter(inventory, "root")
        records = (
            (marker_filter, ["--arg", "g", "abc"],
             b'{"schema":"issue779-native-dispatch-marker-v1","generation":"abc","fixture_parent_absent":true}'),
            (inventory_filter, ["--arg", "root", "source"],
             b'{"schema":"issue779-build-node-inventory-v1","root_name":"source",'
             b'"directories":{".":{"mode":"0700"}},"files":{"a":{"mode":"0644","bytes":1,'
             b'"sha256":"' + b'a' * 64 + b'"}}}'),
        )
        for predicate, args, raw in records:
            for data, accepted in ((raw, True), (b'{}\n' + raw, False), (raw + b'\n' + raw, False)):
                with self.subTest(args=args, accepted=accepted):
                    result = subprocess.run(
                        [shutil.which("jq"), "-se", *args, predicate], input=data,
                        capture_output=True, timeout=5,
                    )
                    self.assertEqual(accepted, result.returncode == 0, result.stderr)

    def test_file_size_measurement_must_succeed(self):
        fragment = (FRAGMENTS / "retainer-setup.sh").read_text()
        function = shell_function(fragment, "file_fact")
        script = """
set -euo pipefail
protected_parent() { :; }
absolute() { :; }
fail() { exit 77; }
bounded() {
 if [[ $* == *'%u:%g:%a:%h'* ]]; then echo 0:0:600:1
 elif [[ $measurement == fail ]]; then return 1
 else echo "$measurement"; fi
}
measurement=$1
""" + function + '\nfile_fact "$2" 4096\n'
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "file"
            path.touch()
            for value, expected in (("4096", 0), ("4097", 77), ("fail", 77), ("", 77)):
                with self.subTest(value=value):
                    result = run_shell(script, value, str(path))
                    self.assertEqual(expected, result.returncode, result.stderr)

    def test_installed_retainer_requires_a_successful_bounded_size(self):
        fragment = (FRAGMENTS / "retainer-setup.sh").read_text()
        check = extract_one(fragment, r"^protected_parent .*?BASH_SOURCE.*?(?=^self_before=)",
                            "installed script custody check")
        script = """
set -euo pipefail
protected_parent() { :; }
absolute() { :; }
fail() { echo "$1" >&2; exit 77; }
bounded() {
 if [[ $3 == '%u:%g:%a:%h' ]]; then echo 0:0:500:1
 elif [[ $3 != '%s' ]]; then exit 78
 elif [[ $measurement == fail ]]; then return 1
 else echo "$measurement"; fi
}
measurement=$1
""" + check
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "retainer.sh"
            path.write_text(script)
            for value, expected in (("131072", 0), ("131073", 77), ("fail", 77), ("", 77), ("bad", 77)):
                with self.subTest(value=value):
                    result = subprocess.run(["/bin/bash", "--noprofile", "--norc", str(path), value],
                                            capture_output=True, timeout=5)
                    self.assertEqual(expected, result.returncode, result.stderr)
                    if expected:
                        self.assertEqual(b"installed-script-custody", result.stderr.strip())

    def test_checksum_cap_includes_root_and_optional_policy_row(self):
        fragment = (FRAGMENTS / "verify-tree.sh").read_text()
        expression = extract_one(fragment, CHECKSUM_CAP, "checksum cap")
        script = 'set -euo pipefail; root=$1; policy_extra=$2; MAX_MANIFEST_BYTES=8388608; MAX_ROWS=32768\n'
        script += expression + '\nprintf "%s" "$checksum_cap"'
        for root in ("/a", "/long/" + "x" * 1000):
            for extra in (0, 1):
                with self.subTest(root_length=len(root), extra=extra):
                    result = run_shell(script, root, str(extra))
                    self.assertEqual(0, result.returncode, result.stderr)
                    expected = 8388608 + 32768 * max(0, len(root) - 3)
                    if extra:
                        expected += 67 + len(root + "/fixture-policy.json")
                    self.assertEqual(expected, int(result.stdout))


if __name__ == "__main__":
    unittest.main()
