"""Replay the Config compatibility verifier with an exact candidate package feed."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
import zipfile
from xml.etree import ElementTree


REPOSITORY = Path(__file__).resolve().parents[2]
VERIFIER = Path("scripts/verify-config-compatibility.sh")
FIXTURES = Path("tests/config-key-compatibility")


# Exercise the shell verifier without an SDK or network. The stub packs real
# archives and checks the bytes of each assembly passed to the bootstrap.
DOTNET_STUB = r'''
import json
import os
from pathlib import Path
import sys
import zipfile
from xml.etree import ElementTree

args = sys.argv[1:]
command = args[0]
if "STUB_SDK_TRACE" in os.environ:
    with open(os.environ["STUB_SDK_TRACE"], "a") as trace:
        trace.write(json.dumps(args) + "\n")
if command == "restore":
    sys.exit(0)
if command == "pack":
    project = Path(args[1])
    rows = [line.split("\t") for line in Path(os.environ["STUB_INVENTORY"]).read_text().splitlines()]
    projects = [project]
    if project.suffix == ".proj":
        entries = ElementTree.parse(project).findall("./ItemGroup/_ConfigProject")
        projects = [project.parent / entry.attrib["Include"] for entry in entries]
    version = next(arg.split("=", 1)[1] for arg in args if arg.startswith("-p:Version="))
    output = Path(args[args.index("--output") + 1])
    output.mkdir(parents=True, exist_ok=True)
    for entry in projects:
        package_id = next(row[0] for row in rows if entry.as_posix().endswith("/" + row[1]))
        with zipfile.ZipFile(output / f"{package_id}.{version}.nupkg", "w") as package:
            package.writestr(f"lib/net10.0/{package_id}.dll", package_id)
    sys.exit(0)
if command == "build":
    project = Path(args[1])
    output = Path(next(arg.split("=", 1)[1] for arg in args if arg.startswith("-p:OutputPath=")))
    output.mkdir(parents=True, exist_ok=True)
    name = {
        "PreviousConsumer.csproj": "PreviousConsumer.dll",
        "PreviousProviderPlugin.csproj": "PreviousProviderPlugin.dll",
        "CandidateBootstrap.csproj": "CandidateBootstrap.dll",
    }[project.name]
    (output / name).write_bytes(b"fixture")
    sys.exit(0)
if Path(command).name == "PreviousConsumer.dll":
    print("BASELINE PASS: synthetic previous consumer")
    sys.exit(0)
if Path(command).name == "CandidateBootstrap.dll":
    mode, assembly = args[1:]
    path = Path(assembly)
    if mode == "guarded-package":
        package_id = path.read_text()
        if path.name != f"{package_id}.dll" or path.parent.name != package_id:
            sys.exit(91)
        with open(os.environ["STUB_TRACE"], "a") as trace:
            trace.write(json.dumps([mode, package_id, str(path)]) + "\n")
        if package_id == os.environ.get("STUB_FAULT_ID"):
            if os.environ["STUB_FAULT_KIND"] == "exit":
                print("GUARDED REJECTED: Code: config-package-version-mismatch")
                sys.exit(42)
            print("GUARDED REJECTED: Code: unrelated-error")
            sys.exit(0)
        print("GUARDED REJECTED: Code: config-package-version-mismatch")
    elif mode == "guarded":
        print("GUARDED REJECTED: Code: config-package-version-mismatch")
    elif mode == "unguarded":
        print("UNGUARDED RUNTIME FAILURE: TypeLoadException")
    elif mode in ("startup", "dependencies", "host-builder"):
        print(f"{mode.upper()} REJECTED: Code: config-package-version-mismatch")
        print("CALLBACKS: root-factory=0 dependency-registration=0")
    else:
        sys.exit(92)
    sys.exit(0)
sys.exit(93)
'''

GIT_STUB = r'''
import os
import sys
import tarfile

args = sys.argv[1:]
if args[:2] == ["--no-replace-objects", "-C"]:
    if args[3:5] == ["cat-file", "-t"]:
        print("commit")
    elif args[3] == "archive":
        with tarfile.open(fileobj=sys.stdout.buffer, mode="w|") as archive:
            if args[4] == "b" * 40 and "STUB_RESPONSE" in os.environ:
                archive.addfile(tarfile.TarInfo(os.environ["STUB_RESPONSE"]))
    else:
        sys.exit(91)
    sys.exit(0)
if len(args) < 3 or args[0] != "-C":
    sys.exit(90)
if args[2] == "rev-parse" and args[3:] == ["HEAD"]:
    print("a" * 40)
elif args[2] not in ("cat-file", "checkout"):
    sys.exit(91)
'''


class ConfigCompatibilityTests(unittest.TestCase):
    def test_fixture_project_references_match_the_package_inventory(self):
        fixture_root = REPOSITORY / FIXTURES
        inventory_path = fixture_root / "package-family.tsv"
        inventory = [line.split("\t") for line in inventory_path.read_text(encoding="utf-8").splitlines()]
        candidate_versions = {package_id: f"$({property_name})" for package_id, _, property_name in inventory}
        historical_versions = dict.fromkeys(candidate_versions, "$(AppSurfacePackageVersion)")
        source_targets = fixture_root / "ConfigCompatibilitySourceReferences.targets"
        source_references = ElementTree.parse(source_targets).findall("./ItemGroup/ProjectReference")
        cases = (
            ("candidate-bootstrap/CandidateBootstrap.csproj", candidate_versions),
            ("previous-consumer/PreviousConsumer.csproj", historical_versions),
            ("previous-provider-plugin/PreviousProviderPlugin.csproj", historical_versions),
        )

        for project, expected in cases:
            with self.subTest(project=project):
                project_path = fixture_root / project
                declarations = ElementTree.parse(project_path)
                references = declarations.findall("./ItemGroup/PackageReference")
                self.assertCountEqual(
                    list(expected.items()),
                    [(reference.attrib["Include"], reference.get("Version")) for reference in references
                     if reference.get("Include", "").startswith("ForgeTrust.AppSurface.")],
                )
                source_import = declarations.find("./Import[@Project='../ConfigCompatibilitySourceReferences.targets']")
                self.assertIsNotNone(source_import)
                self.assertCountEqual(
                    [REPOSITORY / path for _, path, _ in inventory],
                    [(project_path.parent / reference.attrib["Include"]).resolve() for reference in source_references],
                )

    @staticmethod
    def _stub_runner(root):
        runner = root / "runner"
        (runner / VERIFIER.parent).mkdir(parents=True)
        (runner / FIXTURES / "old-build").mkdir(parents=True)
        shutil.copyfile(REPOSITORY / VERIFIER, runner / VERIFIER)
        shutil.copyfile(
            REPOSITORY / FIXTURES / "old-build/Directory.Build.targets",
            runner / FIXTURES / "old-build/Directory.Build.targets",
        )
        (runner / FIXTURES / "baseline-commit.txt").write_text("a" * 40 + "\n", encoding="utf-8")
        inventory = runner / FIXTURES / "package-family.tsv"
        package_ids = ["Example.Config", "Example.Core", "Example.Config.Extra"]
        inventory.write_text(
            "".join(
                f"{package_id}\tpackages/{package_id}.csproj\tVersion{index}\n"
                for index, package_id in enumerate(package_ids)
            ),
            encoding="utf-8",
        )
        command_bin = root / "bin"
        command_bin.mkdir()
        for name, source in (("dotnet", DOTNET_STUB), ("git", GIT_STUB)):
            executable = command_bin / name
            executable.write_text(f"#!{sys.executable}\n{source}", encoding="utf-8")
            executable.chmod(0o755)

        env = dict(
            os.environ,
            DOTNET_HOST_PATH=str(command_bin / "dotnet"),
            PATH=str(command_bin) + os.pathsep + os.environ["PATH"],
            STUB_INVENTORY=str(inventory),
            NUGET_HTTP_CACHE_PATH=str(root / "http-cache"),
        )
        return runner, package_ids, env

    def test_compiler_packages_share_invocations_only_within_compatible_archives(self):
        with tempfile.TemporaryDirectory(prefix="config pack ") as temporary:
            root = Path(temporary).resolve()
            runner, package_ids, environment = self._stub_runner(root)
            for index, response in enumerate((None, "packages/MSBuild.rsp", "Directory.Build.rsp")):
                with self.subTest(response=response):
                    output = root / f"inputs-{index}"
                    trace = root / f"trace-{index}.jsonl"
                    env = dict(environment, STUB_SDK_TRACE=str(trace))
                    if response:
                        env["STUB_RESPONSE"] = response
                    result = subprocess.run(
                        ["bash", str(runner / VERIFIER), "--prepare-path-policy", str(output), "--snapshot", "b" * 40],
                        cwd=runner, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                        text=True, timeout=30, check=False,
                    )
                    self.assertEqual(result.returncode, 0, result.stdout)
                    calls = [json.loads(line) for line in trace.read_text(encoding="utf-8").splitlines()]
                    projects = ["previous-source.proj"]
                    if response:
                        projects.extend(f"candidate-source/packages/{package_id}.csproj" for package_id in package_ids)
                    else:
                        projects.append("candidate-source.proj")
                    self.assertEqual(
                        [(call[0], Path(call[1]).relative_to(output).as_posix()) for call in calls],
                        [(action, project) for project in projects for action in ("restore", "pack")],
                    )
                    for project, restore, pack in zip(projects, calls[::2], calls[1::2]):
                        self.assertIn("--force-evaluate" if project.startswith("previous") else "--locked-mode", restore)
                        self.assertIn("--no-restore", pack)
                        for call in (restore, pack):
                            self.assertIn("-m:1", call)
                            self.assertIn("--disable-build-servers", call)
                            self.assertEqual("-noAutoResponse" in call, project.endswith(".proj"))
                        if project.endswith(".proj"):
                            driver = ElementTree.parse(output / project)
                            self.assertEqual([entry.get("Include") for entry in driver.findall("./ItemGroup/_ConfigProject")],
                                             [f"{Path(project).stem}/packages/{name}.csproj" for name in package_ids])
                            for action in ("Restore", "Pack"):
                                task = driver.find(f"./Target[@Name='{action}']/MSBuild")
                                self.assertEqual(task.attrib, dict(Projects="@(_ConfigProject)", Targets=action,
                                                                   BuildInParallel="false", StopOnFirstFailure="true"))
                    rows = (output / "packages.tsv").read_text(encoding="utf-8").splitlines()[1:]
                    self.assertEqual([row.split("\t")[:2] for row in rows],
                                     [[family, name] for family in ("previous", "candidate") for name in package_ids])

    def test_mixed_probes_use_each_historical_package_in_inventory_order(self):
        with tempfile.TemporaryDirectory(prefix="appsurface-config-probes-") as temporary:
            root = Path(temporary).resolve()
            runner, package_ids, environment = self._stub_runner(root)
            archive = root / "archive"
            (archive / ".git").mkdir(parents=True)
            candidate = root / "candidate"
            candidate.mkdir()
            for package_id in package_ids:
                with zipfile.ZipFile(candidate / f"{package_id}.9.0.0-test.nupkg", "w") as package:
                    package.writestr(f"lib/net10.0/{package_id}.dll", f"candidate {package_id}")

            for fault in (None, "exit", "diagnostic"):
                with self.subTest(fault=fault):
                    fixture_root = root / f"fixtures-{fault}"
                    trace = root / f"trace-{fault}.jsonl"
                    env = dict(environment, STUB_TRACE=str(trace))
                    if fault:
                        env.update(STUB_FAULT_ID=package_ids[1], STUB_FAULT_KIND=fault)
                    result = subprocess.run(
                        [
                            "bash", str(runner / VERIFIER),
                            "--archive", str(archive),
                            "--packages", str(root / "previous"),
                            "--fixtures", str(fixture_root),
                            "--candidate-packages", str(candidate),
                        ],
                        cwd=runner,
                        env=env,
                        stdout=subprocess.PIPE,
                        stderr=subprocess.STDOUT,
                        text=True,
                        timeout=60,
                        check=False,
                    )
                    records = [json.loads(line) for line in trace.read_text(encoding="utf-8").splitlines()]
                    expected_ids = package_ids[:2] if fault else package_ids
                    self.assertEqual([record[1] for record in records], expected_ids, result.stdout)
                    for mode, package_id, path in records:
                        self.assertEqual(mode, "guarded-package")
                        self.assertEqual(Path(path).parts[-2:], (package_id, f"{package_id}.dll"))
                        self.assertIn("old-package-assemblies", Path(path).parts)
                    if fault:
                        self.assertNotEqual(result.returncode, 0, result.stdout)
                        self.assertNotIn("MIXED FAMILY PASS:", result.stdout)
                        failed_id = package_ids[1]
                        receipt = fixture_root / f"mixed-old-{failed_id}.txt"
                        if fault == "exit":
                            self.assertEqual(
                                receipt.read_text(encoding="utf-8").strip(),
                                "GUARDED REJECTED: Code: config-package-version-mismatch",
                            )
                            self.assertIn(
                                f"mixed-old-{failed_id} failed to run the historical package guard.",
                                result.stdout,
                            )
                        else:
                            self.assertEqual(
                                receipt.read_text(encoding="utf-8").strip(),
                                "GUARDED REJECTED: Code: unrelated-error",
                            )
                            self.assertIn(
                                f"mixed-old-{failed_id} did not produce the normative package mismatch diagnostic.",
                                result.stdout,
                            )
                        self.assertFalse((fixture_root / f"mixed-old-{package_ids[2]}.txt").exists())
                    else:
                        self.assertEqual(result.returncode, 0, result.stdout)
                        self.assertIn("BASELINE PASS:", result.stdout)
                        self.assertIn("STARTUP BOUNDARIES PASS:", result.stdout)
                        self.assertIn("UNGUARDED CONTROL PASS:", result.stdout)
                        self.assertIn("MIXED FAMILY PASS:", result.stdout)
                        self.assertEqual(
                            {path.name for path in fixture_root.glob("mixed-old-*.txt")},
                            {f"mixed-old-{package_id}.txt" for package_id in package_ids},
                        )
                        for package_id in package_ids:
                            self.assertEqual(
                                (fixture_root / f"mixed-old-{package_id}.txt").read_text(encoding="utf-8").strip(),
                                "GUARDED REJECTED: Code: config-package-version-mismatch",
                            )

    def test_inventory_rejects_case_only_duplicate_id_or_version_property_before_sdk(self):
        with tempfile.TemporaryDirectory(prefix="appsurface-config-inventory-") as temporary:
            runner = Path(temporary).resolve()
            (runner / VERIFIER.parent).mkdir(parents=True)
            (runner / FIXTURES).mkdir(parents=True)
            shutil.copyfile(REPOSITORY / VERIFIER, runner / VERIFIER)
            shutil.copyfile(
                REPOSITORY / FIXTURES / "baseline-commit.txt",
                runner / FIXTURES / "baseline-commit.txt",
            )
            inventory = runner / FIXTURES / "package-family.tsv"

            dotnet = runner / "dotnet"
            dotnet.write_text(
                '#!/bin/sh\n: > "$DOTNET_SENTINEL"\nexit 90\n',
                encoding="utf-8",
            )
            dotnet.chmod(0o755)
            sentinel = runner / "dotnet-called"
            output = runner / "compiler-inputs"
            cases = (
                ("ID", "example.one\tpackages/two/Two.csproj\tTwoVersion"),
                ("version property", "Example.Two\tpackages/two/Two.csproj\tsharedversion"),
            )
            for field, duplicate in cases:
                with self.subTest(field=field):
                    inventory.write_text(f"Example.One\tpackages/one/One.csproj\tSharedVersion\n{duplicate}\n",
                                         encoding="utf-8")
                    result = subprocess.run(
                        [
                            "bash", str(runner / VERIFIER),
                            "--prepare-path-policy", str(output),
                            "--snapshot", "a" * 40,
                        ],
                        cwd=runner,
                        env=dict(os.environ, DOTNET_HOST_PATH=str(dotnet), DOTNET_SENTINEL=str(sentinel)),
                        stdout=subprocess.PIPE,
                        stderr=subprocess.STDOUT,
                        text=True,
                        timeout=30,
                        check=False,
                    )

                    self.assertFalse(sentinel.exists(), result.stdout)
                    self.assertFalse(output.exists(), result.stdout)
                    self.assertEqual(result.returncode, 2, result.stdout)
                    self.assertIn("duplicate ID, project, or version property", result.stdout)

    @unittest.skipUnless(
        os.environ.get("APPSURFACE_CONFIG_COMPATIBILITY_CANDIDATE_FEED"),
        "Provide a packed Config candidate family to run the standalone replay.",
    )
    def test_reordered_inventory_and_explicit_dotnet_host(self):
        feed = Path(os.environ["APPSURFACE_CONFIG_COMPATIBILITY_CANDIDATE_FEED"]).resolve(strict=True)
        selected_dotnet = shutil.which(os.environ.get("DOTNET_HOST_PATH") or "dotnet")
        self.assertIsNotNone(selected_dotnet)
        selected_dotnet = str(Path(selected_dotnet).resolve(strict=True))

        with tempfile.TemporaryDirectory(prefix="appsurface-config-regression-") as temporary:
            run_root = Path(temporary).resolve()
            runner = run_root / "runner"
            (runner / VERIFIER.parent).mkdir(parents=True)
            shutil.copyfile(REPOSITORY / VERIFIER, runner / VERIFIER)
            shutil.copytree(REPOSITORY / FIXTURES, runner / FIXTURES, ignore=shutil.ignore_patterns("bin", "obj"))
            for name in ("global.json", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"):
                shutil.copyfile(REPOSITORY / name, runner / name)

            inventory = runner / FIXTURES / "package-family.tsv"
            rows = inventory.read_text(encoding="utf-8").splitlines()
            config_row = next(row for row in rows if row.startswith("ForgeTrust.AppSurface.Config\t"))
            rows.remove(config_row)
            reordered_rows = [config_row, *rows]
            inventory.write_text("\n".join(reordered_rows) + "\n", encoding="utf-8")
            expected_ids = [row.split("\t")[0] for row in reordered_rows]

            trace = run_root / "probes.jsonl"
            host = run_root / "selected-dotnet"
            host.write_text(
                f"#!{sys.executable}\n"
                "import json, os, sys\n"
                "from pathlib import Path\n"
                "if len(sys.argv) == 4 and sys.argv[2] == 'guarded-package':\n"
                "    with open(os.environ['PROBE_TRACE'], 'a') as trace:\n"
                "        trace.write(json.dumps(Path(sys.argv[3]).stem) + '\\n')\n"
                "host = os.environ['REAL_DOTNET_HOST']\n"
                "os.execv(host, [host, *sys.argv[1:]])\n",
                encoding="utf-8",
            )
            host.chmod(0o755)

            fallback = run_root / "path-bin" / "dotnet"
            fallback.parent.mkdir()
            fallback.write_text("#!/bin/sh\necho 'Unexpected dotnet fallback through PATH' >&2\nexit 90\n", encoding="utf-8")
            fallback.chmod(0o755)
            env = {
                **os.environ,
                "DOTNET_HOST_PATH": str(host),
                "REAL_DOTNET_HOST": selected_dotnet,
                "PROBE_TRACE": str(trace),
                "PATH": str(fallback.parent) + os.pathsep + os.environ["PATH"],
            }
            command = ["bash", str(runner / VERIFIER)]
            baseline = subprocess.check_output([*command, "--print-baseline-commit"], cwd=runner, text=True).strip()
            archive = run_root / "archive"
            subprocess.run(["git", "init", "--quiet", str(archive)], check=True)
            subprocess.run(
                ["git", "-C", str(archive), "fetch", "--quiet", "--no-tags", "--depth=1", str(REPOSITORY), baseline],
                check=True,
            )
            fixture_root = run_root / "builds"
            result = subprocess.run(
                [
                    *command,
                    "--archive", str(archive),
                    "--packages", str(run_root / "previous-packages"),
                    "--fixtures", str(fixture_root),
                    "--candidate-packages", str(feed),
                ],
                cwd=runner,
                env=env,
                stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT,
                text=True,
                timeout=300,
                check=False,
            )

            self.assertEqual(result.returncode, 0, result.stdout)
            self.assertIn("BASELINE PASS:", result.stdout)
            self.assertIn("STARTUP BOUNDARIES PASS:", result.stdout)
            self.assertIn("UNGUARDED CONTROL PASS:", result.stdout)
            self.assertIn("MIXED FAMILY PASS:", result.stdout)
            self.assertEqual(
                [json.loads(line) for line in trace.read_text(encoding="utf-8").splitlines()],
                expected_ids,
            )
            self.assertEqual(
                {path.name for path in fixture_root.glob("mixed-old-*.txt")},
                {f"mixed-old-{package_id}.txt" for package_id in expected_ids},
            )
            for package_id in expected_ids:
                self.assertEqual(
                    (fixture_root / f"mixed-old-{package_id}.txt").read_text(encoding="utf-8").splitlines()[0],
                    "GUARDED REJECTED: Code: config-package-version-mismatch",
                )
