#!/usr/bin/env python3
"""Shared bounded GitHub evidence transport and digest checks."""

from hashlib import sha256
import subprocess
from threading import Timer


class InvalidEvidence(ValueError):
    """Evidence failure whose stable caller-facing key is available as ``reason``."""

    def __init__(self, reason):
        super().__init__(reason)
        self.reason = reason


def require(condition, reason):
    """Raise ``InvalidEvidence(reason)`` unless the evidence condition holds."""
    if not condition:
        raise InvalidEvidence(reason)


def fetch_bytes(repository, endpoint, *, limit, timeout, allow_escape_sequences=False):
    """Fetch a GitHub API response as bytes under caller-supplied bounds.

    ``repository`` is an ``owner/name`` slug and ``endpoint`` is relative to its
    ``repos/{repository}/`` API route. ``limit`` is the maximum accepted response
    size in bytes. ``timeout`` is the process deadline in seconds. Enabling
    ``allow_escape_sequences`` passes GitHub CLI's binary-response option for
    archive and log downloads. Oversized responses use the
    ``provider-response-size`` reason. Launch, timeout, and nonzero-exit failures
    use ``provider-response-unavailable``.
    """
    command = ["gh", "api"]
    if allow_escape_sequences:
        command.append("--allow-escape-sequences")
    command.append(f"repos/{repository}/{endpoint}")

    try:
        with subprocess.Popen(
            command, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL
        ) as process:
            deadline = Timer(timeout, process.kill)
            deadline.start()
            try:
                data = process.stdout.read(limit + 1)
                if len(data) > limit:
                    process.kill()
                    raise InvalidEvidence("provider-response-size")
                require(process.wait() == 0, "provider-response-unavailable")
            finally:
                deadline.cancel()
    except OSError as error:
        raise InvalidEvidence("provider-response-unavailable") from error
    except subprocess.SubprocessError as error:
        raise InvalidEvidence("provider-response-unavailable") from error

    return data


def require_sha256(data, expected_digest, reason="artifact-archive-digest"):
    """Require exact SHA-256 integrity for raw hex or ``sha256:`` provider values.

    A mismatch raises ``InvalidEvidence`` with the supplied ``reason``. The
    default reason matches GitHub Actions artifact archive metadata checks.
    """
    if isinstance(expected_digest, str) and expected_digest.startswith("sha256:"):
        expected_digest = expected_digest[len("sha256:"):]
    require(sha256(data).hexdigest() == expected_digest, reason)
