# ForgeTrust.AppSurface.Evidence.Cli

`ForgeTrust.AppSurface.Evidence.Cli` supplies the internal workflow used by the public `appsurface evidence` commands. Most adopters install the [AppSurface CLI](../../Cli/ForgeTrust.AppSurface.Cli/README.md), not this package directly.

Start with the [EvidenceHost guide](../../start-here/evidencehost.md). The workflow reads only explicit policy and diff inputs; it does not scan consumer assemblies, discover test projects, provision third-party services, or report outbound usage telemetry. The preview [`test` producer](#test-producer-preview) lists the tests of the projects a policy declares; it never searches for projects.

See the canonical [producer reuse guide](../../guides/evidence-reuse.md) for complete input declarations, optional multi-file report custody, cooperative child lifetime, reuse/audit CLI behavior, and candidate 1.1 constraints.

<!-- appsurface-release-guidance: begin -->
## Release Guidance

AppSurface ships as a coordinated package family. Before installing this package
from a prerelease feed, check the [package chooser](https://github.com/forge-trust/AppSurface/blob/main/packages/README.md) and [release hub](https://github.com/forge-trust/AppSurface/blob/main/releases/README.md)
for current release risk, migration guidance, and readiness.
<!-- appsurface-release-guidance: end -->

## Command workflow

```bash
appsurface evidence init --sample
appsurface evidence doctor --path src/Orders/SubmitOrder.cs
appsurface evidence explain --path src/Orders/SubmitOrder.cs
appsurface evidence run --diff-file artifacts/changed.patch --solution App.slnx
appsurface evidence verify TestResults/evidence/evidence-manifest.json
```

| Command | Behavior |
| --- | --- |
| `init --sample` | Creates a marked, non-overwriting policy, host skeleton, and local README. `--force` may replace only previously marked starter files. |
| `doctor` | Resolves policy and diff, checks selected Docker and browser prerequisites, and reports [envelope verification status](#doctor-preflight). |
| `explain` | Writes the resolved plan and a human-readable summary without running producers. |
| `run` | Runs selected built-in `coverage`, [scoped coverage](#scoped-patch-coverage) and preview [`test`](#test-producer-preview) evidence one producer at a time, writes a canonical plan/manifest/summary, and writes a GitHub step summary when available. Once the new plan passes validation, the command deletes the earlier manifest, summary and the selected `test` and scoped coverage producers' artifact directories before starting producers, so a cancelled rerun cannot leave an old passing manifest or receipt behind. Consumer-owned browser/E2E or resource-backed producers run through the separate Aspire EvidenceHost package. |
| `verify` | Recomputes binding and digest verification and checks every manifest-listed artifact on disk, without running any producer. See [Verifying evidence](#verifying-evidence). |

The `explain` summary labels a profile as an `explicit no-evidence profile` only when it declares no resources, producers, or obligations. A profile with resources or producers and no obligations still lists those requirements and shows `Obligations: none`.

Both `explain` and `run` write `evidence-summary.json` beneath the selected output directory using the [Core path helper](../../ForgeTrust.AppSurface.Core/README.md#path-utilities).

For [changed-path planning](../ForgeTrust.AppSurface.Evidence.Planner/README.md#minimal-use), `--diff-file` captures the patch bytes and their digest once for planning and later coverage checks. CLI admission and plan resolution share one changed-path parse. Malformed UTF-8 reports `ASEVD136`, including when a diff is the only selector. An input with no changed paths reports `ASEVD207` when no explicit paths are supplied. With explicit paths, an empty or whitespace-only diff reports `ASEVD101`. Omit `--diff-file` to plan from explicit paths alone.

### Named profile selector

`prepare-tests`, `explain` and `run` accept `--profile <id>` to select one declaration directly from the supplied trusted policy. The ID match is exact and case-sensitive, and the selected declaration is used as written. The selector does not read or infer a diff, evaluate path rules, apply fallback, or combine profiles. If `--profile` is absent, existing changed-path selection remains in effect.

```bash
appsurface evidence explain --policy .github/evidence.policy.json --profile full-suite --output "$EXPECTED_DIR"
appsurface evidence run --policy .github/evidence.policy.json --profile full-suite --solution ForgeTrust.AppSurface.slnx --output "$RUN_DIR"
```

`--profile` is supported only by `prepare-tests`, `explain` and `run`. Supplying it with `--path` or `--diff-file`, including an explicitly empty value for either, is rejected as `ASEVD222` before the CLI reads diff inputs, writes plan artifacts, or starts producers. Supply `--profile` once. Repeated options use `ASEVD221`, including when one occurrence has no value or the command route is supplied as one argument. Option names are case-insensitive and profile IDs are exact and case-sensitive. Blank or malformed IDs use `ASEVD121`. An unknown exact ID uses `ASEVD162`. A selected profile that requires patch-bound coverage, including [scoped patch coverage](#scoped-patch-coverage), fails as `ASEVD163` during planning. Select an overall-only profile for an unchanged or docs-only full run. See the [planner selection contract](../ForgeTrust.AppSurface.Evidence.Planner/README.md#named-profile-selection).

Named planning validates the built-in `coverage` kind case-insensitively in every profile. Invalid execution options report `ASEVD129` through `ASEVD131`, and invalid artifact retention reports `ASEVD132`. A built-in coverage declaration with neither a gate nor a scope reports `ASEVD164`. Correct the policy before generating the expected plan or starting a run.

The named `explain` summary shows overall thresholds for built-in `coverage` producers. Custom producers appear in the required producer list and a [consumer-owned EvidenceHost](../ForgeTrust.AppSurface.Evidence.Aspire/README.md) owns their execution.

### Named-profile compatibility

Upgrade the producer CLI, standalone verifiers, and prepared hosts to the same coordinated package version before enabling named runs. In the source CLI fixture, `0.2.0-preview.15` rejected a generated 1.2 bundle with `ASEVD203`, and the 1.1-capable verifier built at `48395083` rejected it with `ASEVD209`. Both exited nonzero with the adjacent plan and with an explicit `--plan`. The [packed compatibility proof](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#packed-named-profile-package-proof) exercises the same reader boundary with the installed candidate.

Policy, plan, and manifest inputs use the shared [bounded JSON reader](../ForgeTrust.AppSurface.Evidence.Contracts/README.md#bounded-json-input). The CLI counts up to 20 MiB per input before parsing and rejects malformed or ambiguous documents. Invalid or unreadable policy input reports `ASEVD205`. Invalid or unreadable plan and manifest input reports `ASEVD209`. These errors omit JSON content and raw reader messages. Missing or invalid input paths report `ASEVD204` for policy and `ASEVD208` for plans and manifests.

The CLI also checks generated plans and manifests against the same 20 MiB verification limit before writing them. A plan can be larger than its policy because it contains both the selected profile and the policy snapshot. `explain` and `run` report `ASEVD217` if the plan exceeds the limit. `run` rejects an oversized plan before retiring earlier output or starting producers. It reports the same code if the resulting manifest exceeds the limit. Shorten descriptive policy text, changed-path inputs, or diagnostics and rerun.

### Reusing a run output directory

After validating the new plan, `run` retires the earlier manifest and summary before publishing the plan or starting producers. The same step removes output under `artifacts/` for the selected [test](#test-producer-preview) and [scoped coverage](#scoped-patch-coverage) producers. Until a replacement manifest is written, `verify` reports a missing manifest (`ASEVD208`). Use a separate `--output` directory to retain an earlier run.

The CLI checks `artifacts/` and every selected producer directory before deleting any output. If one is a symbolic link or reparse point, the run exits with `ASEVD216` and preserves the earlier output. These link checks cover the artifact directories. Choose a trusted `--output` directory and trusted parent directories.

## Doctor preflight

A valid policy and diff return exit code 0 with `ready_with_external_prerequisites`. The `trusted-envelope`
check reports `unverified` for every profile, including in GitHub Actions. Read the individual checks for
Docker and browser requirements. A planning or input error returns a nonzero exit with its diagnostic.

Use the report to prepare a run. Release-envelope validation takes place in the consumer's
[protected workflow with its registered verifier](../../guides/evidencehost-cookbook.md#release-evidence).

## Incomplete profiles are not complete evidence

An intentionally selected `no-evidence` profile may close a gate. A skipped test project, unavailable browser, missing Docker runtime, or unsupported producer cannot. A filtered test suite cannot close a repository-wide coverage assertion; it can close the [`test` assertion](#test-producer-preview) of a producer that names its filter in the plan, or the [scoped patch coverage assertion](#scoped-patch-coverage) of a producer that names its projects and sources in the plan. `run` returns a failing command and a manifest with `ClaimKind.None` for those cases, preserving the diagnostic and next action in `evidence-summary.json`.

For an `ObservationOnly` claim, the `next` field in `evidence-summary.json` identifies the result as informational and directs gate consumers to run fresh evidence without `--observation-only`.

The built-in coverage producer is an in-process adapter over the private [`ForgeTrust.AppSurface.Evidence.Coverage`](../ForgeTrust.AppSurface.Evidence.Coverage/README.md) engine shared with `appsurface coverage run` and `appsurface coverage gate`. Its policy declaration carries the exact overall and optional patch thresholds, tolerance, and patch-line mode; the resolved plan binds those values before collection begins. When a patch gate is selected, `evidence run` captures the bounded `--diff-file` bytes during planning and reuses that immutable snapshot for gate evaluation, so replacing the file mid-run cannot change the measured input. It does not silently convert a partial test selection into a full-profile claim.

[Coverage receipt lookup](../../guides/evidence-reuse.md#coverage-reload-and-reuse) includes the selected
frameworks, inherited reload setting, per-target choices and declared settings bytes. Both explain and run
use the same [evaluation probe](CoverageReloadProbe.cs). Use trusted projects because MSBuild can execute
property functions during evaluation. The existing key deadline covers SDK identification, solution listing
and all property queries. A timeout or unverifiable selection prevents reuse. Explain leaves the store
unchanged. Fresh coverage repeats preflight after its explicit solution build when preparing a receipt.

The CLI reuse resolver has an internal per-instance `sdkExecutableForTests` seam for deterministic SDK-version-query tests. A supplied path must be fully qualified; it affects only SDK version queries. Production omits it and resolves `dotnet` normally. It does not replace the coverage engine process runner or add a user-facing executable override. The optional internal `sdkTimeProvider` defaults to `TimeProvider.System` and drives only the 30-second SDK query timer (`SdkQueryTimeout`). [Process tests](../../Cli/ForgeTrust.AppSurface.Cli.Tests/EvidenceSdkIdentityFailureCoverageTests.cs) advance this clock after the process signals readiness or the root exits with a child holding a pipe. Real-time watchdogs and caller cancellation remain independent. The query deadline also covers stdout/stderr draining, including after root exit. Deadline expiry returns `unavailable`; caller cancellation propagates. Actual root termination is joined on cancellation. Releasing the readers does not prove that an unregistered descendant has stopped; the query never admits a receipt from incomplete SDK identity.

Coverage declarations may also set `coverageExecution` with a simple `configuration` identifier, `parallelism` from 1 through 32 (or a [scoped schedule](#isolating-scoped-projects)), and `testResults` of `none` or `junit`. Both full and [scoped coverage](#scoped-patch-coverage) now build and test in `Release` when the whole block or just `configuration` is absent. This matches the repository-wide build. To exercise debug-only code or retain earlier coverage baselines, set `"configuration": "Debug"` inside `coverageExecution`. Keep the existing parallelism and result settings. Defaults are one process and no managed results. Regenerate evidence after upgrading because compiler optimizations can change which lines and branches are measurable. These options select the build and test envelope only; the built-in producer keeps its collector, AppSurface test exclusions, coverage gates, and source scope unchanged. See the [`EvidenceCoverageExecutionOptions` contract](https://github.com/forge-trust/AppSurface/blob/main/Evidence/ForgeTrust.AppSurface.Evidence.Contracts/EvidenceCoverageExecutionOptions.cs) for the public shape and validation limits.

Coverage execution uses the same fail-mode [watchdog and no-dump VSTest hang policy](../../Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-hang-diagnostics) as `coverage run`. Its `TimeoutSeconds` producer deadline includes discovery and build time and can further limit the automatic VSTest timer at each test launch. Evidence also fixes the no-progress watchdog at 10 minutes, which caps the automatic VSTest timeout at 9 minutes even when `TimeoutSeconds` is increased. Solution and scoped runs pass `--logger "console;verbosity=normal"`, so each finished test counts as progress and a long project is stopped only when no test finishes for that long. Evidence has no watchdog or test-argument opt-out for disabling automatic blame; use `coverage run` when those controls are needed. An expired producer deadline maps to `TimedOut` without assertions. After a timeout, the Evidence result may point to `coverage/timings.json` when that owned artifact was written; it never copies test names or sequence XML into the result. The [#815 migration guide](../../releases/issue-815-vstest-hang.md#migration-choices) explains the timing limits and actor-specific outcomes.

## Test producer (preview)

The built-in `test` producer runs the test projects a policy declares and closes one assertion, `appsurface/test/discovery-complete@1`, only when **every test the declared projects and filters selected ran once and passed**. It makes no coverage claim.

**Preview.** The kind `test`, the assertion id and receipt schema versions 1 and 2 may change without a compatibility step until a real route has closed with them. See the [upgrade note](#upgrade-note-and-mixed-versions).

**When to use it.** Use it for paths that have no production code to cover, such as workflows, scripts and release tooling, where the truthful evidence is that the tests exercising them ran. Use the `coverage` kind when a coverage threshold is the evidence. For resource-backed or browser tests, register your own producer in an [EvidenceHost](../ForgeTrust.AppSurface.Evidence.Aspire/README.md); the `test` kind is not available through a resource-backed profile.

### Protected prebuilt tests

The [protected worker](ProtectedTestSandbox.cs) starts with a fixed environment. It clears both reload variables
from the controller. The [runner](ProtectedTestBuild.cs) puts the reload default after the MSBuild diagnostic
options for discovery and execution only. To exercise live JSON changes, set
`--hostBuilder:reloadConfigOnChange=true` on the test host itself or use the
[ordinary test workflow](#build-configuration-and-locked-restore) with an explicit environment setting.

Use this pilot when the protected job already builds a single C# VSTest project. The observer requires a `Csc` task for that project, so F# and Visual Basic test projects cannot supply this proof. Replace **that** build step with `appsurface evidence prepare-tests`. Keep the candidate solution build separate. An existing directory of binaries has no independent record of how it was produced. Use the [ordinary test workflow](#build-configuration-and-locked-restore) if the worker cannot enforce isolation.

Replace only the project's string path in the [first-run policy](#first-run) with the following object. Keep the filter or group and minimum. Upgrade readers before changing the policy. The [contract](../ForgeTrust.AppSurface.Evidence.Contracts/README.md#protected-test-build-contract) changes to 1.4 even for an unselected declaration.

```json
{
  "path": {
    "project": "tests/Tooling.Tests/Tooling.Tests.csproj",
    "build": "prebuilt",
    "configuration": "Release"
  },
  "filter": { "group": "pilot" },
  "minimumTests": 4
}
```

| Command | Inputs and results |
| --- | --- |
| `prepare-tests` | Select one test producer and one single-target project by `--policy` and either `--profile` or changed paths/diff. Use `--locked-mode` here for a committed lock. A fresh external `--output` receives only `test-build.json`. Keep the printed SHA-256 in protected job state. No claim is issued. |
| `explain` | Give the same selection, `--test-build <record>`, `--expected-test-build-sha256 <pin>` and a fresh external `--output`. Keep this plan separate for the gate. |
| `run` | Repeat the selection and both build options with another fresh external output. The runner lists and executes against the same sealed Release target with build and restore disabled. Configuration overrides, restore flags and result reuse are invalid. |
| `verify` | Supply the manifest and both build options while the original private state and files are available. Admission additionally requires `--for-gate --plan <expected-plan>`. Artifact relocation is unsupported. Ordinary integrity verification of a recorded failed run confers no admission. |

The [protected worker recipe](../../guides/evidencehost-cookbook.md#protected-release-test-pilot) describes the required environment, file ownership, rollback and timing comparison. No build options are accepted for an ordinary selection. If preparation, custody or identity checks fail, `ASEVD223` identifies the rejected boundary. Repair the input or start with new job directories. Never repin altered files. The producer refuses incomplete phase observations and retains no raw build logs, TRX or test names. The pilot cannot certify arbitrary loading by custom test code.

Allow time for the entire protected operation. The selected producer's `timeoutSeconds` applies independently
to preparation, reopening the build for each command and producing the result. Include container startup,
mount probes, restore, compilation and inventory in the preparation budget. Discovery and execution include
repeated file checks. Use the end-to-end wall clock for comparison and keep a finite job timeout.

Check compatibility before timing a consumer. The pilot uses a single MSBuild node and a private
diagnostic log capped at 256 MiB per phase. A large graph may exceed that limit. Use a clean checkout
with at most 256 projects and no existing `bin` or `obj` directories anywhere. Folders shared by
multiple projects stay read-only and cannot participate in the selected graph. The pilot accepts
framework-dependent outputs with standard managed assets and Linux ARM64 native libraries. It rejects
`runtimeTargets` in the dependency manifest and foreign-architecture ELF files, even in unused runtime
folders. Keep the [ordinary workflow](#build-configuration-and-locked-restore) for multi-platform
asset layouts. Do not remove assets from a build to make it pass.

The [pinned ARM64 SDK](https://github.com/forge-trust/AppSurface/blob/main/scripts/ci/prebuilt-tests/README.md#local-run) ships an apphost
template with the ELF `DF_SYMBOLIC` flag. The pilot accepts this executable only when its entire
SHA-256 matches the single SDK template in the read-only image. Its dependencies still undergo
the same native checks. A patched copy, a library using that flag, or an apphost used as a
dependency fails validation. The legacy [ELF dynamic tags](https://gabi.xinuos.com/elf/08-dynamic.html)
follow the same rules even when their values are zero. `DT_SYMBOLIC` requires the same template
match, and the pilot rejects both `DT_TEXTREL` and `DF_TEXTREL`. Use the ordinary workflow for
customized apphosts.

### Build configuration and locked restore

With a string project path the test producer defaults to `Release`. Use `appsurface evidence run --configuration Debug` for a project that needs Debug. The producer uses the same configuration for project evaluation, restore, build, discovery, and execution.

For CI with committed NuGet lockfiles, add `--locked-mode` to `evidence run`. The test producer uses `dotnet restore --locked-mode`, then builds with `--no-restore` and discovers and executes tests with `--no-build`. If the project dependencies and lockfile disagree, restore fails before the project builds or tests, and the producer cannot close its assertion. Prepare and commit the applicable lockfiles before opting in. These options require a selected built-in `test` producer and apply to that producer's projects. See [NuGet lockfile behavior](https://learn.microsoft.com/en-us/nuget/consume-packages/package-references-in-project-files#restore-behavior-with-lock-file).

### First run

Add this profile to `profiles` and this rule to `rules` in your [evidence policy](../ForgeTrust.AppSurface.Evidence.Contracts/README.md#test-producer-declaration-preview). The only value to change is the project path.

<!-- test-producer-profile: begin -->
```json
{
  "id": "tooling-tests",
  "scope": "Targeted",
  "resources": [],
  "producers": [
    {
      "id": "tooling-tests",
      "kind": "test",
      "version": "1.0.0",
      "requiredResources": [],
      "assertionIds": ["appsurface/test/discovery-complete@1"],
      "artifactSlots": [
        { "logicalName": "test-receipt", "relativeRoot": "test", "mediaType": "application/json", "required": true, "maximumBytes": 65536 }
      ],
      "timeoutSeconds": 900,
      "test": {
        "projects": [
          { "path": "tests/REPLACE-ME.Tests/REPLACE-ME.Tests.csproj" }
        ]
      }
    }
  ],
  "obligations": [
    {
      "id": "tooling-tests-complete",
      "riskClass": "tooling",
      "rationale": "Script changes need the tests that exercise them to run and pass.",
      "requiredProducerIds": ["tooling-tests"],
      "requiredAssertionId": "appsurface/test/discovery-complete@1"
    }
  ]
}
```
<!-- test-producer-profile: end -->

<!-- test-producer-rule: begin -->
```json
{ "id": "scripts", "pattern": "scripts/**", "profileId": "tooling-tests", "precedence": 0 }
```
<!-- test-producer-rule: end -->

Then run the three commands from the repository root:

```bash
appsurface evidence explain --path scripts/build.sh
appsurface evidence run --path scripts/build.sh
appsurface evidence verify TestResults/evidence/evidence-manifest.json
```

`explain` starts no process and shows what will run:

```text
Evidence plan: tooling-tests (targeted)
Why: scripts
Changed paths: scripts/build.sh
Obligations: tooling-tests-complete
Required producers: tooling-tests
Required resources: none
Test producer 'tooling-tests' (timeout 900s):
  tests/Tooling.Tests/Tooling.Tests.csproj | filter: (none, every test) | minimumTests: 1
Preview: the 'test' producer kind, its assertion id and its receipt format may change without a compatibility step. See Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#test-producer-preview
```

`run` prints one progress line per phase on standard error, then the claim and the counts table. The same table goes to the GitHub step summary.

```text
[1/1] evaluating
[1/1] restoring
[1/1] building
[1/1] discovering
[1/1] running 41 tests
Notice: tests/Tooling.Tests/Tooling.Tests.csproj discovered 41 tests and declares no minimumTests; a filter that starts matching fewer would still pass. Consider "minimumTests": 41.
Evidence result: TargetedComplete
Execution: Passed
Closed obligations: tooling-tests-complete
Unmediated obligations: none
Next: Targeted evidence is complete.
Check manifest provenance and gate requirements separately.
Test producer 'tooling-tests':
| Project | Discovered | Executed | Passed | Failed | Skipped | Reason |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| tests/Tooling.Tests/Tooling.Tests.csproj | 41 | 41 | 41 | 0 | 0 | Complete |
No coverage claim was made.
```

`verify` prints the manifest's claim and eligibility on its first line, followed by a reminder about
provenance and gate requirements.

```text
Evidence manifest verified: TargetedComplete (PullRequestGate)
Check manifest provenance and gate requirements separately.
```

An incomplete run exits non-zero with `ASEVD211`. Its first line names the operation and the project, and each incomplete project gets its reason, the next action, a documentation anchor and the command to rerun:

```text
evidence run: test producer 'tooling-tests' is incomplete for tests/Tooling.Tests/Tooling.Tests.csproj (1 of 1 project(s) incomplete, 1 with failing tests).
- producer=tooling-tests project=tests/Tooling.Tests/Tooling.Tests.csproj phase=reconcile reason=TestsFailed
  next: Run the printed command and fix the failing tests. Rerunning unchanged cannot help.
  docs: Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#reason-testsfailed
  rerun (run from the project directory), one argument per line:
      dotnet
      test
      Tooling.Tests.csproj
      ...
  as one POSIX shell line: dotnet test Tooling.Tests.csproj -c Release --no-build --disable-build-servers -nodeReuse:false -tl:off --nologo -- RunConfiguration.EnvironmentVariables.DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=false
```

This example assumes neither reload setting is inherited. When either prefix supplies a choice, the [test source](DotnetCliTestRunSource.cs) omits the separator and inline default. Rerun in the same environment to preserve that choice.

Compiler and test output are not shown and not kept, because they can contain test names. The one-line shell form is printed only when every argument can be quoted safely.

### Choosing `filter` and `minimumTests`

1. Start with no filter. The producer then selects every test in the project.
2. Add a filter only by fully qualified name prefix, for example `FullyQualifiedName~MyCompany.Tooling.Release`. The filter is a [VSTest filter expression](https://learn.microsoft.com/dotnet/core/testing/selective-unit-tests), passed as one argument and never through a shell. `&` and `|` inside a value need a backslash.
3. Set `minimumTests` to the count the first passing receipt reports. Without it, a filter that starts matching fewer tests can still pass if it matches at least one test and every selected test runs and passes; a filter that matches no test always fails with `EmptyDiscovery`. `run` prints a notice when more than one test was discovered and no minimum is declared.

The filter is public plan data: it appears in the policy, the plan, `explain` and rerun hints. Changing a project, a filter or a minimum changes `PlanDigest`.

### Selecting a test group

A project entry can select a named set of tests instead of a filter. Mark the tests with a `TestGroup` trait and name the group in the policy:

```csharp
[Trait("TestGroup", "lifecycle-cli")]
public sealed class CoverageArtifactMetadataDurabilityTests
```

```json
"test": {
  "projects": [
    { "path": "tests/Tooling.Tests/Tooling.Tests.csproj", "filter": { "group": "lifecycle-cli" }, "minimumTests": 171 }
  ]
}
```

- **What runs.** The group runs as the filter `TestGroup=<id>`, in one test host, exactly as a filtered entry does. `explain` prints both: `group: lifecycle-cli (filter: TestGroup=lifecycle-cli)`. The same listing is `dotnet test <project> --list-tests --filter "TestGroup=lifecycle-cli"`.
- **Group ID.** 1 to 64 characters from `A-Z`, `a-z`, `0-9`, `.`, `_` and `-` (`ASEVD167`). The same ID may be used in several projects; each entry is checked on its own.
- **One selection per entry.** `filter` is either a string or the group object. An object with any other property, or with both, does not load (`ASEVD205`). A policy built in code with both `Filter` and `Group` set is rejected with `ASEVD166`. To combine a group with other terms, write the whole selection as a filter string, for example `TestGroup=lifecycle-cli|FullyQualifiedName~Shared`.
- **Membership.** A test joins a group only by carrying the trait. `explain` starts no process and does not check membership; the run does, with the same `EmptyDiscovery` and `BelowMinimum` reasons as a filter. Set `minimumTests` so that a trait removed by mistake fails the run.
- **Contract version.** A group in any profile requires contract 1.2 for both changed paths and `--profile`. A [structured schedule](#isolating-scoped-projects) takes precedence and requires 1.3. A [prebuilt project](#protected-prebuilt-tests) takes precedence over both and requires 1.4. See [mixed versions](#test-groups-and-mixed-versions).

**When to use a group, and when a filter.** Use a group when the set is a list of classes that someone chose, so the choice lives beside the tests and a rename does not break it. Keep a filter when new tests should join by name, such as `FullyQualifiedName~CoverageFanIn`, because a new class in that family would not carry the trait. In this repository the [test hosts guide](../../guides/test-sharding.md#test-groups-are-a-separate-label) explains how groups sit beside test hosts.

### What the producer does

For every declared project, in declaration order:

1. **File check, no process.** The project file must exist and stay inside the repository after links are resolved.
2. **Evaluate** with `dotnet msbuild -getProperty` to check the toolchain, one target framework, no run-settings file or inline property, and the VSTest runner.
3. **Restore**, then **build** with `--no-restore`. Repeat the evaluation before discovery because restored imports and generated files can change the project settings.
4. **Discover** with `dotnet test --no-build --list-tests`. A listing with no test skips the run.
5. **Run** with a TRX logger into a private scratch directory, then **reconcile** the listing with the results by test name.

For ordinary runs, the [test source](DotnetCliTestRunSource.cs) captures the inherited reload choice once for filtered discovery,
execution and the rerun hint. With both prefixes absent it appends the [inline default](../../Cli/ForgeTrust.AppSurface.Cli/README.md#test-configuration-reload)
after the VSTest separator. The filter, listing option, logger and results directory precede that separator.
Set `DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=true` before starting Evidence to test automatic reload.
A web-only setting remains intact. Conflicting environment aliases or a change between phases stop the launch.
For that diagnostic, remove conflicting spellings of each reload variable, keep the environment stable and
restart the evidence run. Retrying an individual command cannot repair the captured choice.
The producer refuses nonblank `VSTestSetting`, `RunSettingsFilePath`, and `VSTestCLIRunSettings` values before restore and after a successful build.
An inline project value would be replaced when the producer appends its default after the VSTest separator,
which could discard the project's reload choice and other settings. Diagnostics identify the property without
including its value. Remove the setting or use another evidence approach that supports it.

Steps 1 and 2 finish for every project before the first restore, so a mistake in the last declared project is reported before any build. Every project is attempted even after an earlier one is incomplete. The producer owns a deadline earlier than `timeoutSeconds` (a reserve of one tenth, between 1 and 30 seconds) so it can still write its receipt. Child processes run with standard input closed and English output. Evaluation, restore, build, discovery, and execution use the same `--disable-build-servers`, `-nodeReuse:false`, `-tl:off`, and `--nologo` flags. Disabling build servers and node reuse reduces the chance that a child holds a redirected pipe open after the command exits.

Evaluation and discovery require a complete output capture, even when the captured prefix is valid. Each stream has an 8 MiB limit. After the process exits, the runner waits up to 5 seconds for both pipes to close. An incomplete capture reports which limit was exceeded, or both when applicable, using fixed metadata. Child output from these failures stays out of receipts and diagnostics.

### Reasons

Each project gets exactly one reason: the first in this table that applies. `Unavailable` means the producer could not observe the project; `Failed` means it observed the project and the assertion does not hold. The producer outcome is the most severe project outcome in the order `TimedOut`, `Unavailable`, `Failed`, `Passed`, and only `Passed` closes the assertion.

| Reason | Outcome | Meaning | Next action, and whether rerunning unchanged can help |
| --- | --- | --- | --- |
| <a id="reason-projectnotfound"></a>`ProjectNotFound` | `Unavailable` | The declared project file does not exist, or resolves outside the repository. | Policy error: correct the declared project path. Rerunning unchanged cannot help. |
| <a id="reason-toolchainunavailable"></a>`ToolchainUnavailable` | `Unavailable` | The `dotnet` host could not start or reported no compatible SDK. | Install the SDK that global.json requires or put the right dotnet on PATH. Rerunning unchanged cannot help. |
| <a id="reason-multitargetunsupported"></a>`MultiTargetUnsupported` | `Unavailable` | The project evaluates to more than one target framework. | This preview runs single-target projects only; declare a single-target test project. Rerunning unchanged cannot help. |
| <a id="reason-runsettingsunsupported"></a>`RunSettingsUnsupported` | `Unavailable` | The project evaluates a nonblank `RunSettingsFilePath`, `VSTestSetting`, or `VSTestCLIRunSettings`. | Clear RunSettingsFilePath, VSTestSetting and VSTestCLIRunSettings for this project or use other evidence. Project settings can change test selection, and inline settings can be overwritten. Rerunning unchanged cannot help. |
| <a id="reason-unsupportedrunner"></a>`UnsupportedRunner` | `Unavailable` | The nearest `global.json` or `TestingPlatformDotnetTestSupport` selects a runner other than VSTest. | Microsoft.Testing.Platform is not supported in this preview (tracked in TODOS.md); use a VSTest project. Rerunning unchanged cannot help. |
| <a id="reason-restorefailed"></a>`RestoreFailed` | `Unavailable` | `dotnet restore` failed. | Run the printed dotnet restore command and fix the feed, package, or lockfile error. Rerunning unchanged can help after an outage. |
| <a id="reason-buildfailed"></a>`BuildFailed` | `Failed` | `dotnet build` failed, project evaluation failed, or conflicting reload aliases prevented evaluation. An incomplete evaluation capture includes a sub-reason in the receipt and the CI summary. | Run the printed command to diagnose a build error or incomplete evaluation output. Rerunning unchanged can help after a transient drain timeout. |
| <a id="reason-discoveryfailed"></a>`DiscoveryFailed` | `Unavailable` | The listing failed to start or exited nonzero (`ExitCode`), had an unrecognized shape (`ListingShapeUnrecognized`), or returned an incomplete capture. | Run the printed listing command and check the reported sub-reason. Rerunning unchanged can help after a transient exit failure or drain timeout. |
| <a id="reason-runaborted"></a>`RunAborted` | `Failed` | The test host stopped, or the run exited non-zero without reporting a failed test. | The test host stopped without reporting a failed test; run the printed command to see why. Rerunning unchanged can help. |
| <a id="reason-resultsmissingorstale"></a>`ResultsMissingOrStale` | `Unavailable` | The results file was missing, malformed, too large, or disagreed with its own counters. | The results file was missing, malformed or inconsistent. Rerunning unchanged can help. |
| <a id="reason-emptydiscovery"></a>`EmptyDiscovery` | `Failed` | The project and filter select no test. | The project and filter select no test; correct the filter. Rerunning unchanged cannot help. |
| <a id="reason-belowminimum"></a>`BelowMinimum` | `Failed` | Fewer tests were discovered than `minimumTests`. | Fewer tests were discovered than minimumTests; restore the missing tests or correct the minimum. Rerunning unchanged cannot help. |
| <a id="reason-ambiguousidentity"></a>`AmbiguousIdentity` | `Failed` | Two listed tests or two results print the same name. | Two tests print the same name; narrow the filter to avoid them or give them distinct names. Rerunning unchanged cannot help. |
| <a id="reason-missingresult"></a>`MissingResult` | `Failed` | A listed test produced no result under its listed name. | A listed test produced no result under its listed name; run the two printed commands and compare. Rerunning unchanged cannot help. |
| <a id="reason-unexpectedresult"></a>`UnexpectedResult` | `Failed` | A result has no listed test. | A result has no listed test; run the two printed commands and compare. Rerunning unchanged cannot help. |
| <a id="reason-testsfailed"></a>`TestsFailed` | `Failed` | Every listed test has one result and at least one failed. | Run the printed command and fix the failing tests. Rerunning unchanged cannot help. |
| <a id="reason-testsskipped"></a>`TestsSkipped` | `Failed` | Every listed test has one result, none failed, and at least one was skipped. | A selected test was skipped; exclude it by filter with a minimumTests guard or make it run. Rerunning unchanged cannot help. |
| <a id="reason-complete"></a>`Complete` | `Passed` | Every listed test ran exactly once and passed. | Nothing to do. |
| <a id="reason-deadlineexceeded"></a>`DeadlineExceeded` | `TimedOut` | The project was running when the producer's internal deadline passed. | The producer deadline passed during this project; raise timeoutSeconds or fix the hang. Rerunning unchanged rarely helps. |
| <a id="reason-notrun"></a>`NotRun` | `TimedOut` | The project had not started when the producer's internal deadline passed. | The producer deadline passed before this project started; fix the earlier project or raise timeoutSeconds. |

### Receipt

`run` writes `artifacts/<producer id>/test/test-receipt.json` for every outcome the producer returns, and [`verify`](#verifying-evidence) fails if it is later missing or altered.

| Field | Meaning |
| --- | --- |
| `schemaVersion` | `1` for ordinary execution or `2` for [protected prebuilt tests](#protected-prebuilt-tests). Readers must reject unknown versions. |
| `producerId`, `recordSha256`, `inventorySha256` | Version 2 binds the selected producer and the [protected plan digests](../ForgeTrust.AppSurface.Evidence.Contracts/README.md#protected-test-build-contract). |
| `configuration`, `framework` | Version 2 records `Release` and the verified target framework. |
| `projects[].discoveryMilliseconds`, `projects[].executionMilliseconds`, `projects[].reconciliationMilliseconds` | Version 2 records time spent in each phase. Preparation records restore and build durations separately. |
| `projects[]` | One entry per declared project, in declaration order. |
| `projects[].path` | The declared project path. |
| `projects[].filterSha256` | Lower-case SHA-256 of the UTF-8 filter text, or `null` without a filter. For a [group entry](#selecting-a-test-group) the text is `TestGroup=<id>`. It binds the receipt to the plan; it is not confidentiality. |
| `projects[].group` | The declared group ID. Present only for a group entry. |
| `projects[].selectionSha256` | Present only for a group entry. Lower-case SHA-256 of the discovered test names: sorted by ordinal comparison, duplicates kept, each written as UTF-8 followed by one line feed. `null` when the listing did not finish. No test name is kept, so two receipts can be compared for a change in group membership but `verify` cannot recompute the value. |
| `projects[].minimumTests` | The effective minimum. |
| `projects[].discovered` | Tests the listing selected. Kept when the deadline passes after the listing finished. |
| `projects[].executed` | Results that passed or failed. |
| `projects[].passed`, `failed`, `skipped` | Results by outcome. Zero where a step never ran. |
| `projects[].reason` | One of `ProjectNotFound`, `ToolchainUnavailable`, `MultiTargetUnsupported`, `RunSettingsUnsupported`, `UnsupportedRunner`, `RestoreFailed`, `BuildFailed`, `DiscoveryFailed`, `RunAborted`, `ResultsMissingOrStale`, `EmptyDiscovery`, `BelowMinimum`, `AmbiguousIdentity`, `MissingResult`, `UnexpectedResult`, `TestsFailed`, `TestsSkipped`, `Complete`, `DeadlineExceeded`, `NotRun`. |
| `projects[].subReason` | A diagnostic code for incomplete evaluation output (`BuildFailed`) or a discovery failure (`DiscoveryFailed`). Incomplete captures use `OutputTooLarge` for a byte limit, `OutputDrainTimedOut` for a post-exit drain deadline, or `OutputTooLargeAndDrainTimedOut` for both. Other discovery failures use `ExitCode` or `ListingShapeUnrecognized`. Outcomes without a sub-reason use `null`. |

A passing receipt:

```json
{"schemaVersion":1,"projects":[{"path":"tests/Tooling.Tests/Tooling.Tests.csproj","filterSha256":null,"minimumTests":41,"discovered":41,"executed":41,"passed":41,"failed":0,"skipped":0,"reason":"Complete","subReason":null}]}
```

A passing receipt for a group entry:

```json
{"schemaVersion":1,"projects":[{"path":"tests/Tooling.Tests/Tooling.Tests.csproj","filterSha256":"3e198367aebb67557548bba44b57ca86c9a66d84d71bc28b73a170f642a4633c","group":"lifecycle-cli","selectionSha256":"9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08","minimumTests":171,"discovered":171,"executed":171,"passed":171,"failed":0,"skipped":0,"reason":"Complete","subReason":null}]}
```

The `selectionSha256` value in this example is illustrative. `group` and `selectionSha256` are additions to schema version 1: a receipt without a group entry has the same bytes as before, and no existing field changed meaning.

An incomplete receipt:

```json
{"schemaVersion":1,"projects":[{"path":"tests/Tooling.Tests/Tooling.Tests.csproj","filterSha256":"dcad9588ff7dae9e7b2bc061753c6d6c69ec31e4275f513a71d5f3172cd32127","minimumTests":1,"discovered":4,"executed":4,"passed":3,"failed":1,"skipped":0,"reason":"TestsFailed","subReason":null}]}
```

The receipt, the manifest, `evidence-summary.json`, the step summary and the console never contain a test name. An internal producer error writes a trace with the exception type and stack frames only under `<output>/diagnostics`.

### Gate recipe for CI

`verify` proves the files are intact. It does not prove the gate passed. Check the claim as well:

```bash
appsurface evidence run --diff-file artifacts/changed.patch --output TestResults/evidence
appsurface evidence verify TestResults/evidence/evidence-manifest.json
jq -e '.ClaimKind == "TargetedComplete" and .Eligibility == "PullRequestGate"' TestResults/evidence/evidence-manifest.json
```

`run` already exits non-zero when the claim is `None`. The `jq` line is for a later job that receives the manifest as an artifact.

### What closes in this preview

- **Proven:** xunit v2 projects on VSTest, single target framework. Other frameworks are unproven and are not rejected by name: an NUnit or MSTest project whose listing and results match the supported shape can reach `Complete`. A project whose listing or results do not match that shape fails closed.
- **Identity is the printed test name.** In a survey of this repository, 41 of 59 measured test projects reconciled complete with no filter. Projects where two tests print the same name, or where a theory lists once and reports several rows, cannot close unfiltered; those include the largest suites. Narrow the filter to avoid such rows.
- **Not supported:** more than one target framework, a run-settings file, Microsoft.Testing.Platform, resource-backed profiles.

### Finding an ambiguous or missing test

`AmbiguousIdentity`, `MissingResult` and `UnexpectedResult` name no test, by design. To find it, compare the listing and results from the project directory. The examples use the default reload policy. If the original run inherited a `DOTNET_` or `ASPNETCORE_` reload choice, keep that environment and omit the trailing `-- RunConfiguration.EnvironmentVariables.DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=false` from both commands.

```bash
dotnet test My.Tests.csproj -c Release --no-build --list-tests --filter "<your filter>" \
  -- RunConfiguration.EnvironmentVariables.DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=false | sort > listed.txt
dotnet test My.Tests.csproj -c Release --no-build --filter "<your filter>" --logger "trx;LogFileName=local.trx" \
  -- RunConfiguration.EnvironmentVariables.DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=false
```

A name that appears twice in `listed.txt` is ambiguous. A `testName` in the TRX file that is not in `listed.txt`, or the reverse, is the unexpected or missing one. The usual causes are theory rows with non-serializable data and long string arguments that xunit shortens to the same text.

### Excluding known-skipped tests

A skipped test leaves the assertion open (`TestsSkipped`). To leave a deliberately skipped test out, exclude it by name and guard the remainder with a minimum:

```json
{ "path": "tests/Tooling.Tests/Tooling.Tests.csproj", "filter": "FullyQualifiedName~Tooling&FullyQualifiedName!~Tooling.Slow.SkippedCase", "minimumTests": 40 }
```

### Upgrade note and mixed versions

Tested on 2026-11-22 with released CLI 0.2.0-preview.14 against a CLI that knows the `test` block.

- A CLI that does not know the `test` property plans such a policy without complaint, reports the producer `Unavailable` at `run`, and yields claim `None`. It cannot produce a gate-eligible claim from a `test` profile.
- It also fails `verify` with `ASEVD203` on every plan a newer CLI wrote from a policy that holds a `test` block, including plans for changes that select no `test` producer.
- A plan written by an older CLI from such a policy verifies on a newer CLI, but its `PolicyDigest` is that of the policy without the block. A consumer that must know the block was in force compares `PolicyDigest` with one computed by an upgraded CLI.

**Rollout order:** upgrade every CLI that runs `run` or `verify`, then add a `test` block to a shared policy. **Rollback:** remove the `test` block from the policy first, then downgrade.

#### Test groups and mixed versions

A [group entry](#selecting-a-test-group) is written as an object under `filter` so that a reader released before groups stops instead of running the whole project. A reader that only ignored the group would run every test and report the result as the declared selection.

- Tested on 2026-12-15 with released CLI 0.2.0-preview.15 against a run made by a CLI that knows groups: `explain` on the group policy fails with `ASEVD205`, and `verify` on the run's manifest fails with `ASEVD209` because it cannot read the plan. Both exit nonzero.
- An earlier test on 2026-12-12 showed that the same release ignores a plain `"group"` property beside `path`, which is why that shape is not used.
- The reader rejects a group labelled 1.0 or 1.1 and a changed-path plan labelled 1.2 without a group. A [structured schedule](#isolating-scoped-projects) anywhere in the policy requires at least 1.3. A [prebuilt project](#protected-prebuilt-tests) requires 1.4 even when its profile is unselected.

**Rollout order:** upgrade every CLI that runs `explain`, `run` or `verify`, and every prepared host, then add a group entry to a shared policy. **Rollback:** replace the group object with the filter string `TestGroup=<id>` first, then downgrade. The filter string selects the same tests but gives a different `PlanDigest` and no `group` or `selectionSha256` in the receipt.

### Test producer pitfalls

- The claim is "ran and passed", not "exercised the change". A test that returns early passes. Prefer an explicit skip, which leaves the assertion open.
- A route that replaces broader evidence needs a replayed known regression that the selected tests catch. Selection completeness does not show the tests are the right ones.
- A filter that matches fewer tests can still pass if it matches at least `minimumTests` tests, or one when no minimum is set, and every selected test runs and passes. A filter that matches nothing always fails.
- A group proves that the tests carrying the trait ran, not that the right tests carry it. A class left without the trait is silently outside the group; `minimumTests` and a changed `selectionSha256` are the only signals.
- Identity is the printed name, so two different tests that swap one name between the listing and the run are not detected.
- A property supplied only by a restored package's build files is not seen by the evaluation step. A package that switches the runner still fails closed at the listing; a package that supplies a run-settings file would not be detected.
- `run` builds and executes repository code with the caller's environment, and writes build output into the working tree. Do not run it beside another build of the same project. Producers run one at a time.
- See [reusing a run output directory](#reusing-a-run-output-directory) for artifact cleanup before reruns.
- A resource-backed profile that selects a `test` producer is rejected with `ASEVD214`. Two artifact-writing producers whose ids differ only by case are rejected with `ASEVD215`.
- The receipt slot must use `relativeRoot` `test`, and its `maximumBytes` must be at least 4096 plus, per project, 512 plus six bytes per character of the project path, plus 256 for each group entry and 1,024 for each [prebuilt project](#protected-prebuilt-tests). The planner checks both (`ASEVD146`, `ASEVD147`) so a run never finishes its tests and then fails to write the receipt.

Profiles that select the preview test producer require a fresh CLI run (`ASEVD219`). Omit `--reuse` for these profiles.

## Scoped patch coverage

A `coverage` producer that declares a `coverageScope` block runs only the test projects it names and closes one assertion, `appsurface/coverage/patch-scoped@1`, when the changed lines under its source patterns meet its patch thresholds, counting only the coverage of the assembly each source entry declares. It never closes a repository-wide coverage assertion and never evaluates overall thresholds.

**When to use it.** Use it for a pull request that touches one package, where running every test project in the solution costs more than the evidence is worth, and keep a repository-wide gate somewhere else, such as on the default branch. Use an ordinary `coverage` producer with `coverageGate` when overall coverage is the evidence, and the [`test` producer](#test-producer-preview) when the evidence is that selected tests ran with no coverage claim.

```json
{
  "id": "config-patch-coverage",
  "kind": "coverage",
  "version": "1.0.0",
  "requiredResources": [],
  "assertionIds": ["appsurface/coverage/patch-scoped@1"],
  "artifactSlots": [
    { "logicalName": "scoped-coverage-receipt", "relativeRoot": "coverage-scope", "mediaType": "application/json", "required": true, "maximumBytes": 262144 }
  ],
  "timeoutSeconds": 900,
  "coverageScope": {
    "projects": ["Config/ForgeTrust.AppSurface.Config.Tests/ForgeTrust.AppSurface.Config.Tests.csproj"],
    "sources": [
      { "pattern": "Config/ForgeTrust.AppSurface.Config/**", "assembly": "ForgeTrust.AppSurface.Config" }
    ],
    "minPatchLinePercent": 95,
    "minPatchBranchPercent": 85,
    "patchLineMode": "codecov",
    "tolerancePercent": 0.5
  }
}
```

| Field | Meaning |
| --- | --- |
| `projects` | 1 to 32 unique repository-relative test project paths, each in a subdirectory. Only these run. They are resolved against the repository root, not the current directory. A project at the repository root fails planning with `ASEVD153`, because its directory would be the whole repository. |
| `sources` | 1 to 32 entries. `pattern` uses the producer `inputs` grammar: `*` inside a segment, `**` as a whole segment. `assembly` is the Cobertura `package` name, which is the compiled assembly name. |
| `minPatchLinePercent`, `minPatchBranchPercent` | At least one is required, each 0 to 100. |
| `patchLineMode`, `tolerancePercent` | As in `coverageGate`: `measurable` or `codecov`, and a grace margin subtracted from each threshold. |

The planner enforces the shape with `ASEVD150` to `ASEVD161`, listed in the [planner diagnostics](../ForgeTrust.AppSurface.Evidence.Planner/README.md#scoped-coverage-diagnostics). `coverageGate` must be absent, the profile must be `Targeted`, and the producer id must be one safe path segment.

### Isolating scoped projects

To run a test project without overlapping other projects in the same scoped run, put its exact path in the producer's `coverageExecution.parallelism` object. For example, the [`scoped-postgresql-testing` route](https://github.com/forge-trust/AppSurface/blob/main/.github/evidence.policy.json) selects three projects. This fragment isolates the Durable PostgreSQL tests and lets the CLI and PostgreSQL testing suites share two process slots.

```json
{
  "coverageExecution": {
    "configuration": "Release",
    "parallelism": {
      "limit": 2,
      "exclusiveTestProjects": [
        "Durable/ForgeTrust.AppSurface.Durable.PostgreSql.Tests/ForgeTrust.AppSurface.Durable.PostgreSql.Tests.csproj"
      ]
    }
  }
}
```

- With no explicit isolation, use an integer from 1 through 32. Omission defaults to 1. The object requires both members, the same limit range, and 1 to 32 exact paths from the scope. Match case and use forward slashes. Never use a basename, an alias or a duplicate, including one differing only by case.
- The scoped producer passes absolute project paths to one coverage run. It also isolates projects under an `IntegrationTests` directory, projects ending in `.IntegrationTests.csproj` and projects that reference Playwright. Directory checks start at the repository root regardless of the invoking directory.
- Exclusive projects run one at a time before ordinary work. Both groups retain scope order. [Test hosts](../../guides/test-sharding.md#hosts-under-coverage-run) of an isolated project may overlap each other. Ordinary processes share the limit. The run merges all projects once and evaluates the same scoped gate and receipt.
- The CLI rejects malformed schedules, extra fields inside the object and `coverageExecution.exclusiveTestProjects` as a sibling with `ASEVD205`. See [planner diagnostics](../ForgeTrust.AppSurface.Evidence.Planner/README.md#scoped-coverage-diagnostics) for invalid limits (`ASEVD130`) and invalid subsets or applicability (`ASEVD168`).

Upgrade the CLI, prepared hosts and all verifiers before writing the object. An integer-only reader rejects it at policy read time. Structured schedules require at least [contract 1.3](../ForgeTrust.AppSurface.Evidence.Contracts/README.md#scoped-project-isolation) even in an unselected profile. For rollback, set `parallelism` to the integer `1` and regenerate evidence. This preserves isolation while serializing ordinary work. Whole-solution coverage continues to use integer parallelism.

### How a scoped run is scored

Scoped runs use `console;verbosity=normal` so the [coverage watchdog](../../Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-watchdog) can see completed tests during long runs. The per-project `dotnet-test.log` can contain test names. The 10-minute no-progress timeout and the producer deadline still apply.

`run` requires `--solution` and `--diff-file`, runs the declared projects once into `coverage-scoped/<producer id>`, and reads the merged report by package. Each added line under a source pattern is scored only from rows of that entry's assembly:

| Line | Result |
| --- | --- |
| The declared assembly has a row for the file and line | Covered or uncovered. `patchLineMode` decides partial branches. |
| No row, and the assembly is in the report | Not applicable, for example an interface or a comment, unless another package has rows for the file. |
| The declared assembly has no row for the file, but another package does | Mismatched. The run fails with `AssemblyMismatch`. |
| No row, and the assembly is not in the report | Unknown. The run fails before scoring. |
| The path matches no source pattern | Counted as out of scope, never scored. |

The verdict is the first that applies:

| Reason | Outcome | When |
| --- | --- | --- |
| `ScopeAssemblyNotInstrumented` | `Failed` | A declared assembly is missing from the merged report, whether or not the diff touched it. |
| `AssemblyMismatch` | `Failed` | A changed in-scope file has rows only under a package other than its declared assembly, so the declared name is wrong for it. The file is listed in `unknownFiles`. |
| `NothingInScope` | `Failed` | No changed file, by new or previous path, is under a source pattern or inside a declared test project's directory. |
| `BelowThreshold` | `Failed` | A declared metric with at least one measurable point is under its threshold after tolerance. |
| `Complete` | `Passed` | Otherwise. A metric with nothing to measure is `notApplicable`, never 100%. |
| `RunFailed` | `Failed` | A declared test, the merge or the report step failed. |
| `SolutionUnavailable`, `DiffUnavailable` | `Unavailable` | `--solution` or `--diff-file` is missing. |
| `DeadlineExceeded` | `TimedOut` | `timeoutSeconds` expired. |

A tests-only change inside a declared test project passes with both metrics `notApplicable`. A change that touches the scope and other files is scored on its in-scope lines, and the receipt counts the rest.

### Scoped receipt

`artifacts/<producer id>/coverage-scope/scoped-coverage-receipt.json`, schema version 1, is written for every reason, including a timeout. It holds totals only: `reason`, `overallGateEvaluated: false`, the declared `projects`, each source with `assemblyReported` (`true`, `false`, or `null` when no report was read), the `thresholds`, the `line` and `branch` metrics (`outcome`, `reason`, `changedLines`, `measurable`, `covered`, `percent`), `inScopeFiles`, `outOfScopeFiles`, and `unknownFiles` (changed files whose assembly was missing or mismatched), up to 50 paths of at most 512 characters with an `unknownFilesTruncated` flag. Per-line detail is in `coverage-scoped/<producer id>/coverage-patch-targets.json` and `.md`, which the manifest diagnostic names. Those files come from the repository-wide patch evaluator, so treat them as a guide to where to look, not as the scoped verdict: they also list changed files outside `sources`, and they merge hits from every package. The receipt's metrics are the scoped result. The planner derives the smallest allowed slot `maximumBytes` from the declaration (`ASEVD159`), so a run never finishes its tests and then fails to write the receipt.

`explain` lists each scoped producer's projects, sources and thresholds, and `evidence-summary.json` carries them under `scopedCoverageProducers`, both in the plan summary that `explain` writes and in the manifest summary that `run` writes over it.

### Scoped coverage pitfalls

- A scoped pass says nothing about overall coverage or about changed files outside `sources`. Without an unconditional repository-wide gate, overall coverage can erode one scoped pull request at a time.
- A line covered only by a test project that is not declared counts as uncovered. This fails closed and usually means the project list is incomplete.
- A source file compiled into two assemblies is scored from the declared assembly only. Hits from the other assembly do not count. The per-line `coverage-patch-targets` files merge both assemblies, so they can show such a line as covered while the scoped score counts it uncovered.
- The assembly name must match the Cobertura package name. A project that overrides `AssemblyName` needs that name declared. A name that is missing from the report fails with `ScopeAssemblyNotInstrumented`; a name that is in the report but wrong for a changed file fails with `AssemblyMismatch` when another package reports that file, even when the change only renames the file and adds no lines. A wrong name is not caught for a changed file that no package reports, such as an interface.
- A file excluded from coverage by `[ExcludeFromCodeCoverage]` or a collector filter has no rows and is reported as not applicable. The repository-wide patch gate has the same gap.
- Routing is not checked by the planner. A policy rule broader than the producer's sources, such as `Config/**` for a producer that answers for `Config/ForgeTrust.AppSurface.Config/**`, lets a change elsewhere under `Config/` reach the scoped producer, which then fails with `NothingInScope` or scores only part of the change. Add a policy test that every rule selecting a scoped profile matches only paths under its sources or declared test project directories.
- The supplied patch is not checked against the checkout that was measured, as with every coverage claim today.
- If a host enforces `timeoutSeconds` before the producer's own handler runs, the receipt is missing and the manifest is `Invalid`, which is never gate-eligible.
- The run also writes the ordinary `coverage-gate.json` and `.md` with zero overall thresholds, only so the patch-targets files exist. Read the scoped receipt, not that gate result. If the merged report has no valid lines or branches at all, that gate step fails and the run reports `RunFailed`.
- `--reuse` is refused for a profile with a scoped producer (`ASEVD220`). Run it fresh.
- With scalar parallelism, a CLI that predates scoped coverage drops the `coverageScope` block while reading the policy, plans the producer as an ordinary coverage producer, and reports it `Invalid` at `run` because it has no `coverageGate`. Upgrade every CLI that runs `run` or `verify` before adding a scoped producer to a shared policy.

## Verifying evidence

```bash
appsurface evidence verify TestResults/evidence/evidence-manifest.json [--plan <evidence-plan.json>] [--artifact-root <directory>] [--for-gate]
```

| Option | Default | Meaning |
| --- | --- | --- |
| `--plan` | `evidence-plan.json` beside the manifest when omitted | The resolved plan the manifest must bind to. A supplied option requires a nonblank path. |
| `--artifact-root` | the `artifacts` directory beside the manifest for the preview test producer | Explicit directory holding one subdirectory per producer id. |
| `--for-gate` | off | Require a gate-eligible claim in addition to checking integrity. |

`verify` re-resolves the policy snapshot inside the plan, compares digests, and then runs the shared [artifact file check](../ForgeTrust.AppSurface.Evidence.Contracts/README.md#retained-artifact-check) for every artifact a producer result lists. For a CLI coverage run with receipt custody, the default uses the [coverage custody layout](../../guides/evidence-reuse.md#coverage-report-custody) beside the manifest. Keep the whole run directory together when moving it. A manifest that lists no artifacts never touches the artifact root.

In a [protected named-profile gate](../../guides/evidencehost-cookbook.md#named-full-runs-on-protected-main), generate the expected plan independently from the producer output using the same captured trusted checkout, policy, and configured profile ID. Run `verify` with that plan and `--for-gate`. A blank `--plan` fails with `ASEVD208` before any bundle files are opened. The expected plan binds the selected obligations. CI must separately bind the checkout SHA, workflow run, attempt, and exact uploaded artifact ID. A valid manifest for another profile, policy, or path-selected run does not satisfy that expected plan.

| Code | Meaning | Next action |
| --- | --- | --- |
| `ASEVD203` | The plan has no resolvable policy snapshot, or the plan and manifest do not bind. | Use the plan and manifest from one run; do not edit them. A plan written by a different CLI version can also fail here. |
| `ASEVD208` | A plan or manifest path is empty or invalid, or the file is missing. | Check that the paths point to files from the same run. If the files are missing, rerun `appsurface evidence run`. |
| `ASEVD209` | The plan or manifest could not be read as supported JSON within the input limit. | Regenerate the input using the current supported schema. |
| `ASEVD213` | A listed artifact is missing, linked, outside the artifact root, or has a different length or SHA-256. The message names the artifact, the producer and the status. | Rerun `appsurface evidence run` and verify the plan, manifest and artifacts from that one run. |

By default, `verify` checks integrity and exits 0 for an intact manifest whose claim is `None`.
Use `--for-gate` to also require a gate-eligible claim.

Before using the manifest as gate evidence, establish its provenance through the consumer's workflow and
apply that workflow's claim and eligibility requirements. Read `ClaimKind` and `Eligibility` from the
[manifest JSON](../ForgeTrust.AppSurface.Evidence.Contracts/README.md) in automation.

## Pitfalls

- Do not run a repository-wide coverage gate after intentionally filtering out required tests and expect a complete claim. A filtered suite cannot close a repository-wide coverage assertion. It can close the `test` assertion of a producer whose filter is declared in the policy, or the [scoped patch coverage](#scoped-patch-coverage) assertion of a producer whose projects and sources are declared in the policy, both bound into the plan.
- Treat `doctor` exit code 0 and `ready_with_external_prerequisites` as [preflight results](#doctor-preflight).
  Gate releases on a `ReleaseComplete` claim from the [protected workflow with its registered verifier](../../guides/evidencehost-cookbook.md#release-evidence).
- Do not set `--observation-only` on a job that must satisfy a PR or release gate.
- Do not hand-edit generated artifacts; use `verify`.

Read next: the [CLI command reference](../../Cli/ForgeTrust.AppSurface.Cli/README.md), [contracts](../ForgeTrust.AppSurface.Evidence.Contracts/README.md), and the [EvidenceHost cookbook](../../guides/evidencehost-cookbook.md).
