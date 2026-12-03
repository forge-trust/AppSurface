"""Parse the study's identity-bound timing observations."""

from pathlib import Path
import math
import re


EXPECTED_MARKER_IDS = frozenset(
    {
        "planner.plan.resolve",
        "planner.plan.write",
        "planner.run.resolve",
        "planner.run.write",
        "planner.run.replan",
        "planner.verify.resolve",
        "planner.verify.replan",
        "manifest.run.build",
        "manifest.run.write",
    }
)

MARKER_PATTERN = re.compile(r"^ASEVD_STUDY ([a-z][a-z0-9.]*) (\S+)$")


def read_phase_totals(path):
    """Return planner and manifest milliseconds after validating all nine marker identities."""
    durations = {}
    for line_number, line in enumerate(Path(path).read_text(encoding="utf-8").splitlines(), start=1):
        if not line.startswith("ASEVD_STUDY"):
            continue

        match = MARKER_PATTERN.fullmatch(line)
        if match is None:
            raise ValueError(f"malformed study timing marker on line {line_number}")

        marker_id, raw_duration = match.groups()
        if marker_id not in EXPECTED_MARKER_IDS:
            raise ValueError(f"unknown study timing marker on line {line_number}: {marker_id}")
        if marker_id in durations:
            raise ValueError(f"duplicate study timing marker on line {line_number}: {marker_id}")

        try:
            duration = float(raw_duration)
        except ValueError as error:
            raise ValueError(f"invalid study timing duration on line {line_number}") from error
        if not math.isfinite(duration) or duration < 0:
            raise ValueError(f"invalid study timing duration on line {line_number}")
        durations[marker_id] = duration

    missing = EXPECTED_MARKER_IDS.difference(durations)
    if missing:
        raise ValueError("missing study timing markers: " + ", ".join(sorted(missing)))

    totals = {
        "planner": sum(duration for marker_id, duration in durations.items() if marker_id.startswith("planner.")),
        "manifest": sum(duration for marker_id, duration in durations.items() if marker_id.startswith("manifest.")),
    }
    # With nonnegative durations, a finite combined total also bounds both phases.
    if not math.isfinite(totals["planner"] + totals["manifest"]):
        raise ValueError("non-finite study timing total")
    return totals
