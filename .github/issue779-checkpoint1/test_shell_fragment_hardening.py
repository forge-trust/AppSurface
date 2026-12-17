"""Exercise detached shell helpers with synthetic inputs only."""

from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parent
FRAGMENTS = ROOT / "procedures/fragments"


def run_shell(script, *args):
    return subprocess.run(
        ["/bin/bash", "--noprofile", "--norc", "-c", script, "fragment-test", *args],
        capture_output=True, timeout=5,
    )


class ShellFragmentHardeningTests(unittest.TestCase):
    def test_ownership_scan_failure_and_mutable_output_reject(self):
        fragment = (FRAGMENTS / "fixture-root-preflight.sh").read_text()
        loop = fragment[fragment.index('for root in '):fragment.index('\nIFS=')]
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
        marker_filter = marker.split('bounded /usr/bin/jq -se', 1)[1].split("'", 2)[1]
        inventory = (FRAGMENTS / "validate-node-inventory.sh").read_text()
        inventory_filter = inventory.split('bounded jq -se', 1)[1].split("'", 2)[1]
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
        function = fragment[fragment.index("file_fact()"):fragment.index("# Self source")]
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

    def test_checksum_cap_includes_root_and_optional_policy_row(self):
        fragment = (FRAGMENTS / "verify-tree.sh").read_text()
        start = fragment.index(" checksum_cap=$")
        expression = fragment[start:fragment.index("\n ancestor_nodes=", start)]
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
