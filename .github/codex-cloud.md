# AppSurface in Codex Cloud

Use the same two settings for each [Codex Cloud environment](https://learn.chatgpt.com/docs/environments/cloud-environments#create-and-publish-an-environment).
The checkout supplies the installer and startup instructions, so changes to either travel with the branch.

1. In **Settings → Codex Cloud → Environments**, create an environment for
   [forge-trust/AppSurface](https://github.com/forge-trust/AppSurface). Choose a revision containing
   [agent-setup.sh](../agent-setup.sh) and this guide. Use a clean checkout on Linux x64.
2. Start with **Only me**, no secrets or deployment credentials, and restricted internet access.
   Enable the [package manager domains](https://learn.chatgpt.com/docs/environments/cloud-environments#connect-to-services)
   for npm and GitHub releases. Add `api.nuget.org`, `nodejs.org` and `dotnetcli.blob.core.windows.net`.
3. Use these settings from the AppSurface checkout root. If setup starts in a parent directory, adjust
   the path to the script, for example `bash AppSurface/agent-setup.sh`.

| Field | Value |
| --- | --- |
| Install script | `bash ./agent-setup.sh` |
| Start skill | Read and follow the “Start a task” section of `.github/codex-cloud.md` in the AppSurface checkout. |

Run setup, check for **Setup passed** and review `git status --short` before publishing. Open a new
task in the published environment and run the first-task checks below.

## Start a task

Read [AGENTS.md](../AGENTS.md). AppSurface is a library monorepo. Start only the services needed for
the selected example or tests. In each new Bash shell, change to the checkout root and run

```bash
source "$HOME/.local/share/appsurface/env.sh"
```

For the first task after publishing, verify the tools and checkout. Compare the SDK and pnpm versions
with [global.json](../global.json) and [Web/package.json](../Web/package.json).

```bash
dotnet --version
node --version
pnpm --version
task --version
dotnet test ForgeTrust.AppSurface.Core.Tests --no-restore
pnpm --dir Web run assets:typecheck
git merge-base HEAD origin/main
task evidence:plan
git status --short
```

After a branch refresh, run `dotnet tool restore`, `dotnet restore ForgeTrust.AppSurface.slnx --locked-mode`
and `pnpm --dir Web install --frozen-lockfile` if dependencies changed or build inputs are missing.
For toolchain changes, repeat setup and [republish the environment](https://learn.chatgpt.com/docs/environments/cloud-environments#reuse-and-update-saved-state).
Check a new task after republishing. Existing tasks keep their previous state.

Build and test the affected projects, then run [local verification](../CONTRIBUTING.md#local-verification)
with `task evidence`. The default comparison requires `origin/main` and enough history to find the merge base.
Report any checks the environment cannot run.

## What setup covers

The installer needs a Git checkout, Bash, curl, tar, gzip, SHA-256 and SHA-512 utilities, and the
[.NET runtime libraries](https://learn.microsoft.com/dotnet/core/install/linux-ubuntu#dependencies).
It selects Linux or macOS tools for x64 or arm64. Prefer Linux x64 for cloud tasks because some
[AppHost examples](../examples/aspire-apphost/) have platform-specific lockfiles only for Linux x64
and macOS arm64. On Linux arm64, even a locked restore can create untracked
`packages.linux-arm64.lock.json` files for projects missing that platform's lockfile.
Keep those files out of unrelated changes.

- The script verifies archive checksums before unpacking Node 24, [Task v3](https://taskfile.dev/),
  and the exact .NET 10 SDK. It installs the workspace's pnpm with that Node installation.
- It restores the [local .NET tools](../.config/dotnet-tools.json), prepares the
  [pinned Aspire bundle](./scripts/setup-pinned-aspire-bundle.sh), restores the solution in locked mode
  and installs the [Web workspace](../Web/pnpm-workspace.yaml) with its frozen lockfile.
- It runs the [Core tests](../ForgeTrust.AppSurface.Core.Tests/), builds the
  [Aspire example](../examples/aspire-apphost/README.md), and runs Web type checks and asset tests.
  The [RazorWire tests](../Web/ForgeTrust.RazorWire/package.json) rebuild generated assets. Use a clean
  checkout so setup cannot overwrite local edits to those files. Run `task build` for a full solution build.
- Docker and browsers are separate capabilities. Check `docker info` and image registry access for
  [PostgreSQL fixtures](../PostgreSql/ForgeTrust.AppSurface.PostgreSql.Testing.Tests/) and
  [Keycloak](../examples/auth-aspire-keycloak-apphost/README.md).
  [RazorWire browser tests](../Web/ForgeTrust.RazorWire.IntegrationTests/README.md) need Chromium,
  browser download access and its OS libraries.

Versioned tools live under `$HOME/.local/share/appsurface`. Rerunning setup reuses installed tools and
rechecks restores and tests. The script leaves shell profiles alone and replaces `env.sh` only on success.
It exits nonzero on failure. Check the failing command before retrying, since a previous `env.sh` may
still exist. Give environments with different toolchains separate home directories.

Leave both legacy variables unset for normal setup. `BE_RESTORE=0` skips the entire standard installation
and its checks. `FE_RESTORE_PATTERNS` requests an additional `yarn install --immutable` for each matched
directory containing a package.json, even with `BE_RESTORE=0`. It takes semicolon-separated shell globs
relative to the checkout and requires an existing Yarn installation. The Web workspace uses pnpm.

When changing the installer, run `python3 -B scripts/tests/test_agent_setup.py` for the
[offline regression tests](../scripts/tests/test_agent_setup.py). Update the architecture checksums
with the corresponding [Node releases](https://nodejs.org/dist/) and
[Task releases](https://github.com/go-task/task/releases) when changing their pins.
