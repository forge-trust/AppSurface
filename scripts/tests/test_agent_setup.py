"""Run the agent bootstrap in an isolated checkout with no real downloads or builds."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
from typing import NamedTuple
import unittest


ROOT = Path(__file__).resolve().parents[2]
SDK = json.loads((ROOT / "global.json").read_text())["sdk"]["version"]
PNPM = json.loads((ROOT / "Web/package.json").read_text())["packageManager"].removeprefix("pnpm@")

# Delegate only JSON parsing to Node. Record the working directory and argument boundaries
# so that the tests exercise shell quoting even when both HOME and the checkout contain spaces.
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
    target.write_bytes(b'{"releases":[]}' if target.suffix == ".json" else b"not a release archive")
elif name == "tar":
    sys.exit(92)
elif name == "node" and args != ["--version"]:
    os.execv(os.environ["REAL_NODE"], ["node", *args])
elif args == ["--version"]:
    print(os.environ[name.upper() + "_VERSION"])
elif name == "dotnet" and args[0] == "restore":
    sys.exit(int(os.environ.get("RESTORE_EXIT", 0)))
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
        self.home.mkdir()
        for name in ("agent-setup.sh", ".github/scripts/setup-pinned-aspire-bundle.sh",
                     "global.json", "Web/package.json"):
            target = self.checkout / name
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(ROOT / name, target)
        (self.checkout / "ForgeTrust.AppSurface.slnx").touch()
        fake_bin = self.base / "fake bin"
        self.stub(fake_bin, "uname", "curl", "tar", "yarn")
        self.env = {
            "HOME": str(self.home), "PATH": f"{fake_bin}{os.pathsep}{os.environ['PATH']}",
            "TRACE": str(self.trace), "DOTNET_VERSION": SDK, "PNPM_VERSION": PNPM,
            "TASK_VERSION": "3.53.1", "NODE_VERSION": "v24.18.0",
        }

    @staticmethod
    def stub(directory, *names):
        directory.mkdir(parents=True, exist_ok=True)
        for name in names:
            path = directory / name
            path.write_text(STUB)
            path.chmod(0o755)

    def prepare_tools(self):
        self.env["REAL_NODE"] = shutil.which("node") or self.fail("Node is required to test JSON parsing")
        self.node_bin = self.tools / f"node-{self.env['NODE_VERSION']}/bin"
        self.sdk_home = self.tools / f"dotnet-{SDK}"
        self.task_home = self.tools / f"task-{self.env['TASK_VERSION']}"
        self.stub(self.node_bin, "node", "pnpm", "npm")
        self.stub(self.sdk_home, "dotnet", "dnx")
        self.stub(self.task_home, "task")

    def run_setup(self, expected=0, error=None, **overrides) -> list[Invocation]:
        self.trace.write_text("")
        result = subprocess.run(
            ["/bin/bash", str(self.checkout / "agent-setup.sh")], cwd=self.base,
            env=self.env | overrides, text=True, capture_output=True, timeout=30)
        self.assertEqual(expected, result.returncode, result.stdout + result.stderr)
        if error:
            self.assertIn(error, result.stderr)
        records = map(json.loads, self.trace.read_text().splitlines())
        return [Invocation(Path(cwd), tool, args) for cwd, tool, args in records]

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

    def test_invalid_archive_is_never_extracted(self):
        for platform, artifact in (("Linux x86_64", "linux-x64"), ("Linux aarch64", "linux-arm64"),
                                   ("Darwin arm64", "darwin-arm64"), ("Darwin x86_64", "darwin-x64")):
            with self.subTest(platform=platform):
                calls = self.run_setup(1, PLATFORM=platform)
                self.assertEqual(["uname", "curl"], [call.tool for call in calls])
                self.assertIn(f"-{artifact}.tar.gz", " ".join(calls[1].args))
                self.assertEqual([], list(self.tools.iterdir()))

    def test_cached_tools_restore_and_run_checks_from_the_checkout(self):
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
            "dotnet test ForgeTrust.AppSurface.Core.Tests --no-restore",
            "dotnet build examples/aspire-apphost --no-restore",
            "pnpm --dir Web run assets:typecheck",
            "pnpm --dir Web run assets:test",
        ):
            tool, *args = command.split()
            self.assertIn(Invocation(self.checkout, tool, args), calls)
        self.assertEqual("unchanged", bashrc.read_text())
        shell = subprocess.run(
            ["/bin/bash", "-ec", 'source "$HOME/.local/share/appsurface/env.sh"; '
             'echo "$DOTNET_ROOT"; command -v dotnet node pnpm task'],
            cwd=self.base, env=self.env, text=True, capture_output=True, check=True)
        self.assertEqual([self.sdk_home, self.sdk_home / "dotnet", self.node_bin / "node",
                          self.node_bin / "pnpm", self.task_home / "task"],
                         [Path(line) for line in shell.stdout.splitlines()])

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
