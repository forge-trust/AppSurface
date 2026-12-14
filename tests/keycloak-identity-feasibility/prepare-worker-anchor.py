#!/usr/bin/env python3
"""Prepare a portable reader and complete worker closure from two local candidate packages.

Restore has cleared feeds and fresh private package, HTTP and scratch directories. The generated
project lives outside every checkout and has one assembly reference to the extracted pure DLL.
This prepares a private fixture; it neither publishes packages nor starts a runtime container.
"""

import argparse
import json
import os
from pathlib import Path
import tempfile

from memory_fixture import MEMORY_READER_ASSEMBLY, require_memory_reader_payload
from replay_environment import (SDK_VERSION, dotnet_host, prepared_file_manifest, run_offline_build,
                                stage_and_verify_sdk_pin, stage_source_file)
from worker_payload import (PURE_LIBRARY, contains_worker_payload, open_worker_package_pair,
                            stage_payload_file, verify_staged_worker_payload, worker_payload_manifest,
                            write_worker_payload)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package", type=Path, required=True)
    parser.add_argument("--adapter-package", type=Path, required=True)
    parser.add_argument("--evidence", type=Path, required=True)
    parser.add_argument("--sdk", type=Path, required=True)
    args = parser.parse_args()
    os.umask(0o077)
    repo = Path(__file__).resolve().parents[2]
    sdk_pin_bytes = (repo / "global.json").read_bytes()
    args.evidence.mkdir(parents=True, exist_ok=False)
    root = Path(tempfile.mkdtemp(prefix="i888-memory-worker-", dir="/private/tmp")).resolve()
    for name in ("source", "extracted", "code", "fixture-publish"):
        (root / name).mkdir(mode=0o700)
    source = Path(__file__).with_name("memory-library-probe") / "Program.cs"
    probe_source_sha256 = stage_source_file(source, root / "source/Program.cs")
    with open_worker_package_pair(args.package, args.adapter_package) as pair:
        pure, closure = pair.read_payload()
    (root / "extracted" / PURE_LIBRARY).write_bytes(pure)
    write_worker_payload(root / "code", closure)
    verify_staged_worker_payload(root / "code", closure)
    project = root / "source/MemoryLibraryProbe.csproj"
    project.write_text(f'''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
    <AssemblyName>{MEMORY_READER_ASSEMBLY}</AssemblyName>
    <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
    <IsPackable>false</IsPackable><UseAppHost>false</UseAppHost>
  </PropertyGroup>
  <ItemGroup><Reference Include="ForgeTrust.AppSurface.Auth.Keycloak">
    <HintPath>../extracted/ForgeTrust.AppSurface.Auth.Keycloak.dll</HintPath>
  </Reference></ItemGroup>
</Project>
''')
    dotnet = dotnet_host(args.sdk)
    stage_and_verify_sdk_pin(dotnet, root, sdk_pin_bytes, required_version=SDK_VERSION)
    publish = root / "fixture-publish"
    publish_log = args.evidence / "1.log"
    result = run_offline_build(dotnet, project, cache_root=root, publish_to=publish,
                               restore_log=args.evidence / "0.log", output_log=publish_log)
    outcomes = [{"command": step.command, "exitCode": step.exit_code, "seconds": step.seconds}
                for step in result.commands]
    verification_failure = result.verification_failure
    success = result.failed_stage is None
    if success:
        try:
            require_memory_reader_payload(publish)
        except ValueError as error:
            verification_failure = "verify-reader-publish"
            with publish_log.open("a") as log:
                log.write(f"\n{verification_failure} failed: {error}\n")
            success = False
    if success:
        for path in publish.rglob("*"):
            if path.is_file():
                stage_payload_file(root / "code", path.relative_to(publish).as_posix(), path.read_bytes(),
                                   conflict_message="fixture output would replace candidate bytes")
    worker_manifest = worker_payload_manifest(closure)
    runtime_manifest = prepared_file_manifest(root / "code")
    success = success and contains_worker_payload(runtime_manifest, worker_manifest)
    receipt = {"schema": 1, "kind": "extracted-worker-anchor-preparation", "passed": success,
               "preparedRoot": str(root), "sdk": str(args.sdk.resolve()), "commands": outcomes,
               "emptyPackageCache": not any((root / "nuget").iterdir()),
               "clearedPackageFeeds": project.with_name("NuGet.Config").read_text(), "probeSourceSha256": probe_source_sha256,
               "packageSha256": pair.pure_sha256, "adapterPackageSha256": pair.adapter_sha256,
               "workerClosure": worker_manifest, "runtimePayload": runtime_manifest}
    if verification_failure is not None:
        receipt["verificationFailure"] = verification_failure
    (args.evidence / "receipt.json").write_text(json.dumps(receipt, indent=2) + "\n")
    print(json.dumps({"passed": success, "preparedRoot": str(root), "workerFiles": len(closure)}))
    return 0 if success else 1


if __name__ == "__main__":
    raise SystemExit(main())
