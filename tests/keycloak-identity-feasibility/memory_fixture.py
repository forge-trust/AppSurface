"""Shared, testable primitives for the private memory and boundary fixtures."""

import argparse
import fcntl
import json
import os
from pathlib import Path
import subprocess
import sys
import time
import uuid

from replay_environment import FIXTURE_SDK_IMAGE as SDK
from replay_environment import docker_endpoint, is_stopped_container_state, is_stopped_process_census

LABEL = "issue888-supervised"
STOP_LIMIT = 30.0
MEMORY_FIXTURE_ROOT_PARENT = Path("/private/tmp")
MEMORY_READER_ASSEMBLY = "ForgeTrust.AppSurface.Auth.Keycloak.Tests"
INJECTED_STOP_OBSERVER_EXIT_CODE = 75
INJECTED_STOP_OBSERVER_OUTPUT = {
    "code": "InjectedStoppedObservationUnavailable",
    "leaseHeld": True,
    "activeHeld": True,
}
INJECTED_STOP_OBSERVER_RESULT = {
    "exitCode": INJECTED_STOP_OBSERVER_EXIT_CODE,
    **INJECTED_STOP_OBSERVER_OUTPUT,
}


def require_memory_reader_payload(root: Path) -> None:
    """Require the framework-dependent reader's entry-point files."""
    entrypoint_files = (root / (MEMORY_READER_ASSEMBLY + suffix)
                        for suffix in (".dll", ".deps.json", ".runtimeconfig.json"))
    missing = [path.name for path in entrypoint_files if path.is_symlink() or not path.is_file()]
    if missing:
        raise ValueError("memory reader is missing entry-point files: " + ", ".join(missing))


def durable_new(path, value):
    temporary = path.with_name(path.name + "." + uuid.uuid4().hex + ".tmp")
    try:
        with temporary.open("x", encoding="utf-8") as stream:
            json.dump(value, stream, sort_keys=True)
            stream.flush()
            os.fsync(stream.fileno())
        os.link(temporary, path)
        temporary.unlink()
        sync_directory(path.parent)
    finally:
        temporary.unlink(missing_ok=True)


