"""Materialize the shell files used by portable fixture tests."""

import hashlib
import importlib.util
from pathlib import Path


ROOT = Path(__file__).resolve().parent
MATERIALIZER = "procedures/fixture_source.py"
COMMAND_RECEIPTS = "procedures/command_receipts.py"
spec = importlib.util.spec_from_file_location("c1_fixture_test_materializer", ROOT / MATERIALIZER)
fixture_source = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fixture_source)

SCRIPTS = {ROOT / rel.removesuffix(".in"): case for case, rel in fixture_source.TEMPLATES.items()
           if case not in fixture_source.INDEXED}
SCRIPTS.update({ROOT / f"procedures/slot/checkpoint-{case.lower()}.sh": case
                for case in fixture_source.INDEXED})


def fixture_inputs(case):
    """Record the renderer's source reads for a detached capture."""
    inputs = [MATERIALIZER]

    def read_source(rel):
        inputs.append(rel)
        return (ROOT / rel).read_bytes()

    fixture_source.materialize(case, read_source)
    return tuple(inputs)


def command_receipt_capture():
    """Capture the real command-receipt module for detached bridge tests."""
    path = ROOT / COMMAND_RECEIPTS
    relative = path.relative_to(ROOT.parents[1]).as_posix()
    return {"files": {relative: {"sha256": hashlib.sha256(path.read_bytes()).hexdigest()}}}


def read_fixture_text(path):
    """Read a logical checkpoint through the same renderer as native dispatch."""
    path = Path(path).resolve()
    case = SCRIPTS.get(path)
    if case is None:
        return path.read_text()
    return fixture_source.materialize(case, lambda rel: (ROOT / rel).read_bytes()).decode("utf-8")
