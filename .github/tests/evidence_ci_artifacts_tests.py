from hashlib import sha256
from io import BytesIO
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

SCRIPTS = Path(__file__).resolve().parents[1] / "scripts"
if str(SCRIPTS) not in sys.path:
    sys.path.insert(0, str(SCRIPTS))

import evidence_ci_artifacts as ARTIFACTS


class RecordingBytesIO(BytesIO):
    def __init__(self, data):
        super().__init__(data)
        self.read_sizes = []

    def read(self, size=-1):
        self.read_sizes.append(size)
        return super().read(size)


class FakeProcess:
    def __init__(self, output=b"", returncode=0):
        self.stdout = RecordingBytesIO(output)
        self.returncode = returncode
        self.killed = False

    def __enter__(self):
        return self

    def __exit__(self, *_args):
        self.wait()

    def kill(self):
        self.killed = True

    def wait(self):
        return -9 if self.killed else self.returncode


class RecordingTimer:
    def __init__(self, timeout, callback):
        self.timeout = timeout
        self.callback = callback
        self.cancelled = False

    def start(self):
        pass

    def cancel(self):
        self.cancelled = True


class ImmediateTimer(RecordingTimer):
    def start(self):
        self.callback()


class EvidenceCiArtifactsTests(unittest.TestCase):
    def test_parse_json_rejects_ambiguous_or_invalid_evidence_with_stable_reasons(self):
        self.assertEqual({"node": "24.22.3"}, ARTIFACTS.parse_json(b'{"node":"24.22.3"}'))
        cases = (
            (b'{"nested":{"node":1,"node":2}}', "duplicate-json-key"),
            (b'{"plannerMs":NaN}', "non-finite-json-number"),
            (b'{"plannerMs":Infinity}', "non-finite-json-number"),
            (b'{"node":', "invalid-json"),
        )
        for payload, reason in cases:
            with self.subTest(reason=reason, payload_size=len(payload)):
                with self.assertRaises(ARTIFACTS.InvalidEvidence) as failure:
                    ARTIFACTS.parse_json(payload)
                self.assertEqual(reason, failure.exception.reason)

    def test_parse_json_reports_decoder_recursion_failure(self):
        with patch.object(ARTIFACTS.json, "loads", side_effect=RecursionError):
            with self.assertRaises(ARTIFACTS.InvalidEvidence) as failure:
                ARTIFACTS.parse_json(b"[]")
        self.assertEqual("invalid-json", failure.exception.reason)

    def test_fetch_bytes_applies_cap_timeout_and_binary_escape_option(self):
        process = FakeProcess(b"artifact")
        timers = []

        def make_timer(timeout, callback):
            timer = RecordingTimer(timeout, callback)
            timers.append(timer)
            return timer

        with patch.object(ARTIFACTS.subprocess, "Popen", return_value=process) as popen:
            with patch.object(ARTIFACTS, "Timer", side_effect=make_timer):
                data = ARTIFACTS.fetch_bytes(
                    "forge-trust/AppSurface",
                    "actions/artifacts/17/zip",
                    limit=16,
                    timeout=12,
                    allow_escape_sequences=True,
                )

        self.assertEqual(b"artifact", data)
        self.assertEqual(
            [
                "gh",
                "api",
                "--allow-escape-sequences",
                "repos/forge-trust/AppSurface/actions/artifacts/17/zip",
            ],
            popen.call_args.args[0],
        )
        self.assertEqual([17], process.stdout.read_sizes)
        self.assertEqual(12, timers[0].timeout)
        self.assertTrue(timers[0].cancelled)

    def test_oversized_fetch_uses_provider_response_size_reason(self):
        process = FakeProcess(b"12345")
        with patch.object(ARTIFACTS.subprocess, "Popen", return_value=process):
            with patch.object(ARTIFACTS, "Timer", RecordingTimer):
                with self.assertRaises(ARTIFACTS.InvalidEvidence) as raised:
                    ARTIFACTS.fetch_bytes("owner/repo", "logs", limit=4, timeout=3)

        self.assertEqual("provider-response-size", raised.exception.reason)
        self.assertEqual("provider-response-size", str(raised.exception))
        self.assertTrue(process.killed)

    def test_process_failure_uses_provider_response_unavailable_reason(self):
        process = FakeProcess(returncode=1)
        with patch.object(ARTIFACTS.subprocess, "Popen", return_value=process):
            with patch.object(ARTIFACTS, "Timer", RecordingTimer):
                with self.assertRaises(ARTIFACTS.InvalidEvidence) as raised:
                    ARTIFACTS.fetch_bytes("owner/repo", "runs", limit=4, timeout=3)

        self.assertEqual("provider-response-unavailable", raised.exception.reason)

    def test_timeout_uses_provider_response_unavailable_reason(self):
        process = FakeProcess()
        with patch.object(ARTIFACTS.subprocess, "Popen", return_value=process):
            with patch.object(ARTIFACTS, "Timer", ImmediateTimer):
                with self.assertRaises(ARTIFACTS.InvalidEvidence) as raised:
                    ARTIFACTS.fetch_bytes("owner/repo", "runs", limit=4, timeout=0.01)

        self.assertEqual("provider-response-unavailable", raised.exception.reason)
        self.assertTrue(process.killed)

    def test_launch_failure_uses_provider_response_unavailable_reason(self):
        with patch.object(ARTIFACTS.subprocess, "Popen", side_effect=OSError("missing gh")):
            with self.assertRaises(ARTIFACTS.InvalidEvidence) as raised:
                ARTIFACTS.fetch_bytes("owner/repo", "runs", limit=4, timeout=3)

        self.assertEqual("provider-response-unavailable", raised.exception.reason)

    def test_require_sha256_accepts_raw_and_github_prefixed_digest(self):
        data = b"archive bytes"
        digest = sha256(data).hexdigest()

        ARTIFACTS.require_sha256(data, digest)
        ARTIFACTS.require_sha256(data, f"sha256:{digest}")

    def test_require_sha256_reports_the_supplied_reason_on_mismatch(self):
        with self.assertRaises(ARTIFACTS.InvalidEvidence) as raised:
            ARTIFACTS.require_sha256(b"actual", "sha256:" + "0" * 64, "custom-digest")

        self.assertEqual("custom-digest", raised.exception.reason)

    def test_shared_require_preserves_reason_on_invalid_evidence(self):
        with self.assertRaises(ARTIFACTS.InvalidEvidence) as raised:
            ARTIFACTS.require(False, "artifact-metadata")

        self.assertEqual("artifact-metadata", raised.exception.reason)


if __name__ == "__main__":
    unittest.main()
