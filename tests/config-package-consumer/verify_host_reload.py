#!/usr/bin/env python3
"""Check eager host reload behavior in the built, isolated package consumer.

Run from the generated consumer directory, passing its Consumer.dll path. Each
case launches a fresh process so the framework reads real environment variables
and command-line arguments without changing the parent process environment.
"""

import argparse
import json
import os
from pathlib import Path
import subprocess


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def evidence(output, prefix):
    records = [line[len(prefix):] for line in output.splitlines() if line.startswith(prefix)]
    require(len(records) == 1, f"Expected one {prefix.strip()} record.")
    return json.loads(records[0])


def child_environment(mode, dotnet=None, aspnetcore=None):
    """Return a child-only environment with unambiguous reload choices."""
    environment = os.environ.copy()
    reload_keys = {
        "DOTNET_HOSTBUILDER:RELOADCONFIGONCHANGE",
        "ASPNETCORE_HOSTBUILDER:RELOADCONFIGONCHANGE",
        "DOTNET_ENVIRONMENT",
        "PAYMENTS:APIKEY",
        "PAYMENTS__APIKEY",
        "CONFIG_PACKAGE_CONSUMER_MODE",
    }
    for key in list(environment):
        if key.upper() in reload_keys or key.upper().replace("__", ":") in reload_keys:
            del environment[key]
    environment["DOTNET_ENVIRONMENT"] = "Production"
    environment["CONFIG_PACKAGE_CONSUMER_MODE"] = mode
    if dotnet is not None:
        environment["DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE"] = dotnet
    if aspnetcore is not None:
        environment["ASPNETCORE_HOSTBUILDER__RELOADCONFIGONCHANGE"] = aspnetcore
    return environment


def run_consumer(consumer, mode, dotnet=None, aspnetcore=None, arguments=()):
    """Run the actual package consumer without rebuilding or interpreting its arguments."""
    return subprocess.run(
        ["dotnet", str(consumer), *arguments],
        env=child_environment(mode, dotnet, aspnetcore),
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=60, check=False,
    )


def check_observation(observation, enabled, marker, case):
    """Check the framework's registered sources, including the actual default JSON files."""
    sources = observation["JsonSources"]
    paths = [source["Path"] for source in sources]
    require("appsettings.json" in paths and "appsettings.Production.json" in paths,
            f"{case}: default JSON sources are missing.")
    require(len(paths) == len(set(paths)), f"{case}: duplicate JSON sources.")
    require(all(source["ReloadOnChange"] is enabled for source in sources),
            f"{case}: JSON reload flags disagree with the selected setting.")
    require(observation["CommandLineMarker"] is marker, f"{case}: command-line marker changed.")
    return paths


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("consumer", type=Path, help="Built Consumer.dll in the isolated consumer")
    consumer = parser.parse_args().consumer.resolve()

    # name, DOTNET_ choice, ASPNETCORE_ choice, host argument, program flag, normal inspection flag
    cases = (
        ("default", None, None, None, False, False),
        ("dotnet-on", "true", None, None, True, True),
        ("dotnet-off", "false", None, None, False, False),
        ("argument-on", None, None, "true", True, False),
        ("argument-off", None, None, "false", False, False),
        ("argument-on-over-dotnet-off", "false", None, "true", True, False),
        ("argument-off-over-dotnet-on", "true", None, "false", False, True),
        ("web-prefix-ignored", None, "true", None, False, False),
    )
    candidate_reference = None
    source_paths = None
    passed = []
    for mode in ("baseline", "candidate"):
        for name, dotnet, aspnetcore, choice, program_enabled, inspection_enabled in cases:
            case = f"{mode}/{name}"
            # The framework handles positional values, duplicate keys and spaces.
            arguments = [] if name == "default" else [
                "positional value", "--ConsumerReloadProof:Marker=first value",
                "--ConsumerReloadProof:Marker", "second value with spaces",
            ]
            if choice is not None:
                arguments.extend(["--HoStBuIlDeR:ReLoAdCoNfIgOnChAnGe", choice])
            result = run_consumer(consumer, mode, dotnet, aspnetcore, arguments)
            require(result.returncode == 0, f"{case}: consumer exited {result.returncode}.\n{result.stdout}")
            proof = evidence(result.stdout, "Host reload evidence: ")
            marker = bool(arguments)
            observations = (
                ("program", proof["program"], program_enabled, marker),
                ("inspection", proof["inspection"]["normal"], inspection_enabled, False),
                ("inspection-with-arguments", proof["inspection"]["withArguments"], program_enabled, marker),
            )
            for site, observation, enabled, expected_marker in observations:
                paths = check_observation(observation, enabled, expected_marker, f"{case}/{site}")
                if source_paths is None:
                    source_paths = paths
                require(paths == source_paths, f"{case}/{site}: default JSON source order changed.")

            prefix = "Environment candidate inspection evidence: "
            if mode == "candidate":
                candidate = evidence(result.stdout, prefix)
                if candidate_reference is None:
                    candidate_reference = candidate
                require(candidate == candidate_reference, f"{case}: candidate enumeration or source activity changed.")
            else:
                require(not any(line.startswith(prefix) for line in result.stdout.splitlines()),
                        f"{case}: baseline unexpectedly ran candidate inspection.")
            passed.append(case)

        for name, dotnet, arguments, exception in (
            ("invalid-dotnet", "not-a-bool", [], "System.InvalidOperationException"),
            ("invalid-argument", None, ["--hostBuilder:reloadConfigOnChange=not-a-bool"], "System.InvalidOperationException"),
            ("invalid-short-switch", None, ["-unsupported=value"], "System.FormatException"),
        ):
            case = f"{mode}/{name}"
            result = run_consumer(consumer, mode, dotnet, arguments=arguments)
            require(result.returncode != 0 and exception in result.stdout,
                    f"{case}: framework exception was not preserved.\n{result.stdout}")
            passed.append(case)

    print("Host reload matrix evidence: " + json.dumps({
        "cases": passed, "jsonSources": source_paths, "candidateInspectionUnchanged": True,
    }))


if __name__ == "__main__":
    main()
