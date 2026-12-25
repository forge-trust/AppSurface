"""Run the agent bootstrap in an isolated checkout with no real downloads or builds."""

import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tarfile
import tempfile
from typing import NamedTuple
import unittest


ROOT = Path(__file__).resolve().parents[2]
SDK = json.loads((ROOT / "global.json").read_text())["sdk"]["version"]
PNPM = json.loads((ROOT / "Web/package.json").read_text())["packageManager"].removeprefix("pnpm@")

# Record argument boundaries and working directories even when paths contain spaces.
STUB = r'''#!/usr/bin/env python3
import json, os, sys
from pathlib import Path

name, args = Path(sys.argv[0]).name, sys.argv[1:]
with open(os.environ["TRACE"], "a", encoding="utf-8") as trace:
    trace.write(json.dumps([os.getcwd(), name, args]) + "\n")
if name == "uname":
    print(os.environ.get("PLATFORM", "Linux x86_64"))
elif name == "curl":
    target = Path(args[args.index("-o") + 1])
    if "NODE_ARCHIVE" in os.environ:
        target.write_bytes(Path(os.environ["NODE_ARCHIVE"]).read_bytes())
    else:
        target.write_bytes(b'{"releases":[]}' if target.suffix == ".json" else b"not a release archive")
elif name == "tar":
    sys.exit(92)
elif args == ["--version"]:
    print(os.environ[name.upper() + "_VERSION"])
elif name == "dotnet" and args[0] == "restore":
    sys.exit(int(os.environ.get("RESTORE_EXIT", 0)))
elif name == "dotnet" and args[0] == "run":
    sys.exit(int(os.environ.get("CONFIG_EXIT", 0)))
elif name == "dotnet" and args[0] == "test":
    Path(os.environ["TEST_ENV"]).write_text(json.dumps(dict(os.environ)))
'''


class Invocation(NamedTuple):
    directory: Path
    tool: str
    args: list[str]


class AgentSetupTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.base = Path(temporary.name).resolve()
        self.checkout = self.base / "mock checkout"
        self.home = self.base / "home with spaces"
        self.tools = self.home / ".local/share/appsurface"
        self.trace = self.base / "trace.jsonl"
        self.test_env = self.base / "test-env.json"
        self.home.mkdir()
        for name in ("agent-setup.sh", ".github/scripts/setup-pinned-aspire-bundle.sh",
                     "global.json", "Web/package.json"):
            target = self.checkout / name
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(ROOT / name, target)
        (self.checkout / "ForgeTrust.AppSurface.slnx").touch()
        self.fake_bin = self.base / "fake bin"
        self.stub(self.fake_bin, "uname", "curl", "yarn", "node", "npm", "pnpm")
        self.env = {
            "HOME": str(self.home), "PATH": f"{self.fake_bin}{os.pathsep}{os.environ['PATH']}",
            "TRACE": str(self.trace), "TEST_ENV": str(self.test_env),
            "DOTNET_VERSION": SDK, "PNPM_VERSION": PNPM,
            "TASK_VERSION": "3.55.0", "NODE_VERSION": "v24.18.0",
        }

    @staticmethod
    def stub(directory, *names):
        directory.mkdir(parents=True, exist_ok=True)
        for name in names:
            path = directory / name
            path.write_text(STUB)
            path.chmod(0o755)

    def prepare_tools(self, *, web=True):
        self.node_bin = self.tools / f"node-{self.env['NODE_VERSION']}/bin"
        self.sdk_home = self.tools / f"dotnet-{SDK}"
        self.task_home = self.tools / f"task-{self.env['TASK_VERSION']}"
        if web:
            self.stub(self.node_bin, "node", "pnpm", "npm")
        self.stub(self.sdk_home, "dotnet", "dnx")
        self.stub(self.task_home, "task")

    def run_setup(self, expected=0, error=None, args=(), **overrides) -> list[Invocation]:
        self.trace.write_text("")
        result = subprocess.run(
            ["/bin/bash", str(self.checkout / "agent-setup.sh"), *args], cwd=self.base,
            env=self.env | overrides, text=True, capture_output=True, timeout=30)
        self.assertEqual(expected, result.returncode, result.stdout + result.stderr)
        if error:
            self.assertIn(error, result.stderr)
        records = map(json.loads, self.trace.read_text().splitlines())
        return [Invocation(Path(cwd), tool, args) for cwd, tool, args in records]

    def in_fresh_shell(self, command: str) -> str:
        script = 'source "${APPSURFACE_HOME:-$HOME/.local/share/appsurface}/env.sh"\n' + command
        return subprocess.run(
            ["/bin/bash", "-ec", script], cwd=self.base, env=self.env,
            text=True, capture_output=True, check=True).stdout

    def test_disabled_setup_preserves_legacy_yarn_globs(self):
        self.assertEqual([], self.run_setup(BE_RESTORE="0"))
        projects = [self.checkout / "web apps" / name for name in ("one", "two")]
        for project in projects:
            project.mkdir(parents=True)
            (project / "package.json").touch()
        calls = self.run_setup(BE_RESTORE="0", FE_RESTORE_PATTERNS="missing/*;web apps/*")
        self.assertEqual([Invocation(path, "yarn", ["install", "--immutable"]) for path in projects], calls)

    def test_unsupported_os_fails_before_downloading(self):
        calls = self.run_setup(1, PLATFORM="FreeBSD x86_64")
        self.assertEqual([Invocation(self.checkout, "uname", ["-sm"])], calls)

    def test_invalid_profile_does_not_start_a_full_install(self):
        for options in ({"APPSURFACE_PROFILE": ""}, {"APPSURFACE_PROFILE": "web"}, {"args": ["core"]}):
            with self.subTest(options=options):
                self.assertEqual([], self.run_setup(2, error="APPSURFACE_PROFILE", **options))
                self.assertFalse(self.tools.exists())

    def test_agent_home_rejects_relative_paths_and_git_ancestors(self):
        marker = self.checkout / ".git"
        marker.write_text("gitdir: elsewhere")
        alias = self.base / "alias"
        alias.symlink_to(self.checkout, target_is_directory=True)
        for location in ("relative", self.base / "bad:path", self.checkout / "state", alias / "state"):
            with self.subTest(location=location):
                calls = self.run_setup(1, error="APPSURFACE_HOME", APPSURFACE_HOME=str(location))
                self.assertEqual(["uname"], [call.tool for call in calls])
        self.assertFalse((self.checkout / "state").exists())

    def test_invalid_archive_is_never_extracted(self):
        self.stub(self.fake_bin, "tar")
        for platform, artifact in (("Linux x86_64", "linux-x64"), ("Linux aarch64", "linux-arm64"),
                                   ("Darwin arm64", "darwin-arm64"), ("Darwin x86_64", "darwin-x64")):
            with self.subTest(platform=platform):
                calls = self.run_setup(1, PLATFORM=platform)
                self.assertEqual(["uname", "curl"], [call.tool for call in calls])
                self.assertIn(f"-{artifact}.tar.gz", " ".join(calls[1].args))
                self.assertEqual([], list(self.tools.iterdir()))

    def test_uncached_node_archive_is_extracted_and_reused(self):
        self.prepare_tools(web=False)
        release = self.base / f"node-{self.env['NODE_VERSION']}-linux-x64"
        self.stub(release / "bin", "node", "npm", "pnpm")
        archive = self.base / f"{release.name}.tar.gz"
        with tarfile.open(archive, "w:gz") as bundle:
            bundle.add(release, arcname=release.name)

        # Pin the fixture in the disposable checkout so both the checksum tool and tar run for real.
        installer = self.checkout / "agent-setup.sh"
        digest = hashlib.sha256(archive.read_bytes()).hexdigest()
        installer.write_text(re.sub(r"node_sha=[a-f0-9]{64}", f"node_sha={digest}", installer.read_text()))
        calls = self.run_setup(NODE_ARCHIVE=str(archive))
        downloads = [call for call in calls if call.tool == "curl"]
        self.assertEqual(1, len(downloads))
        self.assertIn(f"https://nodejs.org/dist/{self.env['NODE_VERSION']}/{archive.name}", downloads[0].args)
        self.assertTrue(os.access(self.node_bin / "node", os.X_OK))
        self.assertEqual(self.node_bin / "node", Path(self.in_fresh_shell("command -v node").strip()))

        repeated = self.run_setup()
        self.assertFalse(any(call.tool == "curl" for call in repeated))

    def test_default_full_restores_and_runs_checks_from_the_checkout(self):
        self.prepare_tools()
        bashrc = self.home / ".bashrc"
        bashrc.write_text("unchanged")
        calls = self.run_setup()
        self.assertTrue(all(call.directory == self.checkout for call in calls))
        self.assertFalse(any(call.tool in {"curl", "npm"} for call in calls))
        self.assertTrue(any(call.tool == "dnx" and "setup" in call.args for call in calls))
        self.assertEqual(1, calls.count(Invocation(self.checkout, "pnpm", ["--version"])))
        for command in (
            "dotnet tool restore",
            "dotnet restore ForgeTrust.AppSurface.slnx --locked-mode",
            "pnpm --dir Web install --frozen-lockfile",
            "dotnet run --project examples/config-key-contract --no-restore -c Release",
            "dotnet test ForgeTrust.AppSurface.Core.Tests --no-restore -c Release",
            "dotnet build examples/aspire-apphost --no-restore",
            "pnpm --dir Web run assets:typecheck",
            "pnpm --dir Web run assets:test",
        ):
            tool, *args = command.split()
            self.assertIn(Invocation(self.checkout, tool, args), calls)
        self.assertEqual("unchanged", bashrc.read_text())
        self.assertEqual("full", json.loads(self.test_env.read_text())["APPSURFACE_PROFILE"])
        output = self.in_fresh_shell('echo "$DOTNET_ROOT"; command -v dotnet node pnpm task')
        self.assertEqual([self.sdk_home, self.sdk_home / "dotnet", self.node_bin / "node",
                          self.node_bin / "pnpm", self.task_home / "task"],
                         [Path(line) for line in output.splitlines()])

    def test_core_needs_no_web_manifest_node_or_aspire(self):
        self.prepare_tools(web=False)
        (self.checkout / "Web/package.json").unlink()
        calls = self.run_setup(APPSURFACE_PROFILE="core")
        self.assertEqual({"uname", "dotnet", "task"}, {call.tool for call in calls})
        self.assertEqual([
            ["--version"],
            ["tool", "restore"],
            ["restore", "ForgeTrust.AppSurface.Core.Tests", "--locked-mode"],
            ["restore", "examples/config-key-contract", "--locked-mode"],
            ["run", "--project", "examples/config-key-contract", "--no-restore", "-c", "Release"],
            ["test", "ForgeTrust.AppSurface.Core.Tests", "--no-restore", "-c", "Release"],
        ], [call.args for call in calls if call.tool == "dotnet"])
        self.assertNotIn(str(self.node_bin), json.loads(self.test_env.read_text())["PATH"])

    def test_cloud_defaults_and_safe_temp_directory_survive_a_new_shell(self):
        self.tools = self.base / "cloud workspace/.appsurface"
        self.prepare_tools(web=False)
        sandbox = self.base / "tmp"
        marker = sandbox / ".git"
        marker.mkdir(parents=True)
        self.env.update(APPSURFACE_HOME=str(self.tools), TMPDIR=str(sandbox))
        self.run_setup(APPSURFACE_PROFILE="core")
        output = self.in_fresh_shell("python3 -c 'import json, os; print(json.dumps(dict(os.environ)))'")
        for environment in (json.loads(self.test_env.read_text()), json.loads(output)):
            self.assertEqual("core", environment["APPSURFACE_PROFILE"])
            self.assertEqual("4", environment["DOTNET_PROCESSOR_COUNT"])
            self.assertEqual("false", environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"])
            for key, child in (("DOTNET_CLI_HOME", ""), ("XDG_CONFIG_HOME", "config"), ("XDG_DATA_HOME", "data"),
                               ("XDG_CACHE_HOME", "cache"), ("NUGET_PACKAGES", "packages"), ("TMPDIR", "tmp")):
                self.assertEqual(self.tools / child, Path(environment[key]))
        self.assertTrue((self.tools / "tmp").is_dir())
        self.assertTrue(marker.is_dir())

    def test_explicit_full_preserves_configured_caches_and_processor_count(self):
        self.prepare_tools()
        overrides = {
            "DOTNET_PROCESSOR_COUNT": "2",
            "DOTNET_CLI_HOME": str(self.base / "cli"),
            "NUGET_PACKAGES": str(self.base / "shared packages"),
            "NUGET_SCRATCH": str(self.base / "shared locks"),
            "XDG_CACHE_HOME": str(self.base / "cache"),
            "XDG_DATA_HOME": str(self.base / "data"),
            "XDG_CONFIG_HOME": str(self.base / "config"),
        }
        calls = self.run_setup(APPSURFACE_PROFILE="full", **overrides)
        self.assertIn(Invocation(self.checkout, "pnpm", ["--dir", "Web", "run", "assets:test"]), calls)
        actual = json.loads(self.test_env.read_text())
        for name, value in overrides.items():
            self.assertEqual(value, actual[name])

    def test_failed_profile_switch_keeps_the_last_successful_activation(self):
        self.prepare_tools()
        self.run_setup(APPSURFACE_PROFILE="core")
        activation = self.tools / "env.sh"
        previous = activation.read_text()
        calls = self.run_setup(17, APPSURFACE_PROFILE="full", CONFIG_EXIT="17")
        self.assertEqual("run", calls[-1].args[0])
        self.assertEqual(previous, activation.read_text())

    def test_full_rejects_an_unpinned_package_manager(self):
        (self.checkout / "Web/package.json").write_text('{"packageManager":"pnpm@latest"}')
        calls = self.run_setup(1, error="exact pnpm version")
        self.assertEqual(["uname"], [call.tool for call in calls])

    def test_invalid_sdk_pin_stops_before_restore(self):
        self.prepare_tools()
        (self.checkout / "global.json").write_text('{"sdk":{"version":"11.0.100"}}')
        calls = self.run_setup(1)
        self.assertFalse(any(call.tool in {"dotnet", "curl"} for call in calls))

    def test_uncached_sdk_requires_a_checksum_from_its_release_channel(self):
        self.prepare_tools()
        (self.checkout / "global.json").write_text('{"sdk":{"version":"10.0.9999"}}')
        calls = self.run_setup(1, error="No Microsoft checksum for dotnet-sdk-10.0.9999-linux-x64.tar.gz")
        downloads = [call.args for call in calls if call.tool == "curl"]
        self.assertEqual(1, len(downloads))
        metadata = "https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json"
        self.assertIn(metadata, downloads[0])

    def test_version_mismatch_identifies_the_tool_before_restore(self):
        self.prepare_tools()
        for tool, variable in ((".NET", "DOTNET_VERSION"), ("Node", "NODE_VERSION"), ("pnpm", "PNPM_VERSION")):
            with self.subTest(tool=tool):
                error = f"Expected {tool} {self.env[variable]}, found stale."
                calls = self.run_setup(1, error=error, **{variable: "stale"})
                self.assertFalse(any("restore" in call.args for call in calls))
                self.assertFalse((self.tools / "env.sh").exists())

    def test_restore_failure_preserves_previous_environment_and_stops_setup(self):
        self.prepare_tools()
        env_file = self.tools / "env.sh"
        env_file.write_text("previous")
        calls = self.run_setup(42, RESTORE_EXIT="42")
        restore = Invocation(self.checkout, "dotnet", ["restore", "ForgeTrust.AppSurface.slnx", "--locked-mode"])
        self.assertEqual(restore, calls[-1])
        self.assertEqual("previous", env_file.read_text())


if __name__ == "__main__":
    unittest.main()