def sync_directory(path):
    descriptor = os.open(path, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(descriptor)
    finally:
        os.close(descriptor)


def remaining(deadline, maximum=8):
    value = min(maximum, deadline - time.monotonic())
    if value <= 0:
        raise TimeoutError("shared stop deadline exhausted")
    return value


def commit_active_marker_clear(path: Path, expected: dict, deadline: float, *, injected_failure=None) -> float:
    """Under the held lease after stop proof, commit the clear and return its monotonic completion time."""
    if json.loads(path.read_bytes()) != expected:
        raise RuntimeError("active record changed")
    remaining(deadline)
    path.unlink()
    try:
        sync_directory(path.parent)
        if injected_failure is not None:
            raise injected_failure
        completed = time.monotonic()
        if completed >= deadline:
            raise TimeoutError("shared stop deadline exhausted")
        return completed
    except BaseException:
        durable_new(path, expected)
        raise


def run_stopped_observer(path: Path, deadline: float):
    """Run the independent stopped observer within the caller's existing deadline."""
    command = [sys.executable, "-E", "-s", "-B", str(Path(__file__).resolve()), str(path), str(deadline)]
    return subprocess.run(command, capture_output=True, text=True, timeout=remaining(deadline, 15))


def read_stopped_observation(result, expected_ids):
    """Return the independent stop proof when it covers each expected container exactly once."""
    if result.returncode != 0:
        return None
    try:
        observation = json.loads(result.stdout)
    except json.JSONDecodeError:
        return None
    if not isinstance(observation, dict) or any(
        observation.get(key) is not True for key in ("independentProcess", "leaseHeld", "activeHeld")
    ):
        return None

    expected = tuple(expected_ids)
    states = observation.get("states")
    if not isinstance(states, list) or len(states) != len(expected):
        return None
    observed_ids = set()
    for state in states:
        if not isinstance(state, dict):
            return None
        identifier = state.get("containerId")
        pid = state.get("pid")
        if (not isinstance(identifier, str) or identifier in observed_ids
                or type(pid) is not int or pid != 0 or state.get("status") not in ("created", "exited")):
            return None
        observed_ids.add(identifier)
    return observation if observed_ids == set(expected) else None


class Docker:
    def __init__(self, endpoint=None):
        self.endpoint = docker_endpoint(endpoint)
        self.prefix = ["docker", "--host", self.endpoint]

    def run(self, *arguments, deadline=None, allowed=(0,)):
        timeout = remaining(deadline) if deadline is not None else 10
        result = subprocess.run(self.prefix + list(arguments), stdin=subprocess.DEVNULL,
                                capture_output=True, text=True, timeout=timeout)
        if result.returncode not in allowed:
            raise RuntimeError("Docker operation unavailable: " + arguments[0])
        if len(result.stdout) > 1024 * 1024 or len(result.stderr) > 1024 * 1024:
            raise RuntimeError("Docker response exceeds bound")
        return result

    def daemon(self, deadline=None):
        return self.run("info", "--format", "{{.ID}}", deadline=deadline).stdout.strip()

    def inspect(self, name, deadline=None):
        return json.loads(self.run("inspect", name, deadline=deadline).stdout)[0]


def container_create_args(config: dict, *arguments: str, entrypoint: str, interactive: bool) -> list[str]:
    """Declare the shared fixture profile with the caller's entrypoint and stdin mode."""
    root = Path(config["root"])
    command = ["create", "--name", config["name"], "--label", "appsurface.feasibility=" + LABEL,
               "--label", "appsurface.run=" + config["runId"], "--network", "none", "--ipc", "private",
               "--read-only", "--restart", "no", "--cap-drop", "ALL",
               "--security-opt", "no-new-privileges", "--user", str(os.getuid()) + ":" + str(os.getgid()),
               "--pids-limit", "64", "--memory", "256m", "--tmpfs", "/tmp:rw,mode=1777,size=16m",
               "--env", "NUGET_PACKAGES=/nuget", "--env", "HOME=/tmp/home",
               "--mount", f"type=bind,source={root / 'code'},target=/proof/code,readonly",
               "--mount", f"type=bind,source={root / 'state'},target=/proof/state",
               "--mount", f"type=bind,source={root / 'empty-nuget'},target=/nuget,readonly"]
    if interactive:
        command.append("--interactive")
    anchor = config.get("anchorId")
    if anchor is None:
        command.append("--init")
    else:
        command.extend(["--pid", "container:" + anchor])
    private_input = config.get("privateInput")
    if private_input is not None:
        command.extend(["--mount", f"type=bind,source={private_input},target=/run/appsurface/client-input.json,readonly"])
    return [*command, "--entrypoint", entrypoint, SDK, *arguments]


def inspect_profile(item, config, identifier=None):
    host = item["HostConfig"]
    mounts = item["Mounts"]
    expected = {
        "/proof/code": (str(Path(config["root"]) / "code"), False),
        "/proof/state": (str(Path(config["root"]) / "state"), True),
        "/nuget": (str(Path(config["root"]) / "empty-nuget"), False),
    }
    if config.get("privateInput") is not None:
        if config["privateInput"] != str(Path(config["root"]) / "private-input.json"):
            raise RuntimeError("unqualified private input mount")
        expected["/run/appsurface/client-input.json"] = (config["privateInput"], False)
    anchor = config.get("anchorId")
    if anchor is not None and (len(anchor) != 64 or any(c not in "0123456789abcdef" for c in anchor)):
        raise RuntimeError("invalid namespace anchor")
    pid_mode_matches = host["PidMode"] == "container:" + anchor if anchor else host["PidMode"] in ("", "private")
    if (item["Name"] != "/" + config["name"] or identifier is not None and item["Id"] != identifier
            or item["Config"]["Labels"].get("appsurface.run") != config["runId"]
            or item["Config"]["Labels"].get("appsurface.feasibility") != LABEL
            or item["Image"] != config["imageId"] or item["Config"]["Image"] != SDK
            or host["Privileged"] or not pid_mode_matches
            or host["IpcMode"] not in ("private", "none") or host["NetworkMode"] != "none"
            or not host["ReadonlyRootfs"] or host["RestartPolicy"]["Name"] != "no"
            or host["AutoRemove"] or bool(host.get("Init")) != (anchor is None) or host["CapAdd"]
            or {value.upper() for value in host["CapDrop"] or []} != {"ALL"}
            or set(host["SecurityOpt"] or []) != {"no-new-privileges"}
            or host["PidsLimit"] != 64 or host["Memory"] != 256 * 1024 * 1024
            or host["Tmpfs"] != {"/tmp": "rw,mode=1777,size=16m"}
            or host["Devices"] or host.get("DeviceRequests")
            or item["Config"]["User"] != str(os.getuid()) + ":" + str(os.getgid())
            or len(mounts) != len(expected)):
        raise RuntimeError("container profile changed")
    for mount in mounts:
        if mount["Type"] != "bind" or (mount["Source"], mount["RW"]) != expected.get(mount["Destination"]):
            raise RuntimeError("unexpected mount")
    return item


def held_lock(root):
    stream = (root / "owner.lock").open("a+b")
    os.chmod(root / "owner.lock", 0o600)
    fcntl.flock(stream, fcntl.LOCK_EX | fcntl.LOCK_NB)
    return stream


def verify_stopped(docker, config, identifier, deadline):
    if docker.daemon(deadline) != config["daemonId"]:
        raise RuntimeError("daemon changed")
    by_name = docker.run("ps", "-aq", "--no-trunc", "--filter", "name=^/" + config["name"] + "$", deadline=deadline).stdout.strip()
    if by_name != identifier:
        raise RuntimeError("container name incarnation unavailable")
    item = inspect_profile(docker.inspect(identifier, deadline), config, identifier)
    if not is_stopped_container_state(item["State"]):
        raise RuntimeError("boundary still live or uncertain")
    census = docker.run("top", identifier, deadline=deadline, allowed=(0, 1))
    if not is_stopped_process_census(census):
        raise RuntimeError("stopped process census unavailable")
    return item


def stop_owned(docker, config, identifier, deadline):
    if docker.daemon(deadline) != config["daemonId"]:
        raise RuntimeError("daemon changed")
    item = inspect_profile(docker.inspect(identifier, deadline), config, identifier)
    if item["State"]["Running"]:
        docker.run("stop", "--time", "1", identifier, deadline=deadline)
    return verify_stopped(docker, config, identifier, deadline)


def observe_stop(path: Path, deadline: float) -> int:
    """Verify exact stopped resources from a process outside the owner's lease."""
    observation = json.loads(path.read_text())
    config = observation["config"]
    root = Path(config["root"])
    if (root.parent != MEMORY_FIXTURE_ROOT_PARENT or not root.name.startswith("i888-memory-run-")
            or root.stat().st_uid != os.getuid()):
        raise ValueError("unqualified observation root")
    docker = Docker()
    with (root / "owner.lock").open("a+b") as contender:
        try:
            fcntl.flock(contender, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            pass
        else:
            raise RuntimeError("owner lease was released before stopped observation")
    expected = {"ownerId": config["runId"], "daemonId": config["daemonId"], "name": config["name"]}
    if json.loads((root / "active.json").read_text()) != expected:
        raise RuntimeError("active owner changed before stopped observation")
    if observation.get("injectObserverFailure"):
        print(json.dumps(INJECTED_STOP_OBSERVER_OUTPUT))
        return INJECTED_STOP_OBSERVER_EXIT_CODE
    states = []
    for member, identifier in observation["resources"]:
        item = verify_stopped(docker, member, identifier, deadline)
        states.append({"containerId": identifier, "status": item["State"]["Status"], "pid": item["State"]["Pid"]})
    if json.loads((root / "active.json").read_text()) != expected:
        raise RuntimeError("active owner changed during stopped observation")
    remaining(deadline)
    print(json.dumps({"independentProcess": True, "leaseHeld": True, "activeHeld": True, "states": states}))
    return 0


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=observe_stop.__doc__)
    parser.add_argument("observation", type=Path)
    parser.add_argument("deadline", type=float)
    options = parser.parse_args()
    raise SystemExit(observe_stop(options.observation, options.deadline))
