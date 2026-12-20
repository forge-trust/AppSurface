#!/usr/bin/env python3
"""Run the private BCL-only sealed-memory probe from an isolated prepared payload."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import secrets
import select
import shutil
import subprocess
import tempfile
import time
import uuid

import memory_fixture as boundary
from replay_environment import (STOP_BOUND_SECONDS, commit_active_marker_clear, is_successful_preparation, read_json_receipt,
                                sync_directory, verify_prepared_closure)
from worker_payload import (PURE_LIBRARY, PURE_LIBRARY_MEMBER, WORKER_DLL, contains_worker_payload,
                            open_package_snapshot, open_worker_package_pair, worker_payload_manifest)


DOTNET_ENTRYPOINT = "/usr/share/dotnet/dotnet"


def joined_readers(docker, config, root, value, check, evidence, resources, attachments, assembly):
    attachment = subprocess.Popen(docker.prefix + ["start", "--attach", "--interactive", resources[0][1]],
                                  stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
    attachments.append(attachment)
    if not config.get("workerAnchor"):
        attachment.stdin.write(json.dumps({"secret": value, "authority": "https://identity.example/realms/sample", "client": "sample-web"}))
    attachment.stdin.close()
    attachment.stdin = None
    if config.get("workerAnchor"):
        deadline = time.monotonic() + 15
        metadata_file = root / "state/client-reference.json"
        while True:
            if attachment.poll() is not None:
                raise RuntimeError("packaged worker anchor exited before metadata")
            if metadata_file.exists():
                try:
                    ready = {"stage": "anchor-ready", "descriptor": json.loads(metadata_file.read_text())}
                    break
                except json.JSONDecodeError:
                    # The anchor publishes this readiness record while the parent polls for completion.
                    pass
            time.sleep(min(0.03, boundary.remaining(deadline)))
        check("packaged-worker-bound-to-requested-run", ready["descriptor"]["RunId"] == config["runId"])
        check("packaged-worker-bound-to-requested-client", ready["descriptor"]["ClientId"] == "sample-web"
              and ready["descriptor"]["Authority"] == "https://identity.example/realms/sample")
        private = Path(config["privateInput"])
        os.chmod(private, 0o600)
        private.write_text(json.dumps({"RunId": config["runId"], "Authority": "https://identity.example/realms/sample", "ClientId": "sample-web", "ClientSecret": "rotated-" + secrets.token_urlsafe(48)}))
        os.chmod(private, 0o400)
        check("bootstrap-source-rotated-after-memory-capture", value not in private.read_text())
    else:
        if not select.select([attachment.stdout], [], [], 10)[0]:
            raise TimeoutError("anchor descriptor unavailable")
        ready_line = attachment.stdout.readline()
        check("no-secret-in-anchor-output", value not in ready_line)
        ready = json.loads(ready_line)
    expected_keys = {"runDirectory", "runId", "authority", "clientId", "memoryIdentity"} if assembly != "SealedMemoryProbe" else {"parentPid", "parentStartTicks", "fd", "inode", "run", "authority", "client"}
    keys = {key[0].lower() + key[1:] for key in ready["descriptor"]}
    check("anchor-published-only-descriptor", ready["stage"] == "anchor-ready" and keys == expected_keys)
    descriptor = json.dumps(ready["descriptor"])
    check("no-secret-in-published-reference", value not in descriptor)
    (evidence / "reference.json").write_text(descriptor + "\n")
    for role in ("worker", "web", "foreign"):
        member = dict(config, name=config["name"] + "-" + role)
        member.pop("privateInput", None)
        if role != "foreign":
            member["anchorId"] = resources[0][1]
        identifier = docker.run(*boundary.container_create_args(
            member, "/proof/code/" + assembly + ".dll", descriptor,
            entrypoint=DOTNET_ENTRYPOINT, interactive=True)).stdout.strip()
        resources.append((member, identifier))
        boundary.durable_new(root / (role + "-created.json"), {"containerId": identifier})
        item = boundary.inspect_profile(docker.inspect(identifier), member, identifier)
        check("secret-not-in-member-declaration:" + role, value not in json.dumps(item))
        # This separate synthetic oracle is test input, not an application credential channel.
        result = subprocess.run(docker.prefix + ["start", "--attach", "--interactive", identifier],
                                input=value, capture_output=True, text=True, timeout=10)
        check("secret-not-in-member-output:" + role, value not in result.stdout and value not in result.stderr)
        (evidence / (role + ".log")).write_text(result.stdout + result.stderr)
        observation = json.loads(result.stdout)
        if role == "foreign":
            check("foreign-namespace-reader-rejected", result.returncode == 20 and observation["accepted"] is False
                  and observation["failureStage"] in ("parent-identity", "seals", "file-identity"))
        else:
            check("member-read-same-sealed-capture:" + role, result.returncode == 0
                  and observation["accepted"] is True and observation["failureStage"] == "none")
        boundary.verify_stopped(docker, member, identifier, time.monotonic() + 5)
    return {"stage": "joined-readers-complete", "passed": True, "childrenStopped": True, "testCount": 2}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--prepared-root", type=Path, required=True)
    parser.add_argument("--preparation", type=Path, help="Successful preparation receipt required for --worker-anchor")
    parser.add_argument("--evidence", type=Path, required=True)
    parser.add_argument("--joined-members", action="store_true")
    parser.add_argument("--assembly", choices=("SealedMemoryProbe", boundary.MEMORY_READER_ASSEMBLY),
                        default="SealedMemoryProbe")
    parser.add_argument("--package", type=Path)
    parser.add_argument("--worker-anchor", action="store_true")
    parser.add_argument("--adapter-package", type=Path)
    injection = parser.add_mutually_exclusive_group()
    injection.add_argument("--inject-stop-observer-failure", action="store_true",
                           help="Retain active state and private input when the independent stopped observer is unavailable.")
    injection.add_argument("--inject-clear-commit-failure", action="store_true",
                           help="Retain active state after an injected failure in marker-clear commit.")
    args = parser.parse_args()
    if (args.inject_stop_observer_failure or args.inject_clear_commit_failure) and not args.worker_anchor:
        parser.error("injected worker-anchor controls require --worker-anchor")
    if args.worker_anchor and args.preparation is None:
        parser.error("--worker-anchor requires --preparation")
    if args.preparation is not None and not args.worker_anchor:
        parser.error("--preparation requires --worker-anchor")
    execution_started = time.monotonic()
    os.umask(0o077)
    prepared = args.prepared_root.resolve()
    if (prepared.parent != boundary.MEMORY_FIXTURE_ROOT_PARENT or not prepared.name.startswith("i888-memory-")
            or prepared.stat().st_uid != os.getuid()):
        raise ValueError("unqualified private fixture root")
    source_folder = "sealed-memory-probe" if args.assembly == "SealedMemoryProbe" else "memory-library-probe"
    probe_source_path = source_folder + "/Program.cs"
    expected_probe_source = (Path(__file__).parent / probe_source_path).read_bytes()
    expected_probe_source_sha256 = hashlib.sha256(expected_probe_source).hexdigest()
    root = Path(tempfile.mkdtemp(
        prefix=boundary.MEMORY_FIXTURE_RUN_PREFIX, dir=boundary.MEMORY_FIXTURE_ROOT_PARENT,
    )).resolve()
    shutil.copytree(prepared / "code", root / "code")
    for name in ("state", "empty-nuget"):
        (root / name).mkdir(mode=0o700)
    args.evidence.mkdir(parents=True, exist_ok=False)
    docker = boundary.Docker()
    run_id = uuid.uuid4().hex
    config = {"root": str(root), "runId": run_id, "name": boundary.MEMORY_FIXTURE_CONTAINER_PREFIX + run_id,
              "scenario": "memory", "daemonId": docker.daemon(), "imageId": docker.inspect(boundary.SDK)["Id"]}
    checks = []
    identifier = None
    fault = None
    stop_seconds = None
    summary = None
    resources = []
    attachments = []
    observer_result = None
    retained_at_observer_failure = None
    package_sha256 = None
    adapter_package_sha256 = None
    preparation = None
    value = secrets.token_urlsafe(48)
    if args.worker_anchor:
        if not args.joined_members or args.adapter_package is None or args.assembly != boundary.MEMORY_READER_ASSEMBLY:
            raise ValueError("packaged anchor proof requires joined members and exact adapter package")
        private = root / "private-input.json"
        boundary.durable_new(private, {"RunId": run_id, "Authority": "https://identity.example/realms/sample", "ClientId": "sample-web", "ClientSecret": value})
        os.chmod(private, 0o400)
        config["privateInput"] = str(private)
        config["workerAnchor"] = True

    def record_pure_digest(digest: str) -> None:
        nonlocal package_sha256
        package_sha256 = digest

    def check(name, condition):
        checks.append({"name": name, "passed": bool(condition)})
        if not condition:
            raise AssertionError(name)

    with boundary.held_lock(root) as owner_lock:
        owner_lock_identity = boundary.owner_lock_identity(root, owner_lock)
        active = root / "active.json"
        marker = {"ownerId": run_id, "daemonId": config["daemonId"], "name": config["name"]}
        marker_bytes = boundary.durable_new(active, marker)
        try:
            check("empty-cache-before-execution", not any((root / "empty-nuget").iterdir()))
            probe_source = (prepared / "source/Program.cs").read_bytes()
            check("compiled-probe-source-current", probe_source == expected_probe_source)
            code = root / "code"
            if args.worker_anchor:
                preparation = read_json_receipt(args.preparation)
                prepared_inputs = preparation.value
                check("successful-preparation-for-exact-root", is_successful_preparation(prepared_inputs)
                      and prepared_inputs.get("kind") == "extracted-worker-anchor-preparation"
                      and prepared_inputs.get("preparedRoot") == str(prepared))
                check("probe-source-matches-preparation",
                      hashlib.sha256(probe_source).hexdigest() == prepared_inputs.get("probeSourceSha256"))
                runtime_manifest = verify_prepared_closure(code, prepared_inputs["runtimePayload"])
                boundary.require_memory_reader_payload(code)
                check("runtime-payload-matches-preparation", True)
            dependencies = json.loads((code / (args.assembly + ".deps.json")).read_text())["libraries"]
            check("payload-has-no-Aspire-dependencies", not any("Aspire" in name for name in dependencies))
            if args.assembly == "SealedMemoryProbe":
                check("payload-has-no-package-dependencies", set(dependencies) == {"SealedMemoryProbe/1.0.0"})
            else:
                if args.package is None:
                    raise ValueError("extracted-library proof requires the exact package")
                if args.worker_anchor:
                    with open_worker_package_pair(args.package, args.adapter_package,
                                                  record_pure_digest=record_pure_digest) as pair:
                        adapter_package_sha256 = pair.adapter_sha256
                        _, closure = pair.read_payload()
                    worker_manifest = worker_payload_manifest(closure)
                    check("reader-is-extracted-package-byte-for-byte",
                          runtime_manifest.get(PURE_LIBRARY) == worker_manifest[PURE_LIBRARY])
                    check("complete-worker-payload-is-extracted-candidate",
                          contains_worker_payload(runtime_manifest, worker_manifest))
                    check("archive-digests-match-preparation",
                          package_sha256 == prepared_inputs.get("packageSha256")
                          and adapter_package_sha256 == prepared_inputs.get("adapterPackageSha256"))
                else:
                    with open_package_snapshot(args.package) as (package, package_sha256):
                        expected = package.read(PURE_LIBRARY_MEMBER)
                    check("reader-is-extracted-package-byte-for-byte", (code / PURE_LIBRARY).read_bytes() == expected)
            arguments = ["/proof/code/" + args.assembly + ".dll"] + (["anchor"] if args.joined_members else [])
            if args.worker_anchor:
                arguments = [f"/proof/code/{WORKER_DLL}",
                             "--appsurface-keycloak-memory-anchor", "/run/appsurface/client-input.json", "/proof/state/client-reference.json"]
            identifier = docker.run(*boundary.container_create_args(
                config, *arguments, entrypoint=DOTNET_ENTRYPOINT, interactive=True)).stdout.strip()
            resources.append((config, identifier))
            boundary.durable_new(root / "created.json", {"containerId": identifier})
            item = boundary.inspect_profile(docker.inspect(identifier), config, identifier)
            check("secret-not-in-container-declaration", value not in json.dumps(item))
            if args.joined_members:
                summary = joined_readers(docker, config, root, value, check, args.evidence, resources, attachments, args.assembly)
            else:
                result = subprocess.run(docker.prefix + ["start", "--attach", "--interactive", identifier],
                                    input=json.dumps({"secret": value, "authority": "https://identity.example/realms/sample", "client": "sample-web"}),
                                    capture_output=True, text=True, timeout=25)
                check("secret-not-in-runtime-output", value not in result.stdout and value not in result.stderr)
                (args.evidence / "runtime.log").write_text(result.stdout + result.stderr)
                summary = json.loads(result.stdout)
                check("sealed-memory-probe-exits-zero", result.returncode == 0)
                check("worker-web-and-adversarial-reader-checks", summary["passed"] and summary["childrenStopped"] and summary["testCount"] >= 15)
        except Exception as error:
            fault = type(error).__name__ + ": " + str(error)[:160]
        finally:
            if identifier is not None:
                start = time.monotonic()
                deadline = start + STOP_BOUND_SECONDS

                def require_unchanged_owner():
                    boundary.require_unchanged_owner(root, owner_lock, owner_lock_identity, marker_bytes, deadline)

                try:
                    boundary.stop_owned(docker, config, identifier, deadline)
                    for attachment in attachments:
                        attachment.wait(timeout=boundary.remaining(deadline, 5))
                        stdout, stderr = attachment.communicate(timeout=boundary.remaining(deadline))
                        check("secret-not-in-anchor-runtime-output", value not in stdout and value not in stderr)
                        (args.evidence / "anchor.log").write_text(stdout + stderr)
                    boundary.verify_stopped(docker, config, identifier, deadline)
                    for member, member_id in reversed(resources[1:]):
                        boundary.stop_owned(docker, member, member_id, deadline)
                    for member, member_id in resources[1:]:
                        boundary.verify_stopped(docker, member, member_id, deadline)
                    check("active-remains-through-independent-stop-check", active.exists())
                    check("all-container-readers-stopped", docker.inspect(identifier, deadline)["State"]["Pid"] == 0)
                    check("empty-cache-after-execution", not any((root / "empty-nuget").iterdir()))
                    check("exact-marker-owner-before-clear",
                          active.read_bytes() == marker_bytes and marker["daemonId"] == docker.daemon(deadline))
                    boundary.require_owner_lock(root, owner_lock, owner_lock_identity)
                    observation = root / "stopped-observation.json"
                    boundary.durable_new(observation, {"config": config, "resources": resources,
                                                       "ownerLockIdentity": owner_lock_identity,
                                                       "injectObserverFailure": args.inject_stop_observer_failure})
                    observed = boundary.run_stopped_observer(observation, deadline)
                    boundary.require_owner_lock(root, owner_lock, owner_lock_identity)
                    if args.inject_stop_observer_failure:
                        observer_result = {**json.loads(observed.stdout), "exitCode": observed.returncode}
                        check("exact-injected-observer-failure",
                              observer_result == boundary.INJECTED_STOP_OBSERVER_RESULT)
                        retained_at_observer_failure = {
                            "active": active.read_bytes() == marker_bytes,
                            "privateInput": Path(config["privateInput"]).is_file()}
                        check("active-and-private-input-retained-at-observer-failure", all(retained_at_observer_failure.values()))
                        boundary.durable_new(args.evidence / "observer-failure.json", {
                            "observer": observer_result, "retained": retained_at_observer_failure})
                    check("independent-stop-before-clean", observed.returncode == 0)
                    preclean = boundary.read_stopped_observation(
                        observed, (identifier for _, identifier in resources), owner_lock_identity)
                    check("lease-and-active-held-in-independent-observer", preclean is not None)
                    boundary.durable_new(args.evidence / "preclean.json", preclean)
                    for member, member_id in reversed(resources):
                        require_unchanged_owner()
                        docker.run("rm", member_id, deadline=deadline)
                        remaining_ids = boundary.container_ids_by_exact_name(docker, member["name"], deadline=deadline)
                        check("exact-container-removed-before-clear:" + member["name"].removeprefix(config["name"]), not remaining_ids)
                    if config.get("privateInput"):
                        require_unchanged_owner()
                        Path(config["privateInput"]).unlink()
                        sync_directory(root)
                        check("private-input-removed-after-stopped-observation", not Path(config["privateInput"]).exists())
                    injected_failure = TimeoutError("injected clear commit expiry") if args.inject_clear_commit_failure else None
                    boundary.require_owner_lock(root, owner_lock, owner_lock_identity)
                    completed = commit_active_marker_clear(
                        active, marker, deadline, expected_bytes=marker_bytes, injected_failure=injected_failure)
                    stop_seconds = completed - start
                    check("whole-stop-clean-bound", completed < deadline)
                except Exception as error:
                    fault = fault or type(error).__name__ + ": " + str(error)[:160]
                finally:
                    # SIGKILL only these locally created Docker attachment clients; it does not authorize an
                    # unverified container stop. Preserve active state when stop observation was unavailable.
                    for attachment in attachments:
                        if attachment.poll() is None:
                            try:
                                attachment.kill()
                            except ProcessLookupError:
                                # The child exited before kill(); communicate below still joins and reaps it.
                                pass
                            try:
                                attachment.communicate(timeout=boundary.remaining(deadline, 2))
                            except (subprocess.TimeoutExpired, TimeoutError):
                                try:
                                    attachment.wait(timeout=boundary.remaining(deadline, 1))
                                except (subprocess.TimeoutExpired, TimeoutError):
                                    fault = fault or "AttachmentReapUnavailable"
                    if fault is not None:
                        stop_seconds = time.monotonic() - start
    source_paths = ["run-sealed-memory.py", "memory_fixture.py", "replay_environment.py",
                    "worker_payload.py"]
    if args.assembly != "SealedMemoryProbe":
        source_paths += ["../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/KeycloakClientCredentialMemoryCapture.cs",
                         "../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/KeycloakClientCredentialReference.cs"]
    if args.worker_anchor:
        source_paths += ["../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/realm-ready/Program.cs",
                         "../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/realm-ready/AppSurfaceKeycloakAnchorCommand.cs",
                         "../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/realm-ready/AppSurfaceKeycloakWorkerInputs.cs",
                         "../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/realm-ready/AppSurfaceKeycloakVolumeCommands.cs",
                         "../../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/realm-ready/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.RealmReadyWorker.csproj"]
    sources = {name: hashlib.sha256((Path(__file__).parent / name).read_bytes()).hexdigest() for name in source_paths}
    sources[probe_source_path] = expected_probe_source_sha256
    receipt = {"schema": 1, "kind": "private-linux-sealed-memory-primitive", "joinedMembers": args.joined_members,
               "workerAnchor": args.worker_anchor, "passed": fault is None, "fault": fault,
               "injectedStopObserverFailure": args.inject_stop_observer_failure, "runtimeRoot": str(root),
               "injectedClearCommitFailure": args.inject_clear_commit_failure,
               "observerResult": observer_result, "retainedAtObserverFailure": retained_at_observer_failure,
               "ownerLockIdentity": owner_lock_identity,
               "activeMarkerRetained": (root / "active.json").exists(),
               "assertions": checks, "probe": summary, "image": boundary.SDK, "imageId": config["imageId"],
               "daemonId": config["daemonId"], "stopSeconds": stop_seconds, "containerId": identifier,
               "executionSeconds": time.monotonic() - execution_started,
               "packageSha256": package_sha256,
               "adapterPackageSha256": adapter_package_sha256,
               "preparationSha256": preparation.sha256 if preparation is not None else None,
               "sourceHashes": sources, "noClaim": ["public API/platform acceptance", "actual OIDC exchange", "production credential store", "secure memory erasure"]
               + ([] if args.joined_members else ["cross-container reader access"])}
    boundary.durable_new(args.evidence / "receipt.json", receipt)
    if fault is None:
        shutil.rmtree(root)
    print(json.dumps({"passed": receipt["passed"], "fault": fault, "checks": len(checks), "stopSeconds": stop_seconds}))
    return 0 if fault is None else 1


if __name__ == "__main__":
    raise SystemExit(main())
