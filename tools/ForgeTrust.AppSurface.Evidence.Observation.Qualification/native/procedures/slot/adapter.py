"""Run the fixed baseline or a private allocation case under the same C# owner."""

from pathlib import Path
import hashlib
import json
import types


HERE = Path(__file__).resolve().parent
MAX_CAPTURE = 8 * 1024**2
MAX_BRIDGE = 131072


def bridge(capture_raw, *, read, deadline):
    """Load the fixed captured bridge after the dispatcher's source verification."""
    capture = json.loads(capture_raw)
    path = HERE / "bridge.py"
    raw = read(path, MAX_BRIDGE, deadline=deadline)
    if hashlib.sha256(raw).hexdigest() != capture["files"][
        "tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/procedures/slot/bridge.py"]["sha256"]:
        raise ValueError("slot-bridge-binding")
    module = types.ModuleType("c1_fixed_slot_bridge")
    module.__file__ = str(path)
    exec(compile(raw, str(path), "exec", dont_inherit=True), module.__dict__)
    return module


def capture_bytes(context, *, read, deadline):
    """Read and bind the current capture through the dispatcher's bounded reader."""
    raw = read(context["capture_path"], MAX_CAPTURE, deadline=deadline)
    if hashlib.sha256(raw).hexdigest() != context["capture_sha256"]:
        raise ValueError("slot-capture-binding")
    return raw


def execute(context, *, read, deadline):
    """Run the original fixed slot procedure and validate its retained bytes."""
    raw = capture_bytes(context, read=read, deadline=deadline)
    return bridge(raw, read=read, deadline=deadline).execute_case(context, deadline=deadline)


def verify_retained_evidence(context, *, read, deadline):
    """Re-read actual files and original data predicates without starting work."""
    raw = capture_bytes(context, read=read, deadline=deadline)
    return bridge(raw, read=read, deadline=deadline).verify_packet(context, deadline=deadline)
