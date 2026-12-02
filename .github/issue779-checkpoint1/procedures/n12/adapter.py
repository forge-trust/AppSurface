"""Fixed current-source N12 native adapter; no detached model proves execution."""
from pathlib import Path
import hashlib
import json
import types

HERE = Path(__file__).resolve().parent


def _bridge(capture_raw):
    capture = json.loads(capture_raw)
    path = HERE.parent / "n11/bridge.py"
    rel = ".github/issue779-checkpoint1/procedures/n11/bridge.py"
    raw = path.read_bytes()
    if len(raw) > 131072 or hashlib.sha256(raw).hexdigest() != capture["files"][rel]["sha256"]:
        raise ValueError("native-family-bridge-binding")
    module = types.ModuleType("c1_fixed_native_family_bridge")
    module.__file__ = str(path)
    exec(compile(raw, str(path), "exec", dont_inherit=True), module.__dict__)
    return module


def execute(context, *, deadline):
    """Use actual fixed shell/OS audit/peer prerequisites; count only N12."""
    if context["selector"] != "N12":
        raise ValueError("native-family-selector")
    capture_raw = Path(context["capture_path"]).read_bytes()
    if len(capture_raw) > 8 * 1024**2 or hashlib.sha256(capture_raw).hexdigest() != context["capture_sha256"]:
        raise ValueError("native-family-capture-binding")
    return _bridge(capture_raw).execute_case(context, deadline=deadline)


def verify_retained_evidence(context, *, deadline):
    """Re-read fixed retained leaves and repeat the original predicates; no process start."""
    capture_raw = Path(context["capture_path"]).read_bytes()
    if len(capture_raw) > 8 * 1024**2 or hashlib.sha256(capture_raw).hexdigest() != context["capture_sha256"]:
        raise ValueError("native-family-capture-binding")
    return _bridge(capture_raw).verify_packet(context, deadline=deadline)
