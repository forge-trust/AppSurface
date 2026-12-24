# AppSurface in Codex Cloud

Create one [Codex Cloud environment](https://learn.chatgpt.com/docs/environments/cloud-environments#create-and-publish-an-environment)
per workflow. Both profiles use the same [installer](../agent-setup.sh) and startup instructions.

| Profile | Install script from the checkout root | Choose it for |
| --- | --- | --- |
| Core | `APPSURFACE_PROFILE=core bash ./agent-setup.sh` | Focused .NET library and configuration changes |
| Full (default) | `APPSURFACE_PROFILE=full bash ./agent-setup.sh` | General development, Web, RazorWire, Aspire and solution-wide work |

Core restores the [Core tests](../ForgeTrust.AppSurface.Core.Tests/) and the
[configuration example](../examples/config-key-contract/README.md) with their lockfiles. It needs no Node,
pnpm, Aspire, running services or credentials. Full restores the entire solution in locked mode, prepares the
[pinned Aspire bundle](./scripts/setup-pinned-aspire-bundle.sh) and installs the
[Web workspace](../Web/pnpm-workspace.yaml) with its frozen lockfile.

Both profiles run the configuration example and Core tests in Release. Full also builds the
[Aspire example](../examples/aspire-apphost/README.md) and runs Web type checks and asset tests.
The [RazorWire tests](../Web/ForgeTrust.RazorWire/package.json) rebuild generated assets.
Use a clean checkout to protect local edits. Run `task build` for a full solution build.

## Configure an environment

1. In **Settings → Codex Cloud → Environments**, create an environment for
   [forge-trust/AppSurface](https://github.com/forge-trust/AppSurface). Choose a revision containing
   this guide. Use Linux x64 when available.
2. Start with **Only me**, no secrets or deployment credentials, and restricted internet access.
   Enable the [package manager domains](https://learn.chatgpt.com/docs/environments/cloud-environments#connect-to-services)
   for GitHub releases and NuGet. Allow `api.nuget.org` and `dotnetcli.blob.core.windows.net`.
   Full also needs npm and `nodejs.org`.
3. Set **Environment variables** to include `APPSURFACE_HOME=/workspace/.appsurface`. This keeps tools,
   caches and temporary files outside `/workspace/AppSurface`. Make the variable available to both setup
   and new tasks. Omit it to use `$HOME/.local/share/appsurface` when the home directory is writable.
4. Copy one **Install script** from the table. If setup starts in `/workspace`, use the absolute script
   path, for example `APPSURFACE_PROFILE=core bash /workspace/AppSurface/agent-setup.sh`.
5. Use this **Start skill** for both profiles.

   > Read and follow the “Start a task” section of `.github/codex-cloud.md` in the AppSurface checkout.

Before setup, check that `$APPSURFACE_HOME/tmp` has no Git ancestor. A sandbox can create a synthetic
`/workspace/.git` as well as `/tmp/.git`. Leave both markers intact. If the installer reports a marker,
choose another writable home outside Git trees. If the marker exists only in the shell sandbox,
request approval to run the same install command outside that sandbox.

Check for **Setup passed** and review `git status --short` before publishing. Open a new task in
the published environment. If the task cannot find the Start skill, follow the section below directly.

## Start a task

Read [AGENTS.md](../AGENTS.md) and [CONTRIBUTING.md](../CONTRIBUTING.md). Use the isolated checkout
provided for this task. Create a separate Git worktree only if requested. Start only the services needed
for the selected example or tests. In each new Bash shell, change to the checkout root and run

```bash
source "${APPSURFACE_HOME:-$HOME/.local/share/appsurface}/env.sh"
```

On the first task after publishing, confirm the profile, tools and checkout. Expect `PASS 10/10`
from the configuration example and no Core failures. A Windows-only test skips on Linux.
When the Linux sandbox adds `/workspace/.git`, the [Core path tests](../ForgeTrust.AppSurface.Core.Tests/PathUtilsTests.cs)
can mistake the shared temporary directory for a Git checkout. In that case, use the following
`-e` override on Core test runs. It changes only the test host's temporary directory and preserves
the parent shell's NuGet cache and locking paths.

```bash
echo "$APPSURFACE_PROFILE"
dotnet --version
task --version
dotnet run --project examples/config-key-contract --no-restore -c Release
if [[ -e /workspace/.git ]]; then
    (
        test_tmp=$(mktemp -d /dev/shm/appsurface-core.XXXXXXXX) || exit 1
        trap 'rm -rf -- "$test_tmp"' EXIT
        dotnet test ForgeTrust.AppSurface.Core.Tests --no-restore -c Release -e "TMPDIR=$test_tmp"
    )
else
    dotnet test ForgeTrust.AppSurface.Core.Tests --no-restore -c Release
fi
if [[ "$APPSURFACE_PROFILE" == full ]]; then
    node --version
    pnpm --version
    pnpm --dir Web run assets:typecheck
fi
git merge-base HEAD origin/main
task evidence:plan
git status --short
```

If a branch refresh changed dependencies or removed build inputs, rerun the selected install command
in a clean checkout. In Core, use `dotnet restore <project> --locked-mode` for additional .NET projects.
For toolchain or profile changes, repeat setup and [republish the environment](https://learn.chatgpt.com/docs/environments/cloud-environments#reuse-and-update-saved-state).
Check a new task after republishing. Existing tasks keep their previous state.

Build and test the affected projects, then run [local verification](../CONTRIBUTING.md#local-verification)
with `task evidence`. The default comparison requires `origin/main` and enough history to find the merge base.
Use Full when the selected checks need Web or Aspire. Report any checks the environment cannot run.

## Tools and sandbox settings

The installer needs a Git checkout, Bash, Python 3.9+, curl, tar, gzip, SHA-256 and SHA-512 utilities, and the
[.NET runtime libraries](https://learn.microsoft.com/dotnet/core/install/linux-ubuntu#dependencies).
It selects Linux or macOS tools for x64 or arm64. Prefer Linux x64 for cloud tasks because some
[AppHost examples](../examples/aspire-apphost/) have platform-specific lockfiles only for Linux x64
and macOS arm64. On Linux arm64, even a locked restore can create untracked
`packages.linux-arm64.lock.json` files for projects missing that platform's lockfile.
Keep those files out of unrelated changes.

Both profiles verify checksums before unpacking [Task](https://taskfile.dev/) and the exact .NET 10
SDK from [global.json](../global.json), then restore [local tools](../.config/dotnet-tools.json).
Full also verifies Node 24 and installs the pnpm version from [Web/package.json](../Web/package.json).
Docker and browsers are separate capabilities. Check `docker info` and registry access for
[PostgreSQL fixtures](../PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing.Tests/) and
[Keycloak](../examples/auth-aspire-keycloak-apphost/README.md).
[RazorWire browser tests](../Web/ForgeTrust.RazorWire.IntegrationTests/README.md) need Chromium and its OS libraries.

`APPSURFACE_PROFILE` accepts `core` or `full`. Leaving it unset selects Full. The installer rejects
empty values, unknown profiles and positional arguments. It reuses installed tools, repeats restores
and checks, and replaces `env.sh` only on success. A failure exits nonzero and can leave a previous
profile active. Open a fresh shell after switching profiles. Shell startup files stay unchanged.

Use a private, writable, absolute `APPSURFACE_HOME` outside Git worktrees, without a colon. The
generated `env.sh` records the selected profile and tool paths. It applies the same settings during
setup and in later shells.

- `DOTNET_CLI_HOME` defaults to `$APPSURFACE_HOME`. NuGet packages and XDG data, config and cache
  default to its `packages`, `data`, `config` and `cache` subdirectories. Existing nonempty values win.
  Keep the same settings across shells and share `NUGET_SCRATCH` when sharing NuGet caches.
- `DOTNET_PROCESSOR_COUNT` defaults to `4`. Set it in the environment for a different allocation.
  Setup disables .NET telemetry and ASP.NET development certificate generation.
- `TMPDIR` uses `$APPSURFACE_HOME/tmp`. See [Start a task](#start-a-task) for the Core test override
  when the task sandbox adds a Git marker after setup.
- If first-run NuGet initialization fails creating the `NuGet-Migrations` mutex, check the writable
  directories first. If the sandbox blocks mutex creation, request approval to retry the same install
  command outside the shell sandbox with the same environment settings.

## Compatibility and maintenance

Leave both legacy variables unset for normal setup. `BE_RESTORE=0` skips the entire standard installation
and its checks. `FE_RESTORE_PATTERNS` requests an additional `yarn install --immutable` for each matched
directory containing a package.json, even with `BE_RESTORE=0`. It takes semicolon-separated shell globs
relative to the checkout and requires an existing Yarn installation. The Web workspace uses pnpm.

When changing the installer, run `python3 -B scripts/tests/test_agent_setup.py` for the
[offline regression tests](../scripts/tests/test_agent_setup.py). Update the architecture checksums
with the corresponding [Node releases](https://nodejs.org/dist/) and
[Task releases](https://github.com/go-task/task/releases) when changing their pins.
