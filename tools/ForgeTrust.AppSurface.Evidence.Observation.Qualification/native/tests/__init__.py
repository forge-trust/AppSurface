"""Resolve the native harness and checkout once for portable tests."""

import importlib.util
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
REPOSITORY = ROOT.parents[2]


def load_script(filename):
    """Load a hyphenated entrypoint as a fresh test module without invoking its CLI."""
    path = ROOT / filename
    spec = importlib.util.spec_from_file_location(path.stem.replace("-", "_"), path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module
