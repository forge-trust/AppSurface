"""Race two installed CLI processes and cancel the owner after discovery."""

import os
import pathlib
import signal
import subprocess
import sys
import time


def interrupt(state, command):
    """Run only the fixture's installed CLI. Never signal a PID from disk."""
    ready = state / "discovered"
    published = state / "result.pin"
    if not published.is_file() or ready.exists():
        raise RuntimeError("Expected a fresh interruption control with a published result")
    child_env = dict(os.environ, APPSURFACE_FIXTURE_INTERRUPT="1")
    with (state / "owner.log").open("xb") as log:
        owner = subprocess.Popen(command, env=child_env, stdout=log,
                                 stderr=subprocess.STDOUT, start_new_session=True)
        try:
            deadline = time.monotonic() + 900
            while not ready.exists():
                if owner.poll() is not None or time.monotonic() >= deadline:
                    raise RuntimeError("Owner did not reach the discovery handoff")
                time.sleep(0.05)
            if published.exists():
                raise RuntimeError("Previous result still published during retry")
            contender = subprocess.run(command, capture_output=True, timeout=12)
            if contender.returncode != 1 or b"ASEVD223: Protected test build rejected (worker state)" not in contender.stderr:
                raise RuntimeError("Competing launch failed to reject the occupied worker")
            if owner.poll() is not None or (state / "barrier-expired").exists():
                raise RuntimeError("Owner lost the handoff before cancellation")
        finally:
            if owner.poll() is None:
                owner.send_signal(signal.SIGINT)
            try:
                owner.wait(timeout=60)
            except subprocess.TimeoutExpired:
                owner.kill()
                owner.wait(timeout=5)
                raise
        if owner.returncode == 0:
            raise RuntimeError("Interrupted owner returned success")
    if published.exists() or (state / "active-container").exists() or (state / "barrier-expired").exists():
        raise RuntimeError("Cancellation left a result, an unconfirmed teardown or an expired barrier")
    if (state / "commands").read_text().splitlines() != ["restore", "build", "discover", "run", "discover"]:
        raise RuntimeError("Unexpected build or test execution during the interrupted retry")
    print("Competing launch rejected and owner cancelled after discovery")


if __name__ == "__main__":
    interrupt(pathlib.Path(os.environ["APPSURFACE_TEST_STATE"]), sys.argv[1:])
