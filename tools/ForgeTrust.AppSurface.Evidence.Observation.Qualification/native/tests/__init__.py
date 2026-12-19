"""Resolve the native harness and checkout once for portable tests."""

from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
REPOSITORY = ROOT.parents[2]
