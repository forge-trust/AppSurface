# Contributing to AppSurface

AppSurface maintains a coordinated release contract. This file explains the contribution rules that feed the public release surface.

## Feedback path

AppSurface treats docs and onboarding feedback as product input, not as a second-class support queue. File issues when a package, example, README, or release note leaves you unable to reproduce the intended path.
For quick access, use GitHub's issue template chooser: [choose an issue template](https://github.com/forge-trust/AppSurface/issues/new/choose).

- Use the [**Bug report** issue form](https://github.com/forge-trust/AppSurface/issues/new?template=bug_report.yml) when behavior is broken or surprising.
- Use the [**Feature request** issue form](https://github.com/forge-trust/AppSurface/issues/new?template=feature_request.yml) when you can name a focused product capability, API shape, workflow, or example that would remove friction.
- Use the [**Docs or developer experience feedback** issue form](https://github.com/forge-trust/AppSurface/issues/new?template=docs_feedback.yml) when the code may work, but the route to understanding it is unclear.
- Do not use public issue forms for suspected vulnerabilities, leaked secrets, or exploit details. Use the [security policy](./SECURITY.md) and report sensitive findings privately.
- Include the command, page, example, package, or API where the confusion started. The sharpest reports name the exact step that failed and the next thing you expected to see.
- If you are unsure whether something is a bug, feature request, or docs gap, file the docs/DX form and explain the behavior you expected.

Avoid broad requests such as "improve the docs" without a concrete page, task, or decision point. Narrow feedback is easier to verify and much more likely to turn into a useful change.

## Local setup

Install **.NET SDK 10.0.405 or a newer .NET 10 SDK**, as selected by the repository's [`global.json`](https://github.com/forge-trust/AppSurface/blob/main/global.json), then restore and build from the repository root before opening a pull request. The `latestFeature` roll-forward policy picks the newest installed stable 10.0 SDK at or above the pin, so routine SDK updates need no repository change. It does not accept .NET 11: moving to a new major version is a deliberate change to CI, tests and docs. Prerelease SDKs are not selected. See Microsoft's [SDK selection reference](https://learn.microsoft.com/dotnet/core/tools/global-json) when diagnosing a missing SDK.

```bash
dotnet restore
dotnet build
```

[CI jobs](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml) that build the current checkout install exactly 10.0.405 in a job-owned SDK directory under the runner's temporary directory. This keeps isolated package consumers outside the checkout on the same SDK through `PATH` and `DOTNET_ROOT`, even when the hosted image contains a newer major SDK. Keep the setup inputs, coverage SDK constant and root pin coordinated when advancing the toolchain. Workflow contracts check their agreement. The [frozen package selection study](https://github.com/forge-trust/AppSurface/blob/main/.github/studies/issue-780/README.md) and its replay retain the SDK recorded for the historical checkout. Package caches, consumer target frameworks and coverage thresholds are unchanged.

A newer local SDK can report analyzer or formatting differences that CI does not. Reproduce CI with exactly 10.0.405. Some evidence scripts, such as [`verify-cloudtasks-activation.sh`](https://github.com/forge-trust/AppSurface/blob/main/scripts/verify-cloudtasks-activation.sh), reject any other version. If a newer 10.0 SDK is installed beside it, run them with a .NET host directory whose only 10.0 SDK at or above the pin is 10.0.405, because roll-forward otherwise selects the newer one.

Run the sample or package-specific command you changed, and include that command in your pull request notes. For broad changes, also run the full test suite and coverage command listed in [Local verification](#local-verification).

### Repository tasks

Install [Task v3](https://taskfile.dev/docs/installation) to run common contributor commands by name.
Run `task` from the checkout to list them, or `task --dry build` to see the underlying command.
The [root Taskfile](https://github.com/forge-trust/AppSurface/blob/main/Taskfile.yml) runs commands from
the repository root, even when invoked from a subdirectory. Use root-relative project paths.

| Command | When to use it |
| --- | --- |
| `task restore` | Check that the solution restores with the committed NuGet lock files. |
| `task build` | Build the solution. |
| `task test` | Build and run the solution's tests. After a matching build, use `task test -- --no-build`. Projects that opt in to [test sharding](./guides/test-sharding.md) run as several parallel test hosts and print one summary per host. |
| `task format:check` | Check whether .NET formatting would change files. Use `task format` to apply the edits. |
| `task evidence:plan` | Preview the checks selected for changes against `origin/main`. |
| `task evidence` | Run the selected checks or reuse the verified pass for unchanged worktree inputs. See [local verification](#local-verification) for scope and prerequisites. |
| `task coverage` | Run the [compatibility coverage script](https://github.com/forge-trust/AppSurface/blob/main/scripts/coverage-solution.sh) for the entire solution. It requires Bash and defaults to a non-sandboxed host. Configure it through the script's environment variables. |

Pass arguments to the underlying command after `--`. For example, run one test project with
`task test -- ForgeTrust.AppSurface.Core.Tests`, or compare against another revision with
`task evidence:plan -- --base HEAD~1`. Run the underlying `dotnet` commands directly if you prefer.

## Working on docs

Documentation changes should explain both how to use an API and why a reader would choose it. When a docs change touches public behavior, update the package-level README, repository-level entry point, or release note surface that helps someone discover the change.

For repository command choices, start with the [script inventory](./guides/script-inventory.md) for the audited source baseline and the [repository tooling guide](./guides/repository-tooling.md) for audience, prerequisites, command-form selection, and migration criteria.

Good docs pull requests usually include:

- Reference content for API shape, defaults, constraints, and examples.
- Decision guidance that explains when to use the API and when another approach fits better.
- Pitfalls that call out ordering requirements, generated output, hosting assumptions, or common mistakes.
- Verification notes for commands, links, snippets, or examples that were checked.
- For shared package-policy text, follow the [PackageIndex release-guidance maintainer guide](./tools/ForgeTrust.AppSurface.PackageIndex/README.md#release-guidance) instead of hand-copying `## Release Guidance` prose across package READMEs.

## Filesystem paths

Use the shared utility whenever its contract fits. For new or changed code that builds a child beneath a known root, use `PathUnder` for every child, including string literals. A later change from a literal to a parameter then keeps the same containment check. This rule also applies to equivalent uses of `Path.Combine`, `Path.Join`, `Path.GetFullPath(child, root)`, interpolation, and concatenation.

| Intent | API |
| --- | --- |
| Build a framework file or directory path under a known root | `PathUtils.PathUnder(root, segments)` |
| Build a full fixture path, including the expected path in an assertion | `TestPathUtils.PathUnder(root, segments)` |
| Build a validated relative filesystem path in a test | `TestPathUtils.RelativePath(segments)` |
| Locate the Git repository root in framework code | `PathUtils.FindRepositoryRoot(startPath)` |
| Locate the AppSurface solution root in tests | `TestPathUtils.FindRepoRoot(startPath)` |

Use `System.IO.Path` for operations such as getting the OS temp root, extracting a filename, or computing the relative path between two existing locations. For example, `TestPathUtils.PathUnder(Path.GetTempPath(), "report.csv")` constructs a path without creating a file. A caller that accepts an arbitrary absolute destination can normalize it with `Path.GetFullPath(destination)`. Where a feature also checks symbolic links or filesystem permissions, retain those checks alongside lexical containment. See the [Core path utilities](./ForgeTrust.AppSurface.Core/README.md#path-utilities).

### Test fixture path policy

Apply the same rule in fixture setup, cleanup, and assertions. Add a project reference to `tests/ForgeTrust.AppSurface.Testing/ForgeTrust.AppSurface.Testing.csproj` and a `Using Include="ForgeTrust.AppSurface.Testing"` entry when introducing the helper to a test project. See the [fixture examples](https://github.com/forge-trust/AppSurface/blob/a74cd01f9e3624b158a4a260de178859de40db9b/tests/ForgeTrust.AppSurface.Testing/README.md#common-migrations).

Use raw composition when the helper itself needs the primitive or the behavior under test requires platform semantics, such as resolving an authored link containing a parent segment. Document that reason at the call site. The existing [fixture policy test](./tests/ForgeTrust.AppSurface.Testing.Tests/TestFixturePathPolicyTests.cs) checks test code, while the PR [path-policy verifier](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#repository-filesystem-path-policy) checks changed production and test source with bound framework symbols. Apply the full rule in review, including literal-only calls. Record a necessary exception for one reviewed occurrence in the [path-policy allowlist](https://github.com/forge-trust/AppSurface/blob/main/tests/ForgeTrust.AppSurface.Testing/path-policy-allowlist.yml), with its category and reason.

### Git-aware pull request check

The [build workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml) runs the [Roslyn path analyzer](./tools/ForgeTrust.AppSurface.Evidence.Validation/PathPolicyAnalyzer.cs) during the Release solution build that PR coverage reuses. It checks every tracked C# file, including linked sources, nested templates, file-based programs and [staged fixtures](./tools/ForgeTrust.AppSurface.Evidence.Validation/PathPolicyStagedPrograms.cs). Code compiled only in Debug is outside this check. The verifier uses the exact PR head and its unique merge base with the event’s target commit. Missing history, missing source ownership and invalid exceptions fail the required check.

For a fast local comparison, use the default Git-scoped command below. To run the full [shared Release build](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#shared-release-build), start from a clean checkout, run `dotnet restore ForgeTrust.AppSurface.slnx --locked-mode` and append `--build-solution` to the command.

The verifier checks resolved `System.IO.Path.Combine` and `Path.Join` calls directly, including literal children, aliases, static imports, generated names, and expected fixture paths. It reports two-argument `Path.GetFullPath(child, root)` when the child is statically relative or has a proven relative-path contract. It also reports a root and child joined by interpolation or the string concatenation operators `+` and `+=` with a directory separator when that value reaches a path-taking parameter of the actual `System.IO.File` or `System.IO.Directory` API. Local assignments and copies are followed within the same method, and an overwrite stops the earlier value from reaching the call. A new filesystem use can make an existing string expression relevant.

The hand-built string rule permits strings used only as URLs, display text, or file contents. Arbitrary absolute-destination normalization with one-argument `Path.GetFullPath`, temporary-directory lookup, and filename extraction also pass. A deliberate platform-semantics exception is allowed only for its exact reviewed occurrence. The occurrence identity uses its source file, containing member, rule, normalized expression, and unique anchor. Line shifts can preserve an unchanged occurrence. Edited expressions, copied occurrences, and new uses require review. The verifier checks every exception for a valid category and reason, uniqueness, and stale or expired entries, including entries outside changed files.

Run this committed-head comparison from the repository root before opening a pull request. When the affected projects include an [Aspire AppHost](./Aspire/ForgeTrust.AppSurface.Aspire/README.md), compiler capture needs the SDK's matching dashboard and DCP. CI runs the [pinned Aspire bundle installer](https://github.com/forge-trust/AppSurface/blob/main/.github/scripts/setup-pinned-aspire-bundle.sh) before the check. Run the same script locally if the SDK reports `ASPIRE009`.

```bash
dotnet run --project tools/ForgeTrust.AppSurface.Evidence.Validation --configuration Release -- path-policy --repository . --base origin/main
```

This command compares committed `HEAD` with the unique merge base of `origin/main` and `HEAD`. Staged, unstaged, and untracked edits do not enter the comparison. Commit the intended changes first, and fetch `origin/main` if its history is missing.

Exit code `0` means the policy passes. Exit code `1` reports a path-policy violation. Exit code `2` means the check could not establish a trustworthy comparison or source context, or an exception is invalid, stale, expired, or ambiguous. Exit code `130` means the run was cancelled. For a violation, use the reported helper guidance and rerun the command. For a check error, follow the diagnostic to restore required Git history or source context, resolve an ambiguous edit, or update/remove the exact exception through review. Do not add an exception to hide a missing comparison or analysis input. Rerun after cancellation.

For full fixture paths, use `TestPathUtils.PathUnder`. Use `TestPathUtils.RelativePath` for a validated relative fixture string. In production, use `PathUtils.PathUnder`. Preserve the root and every child segment, including array entries and named arguments. When a suggestion cannot safely unpack spans, side effects, or a complex expression, rewrite the expression into explicit segments before constructing the path. See the [test path helper guidance](https://github.com/forge-trust/AppSurface/blob/main/tests/ForgeTrust.AppSurface.Testing/README.md#policy-failures) and the [validator reference](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#repository-filesystem-path-policy).

## Command-line tools

Build first-party command-line tools, including executables under `tools/`, on [`ForgeTrust.AppSurface.Console`](./Console/ForgeTrust.AppSurface.Console/README.md). Do not parse `args` by hand. The shared runtime supplies command help, required-option and type checks, and typo suggestions, so each tool does not need its own version of them.

- Give each task a named command with typed options. Do not select behavior with an `--operation` option or infer it from which options are present.
- Keep commands thin. Bind options, pass a typed request to a workflow type, and test that type directly.
- When a tool builds its own command runtime instead of using `ConsoleApp`, register commands with the shared `services.AddCommands(assembly)` helper rather than copying the discovery loop. It is internal, so the console package must grant the tool `InternalsVisibleTo`.
- Document exit codes in the tool README. CliFx returns `1` for usage errors; when callers need to tell those apart from a domain failure, map them at the runner as the [validation tool](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#commands-and-exit-codes) does.
- When renaming commands, update workflows, scripts and docs in the same change. Leave callers that check out a pinned older commit on that commit's syntax.

This rule covers executables that a person or workflow runs. MSBuild tasks, file-based example programs and test fixtures may use what fits. Put the reason for any other exception in the tool README. Existing tools that still need migration: [PackageIndex](https://github.com/forge-trust/AppSurface/issues/977), [Coverage.Dogfood](https://github.com/forge-trust/AppSurface/issues/978), [MarkdownSnippets](https://github.com/forge-trust/AppSurface/issues/979), [Durable.AdoptionMetrics](https://github.com/forge-trust/AppSurface/issues/980).

## Test host configuration

Use the [test host helpers](https://github.com/forge-trust/AppSurface/blob/main/tests/ForgeTrust.AppSurface.Testing/README.md#resolve-automatic-reload-before-creating-a-test-host)
when a fixture owns the host. Apply the fallback before creating an eager web builder or building a deferred
host. Default JSON files still load at startup. To exercise live edits, pass
`--hostBuilder:reloadConfigOnChange=true` to the host or set `DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=true`
for the test invocation. Keep application entry points and caller-owned factories independent.

Choose the narrowest opt-in that covers the test. A host argument takes precedence over the run setting.
In [typed Aspire tests](./Aspire/ForgeTrust.AppSurface.Aspire.Testing/README.md#configuration-reload-in-typed-tests),
profile arguments affect the graph only. Use the invocation setting to enable both activation and graph reload.
[Coverage](./Cli/ForgeTrust.AppSurface.Cli/README.md#test-configuration-reload) and
[test evidence](./Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#test-producer-preview)
set the default in the test host. Its children and [auth factories](./Auth/ForgeTrust.AppSurface.Auth.Testing/README.md#configuration-reload-in-a-factory)
can inherit it. Run production-default checks in an isolated child with both the `DOTNET_` and
`ASPNETCORE_` reload variables absent. Keep the parent environment unchanged.

## Testing child processes

For tests that launch a child process, use a [CliWrap-backed helper](./ForgeTrust.AppSurface.Core/README.md#process-execution-utilities)
that returns the exit code, stdout and stderr. Assert the expected exit code and include both output streams in the
assertion’s failure message. Use `System.Diagnostics.Process` directly when the process wrapper itself is under test.

## Release contract

- AppSurface releases the monorepo in unison. Packages, CLI tooling, examples, and docs-facing behavior all roll into the same next version.
- Pull request titles that land on `main` must follow [Conventional Commits](https://www.conventionalcommits.org/) using release-note-friendly types such as `feat`, `fix`, `docs`, `perf`, `refactor`, `test`, `build`, `ci`, `chore`, or `revert`. The squash-merge title is the durable signal for future automation and changelog grouping.
- Add a new file under `releases/unreleased.entries/` whenever a pull request changes behavior, usage guidance, release policy, examples, or docs consumers would care about in release notes. See the [append-only release-note guidance](./releases/README.md#append-only-unreleased-entries). Do not edit [`releases/unreleased.md`](./releases/unreleased.md) for an ordinary feature pull request; CI rejects that shared-template edit unless the pull request is release preparation or is itself updating the release-contract policy. [AppSurface Docs](./Web/ForgeTrust.AppSurface.Docs/README.md) and [release preparation](./tools/ForgeTrust.AppSurface.Release/README.md#append-only-unreleased-entries) compose the stable template.
- Name the file `YYYY-MM-DD-topic.md`, start it with an exact directive such as `<!-- appsurface:unreleased-entry section="included" -->`, then write the Markdown entry. The section value must be `taking-shape`, `included`, or `migration-watch`. The composer sorts filenames and inserts each entry at the bottom of its declared section, after that section's placeholder bullet. Add a new file for corrections instead of changing another pull request's entry; release preparation archives and removes only the entries it consumed and records their paths in the evidence-digested release manifest.
- Maintainers may apply the `no-unreleased-entry` label only for changes that do not belong in the public release story, such as repo administration or workflow-only cleanup.

## Writing documentation

- Link named concepts to their canonical documentation instead of only mentioning them. When prose names a package, guide, example, workflow, policy, diagnostic family, CLI command, or cross-package concept, add a nearby link to the best start-here or reference page unless the same paragraph already defines it completely.
- Prefer useful cross-links over link noise. Link the first meaningful mention in a section, and link again only when the reader is likely to need the destination without scrolling back.
- Use links to connect concepts, not just files. For example, a release note that mentions [PWA install support](./Web/ForgeTrust.AppSurface.Web/Docs/pwa-install.md) should link to the Web package PWA guide and [PWA example](./examples/web-pwa-install/README.md); a note that mentions [RazorWire auth projection](./Web/ForgeTrust.RazorWire.Auth.AspNetCore/README.md) should link to the RazorWire auth package README or [auth proof example](./examples/auth-web-razorwire-proof/README.md).
- Keep link targets durable. Prefer package READMEs, guides, examples, release notes, and public docs routes over transient PRs, local scratch notes, or maintainer-only recovery material.

## Writing release notes

- Start from the public [release hub](./releases/README.md).
- Keep [`CHANGELOG.md`](./CHANGELOG.md) compact. It is the ledger, not the full story.
- Put detailed adoption notes in the current unreleased page or a tagged release page under [`releases/`](./releases/README.md).
- Capture breaking or behavior-changing updates in the unreleased page even before `v0.1.0`. Finalized migration guidance moves into the tagged release page when the version ships.
- Write for package consumers before maintainers. Start each notable entry with the adopter outcome, the package or app shape it applies to, and the next action a reader can take.
- Link every substantial feature, named concept, workflow, diagnostic family, or package boundary to its best start-here material, such as the package README, guide, example, or CLI proof. Do not leave readers to search the repository after a release note names a capability.
- Define internal phrases in plain language before using them as labels. Prefer "[RazorWire can render allowed, forbidden, and anonymous UI from your existing ASP.NET Core policies](./Web/ForgeTrust.RazorWire.Auth.AspNetCore/README.md)" over opaque shorthand such as "passive auth projection" by itself.
- Keep maintainer evidence, warning IDs, diagnostics, and generated-artifact details after the consumer path unless those details change adoption risk.

## Maintainer workflow

- Use the [release authoring checklist](./releases/release-authoring-checklist.md) when preparing a release.
- Use the [PackageIndex maintainer guide](./tools/ForgeTrust.AppSurface.PackageIndex/README.md) when package manifest, generated chooser, readiness, or README release-guidance policy changes.
- Use the [tagged release template](./releases/templates/tagged-release-template.md) when cutting the first versioned release note.
- Keep private maintainer-only recovery notes outside harvested public docs. In this repository, `.github/` is the safe home for that material.

## Local verification

For routine edit and review cycles, run the build and focused tests for the affected projects. Reuse their worktree-local build outputs and the shared developer package caches for ordinary restores. Keep the isolated restores and feeds required by packaging and compatibility checks.

Before pushing substantive changes, run the repository-selected final evidence after the last relevant edit. Run a separate full-solution build or test pass when needed to cover an obligation outside that selection.

```bash
dotnet run --project tools/ForgeTrust.AppSurface.Evidence.Validation --configuration Release -- local-plan
dotnet run --project tools/ForgeTrust.AppSurface.Evidence.Validation --configuration Release -- local
```

For full coverage the [evidence validator](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#ci-collection-overlap-and-scheduling)
builds the solution once and runs exclusive projects first. It then prioritizes CLI, Durable PostgreSQL, Aspire and Docs in that order.
Each runner has two slots for test hosts, including hosts of exclusive projects. One
[PostgreSQL reservation](./guides/test-sharding.md#postgresql-in-solution-coverage) lets database
tests share the runner with unrelated work. Project durations can overlap.
Use the total in `coverage/timings.json` for elapsed collection time.
The [lifecycle selection](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#lifecycle-selection)
assigns overlapping tests to the coverage jobs. Use the [focused build checks](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#focused-build-checks)
to reproduce a Config, Keycloak or Durable transport check independently.

The validator keeps the latest compact proof and latest failure diagnostics in `TestResults/repository-evidence/local/` for each worktree. Use its default for final validation. It reuses the verified pass when the current inputs and retained archive both match. Run `task evidence -- --fresh true` to execute the selected checks again with compact retention, or give `--output` a fresh path to keep the unpacked outputs of a new run. If cleanup is unconfirmed, execution pauses in that worktree and `local-plan` remains available after the prior validator releases its lock. See the [validation tool reference](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#local-development) for recovery, retained files and package-cache behavior.

Up to **four fresh validations** can run at once in separate worktrees when disk space permits.
Run `task evidence` once. The fifth caller waits in ticket order and starts automatically.
A second writer in the same checkout still gets a busy error. Planning and verified reuse in other
worktrees remain available. Use Ctrl+C to cancel your wait. See the
[local validation queue](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#machine-wide-local-validation)
for disk waits, the `--fresh true` and `--output` rules, and recovery after an interrupted producer.

Managed validation lists retained scratch before each run. If fresh producers are deferred, follow
[retained workspaces and disk pressure](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#retained-workspaces-and-disk-pressure)
to check the per-run journal, storage budget and recovery steps. Keep interrupted evidence and isolated
package restores intact. A newer compact ZIP can omit data from a previous attempt.

The separate [repository path-policy check](#git-aware-pull-request-check) compares committed `HEAD` with a target ref and does not include working-tree edits. Run it after committing the intended source changes when you need the same changed-source comparison used by PR CI.

The C# repository evidence tool uses the shared [evidence policy](https://github.com/forge-trust/AppSurface/blob/main/.github/evidence.policy.json) and compares the working tree with `origin/main` by default. `local-plan` prints the selected profile, producers, and obligations; `local` executes and verifies the selected evidence on the current OS. Add `--base <revision>` to select another comparison base, or `--scope all|native|coverage|packages` to plan or run one lane. Use `all` for the complete local policy selection; a scoped pass closes only its selected lane. `selection.json` exposes `requiresNativeCoverage` from the root policy selection. Changes confined to a mapped leaf package or one test project take a [scoped patch coverage route](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#scoped-patch-coverage-routes) that runs only the affected test projects, usually in about a minute instead of a full-solution pass. Project files and `packages*.lock.json` files in those directories are the exception: changing one runs full-solution coverage. Add `--scope coverage --full-coverage true` to run the repository-wide gate that every push to `main` runs. After adding a project or a project reference, regenerate the routes with `scoped-routes --mode write`. Other non-Keycloak test-only changes outside those scoped routes use the direct patch gate; Keycloak test-only changes that select repository-wide PR coverage retain the required ARM64 supplements. Source-code changes combine coverage and package checks, with native fan-in on PRs. Package checks may still be affected by ignored local artifacts in inspected paths; ignore status does not skip a package failure. See the [coverage fan-in guide](./guides/coverage-fan-in.md) and the [validation tool reference](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md) for coverage gates, evidence output, and CI behavior. The standalone `coverage-solution.sh` remains an unconditional compatibility command; it is not the current `build.yml` evidence path.

### Documentation publishing and recovery

The [build workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml)
exports and validates docs on pull requests. Pushes to `main` and manual runs selecting `main` also
hydrate release archives, upload the `github-pages` artifact, and publish it. Manual runs on other
branches validate the export without publishing. Deployment requires a successful export, build,
and coverage evidence gate, and stops on cancellation. The gate accounts for intentional skips
such as the pull-request-only path check. Keep the explicit job results and `!cancelled()` on
deployment so [GitHub's default status check](https://docs.github.com/en/actions/reference/workflows-and-actions/expressions#status-check-functions)
doesn't skip the entire deployment when an earlier optional check is skipped.

Both the build workflow and the
[release publisher](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/release-publish.yml)
share a `github-pages` deployment concurrency group across runs. The release deployment holds this
lock through verification of the public version catalog, docs root, exact tree, and release-manifest
digest, so a queued build cannot replace the site during those reads. Private release-asset digest
verification follows in `verify-public-docs`; final GitHub Release publication still requires both
the locked deployment and that asset verification to succeed. Builds and exports can still run in parallel. The
[concurrency queue](https://docs.github.com/en/actions/how-tos/write-workflows/choose-when-workflows-run/control-workflow-concurrency)
uses `queue: max` so a new build does not replace a pending release deployment. GitHub allows up to
100 pending jobs in that group; job readiness determines queue order, so an older commit can still
publish later if its export takes longer.

The Pages artifact is retained for seven days so a failed deployment can be retried without
rebuilding the docs. Each artifact also contains the [release archives and version catalog](./guides/version-switching.md)
hydrated during export; queuing and retries do not refresh that snapshot. Before rerunning only
the deployment, confirm that both the selected commit and release catalog are still intended.
If a release was published or its docs assets or catalog changed after export, rerun the export
from current `main` before deploying, even when the selected commit has not changed.

If `deploy-appsurface-docs` times out in `syncing_files` after a successful
export, inspect its logs and [GitHub Status](https://www.githubstatus.com/) before rerunning the
deployment job. The pinned [deploy-pages action](https://github.com/actions/deploy-pages) caps its
timeout at ten minutes; a larger timeout input cannot extend that limit. The release deployment
job reserves fifteen minutes for deployment plus public verification without extending the action's
ten-minute bound.

If the artifact has expired, rerun `export-appsurface-docs` and its dependent deployment from the
current `main` run, or start a fresh manual run with `gh workflow run build.yml --ref main`.
See [rerunning jobs](https://docs.github.com/en/actions/managing-workflow-runs-and-deployments/managing-workflow-runs/re-running-workflows-and-jobs)
for the Actions UI and CLI options. Repeated synchronization timeouts with a valid artifact need
Pages service investigation; deployment serialization does not resolve a backend outage.

### CI test-result diagnostics

The [tool-manifest-only exception](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#tool-manifest-coverage-selection)
uses the direct patch gate for an existing local-tool manifest update with optional new release entries.
All four evidence producers, their obligations, and the 95/85 aggregate and applicable patch coverage
thresholds remain required. Mixed implementation or policy changes retain native coverage selection.

The current [build workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml) resolves the shared evidence policy first. Coverage selections run full solution coverage and a separate packed Durable consumer proof. The native coverage-security matrix and PR fan-in run when the root policy selection includes coverage plus another producer and the tool manifest exception does not apply. Non-Keycloak test-only selections and qualifying tool updates use the direct patch gate; Keycloak test-only selections use native fan-in. The consumer
job runs the same [packed-consumer verification](https://github.com/forge-trust/AppSurface/blob/main/Durable/verify-packed-consumers.sh) with the exact
coverage SDK and locked restore. Its failure blocks the build and downstream documentation export.
The coverage lane runs the complete solution through the C# repository evidence validation tool and preserves the existing aggregate and patch gates; see the [coverage fan-in guide](./guides/coverage-fan-in.md) for the current workflow and artifact layout.
Keeping the packed consumer proof in its own job preserves the build job's 60-minute budget for solution verification; it does not reduce the selected tests, change exclusive scheduling, or relax either coverage gate.

For a transient coverage failure, use **Re-run all jobs** if the Observation worker passed and solution
coverage still needs to be collected. The worker and collector must run in the same attempt. If the worker
failed or the final gate can reuse a valid collection, use **Re-run failed jobs**. See the
[coverage retry table](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#rerunning-failed-coverage-jobs)
for artifact lifetimes and other cases.

The direct Codecov-mode patch gate follows the [CLI's documented no-measurable-points behavior](./Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-coverage-gate). The required [v3 native fan-in](./guides/coverage-fan-in.md#current-ci-path) accepts independently verified `notApplicable` dimensions when the approved collector reports zero changed points. Measured composed patch dimensions must meet the patch thresholds. Primary patch metrics are diagnostic, and the independent primary aggregate gate must also pass. Ignored local artifacts in paths the existing package checks inspect can still cause a package-check failure. Review the package diagnostics and remove or resolve unintended local artifacts.

The GitHub Actions full-solution coverage lane publishes a bounded, failure-first test summary from
the AppSurface-managed JUnit output. The CLI owns this report alongside its slow-test diagnostics:
it names failed projects and test cases, includes safely truncated failure detail, and never exceeds
the GitHub step-summary limit. This summary deliberately replaces the per-project GitHub Actions
test logger in the broad coverage lane, which can exceed that limit as the suite grows. Download the
`coverage-collection-diagnostics` artifact for the complete JUnit XML and per-project `dotnet test` logs under `coverage/`,
especially for fork pull requests where [Codecov test-result reporting](https://docs.codecov.com/docs/test-analytics)
is unavailable without a repository token.

The coverage run treats missing or malformed JUnit evidence as a diagnostics warning, never as a
replacement failure for the original test result; use the artifact and the coverage-step log to
diagnose that condition.

The [Package Artifacts workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/package-artifacts.yml) reclaims the preinstalled
Android toolkit at `/usr/local/lib/android` before restore or proof work on its disposable GitHub-hosted
Linux runner. This .NET/Node job does not use Android. Preparation rejects other runner environments,
reports available blocks and inodes before and after, and preserves .NET, Node, NuGet caches, checkout
files, proof workspaces, package archives, and diagnostic evidence. The executable
[runner-preparation guard checks](https://github.com/forge-trust/AppSurface/blob/main/.github/tests/package_runner_capacity_tests.py) exercise the actual
workflow shell with a recording `sudo`; they do not reclaim space on a developer machine. If the job
reports `No space left on device`, inspect its disk diagnostics and the uploaded package-consumer logs
before changing cache ownership, artifact retention, or verification requirements.

The compatibility `coverage-solution.sh` wrapper requires a non-sandboxed host by default and fails before discovery, cleanup, build, or tests when an explicit sandbox marker is enabled. Set `COVERAGE_REQUIRE_NON_SANDBOX=false` only when a restricted compatibility-script run is intentional. The current repository evidence producer also requires a non-sandboxed host for its collection command; see the [non-sandboxed runner reference](./Cli/ForgeTrust.AppSurface.Cli/README.md#require-a-non-sandboxed-runner).

When the compatibility CLI gate uses `COVERAGE_GATE_DIFF_BASE` to select a patch comparison, it also writes
`TestResults/coverage-merged/coverage-patch-targets.json` and
`TestResults/coverage-merged/coverage-patch-targets.md`, even without patch thresholds. Read the
brief, open each `path:line`, identify the relevant test project, run
`dotnet test <project> --no-restore`, then run the full coverage lane and one final full gate.
An empty active queue means the patch is fully covered for the selected gate semantics. Clearing
`COVERAGE_GATE_DIFF_BASE` intentionally runs a nonpatch gate and removes those two target files.
The output stays untracked through the existing `TestResults` ignore rule; do not add target
filenames to `.gitignore`. See the [CLI target-artifact guidance](./Cli/ForgeTrust.AppSurface.Cli/README.md#agent-actionable-patch-targets)
for `--no-clean`, `ASCOV019`, and optional retention in an existing CI artifact upload.
