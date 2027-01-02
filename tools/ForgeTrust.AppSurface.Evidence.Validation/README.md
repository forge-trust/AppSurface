# Repository EvidenceHost acceptance and package validation

AppSurface repository validation has two distinct evidence workflows. `local` and `local-plan` default to the checked-in repository policy; explicit `plan`, `run`, and `verify` use the policy and changed-path, plan, or manifest inputs supplied by the caller. When selected producers execute, `local` and `run` use EvidenceHost and write a manifest; `plan` resolves the policy without execution, and `verify` checks the supplied manifest. CI's separate `collect` snapshots event changes for that policy workflow. The ordinary direct package recipe below runs fixed package journeys outside EvidenceHost and writes `native-validation-receipt.json`; that receipt has no EvidenceHost claim, eligibility, or authority. Use policy-backed operations for changed-path CI evidence, and the direct recipe when validating a supplied package. Both can help when changing [coverage storage](../../guides/coverage-storage.md), package installation, or native Evidence facilities.

An empty local inventory or the direct package receipt is not a policy-backed empty-profile result. Policy-selected execution can produce the manifest and claim consumed by the repository evidence gate; `verify` checks that manifest.

## Commands and exit codes

The validator is built on [`ForgeTrust.AppSurface.Console`](../../Console/ForgeTrust.AppSurface.Console/README.md). Each task is a command with its own typed options; run `COMMAND --help` for that command's required options and defaults.

| Command | Use it to |
| --- | --- |
| [`local-plan`, `local`](#local-development) | Plan or run the evidence selected for working-tree changes. |
| [`local-recover`](#recover-an-interrupted-validation) | Release a single abandoned reservation after verifying all writers have stopped. |
| [`path-policy`](#repository-filesystem-path-policy) | Check filesystem paths in committed C# changes. |
| `collect` | Snapshot a GitHub event's changed paths for `plan`. |
| [`plan`, `run`, `verify`](#policy-backed-evidencehost-manifests-and-claims) | Resolve policy, execute its producers, and check the retained manifest in separate CI jobs. |
| [`validate-tests`](#focused-build-checks) | Execute a named build suite and verify its EvidenceHost manifest. |
| [`scoped-routes`](#scoped-patch-coverage-routes) | Check or regenerate the scoped coverage routes in the evidence policy. |
| [`schema-generate`, `schema-verify`](#maintain-the-contract-schemas) | Regenerate the Evidence Contracts 1.2, 1.3 and 1.4 schemas or verify their checked-in bytes. |
| `collect-coverage`, `capture-native` | Produce coverage inputs for a later `run`. Neither closes an obligation. |
| `native-coverage-inventory` | Print the native coverage producer matrix and evidence settings as JSON. Pass `--include-keycloak-native true` to add both Keycloak ARM64 lanes. |
| `pack-candidate-feed` | Pack a source-bound candidate feed. |
| [`package-recipe`](#run-the-direct-package-journeys) | Run the fixed package journeys without EvidenceHost. |
| [`reuse-package-proof`](#packed-producer-reuse-package-proof) | Prove packed CLI and prepared-host reuse. |

| Exit code | Meaning |
| --- | --- |
| `0` | The command succeeded, or help was requested. |
| `1` | Validation failed, including an input file or checkout that is missing, unreadable or has invalid contents, or a revision Git cannot resolve. For `path-policy`, a violation was found. |
| `2` | Usage error, reported before any work starts: no command, an unknown command or option, or an option value or combination that is invalid on its face. This includes a blank or absent value, malformed syntax, a `--dotnet` or `--coverage-cli` path that is relative or does not exist, an `--output` path that must be fresh but exists, and a local `--repository` that is not a worktree root. `run` also returns `2` when the plan selects a producer whose options are missing. For `path-policy`, any check error. |
| `130` | The run was cancelled. |

Pitfalls:

- Every supplied value is checked, even when the command will not use it. An option given without a value is an error, not an omission (except the switches `--no-restore` and `--full-coverage`, where it means `true`), so an unset shell variable cannot silently disable a gate. Leave the option out to select its default.
- The former `--operation NAME` syntax is rejected with exit code `2`. Put the command name first, as in `local-plan --base origin/main`. The former default mode, selected by `--package` alone, is now `package-recipe --package PATH`.
- `--version` after a command is the candidate package version. Without a command it prints the validator version.
- Unexpected failures print only the exception type, because messages can contain child-process output. Use the retained receipt, manifest or journey artifacts for detail. Usage errors print the option at fault.
- Workflows that check out an older commit must use the syntax of that commit's validator.

Commands bind options and delegate to a workflow type. Add new options to the command and its typed request together, and keep planning or execution logic out of the command. For `plan`, `run`, `verify`, `local`, `local-plan`, `package-recipe` and `pack-candidate-feed`, put option rules in the request's `Validate()` method. The workflow calls it first, so direct callers get the same checks. `DotnetHost` owns the `--dotnet` rule for every command, and `EvidenceProducerCatalog` owns producer ids and declarations. `EvidenceValidationCliApp` owns the exit contract: commands return an outcome and do not throw CliFx exceptions, so a parser failure can't be mistaken for a validation failure. Put `NonblankOptionValidator` on every string option, check syntax before doing any work, and add an invalid value to `EvidenceValidationOptionTests`, which fails when an option has no entry.

## Maintain the contract schemas

After editing the [Evidence Contracts overlays](../../Evidence/ForgeTrust.AppSurface.Evidence.Contracts/README.md#maintaining-the-json-schemas), run `schema-generate`. It starts with 1.1 and applies the 1.2, 1.3 and 1.4 overlays in order, saving each version as a standalone schema. Use `schema-verify` for read-only checks. It exits `1` if a requested file is missing or differs from the generated bytes.

By default both commands process all three outputs. Add `--contract-version 1.2`, `--contract-version 1.3` or `--contract-version 1.4` to generate or verify only that output. For example, selecting 1.3 reads the 1.2 and 1.3 overlays and leaves the other outputs untouched. Run the default verification after changing a shared input so later versions cannot drift.

Both commands accept `--repository PATH`. The default is the current directory, which must contain the schema inputs at their repository-relative paths. Invalid command options or a malformed repository path exit `2`. Unreadable or invalid schema inputs exit `1` before generation can replace the previous schema.

## Repository filesystem path policy

Use the same [path policy](../../CONTRIBUTING.md#git-aware-pull-request-check) locally and in PR CI.

```bash
dotnet run --project tools/ForgeTrust.AppSurface.Evidence.Validation --configuration Release -- path-policy --repository . --base origin/main
```

The `path-policy` operation compares committed `HEAD` with the unique merge base of the selected `--base` ref and `HEAD`. It does not include staged, unstaged, or untracked changes. Fetch the base ref when local history is incomplete. PR CI checks out the immutable event head with full history and passes `--event-file` and `--event-name pull_request` instead of `--base`. The job invokes the same built validator DLL after a locked restore and Release build.

For checks that include Config or Docs consumers, see [package fixture inputs](#package-fixture-inputs) for the required history, feeds and source references.

The check uses Roslyn to resolve `System.IO.Path.Combine` and `Path.Join` overloads and checks the calls directly. This includes literal-only children, aliases, static imports, generated names, and expected fixture paths. It reports two-argument `Path.GetFullPath(child, root)` when the child is statically relative or has a proven relative-path contract. It also reports a root and child joined with a directory separator through interpolation or the string concatenation operators `+` and `+=` when the value reaches a path-taking parameter on the actual `System.IO.File` or `System.IO.Directory` type.

The hand-built string rule follows local assignments, copies, and deconstruction of explicit tuple values within one method. It tracks updates across exception filters and `finally` blocks in C# execution order. A bound `Path.GetFullPath` preserves the input path's origin and returns an absolute path. A writable `ref` call invalidates relative and nonempty proofs while retaining possible origins. An overwrite or completed `out` call ends the earlier value’s flow. A scalar projection such as reading a string's length does not carry the receiver's origin. Strings used only as URLs, display text, or file contents pass, as do normalization of an arbitrary absolute destination, temporary-directory lookup, and filename extraction.

When a hand-built path starts with a local that precedes a separator or a drive prefix, the relative helper requires proof that the local is relative and nonempty. An empty leading value can expose the separator or drive prefix. In that case the diagnostic asks for an explicit root and omits replacement segments.

The [path-policy Git reader](./PathPolicyGit.cs) stages one Release tree per required commit with
`git cat-file --batch`. It verifies each object's identity and length before publishing the tree.
A failed write or malformed object discards the staged files.
The [shared Git reader](./RepositoryGitReader.cs) applies the same environment, 30-second deadline
and pipe cleanup to change detection, ignored-input discovery and committed tree reads. Ordinary
queries use a 16 MiB stdout limit. Use the streaming batch reader for tree materialization so each
blob is checked before the staged tree becomes visible.

For a committed comparison, Git resolves both revisions when finding the unique merge base.
The local comparison pins the checked-out commit before reading the range. The pull-request
comparison checks the event head against the checkout after reading the changed paths.
The [verifier](./PathPolicyVerifier.cs) checks the checkout again before returning a verdict.
For each comparison, `PathPolicySourceReader` batches up to 1,024 inputs from the pinned trees.
These include the exception list, automatic response files that might include other inputs,
and changed sources needed for declaration analysis. Git returns each distinct blob once.
The reader verifies identity and length before decoding. It uses individual reads for a lone
input, paths beyond the batch, or a batch exceeding 16 MiB. Invalid responses fail the check.

As each input is consumed, the reader releases its raw bytes. It keeps up to 4,194,304 UTF-16 code units
of decoded source and keys for declaration analysis and line matching. Keys include the exact
commit and case-sensitive Git path. Larger inputs go through the same bounded Git reader on demand.
Never substitute files from a compiled snapshot or retain source across comparisons.

The verifier compares Release compiler inputs, generated files and preprocessor symbols. Debug-only branches are outside this check. The [full workflow](#shared-release-build) requires every tracked C# file to have an owner. The default local comparison expands from the Git diff. A changed project can also affect unchanged code in referencing projects. When a member of a partial type can change how `Path`, `File`, or `Directory` binds, the check rescans the other declarations of that type. For a required source omitted from project evaluation, the verifier checks the nearest project directory for inputs added during compilation. Directory build props and targets can also trigger analysis of linked and included files outside their directory or projects that import them explicitly. Missing history, ambiguous merge bases or occurrences, invalid source entries, unresolved required contexts, and stale or invalid exceptions fail as check errors. A docs-only PR still validates the exception entries.

If a cancelled build still holds a file on Windows, [scratch cleanup](./PathPolicyScratch.cs) retries deletion after 50, 100 and 200 ms for sharing or lock violations. The SDK work runs once. An error removing the directory after a completed scan fails the check. If the scan already failed or was cancelled, the command preserves that outcome and reports the cleanup error separately.

A `global.json` change rescans every source below it, unless only `version`, `rollForward` or `allowPrerelease` changed and the running .NET host selects the same SDK for the base and head files. The same SDK compiles unchanged sources identically, and the command prints when it applies this rule. It keeps the full scan when it cannot prove the SDKs match, including for custom SDK `paths`.

Each configuration uses one [MSBuild inventory task](./PathPolicyInventoryTask.cs) for ordinary C# projects, including projects outside the solution. It discovers the target frameworks and then evaluates each framework explicitly, even for single-target projects. It reads the evaluated `Compile` and `ProjectReference` items without running build targets. Inventory and compilation share the [compiler build properties](./PathPolicyBuildSettings.cs), so early imports such as `Directory.Build.props` see the selected `TargetFramework` and compiler settings.

The [inventory and batch tasks](./PathPolicyInventoryTask.cs) inherit the global properties that MSBuild parsed from the SDK's `MSBuild.rsp`. Explicit [compiler settings](./PathPolicyBuildSettings.cs) such as `Configuration` take precedence. The batch task removes the traversal's framework and capture hook for discovery, then evaluates the selected framework explicitly. An SDK response file can affect every project, including which external sources a project links.

Each project's discovery and explicit framework evaluations share file lookups and glob expansions through an [MSBuild evaluation context](https://learn.microsoft.com/en-us/dotnet/api/microsoft.build.evaluation.context.evaluationcontext). If a response file already pinned the framework, the project collection can reuse the matching evaluation. A different project or a new inventory after restore starts with fresh lookups so newly generated imports and dependencies stay visible.

[Response-file inventory](./PathPolicyCompilation.cs) groups projects by the nearest `Directory.Build.rsp` up to the filesystem root and the `MSBuild.rsp` beside each project. Each matching pair shares one SDK process per configuration and evaluation pass, including discovery and explicit framework evaluation. An ordering restore starts a new pass because imports can change. The private driver forwards each file by absolute `@` include. MSBuild reads the originals from the same working directory, resolves nested includes and applies the project override after the directory defaults. An empty directory response shields a project-only driver from unrelated scratch ancestors.

An absolute response path containing a percent sign, double quote or line break can change during expansion or parsing. For those paths the verifier [queries the original project](./PathPolicyBuildSettings.cs) once for discovery and once per framework. Keep the temporary directory free of inherited response files for reproducible checks.

Response-file owners retain individual restore and compiler entry points. A shared traversal could lose symbols, linked sources or entire target frameworks. The verifier keeps those projects and their consumers out of compiler batches. [Solution capture](./PathPolicyAnalyzerCapture.cs) checks through the snapshot root for response files that require a separate entry point. Each search caches directory results for its own pass.

The [verifier](./PathPolicyVerifier.cs) checks the directory containing a changed `MSBuild.rsp` or the whole subtree under a changed `Directory.Build.rsp`. It also checks the old locations of renamed or deleted files. Expanding the affected projects brings in linked sources outside those directories.

An automatic response file can include `@settings.args`, a file without an extension, or a chain of other files. For any nonempty diff, the verifier conservatively rechecks the scope of each committed automatic response file containing `@`. Even an unrelated change can trigger that check. This lets the SDK resolve nested includes and quoted paths from the snapshot root. Missing includes fail evaluation. With no automatic response files, this check reads no extra Git blobs.

MSBuild can drop the explicit framework when it builds a dependency. For a single-target project, both inventory paths [merge references](./PathPolicyInventoryTask.cs) from discovery and the explicit framework evaluation, comparing absolute paths case-insensitively on Windows and ordinally elsewhere. Each multi-target build retains its own references. If either evaluation imports a project's own `CustomAfterMicrosoftCommonTargets`, that project and its direct and transitive consumers build individually. Installing the batch capture hook in its place could otherwise hide code behind a conditional compilation symbol.

Both [inventory paths](./PathPolicyInventoryTask.cs) retain the per-framework `PathPolicyStagedSource` declarations used by the [Keycloak replay fixtures](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/README.md). The [compiler](./PathPolicyCompilation.cs) schedules the declaring project before nested builds and binds each staged directory separately. A staged program shares the owner's references and source context. Specify one `AssemblyName` per directory when a program needs a different assembly identity. Keep staged files outside the project's ordinary `Compile` items.

The [Config package verifier](https://github.com/forge-trust/AppSurface/blob/main/scripts/verify_config_package_consumer.py) and [packed CLI proof](./EvidenceReusePackageProof.cs) create consumer projects outside the checkout. Keep each program's copied C# files together in the [explicit fixture mappings](./PathPolicyStagedPrograms.cs). The [Config testing library](../../Config/ForgeTrust.AppSurface.Config.Testing/README.md) supplies the compiler context for the generated console program and its helpers. Aspire tests supply it for both packed CLI tests. These mappings apply only to path analysis. The package proofs still build their isolated consumers.

The [installed Coverage library proof](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Coverage.Dogfood/README.md#installed-library-proof)
creates its consumer project outside the checkout. The [path-policy compiler](./PathPolicyCompilation.cs)
maps the headless fixture's `Program.cs` and its API example to the Coverage dogfood project in both snapshots.
The [staged program](./PathPolicyStagedPrograms.cs) compiles both files together using the project's
references and generated global usings. Keep both files out of the project's normal compile items
so the adapter's own entry point stays separate.

The [project graph](./PathPolicyProjectGraph.cs) indexes dependencies and consumers once per evaluated inventory. Dependency searches follow at least one reference, so an owner reached through a cycle cannot start a batch. Consumer searches retain their starting projects and add every direct and transitive caller. Both searches include references through unchanged projects.

The [capture plan](./PathPolicyCapturePlan.cs) orders all pending owners, including fallbacks, before grouping eligible selections. [Compiler capture](./PathPolicyCompilerBatch.cs) recomputes the plan when restore or the batch filter changes the graph. The validator groups compatible SDK projects by target framework, lockfile and consumer import settings. Within a group, it batches owners that do not depend on one another. Independent consumers can share a dependency build. Each batch restores its dependency graph and builds with up to four MSBuild nodes.

Within one snapshot and configuration, the [compiler workspace](./PathPolicyCompilation.cs) caches completed captures by absolute project path and target framework. A project selected through several routes uses one capture per framework. An empty compiler response leaves the cache entry open for individual capture. Metadata references are shared only within one completed batch because a later build can overwrite a dependency at the same path.

The [fixture plan](./PathPolicyFixturePlan.cs) identifies the compiler owner for each requested mapped or declared group. These owners can enter the same checked batches as directly selected projects, even when no ordinary compile item was requested. Each group still binds separately against its owner's model. Unrequested siblings participate in binding and produce findings only when the owner is expanded. A nearest-project fallback alone cannot enter a batch or expand the source selection.

The SDK's default source glob can pick up generated assembly attributes from a nested project's `obj` directory. The [validator](./PathPolicyCompilerBatch.cs) captures enclosing projects from the outermost directory inward. Independent owners in the first group can share a traversal when they meet the usual [batch rules](./PathPolicyCapturePlan.cs). The validator finishes missing captures individually before starting nested builds, even if the restored filter drops an owner. Later parents may sit inside earlier source globs and must wait their turn. It follows references on both sides of the overlap, so an unselected parent still builds through its actual caller. The plan includes [explicit fixture owners and nearest projects](./PathPolicyCompilation.cs) for sources missing from evaluation. Compiler inputs still determine which late sources belong to each project. When one build requires both projects, MSBuild controls the reference order. Such projects should exclude nested build outputs from their source globs.

Restore can enable an import that was invisible during discovery, such as a target conditioned on the existence of `obj/project.assets.json`. A later restore can reveal a dependency on a parent after an earlier build has already written nested compiler outputs. When the inventory contains nested projects and pending owners span separate builds, the [validator](./PathPolicyCompilerBatch.cs) restores every pending owner before compiling any of them. The [capture plan](./PathPolicyCapturePlan.cs) groups ordering restores independently of compiler order. An enclosing project can restore with its nested project and still compile first. The [ordering restore settings](./PathPolicyBuildSettings.cs) must agree on lock mode, consumer settings and import hooks. Each project path appears once even across frameworks. An individually compiled owner can join a shared restore only if it passes the shared build checks and its outer build has only SDK targets. Custom targets can hook the project's own Restore entry point. Keep those individual restores separate, along with automatic response files and private fixture feeds. Compiler capture still builds each framework separately. Restore lets each dependency select its own frameworks so that an owner’s target framework cannot invalidate a dependency’s lock file. The validator then refreshes the graph and orders the builds using the original source selection. The [inventory task](./PathPolicyInventoryTask.cs) still evaluates every project and framework for references, output collisions and custom targets. It omits the compile and staged source lists on refresh because generated files from an earlier build must never change which owners were selected. A single shared batch, a single owner or a flat project layout skips this extra pass.

Before building any batch owner, the [batch filter](./PathPolicyInventoryTask.cs) evaluates the owners and their dependencies again with fresh imports. A new reference to another owner or an unexamined project requires individual capture for the caller and its consumers. If any reachable project was outside the traversal, the filter stops the entire traversal before compilation. The validator refreshes the full reference graph and reorders pending owners, keeping the original source selection and completed contexts. Each interrupted traversal removes at least one owner from batch eligibility. Independent owners can still build together.

The [batch decision](./PathPolicyInventoryTask.cs) records only the affected callers in `OwnersToIsolate` when a traversal stops. For a completed traversal, `BatchOwners` lists the projects admitted to the shared build. An empty list is normal when fewer than two owners remain compatible. The validator captures them individually without replanning.

The [MSBuild driver](./PathPolicyCompilerBatch.cs) uses [escaped paths](./PathPolicyBuildSettings.cs) for generated task inputs and command-line properties. MSBuild treats commas and semicolons as property separators and can decode percent sequences in a directory name. Escape a literal path once where it enters MSBuild syntax. Use the original path for file access and for checking an evaluated import.

For the [direct response-file fallback](./PathPolicyBuildSettings.cs), quote the filename inside `-getResultOutputFile:"…"`. MSBuild treats percent escapes literally in this switch. An unquoted comma or semicolon can redirect the JSON to a shorter filename outside the scratch directory even when MSBuild reports success.

[Individual compiler captures](./PathPolicyCompilation.cs) keep NuGet restore warnings in the SDK log. Each build, including a forced retry, writes compiler JSON to a fresh file inside the isolated snapshot. The validator reads it only after a successful build and removes it after the attempt. Use a simple filename because `dotnet build` can strip quotes from an absolute path. Project builds resolve it from the snapshot root and file-based builds resolve it beside the entry file.

Before admitting an owner the filter verifies that its effective `CustomAfterMicrosoftCommonTargets` points to the injected file and that the file defines the active `PathPolicyCapture` target. The [SDK drivers and filter](./PathPolicyBuildSettings.cs) share these names. A project using `TreatAsLocalProperty` can replace the hook with an optional import that never loads. The validator captures such owners individually. A compiler error in an admitted batch fails the check immediately.

The [project graph](./PathPolicyProjectGraph.cs) checks for projects that write to the same evaluated `ProjectAssetsFile`, `MSBuildProjectExtensionsPath` or `IntermediateOutputPath`. This can happen when two projects share a directory or redirect their intermediate outputs. The validator keeps those projects and their transitive callers out of shared restore and compilation. The [filter](./PathPolicyInventoryTask.cs) repeats the check before compilation because restored imports can change these paths.

MSBuild chooses the framework for each project reference. When a dependency also needs its own scan, the validator captures it separately. Forcing its explicit framework onto a reference could change early imports, alter the types visible to a consumer and hide or invent a violation.

Two consumers can compile different versions of a dependency to the same path. Reading that path after both builds finish could give Roslyn the wrong version for one consumer. The [inventory task](./PathPolicyInventoryTask.cs) therefore checks evaluated `ProjectReference` metadata during discovery and explicit framework evaluation. If a reference overrides build properties, the referencing project and its direct and transitive consumers build individually. This applies even when the project declaring the override is unchanged.

Overrides include nonempty `Properties`, `AdditionalProperties`, `UndefineProperties`, `SetConfiguration`, `SetPlatform` and `SetTargetFramework` values, plus an enabled `SkipGetTargetFrameworkProperties`. The check also isolates references that name properties in `GlobalPropertiesToRemove`. It ignores the Web SDK’s default removal of `WebPublishProfileFile` because compiler capture never passes a publish profile. Any other name in the same list still triggers individual capture.

A target can change `ProjectReference` after evaluation, for example by setting `AdditionalProperties` before `AssignProjectConfiguration`. The inventory inspects target definitions visible in either evaluation, including imported targets. A custom target that writes references or their configured copies through an item group or task output selects individual capture for the project and its consumers. Even a conditional write counts because the condition can change during the build. Inventory does not execute targets. The check excludes targets supplied under `MSBuildToolsPath` so the SDK’s ordinary transitive references and framework negotiation still allow shared builds.

An evaluated graph cannot name a reference added only when a target executes. If a pending build can write nested outputs, the [scheduler](./PathPolicyCompilerBatch.cs) runs potential reference writers and their callers first. It treats all automatic response-file owners as possible writers, including those discovered together, so direct queries and grouped discovery follow the same ordering rules. If restore first reveals a reference-writing target in a traversal with nested outputs, the [filter](./PathPolicyInventoryTask.cs) stops the traversal so the scheduler can apply that ordering before compilation.

The [compiler capture fields](./PathPolicyCompilation.cs) define the individual SDK query and the [batch task bindings](./PathPolicyCompilerBatch.cs) together. Both read each owner's target framework, test-project marker, generated source directory and package root. Compiler arguments are ordered MSBuild items, so both paths read them separately from scalar properties. When adding an input, update the shared field definitions and exercise both paths in the [compiler context tests](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/PathPolicyCompilerContextTests.cs). The [Roslyn model builder](./PathPolicyModelBuilder.cs) binds each capture against its snapshot and scratch directories. It shares metadata only within one completed batch for identical reference paths and properties. A later build can replace an assembly at the same path.

The compiler tests count SDK process exits through [`PathPolicyCompilationOptions.RecordStage`](./PathPolicyCompilation.cs). Each load counts inventory queries, ordering restores, batch traversals, individual builds and forced captures separately. Each `ResponseFileInventory` exit contributes once to the inventory total and once to its response-file subtotal. Count one exit per forwarded scope on each side of an ordering restore. The direct fallback counts discovery and each framework query separately. Failed commands count once they exit. A command that fails to start has no exit to count. Repeated queries can reuse a diagnostic filename, so counting log files can miss work.

The [progress log](./PathPolicyVerifier.cs) labels SDK calls by snapshot, stage, elapsed milliseconds, exit code and owner or inventory scope. The discovery inventory selects source owners. The ordering inventory checks the restored graph. For a shared restore or capture, the duration covers the entire group of projects listed on the line. Long lists are truncated. Compare each group once. Solution builds report wall time separately, and their work can overlap [package preparation](#package-fixture-inputs). Adding those durations would count the overlap twice.

[Individual capture](./PathPolicyCompilation.cs) handles single projects, multi-target builds, custom imports, file-based programs and isolated package fixtures. Compiler and file-based queries write each MSBuild JSON result to a fresh scratch file so build notices on standard output cannot corrupt it. The SDK still has to succeed and supply valid JSON. If the scratch path contains a switch separator, the query uses a temporary directory. If even that path is ambiguous, it requires the entire standard output to be valid JSON. An incremental build can omit compiler arguments. The verifier retries that owner individually and forces compilation if needed. Only the immediate forced retry reuses the successful restore with `--no-restore`. A failed restore, build or evaluation fails the check.

The [direct scan](./PathPolicyRules.cs) uses the current compilation's `File` and `Directory` members and the path policy's method names to rule out unrelated calls before binding. It checks decoded identifiers, including escaped names and static imports. An unknown member on `File` or `Directory` must still fail, so check the receiver against the compiler's aliases in the current namespace, including global aliases from other files. Complex receivers always go through binding. A call bound to an unrelated method needs no Roslyn operation lookup. The scanner still visits nested calls and checks unresolved candidates. Clean sources contribute an empty result without selecting a diagnostic helper.

The scanner reports direct constructions even when no body needs [control-flow analysis](./PathPolicyFlowScanner.cs). Every two-argument `Path.GetFullPath` call needs flow analysis because a local or guard can prove that the child is relative. A filesystem call needs it only when the enclosing body contains a possible hand-built path origin (`+`, `+=` or string interpolation). Check the entire body, including assignments, lambdas and local functions. Top-level statements share one graph. When adding a new way to create an origin, update the selection rule too. The optional `Scan` observers count direct invocation lookups and outer graph creation separately. Neither counts operations visited inside a graph.

The [solution capture](./PathPolicyAnalyzerCapture.cs) builds dependencies normally. The filtered baseline records compiler responses only for selected owners, including those that gain inputs during the build or supply their own error log. Only the shared checkout collects declared build outputs to check for untracked compiler inputs. Baseline and [supplemental builds](./PathPolicyCompilerBatch.cs) use isolated snapshots and omit that list.

### Package fixture inputs

Both local and [shared Release builds](#shared-release-build) use the [compiler workspace](./PathPolicyCompilation.cs) to select the same fixture inputs for restore ordering and compiler capture. Other projects retain their usual restore settings.

**Config.** When a [Config compatibility fixture](https://github.com/forge-trust/AppSurface/blob/main/tests/config-key-compatibility/README.md) needs a compiler context, the [preparation script](https://github.com/forge-trust/AppSurface/blob/main/scripts/verify-config-compatibility.sh) builds the packages listed in the committed head’s [inventory](https://github.com/forge-trust/AppSurface/blob/main/tests/config-key-compatibility/package-family.tsv) from isolated Git archives. It builds both families in Release. The candidate uses the snapshot under analysis, including for a merge-base scan. The previous consumer and provider plugin use the [pinned historical commit](https://github.com/forge-trust/AppSurface/blob/main/tests/config-key-compatibility/baseline-commit.txt) and the fixture’s build overlay. CI fetches that commit explicitly. If your checkout lacks it, fetch the exact SHA printed by `bash scripts/verify-config-compatibility.sh --print-baseline-commit` before retrying.

The [input verifier](./PathPolicyCompatibilityInputs.cs) checks the manifest’s snapshot and configuration and verifies the version and hash of every package in both families. Each family uses its own feed, cache and fixture locks. Missing history, failed package builds or unavailable verified inputs fail the check. The scanner compiles the fixtures for analysis. The compatibility script runs their separate runtime proof.

When the merge base needs only the historical family, the [compiler workspace](./PathPolicyCompilation.cs) can skip a second packaging run. Both scans use the same historical commit, overlay and Release configuration. Within one comparison, the base copies the historical packages verified during the head scan into fresh scratch and checks their bytes against the original hashes before writing a new source map. A changed package fails the check. Restores, locks and compiler captures stay private to each snapshot.

Without verified head packages the base prepares its own inputs. Selecting a candidate owner also requires a fresh build from the base commit, even if the candidate versions look alike. If a candidate is discovered after a historical restore, the historical capture keeps its original private inputs.

**Docs.** When the committed head contains the [Docs overlay](https://github.com/forge-trust/AppSurface/blob/main/tests/fixtures/DocsPathPolicyReferences.targets), shared inventory, individual response-file queries and compiler capture all use the Docs project in the snapshot under analysis. This applies even to a merge base that predates the overlay. The [concept consumer](https://github.com/forge-trust/AppSurface/blob/main/tests/fixtures/docs-concept-consumer/README.md) and [native consumers](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/docs-native-evidence.yml) use ordinary lockfile rules. Separate packed proofs supply `AppSurfacePackageVersion` to exercise the packaged dependency graph.

Without the overlay, direct and transitive consumers share a [private feed](./PathPolicyFixtureFeed.cs) containing Docs and its first-party dependencies built from the snapshot. The RazorWire compiler package uses the committed browser assets and skips the pack-time freshness check. The [RazorWire runtime contract](https://github.com/forge-trust/AppSurface/blob/main/Web/ForgeTrust.RazorWire/Docs/runtime-contract-pipeline.md#pack-guard) governs regular packages.

The [Docs compiler feed](./PathPolicyFixtureFeed.cs) runs locked restore and pack in manifest order
using the [sequential traversal](../ForgeTrust.AppSurface.PackageIndex/PackageProjectBatch.cs).
Each invocation handles up to ten compatible projects under the same three-minute limit. The
RazorWire entry carries its own MSBuild `AdditionalProperties` for restore and pack. Other entries
keep their defaults. Projects with automatic response files still run separately and receive their
own properties on the command line. Check the group log for SDK errors.
Every expected archive must exist before the next group starts.

For a requested file-based entry with its entire source set selected, [compiler capture](./PathPolicyCompilation.cs) can resolve the includes directly when every project context is already selected. In that case, a separate SDK item query cannot add another owner. Filtered scans that still need to discover includes, project references or potential late-source owners retain the query. All selected scripts still compile, including the [file-based Console sample](../../examples/file-based-console/README.md), which restores published packages using its SDK directive pins without repository-level imports or central package management.

### Shared Release build

The [PR workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml) checks out the exact event head with full history. The `coverage-collection` job restores the [solution](../../ForgeTrust.AppSurface.slnx) in locked mode, prepares the [pinned Aspire bundle](https://github.com/forge-trust/AppSurface/blob/main/.github/scripts/setup-pinned-aspire-bundle.sh) and builds the validator. It runs the full check even on PRs for which the coverage plan skips tests. To reproduce this mode in a clean checkout with the same prerequisites, run

```bash
dotnet restore ForgeTrust.AppSurface.slnx --locked-mode
dotnet run --project tools/ForgeTrust.AppSurface.Evidence.Validation --configuration Release --no-restore -- path-policy --repository . --base origin/main --build-solution
```

With `--build-solution`, the [verifier](./PathPolicyVerifier.cs) selects all tracked C# sources,
projects and file-based entries immediately. Only scoped comparisons need declaration diffs,
partial-type searches, response-file change expansion or SDK version comparisons to select inputs.
Both modes still strictly decode the pinned inputs, evaluate the actual compiler settings,
validate every exception and match existing findings against the merge base.

The [compiler workspace](./PathPolicyCompilation.cs) uses an explicit build mode. `SharedCheckout` uses the restored head in a directory separate from its Git snapshot. `FilteredBaseline` uses the merge-base snapshot itself. A mismatched root fails before SDK evaluation. Omitting the solution build keeps the scoped comparison.

The optional `--build-solution` switch requires the checkout to match the committed head before and after verification. It builds the restored Release solution once in that checkout, including referenced projects outside the solution file. The [capture import](./PathPolicyAnalyzerCapture.cs) requests fresh compiler arguments and enables the [Roslyn analyzer](./PathPolicyAnalyzer.cs) for the duration of the build. A private SARIF diagnostic (`ASPATH001`) records findings and clean inputs. The reader checks the run directory, root and owner, then the [model builder](./PathPolicyModelBuilder.cs) checks references, boundaries, test classification and actual compiler inputs. Duplicate or mismatched reports fail. Missing or incomplete reports, including late-added inputs, require reconstruction from the compiler response. Each source has either verified compiler findings (an empty list is a clean result) or a bound semantic model for local analysis. The [fixture plan](./PathPolicyFixturePlan.cs) identifies the project and framework of each selected group before capture. Those owners retain a compilation for binding the whole group, including unrequested siblings, even when the report covers every requested source. Only requested files and files of expanded owners contribute findings.

The [checkout guard](./RepositoryGitChanges.cs) rejects `assume-unchanged` and `skip-worktree` entries before and after analysis because Git can hide edits to those paths. Use a complete checkout. Ignored build artifacts may remain on disk. If an SDK glob compiles an ignored source, the shared check fails even when Git reports a clean tree. Track that file, exclude it from compilation, or register genuine generated outputs in the generating target's `FileWrites`. The [capture task](./PathPolicyCompilerBatch.cs) also recognizes SDK global usings and framework attributes. Restored package inputs and compiler-generated sources remain available for binding.

The [inventory](./PathPolicyCompilation.cs) still visits every project and file-based program. Linked files retain each owner. Supplemental builds run in an isolated copy of the committed tree to keep package restores and generated files away from the shared outputs. If Git converted line endings, the [model builder](./PathPolicyModelBuilder.cs) reconstructs the affected owner with committed text so shared and supplemental findings have identical source and sink offsets. Other source text mismatches fail verification.

For each shared project and target framework, the [capture import](./PathPolicyAnalyzerCapture.cs) directs Roslyn's generator output to a fresh directory under the project's `obj/path-policy/<run>/`. The [project capture key](./PathPolicyCapturePlan.cs) gives that directory, the compiler response and the analyzer log the same filename stem. This keeps stale `.cs` files out of reconstructed compilations without deleting local outputs. Generated documents stay under the owning project so [coverage](../../guides/coverage-fan-in.md) can resolve their debug symbols after the verifier removes its scratch directory. A target that redirects `CompilerGeneratedFilesOutputPath` after the import fails verification.

[Explicit staging](./PathPolicyStagedPrograms.cs) binds copied examples and intentional negative fixtures against their designated project references. Keep these mappings up to date when moving a fixture. The package proofs still verify the packaged consumer builds. The full check rejects any tracked C# file without a compiler context, even when the file contains no path calls.

The [verifier](./PathPolicyVerifier.cs) checks the [exception list](https://github.com/forge-trust/AppSurface/blob/main/tests/ForgeTrust.AppSurface.Testing/path-policy-allowlist.yml) against head findings first. A stale, ambiguous or duplicate approval fails the check before the baseline build.

Only head findings with a Git predecessor need a baseline. The verifier uses the exact merge-base tree and Release compiler inputs. For the baseline alone, the [capture step](./PathPolicyAnalyzerCapture.cs) writes an SDK solution filter (`.slnf`) that selects the owners of those predecessor files in the original solution. The locked build follows their project references. When no selected owner belongs to the solution, the verifier skips that build. Supplemental capture still handles every required owner missing from the build.

The verifier compares occurrences by source, owner, binding and location, accounting for renames. Additions and copies cannot inherit existing findings. A missing baseline owner cannot supply an exemption.

On success the step exports the built commit. When coverage is selected, [`collect-coverage`](./Commands/CollectionCommands.cs) accepts `--built-release-commit <full lowercase SHA-1>` only with the installed `--coverage-cli` and a matching clean checkout. Use this option only in the same job and workspace immediately after the verified build. The commit identifies the source and cannot certify copied binaries. The [collector](./SolutionCoverageProducer.cs) then passes `--no-build` to the candidate CLI and retains test inventory, source, symbol, receipt and threshold checks. Omit the option to let the collector build normally. The required path-policy job checks the successful step result and head commit after the collection job finishes.

The solution and any required [Config packages](#package-fixture-inputs) build concurrently on the same runner. The head also prepares the [Docs feed](./PathPolicyFixtureFeed.cs) concurrently when a selected fixture needs packages. The head build uses the checkout and Docs packs use the isolated snapshot. The merge-base build shares its snapshot with Docs, so those operations stay sequential. All required inputs must succeed before supplemental capture.

Use the path step duration for the combined Release build and check. The log reports the shared build, merge-base build, distinct files and source contexts separately. The solution count includes files checked by reconstructing the compiler inputs. The analyzer count only includes files with complete compiler reports. To estimate added runner time, subtract a comparable ordinary Release build and include the final verdict job. The later test collection and queue time affect when the required status appears.

The macOS and Windows coverage jobs run the validator's focused path-policy tests as part of the native coverage selection; full-solution collection runs them on Linux. Their branch measurements contribute to the existing aggregate coverage evidence. The required path-policy verdict is checked separately from coverage thresholds.

Progress lines in stdout show elapsed time and identify the active phase. Head and base scans identify their build configuration and report project and file-based evaluation, fixture feed builds, compiler-context capture and retries, and semantic scanning. If a run times out, use the last progress line to identify which phase was active. The diagnostics and exit code still determine the result.

Within each snapshot, [`ReportProgress`](./PathPolicyCompilation.cs) counts a project and framework once when its compiler context becomes available. A batch can report several contexts. Reusing a captured context leaves the count unchanged. Use [`RecordStage`](./PathPolicyCompilation.cs) to count SDK processes.

Existing approved exceptions apply to one uniquely identified occurrence using its file, containing member, rule, normalized expression, and occurrence anchor. Enclosing branch and guard syntax distinguish otherwise identical occurrences. Line and column are diagnostic locations rather than identity. The validator checks category, reason, optional expiry, uniqueness, and stale entries. Use the rule category printed by the command for new entries. The existing fixture-policy test continues to validate the migrated `DynamicUnderBasePath` entries and honors matching `Path.Combine` and `Path.Join` exceptions for calls in its scope. A changed expression or copied call requires a new review. A separate filesystem use cannot reuse an exception from another occurrence. See the [test helper reference](https://github.com/forge-trust/AppSurface/blob/main/tests/ForgeTrust.AppSurface.Testing/README.md#policy-failures) for helper selection and exception examples.

Exit code `0` means the policy passes. Exit code `1` means a path-policy violation was found. Exit code `2` means the check could not establish a valid comparison or analysis context, or exception validation failed. Exit code `130` means cancellation. For code `1`, follow the diagnostic and helper guidance, preserve every path segment, then rerun. For code `2`, restore missing Git history or required source context, simplify an ambiguous occurrence change, or correct the exact exception through review. Do not treat an analysis error as a policy exception. Rerun a cancelled check after the cause has cleared.

## Local development

Run the same checked-in [evidence policy](https://github.com/forge-trust/AppSurface/blob/main/.github/evidence.policy.json) locally before a push:

```bash
dotnet run --project tools/ForgeTrust.AppSurface.Evidence.Validation --configuration Release -- local-plan
dotnet run --project tools/ForgeTrust.AppSurface.Evidence.Validation --configuration Release -- local
```

`local-plan` explains the selected profile, producers and obligations without packing or running tests.
`local` executes that plan on the current OS and verifies its manifest and artifacts. Both default to the
current checkout, `.github/evidence.policy.json`, and `--base origin/main`. Use `--base COMMIT_OR_REF` for
another comparison or `--repository /absolute/checkout` from elsewhere. The default uses
`TestResults/repository-evidence/local/` in the selected worktree and prints the retained archive as
`Local evidence output:`. Each execution uses fresh workspaces under the validator-owned `.scratch/`
directory. Package discovery excludes this directory, where the validator generates consumer projects.
Each execution replaces only its own archive. Executions use `latest.zip`, `latest-failure.zip`, and
`latest-cancelled.zip`. Plans use
the corresponding `latest-plan` names. An empty change inventory or an error before output exists
leaves the previous archives intact. Managed planning and both execution modes share a per-worktree
lock in the worktree's Git metadata directory, including when `--output` is supplied.
The archives keep the source identity, plan, manifest and its files, validation logs, coverage
diagnostics and each scoped route's command logs. When package checks emit the bounded
`durable-template-consumer-proof.json`, the compact archive retains its safe phase details.
Before replacing a successful archive, the validator verifies the original resolved
policy, source identity record, changed-path inventory, plan, and any verified manifest and declared
artifacts inside the staged ZIP. Replacing the archive commits the result. The validator then attempts
to print its path and the gate result. A cancellation observed before replacement preserves the previous
successful archive and retains the current run's cancellation diagnostics when output exists. If
publication fails or is cancelled after manifest finalization, the diagnostic archive
retains the plan and artifacts. Its evidence summary records the publication outcome and points to
`run-status.txt` for details. The finalized manifest is omitted so the diagnostic archive cannot be
replayed as a passing claim.
Archive traversal skips scratch trees outside retained paths. Extract `local-policy.json`,
`changed-paths.json`, `plan/evidence-plan.json`, `proof/evidence-manifest.json`, and `proof/artifacts/`
to replay `verify` with the producing scope. Scratch is removed after successful retention and known
cleanup. If scratch removal fails after publication, the validator reports the scratch path and preserves
the published result. If execution or archiving stops without confirmed cleanup, the scratch path is
retained for diagnosis. When a failed run has a proof directory, an
unreadable or oversized manifest also keeps scratch. The validator tracks the host cleanup result
and confirms subprocess exit and closure of both output pipes before declaring cleanup complete.
Both `local` and `local-plan` record their output path in `appsurface-local-evidence/run.pending-cleanup`
when there is no earlier marker. It lives beside `run.lock`, relative to `git rev-parse --absolute-git-dir`.
If writing the new marker fails before validation starts, the validator tries to remove the partial marker
and reports the original write error.
A crash during execution or unconfirmed child cleanup leaves the marker in place and blocks execution even with an explicit
`--output`. After the prior validator exits, `local-plan` remains available and preserves any earlier
marker. Remove the printed marker only after confirming all earlier validation processes have stopped,
and keep any scratch needed for investigation. Run recovery
planning with `--no-build --no-restore` to avoid rebuilding the validator during diagnosis. The private
`.scratch/package-restore/` cache keeps package discovery out of restored fixtures and keeps the package-gate build warm and its worktree restore metadata usable
between runs. Installed-consumer and cold-cache proofs still have their own isolated restores and feeds.

### Machine-wide local validation

Run [`task evidence`](../../CONTRIBUTING.md#local-verification) once per checkout. The
[producer queue](./LocalEvidenceProducerGate.cs) admits **up to four fresh local validations**
across cooperating checkouts. All producer scopes, `--fresh true` and explicit `--output` share
the limit. Each checkout keeps its own restore metadata, isolated feeds and worktree lock.
Another writer in the same checkout still fails busy. Planning, zero-producer selections and
a verified retained pass in another checkout can complete while all slots are occupied.
See the [implementation status](../../docs/designs/issue-1017-local-validation-queue.md#implementation-status)
for the eight-worktree rehearsal results and remaining rollout checks.

A fifth caller waits automatically. An example status line is
`Waiting for local validation ticket 5: 4/4 reserved, position 1. Elapsed 00:01:00.`
The oldest live ticket has the next turn. A smaller job cannot jump ahead. Progress appears
when the position, capacity, affected volume or required space changes and once a minute while
waiting. The message carries the latest free bytes. Fluctuating readings alone do not trigger
extra messages. After 24 hours the elapsed time includes a day count, for example `1.00:01:01`.
Waiting consumes no producer timeout.
Ctrl+C or Unix SIGTERM cancels the request. The worktree lock stays held. The validator suspends
only its own [cleanup marker](#local-development) during the command-free wait and restores it
before rechecking the requested revision, source, plan and execution inputs. It checks source,
policy and revision again after the SDK and package probes. If anything changed, rerun against
current inputs. Pre-start refusal preserves prior proof and failure archives, even if planning fails.
An explicit output directory can already contain a plan. Keep it and use a fresh path on retry.
The [output claim](./LocalEvidenceOutputClaim.cs) creates a private sibling, retains its identity,
then renames it to the requested path without replacing an existing entry. It verifies the same
empty directory before writing. If publication fails, cleanup can remove only the original empty
staging directory. Unix uses mode 0700. Windows uses the [protected directory ACL](../../Cli/ForgeTrust.AppSurface.Cli/CoverageRunOutputLease.Artifacts.cs)
for the current user and Local System. Arrange access to verified artifacts separately for other accounts.

Once production starts, the comparison commit is pinned. A background fetch in another
worktree can advance `origin/main` without interrupting the run. Source and policy checks
continue against the admitted comparison. If the requested revision points elsewhere at
completion, the archive still describes the original comparison and cannot authorize
[reuse](#local-development) for the new tip.

The [queue store](./LocalEvidenceQueueStore.cs) uses a private `ForgeTrust.AppSurface.LocalEvidence`
directory under `/Users/Shared` on macOS, `/var/tmp` on Linux or the ProgramData known folder on
Windows. The first account creates it. Other accounts, unsafe paths, unreadable state and incompatible
versions fail closed. A participant needs write access to that location and to worktree Git metadata.
The private sibling file `ForgeTrust.AppSurface.LocalEvidence.identity` records the queue directory's
physical identity. A missing or replaced queue with an existing identity file blocks admission.
Preserve both objects. Losing both leaves no record to distinguish first use from data loss.
Do not delete the queue or change its permissions to obtain a slot. Drain pre-queue validators before
switching. Settle outstanding reservations with the compatible version before a format migration.
The first write upgrades an empty version 1 queue to version 2, retaining its next ticket number.
A nonempty older queue has no per-run byte counts and must drain with its original validator.
Use the updated validator across all participating worktrees after the upgrade.
Older validators, separate OS lock namespaces, CI, builds and standalone test commands can still
consume resources independently.

During release or cancellation, the [queue store](./LocalEvidenceQueueStore.cs) commits the removal
before closing the owner's lease. It keeps the queue locked while verifying and retiring that
owner's directory. On Windows the lock file must close before the directory can be emptied.
A failure to remove the directory leaves a diagnostic and does not undo the committed release.

#### Rehearse the queue

Run the [process tests](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/LocalEvidenceQueueProcessTests.cs)
with Git and the repository SDK on the target OS. They create eight linked worktrees in a private
repository, use a private queue and report a trace of producer entries and exits in the test results.

```sh
dotnet test Aspire/ForgeTrust.AppSurface.Aspire.Tests/ForgeTrust.AppSurface.Aspire.Tests.csproj -c Release \
  --filter 'FullyQualifiedName~LocalEvidenceQueueProcessTests' --logger trx
```

With 1–4 held, cancelling 6 must let 5, 7 and 8 start in order. Moving 5's comparison ref in
a separate run must stop it before production and let 6, 7 and 8 start. The crash cases cover
an idle waiter and a parent with a child that continues writing. The tests use controlled producers
and simulated free space. Use the [byte-boundary tests](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/LocalEvidenceQueueTests.cs)
to check admission under disk pressure.

Before rollout, compare one, two and four fresh [full validations](#local-development) on matching
inputs with normal shared caches. Record the selected obligations, queue and execution times,
overlap, memory pressure, timeouts, peak additional bytes and minimum free space. Separately measure
eight cold `task evidence:plan` launches, including their initial restores and builds. Revisit the
[storage allowances](#retained-workspaces-and-disk-pressure) if a run exceeds its own reservation
or combined startup exceeds 2.5 GiB. A controlled handoff alone cannot establish host throughput.

#### Recover an interrupted validation

A dead waiter loses its turn automatically. A granted slot stays charged through verification,
publication and cleanup. If the validator dies, children can still write. When only uncertain owners
block progress, the next caller reports the slot and owner instead of waiting indefinitely.
Inspect the exact run's [journal and workspace](#retained-workspaces-and-disk-pressure) and verify
the validator and **all** its children have stopped. Only then use the reported values in this command.

```sh
dotnet run --no-build --no-restore --project tools/ForgeTrust.AppSurface.Evidence.Validation -c Release -- local-recover --slot <1-4> --owner <run-id>
```

[`local-recover`](./Commands/LocalCommands.cs) accepts one slot and the run's GUID. It rejects a live
lease, another owner or a repeated repair. It never clears a worktree marker or deletes evidence.
If the queue cannot confirm release, the validator reports the affected slot and owner. An archive
may already exist, but the command reports success only after release. If execution already failed
or was cancelled, the original failure or cancellation remains the result.
Follow the [separate checkout recovery procedure](#local-development) when needed. The validator exits
with 0 on success, 1 for failed validation or recovery, 2 for invalid arguments and 130 on cancellation.

#### Recover damaged queue storage

Keep the [machine queue and its identity file](#machine-wide-local-validation) out of automatic cleanup, especially
under `/var/tmp` on Linux. Removing `queue.json` or an owner directory destroys information
needed to prove a safe release. Neither age nor a missing lease proves that children stopped.
The validator refuses damaged state. Use the matching validator for an older format and
[`local-recover`](#recover-an-interrupted-validation) for an intact abandoned grant.

If the saved queue identity differs from the directory, preserve both the queue and its identity
file. A volume can have a different device number after a remount. A matching file ID alone cannot
establish continuity, even for an empty queue. Never edit either identity to force a match.
[`task evidence:plan`](#local-development) inspects the worktree and skips the machine queue.

For an identity mismatch or missing queue files, coordinate a maintenance window with the queue owner.

1. Pause new launches on the entire host, including automation. Drain all validators and waiters.
   Verify that **every** child in every participating checkout has stopped. Check running processes,
   open files and the [worktree journals and markers](#retained-workspaces-and-disk-pressure).
   If ownership, path identity or shutdown is uncertain, stop and keep the remaining state intact.
2. With launches still paused, have the owner rename the damaged private queue directory and
   its sibling identity file, if present, in place to unique, unused names for inspection.
   Preserve their permissions, all evidence,
   worktree markers and journals. Never edit individual queue entries or copy leases into a new queue.
3. Allow one fresh validator to initialize the shared location. Check the reported slot and owner
   and verify normal release before resuming other worktrees. Worktree guards still require their
   [own recovery checks](#local-development).

### Retained workspaces and disk pressure

[Managed local output](./LocalEvidenceOutput.cs) inventories earlier `evidence-workspace-<id>`
directories under the worktree lock before allocating new scratch. Both managed commands report retained
paths and logical byte counts, including older runs without journals. A compressed file can occupy less disk
space than its logical length. The private warm restore cache and caller-owned output are outside the count.

For diagnosis, use the already built validator from the affected checkout. This produces a compact plan
and reports prior workspace sizes without starting the selected producers.

```sh
dotnet run --no-build --no-restore --project tools/ForgeTrust.AppSurface.Evidence.Validation --configuration Release -- local-plan
```

The [per-run journal](./LocalEvidenceLifecycle.cs) lives in the worktree Git metadata directory under
`appsurface-local-evidence/evidence-workspace-<id>.jsonl`. Its first record identifies the operation,
workspace, process ID and start time. Later records track packing, host settlement, publication, disposal
and retention as applicable. Publication records include a verified archive digest when captured for reuse.
The validator retires the record after it removes its own workspace. A crash can leave a partial line
or an orphan record. A journal, an absent retry marker or a newer ZIP cannot establish that an older
run is safe to remove. Never replay a partial proof as a passing claim.

[Journal and cleanup marker retirement](./LocalEvidenceLifecycle.cs) checks the original open file's
identity. Windows deletes by handle. On macOS and Linux the validator moves the file to a fresh name
under the private `appsurface-local-evidence/retired/` directory, verifies its identity again and empties
it through the original handle. Deleting by name could remove another process's replacement even after
that check. Each successful retirement leaves one empty file that consumes filesystem metadata. The
validator never scans or reuses those files, and they do not block the next run. If retirement fails,
preserve both the active and retired entries and inspect the reported paths before retrying.

A managed execution checks for a reusable pass before admitting fresh producers. The
[storage checks](./LocalEvidenceDiskBudget.cs) apply the following defaults.

- At **2.5 GiB of retained logical data per checkout**, defer another fresh producer run.
  Incomplete inventory, links inside retained trees, more than 100,000 entries or
  excessive nesting also defer production. Planning and pass reuse remain available subject to their
  normal lock, cleanup and [workspace requirements](../../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/EvidenceWorkspace.cs).
  Managed planning lists retained paths before creating a workspace, which requires 256 MiB free.
- Fresh runs reserve **7–15 GiB each**. Start with 7 GiB. Add 5 GiB unless Git-ignored
  `bin/Release/net10.0` trees contain at least 5 GiB of binaries (`.dll`, `.so`, `.dylib`, `.exe`).
  Add 3 GiB unless the managed private restore cache contains at least 2 GiB of files. Explicit
  output always includes that 3 GiB. This read-only survey uses logical lengths, inspects at most
  100,000 entries to depth 64 and grants no credit for linked directories. An unavailable or
  over-limit inventory uses 15 GiB. The validator repeats the estimate after waiting. If the grant is too small, it
  releases the slot before production and asks for a new run.
- Each admission checks free space on the worktree, output and applicable temporary volumes. Add
  the incoming estimate to the recorded bytes of all active and uncertain slots, plus 2.5 GiB for
  outside writers and 1 GiB for recovery once. Waiting tickets consume no bytes. These estimates
  can count existing writes again. Startup builds and independent jobs can write outside the queue.
  If your [shared NuGet caches](https://learn.microsoft.com/nuget/consume-packages/managing-the-global-packages-and-cache-folders)
  are on another volume, check its free space separately. A restore during packing can write there.
  One through four warm runs need **10.5, 17.5, 24.5 and 31.5 GiB** free at admission. Four cold
  runs need **63.5 GiB**. A cold run plus a warm run need **25.5 GiB**.
- If other active jobs can finish, a shortage triggers an automatic wait with volume and space details.
  Cleanup can return real disk space as well as release reservations. The oldest waiter checks
  actual free bytes again after the last active run finishes before reporting a persistent shortage.
  Unreadable storage, incomplete inventory or a persistent shortage requires inspection. Check the
  [workspace minimum](../../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/EvidenceWorkspace.cs) too.
  Immediately before host execution recheck the run's own allowance plus 3.5 GiB, including after packing. If the check fails,
  stop and retain the candidate and its build log. No active producer waits for another slot.
- A refusal before production preserves earlier failure diagnostics. Once production begins, normal
  diagnostic publication and conservative cleanup apply. Caller-owned output is never swept.

[Process cancellation](./ValidationProcessCancellation.cs) sends keyboard interrupts and Unix SIGTERM
received by the validator through the same cooperative token. Allow the process to finish stopping children
and draining their output. Killing a wrapper may bypass signal delivery. A hard kill can prevent finalization.

For recovery, identify the exact worktree and run, inspect the journal and marker, and verify that the
validator, child processes and readers are idle. Keep logs, receipts, reports, patches, feeds, packages and
failed attempts together. Compact archives omit parts of scratch. Preserve every file and restore path
when compressing evidence. Before relocating a historical workspace, independently verify a full private
backup by restoring and comparing all paths, bytes and metadata, then check consumers and package isolation.
The validator never sweeps previous runs or infers permission from age. For an exhausted volume, wait for
active work to finish or free independently verified space before retrying.

### Reusing a verified pass

Managed `local` can reuse the last verified pass in the same worktree
as long as the selected inputs and the entire archive still match. The worktree lock and cleanup guard also
apply to this check. The receipt is written only after the verified archive is published, beside the Git
metadata lock as `appsurface-local-evidence/latest-pass.json`. It stores digests and can be regenerated by
a successful fresh run. If the receipt cannot be removed before a fresh run, a revocation marker beside
it disables reuse until a new receipt is published. The validated archive can still be published.
A hit checks the source and verifies the retained archive. After hashing the archive it rechecks the
selected inputs and confirms that the retained path still names the file it hashed.
The original manifest, timing, and archive stay intact. If reuse is skipped, the command reports the reason
before running the selected checks. If the retained receipt or archive is a named pipe or another
non-regular input, validation runs fresh.

For coverage, the worktree receipt also binds the [shared reload identity](../../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/CoverageReloadIdentity.cs).
The solution gate selects the solution's test projects in Release. A scoped gate selects its declared
projects and uses its coverage configuration, which defaults to Release. The validator evaluates each selected
framework with the same SDK, working directory and configuration as the coverage command. The identity includes
the inherited reload choice, effective framework choices and the digest of each declared settings file.
The archive check repeats this evaluation before admitting a hit and before publishing a reusable pass.
When a fresh run gets a [queue slot](#machine-wide-local-validation), it compares the inputs captured
before and after waiting. A change between two known identities stops the run before it replaces prior
evidence. The validator checks coverage settings once more after patch capture and packing, immediately
before launching producers. If only this last check changes or fails, the admitted run can proceed
without recording a reusable receipt. An unavailable coverage identity does not discard the separate
[disk estimate](#retained-workspaces-and-disk-pressure) when the Git inventory succeeded.

Only plain, repository-relative, Git-visible solution and project inputs are eligible. Settings files must
also be declared in the worktree. Missing, linked, external, malformed or unstable inputs require fresh
execution. Evaluation uses bounded `dotnet msbuild -getProperty` commands without restore, build or targets,
and participates in the worktree's child-cleanup tracking. Each command has a 15-second deadline and a 32 KiB
output limit, and a capture has a two-minute deadline. The SDK's own inherited paths for `MSBuild.dll`
and `Sdks` must match the selected SDK directory. Extended MSBuild property functions, additional
resolver folders or mismatched SDK paths disable reuse. Test producers remain fresh-only even when selected alongside coverage.
Profiles without coverage do not launch coverage evaluations.

The identity covers HEAD, the index, working-tree changes, the resolved comparison revision, the policy
snapshot, the selected plan and scope, the validator build, OS and runtime, and the inherited environment.
Volatile shell bookkeeping and the per-invocation Codex tool call ID are excluded from the environment identity.
Plans with producers also bind the selected .NET host and SDK, the name, version, and path of each reported
shared runtime, inherited build configuration, and recognized ignored inputs outside the normal generated
output directories. It hashes the configuration files reported by the selected SDK's
[`dotnet nuget config paths`](https://learn.microsoft.com/dotnet/core/tools/dotnet-nuget-config-paths).
If the configuration inventory or one of its reported files is unavailable, the reuse diagnostic identifies
NuGet configuration and validation runs fresh.
A symbolic link or reparse point at the worktree root or in a Git-visible source path also requires
fresh validation because Git's source identity does not cover the bytes a producer might read through it.
Spacing, field order, and blank lines within the host and runtime sections preserve that part of the fingerprint. The validator reads workload provenance wherever its section appears in the report.
A repeated identity section, conflicting identity values, missing core runtime entry, malformed runtime row,
or invalid SDK, host, or runtime version makes the toolchain identity unavailable, so validation runs fresh.

The bounded reuse inventory includes files and in-worktree link targets in ignored `.gstack/` and `node_modules/` trees.
Each resolved file counts once toward the 128 MiB limit per snapshot, and each link path and target still contributes to the identity.
Separate files with identical bytes each consume their own share of that budget.
When a package manager links to a source workspace, its Git-ignored build directories stay excluded through that link.
Installed dependency files, including executables, still count as inputs. On Unix,
an execute-permission change also invalidates a retained pass. In the managed output directory, the
reuse scan excludes the validator's retained archives and `.scratch/` tree and includes other
ignored files. When Git reports a single collapsed `TestResults/` directory, the
[ignored-input inventory](./LocalEvidenceIgnoredPaths.cs) checks the directory entries down to the managed
output directory on each scan. It skips a second Git query only if it finds just the expected
directories and retained archive files. Any sibling, link, unreadable listing or directory
named after an archive requires the file-level Git query. The build-directory status query can also
confirm an ignored ancestor, such as `node_modules/`. The reader accepts only exact directory matches
from this fingerprint. It still asks `git check-ignore` about every other reported directory because
Git can list a visible parent alongside an ignored file. Only wholly ignored `bin/` and `obj/` roots
qualify for the build-output exclusion.

Each [local fingerprint](./LocalEvidenceInputFingerprint.cs) reads the current HEAD from
the same scoped porcelain v2 status. A literal full comparison ID matching that HEAD is
already resolved for this observation. A ref, abbreviation, different ID or missing HEAD
requires a fresh `git rev-parse`. The scoped listing covers only build paths and cannot
establish whether tracked patches are empty.

If an ignored or inherited input is a named pipe or another non-regular file, an
ignored directory falls outside the supported inventory, or the scan reaches its limits, the
validator reports the repository-relative path when available and runs the selected checks fresh.
When the plan selects package checks, a separate inventory fingerprints project files and templates
throughout the worktree, including ignored
`.gstack/`, `node_modules/` and unpacked projects under `TestResults/repository-evidence/local/`.
This bounded scan shares the [package check's project discovery](../ForgeTrust.AppSurface.PackageIndex/README.md#cloud-tasks-packed-isolation-proof-892).
Both skip Git-wholly-ignored `bin/` and `obj/` directories, Git metadata, and the validator's own
`TestResults/repository-evidence/local/.scratch/` directory. Resolved aliases into generated output
also stay excluded from project discovery.
The fresh scan skips links it cannot resolve inside the worktree. The fingerprint reports an unavailable
inventory when it cannot establish the identity of a linked input. Fresh package checks still execute
if the initial project inventory is unavailable. Publishing a passing package claim requires a matching initial and
final inventory. If either inventory is unavailable or the inputs change, the candidate remains `ObservationOnly`
and validation must run again after the input issue is resolved. Unreadable reuse inputs, a missing receipt,
or different archive bytes also trigger fresh execution. The first run
after upgrading produces a newly verified archive and records its identity for future reuse.

The [local workflow tests](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/LocalEvidenceWorkflowTests.cs) use independent
worktrees and receipts. For an invalidation case, create a passing archive and receipt before changing
the input. Exercise a full reuse hit when the scenario depends on that hit. Fixed-host fixtures may
share a successful `dotnet --info` report. Archive failures, cancellation, cleanup and lock contention
use the fixture's private NuGet configuration. The archive replacement lifecycle still runs real SDK
and NuGet discovery. Tests that change SDK selection or probe behavior must observe each call.
This fixture optimization leaves the live validator's input checks unchanged.

Use `task evidence -- --fresh true` for a new compact pass after changing machine state outside this
identity, such as a running Docker service or an external feed, or when reproducing an intermittent result. The equivalent direct option is `--fresh true`
on the `local` command. Planning and explicit `--output` runs keep their existing behavior.

Use `--output /absolute/fresh-output` when you need a complete, unpacked run for a specific investigation
or a script that consumes the raw files. With explicit output, `Local evidence output:` prints that
directory. After building the tool once, invoke
its DLL directly or use `dotnet run --no-build --no-restore` with the same configuration to avoid rebuilding
the driver. Keep the driver current when changing evidence code.

Local collection combines the merge-base-to-HEAD diff, staged changes, unstaged changes and untracked
nonignored files. It retains both rename names and includes binary, mode-only and deleted paths. Resolve
merge conflicts first. Nothing needs to be committed to select evidence. The collector resolves the base
once without fetching; fetch explicitly when an updated remote comparison is needed. Missing base history
fails with no claim. An empty local inventory exits successfully without creating an evidence manifest;
this is distinct from a reviewed documentation change selecting `NoEvidenceRequired`.
Each local source observation uses the same NUL-delimited untracked inventory for path selection and
digest calculation. One tagged Git listing checks index visibility and collects untracked names.
If the combined output exceeds 16 MiB, the collector repeats the two listings separately under
their individual limits. Each check reads the current worktree, including updates between checks.
An exact comparison commit equal to HEAD needs no second lookup or merge-base
query. When the merge base is HEAD, the committed diff is empty. Named comparisons still resolve
on each collection. Staged, unstaged and untracked changes are checked afresh even on the same commit.
The [Git collector](./RepositoryGitChanges.cs) hashes staged and unstaged patches separately.
When planning against a full commit ID, the collector asks Git for HEAD and tracked status
together. Rechecks use the same query when both patches were empty at planning time.
A named or abbreviated base starts with separate queries, as do rechecks after tracked edits.
Only a complete porcelain v2 header with the same commit and no change records can confirm both
empty patches. The collector still checks index flags, untracked names and file
bytes on every observation. A moved HEAD, any tracked change or a status report over 8 KiB
requires the usual separate comparisons. An empty comparison contributes the digest of zero
bytes. A nonempty one requires the full binary patch, including index-only and mode changes.
The collector checks each path prefix for links before descending. This preserves valid interior
directory names made entirely of whitespace on filesystems that support them, such as `assets/ /file.txt`.

The initial policy digest and the policy used for planning come from the same byte snapshot. The
snapshot applies the 20 MiB input limit while reading. Local execution hashes the current policy as
a stream when it checks for drift against the initial digest.
Local collection rejects tracked `assume-unchanged` or `skip-worktree` index flags, even when those files
currently match HEAD: Git may otherwise conceal source bytes used by a build. Clear the flags explicitly
before running evidence; the collector never changes them. The local digest binds the documented Git
inventory, not every possible MSBuild input. Ignored files remain outside that inventory, so keep
unintended ignored source out of compiler inputs when assessing local evidence.
Git subprocesses disable configured fsmonitor shortcuts and colored diff output, and use fixed
`a/` and `b/` patch prefixes. On Unix, local collection also observes the filesystem's executable
bit even when Git is configured to ignore it. On Windows, stage executable-bit changes with
`git update-index --chmod=+x` or `--chmod=-x` so Git can record them. The caller's Git configuration
is left intact. The validator discards child-process environment overrides that would direct Git
to a different checkout, index, or object store.

Planning happens before the CLI candidate build, full solution coverage and package validation.
Reviewed documentation-only changes avoid all four producers. Test-only changes collect full solution
coverage. Keycloak test changes select the required [ARM64 supplements](../../guides/coverage-fan-in.md#keycloak-native-coverage) on pull requests and pushes to main. Other test-only changes use the direct Codecov-mode patch gate. Ordinary source changes collect
coverage and package checks; on CI pull requests this producer union also selects the native coverage
supplement. Package metadata changes collect package checks.
The Durable template's packaged test directory selects both coverage and package checks: repository
coverage checks template contracts, while the installed package proof executes the generated tests.
The template-specific rule takes precedence over ordinary test-only selection, including test project files.
Native CLI and shared infrastructure changes select the conservative set of all four producers.
`local` creates a fresh package only when required, using locked restore, then calls the same
[`RepositoryEvidenceWorkflow`](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Validation/RepositoryEvidenceWorkflow.cs) and producers as CI. Optional
`--dotnet /absolute/dotnet` selects the host used for packing and producer commands; otherwise the current
SDK host is discovered. A worktree reuse hit confirms an existing pass and retains its original claim. CI and explicit proof operations continue to use their supplied inputs.

Use `--scope coverage`, `--scope packages`, or `--scope native` on either local operation to execute one
lane of the resolved plan. The default `--scope all` runs every selected producer. A scoped pass closes
only that lane; use `all` for a complete local policy result. A package-only or coverage-only plan does
not build the separate native CLI candidate. Scopes never reclassify changed paths: the full policy is
validated before a deterministic projection is bound into that lane's plan and manifest.
The projection applies its already selected profile to the complete inventory through one catch-all
rule. Actual paths remain in the canonical plan and diff digest; long names are not converted into
policy rule patterns with their shorter identifier limit.

The [C# Git collector](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Validation/RepositoryGitChanges.cs) records source content and index state in
`source-state.json` alongside `changed-paths.json`. Its `sourceDigest` is included in the derived
`local-policy.json` policy ID, so the canonical plan and resulting manifest bind the exact local source
state while preserving the checked-in rules and producer contracts. Local execution rechecks source and policy before the
candidate build, after it, and after producer completion. For a run that both packs the CLI and
checks coverage inputs before launch, the post-pack source check also guards the launch probe.
The probe still evaluates the current settings before any producer runs. Eligible producer results are initially
saved as `ObservationOnly`. The validator promotes the manifest atomically after cleanup, artifact,
source and policy checks pass. A failed source check still preserves the original error if the
summary cannot be written. Keep output under
ignored `TestResults` or outside the checkout: writing output into an unignored source directory changes
the inventory and correctly invalidates the run. A local pass covers only the current OS; CI still owns
its selected native supplement. The recorded source digest describes dirty local inputs; package source metadata
retains HEAD and does not claim those edits were committed or independently attested.

## Shared policy and CI

The [build workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml)
plans coverage and calls [native acceptance](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/native-evidence-validation.yml)
on Ubuntu, Windows and macOS. Both use the event source commit and the
[evidence policy](https://github.com/forge-trust/AppSurface/blob/main/.github/evidence.policy.json).
The build's `Evidence manifest gate` requires success from both native acceptance and the coverage
evidence gate. Cancellation, failure, or a skipped dependency blocks the gate. Keep this check required
in branch protection. A standalone dispatch runs the complete selected native acceptance suite.

### Lifecycle selection

Use the same `--lifecycle` value with `plan`, `run` and `verify` under `--scope native`. Omission retains
the package journeys alone for existing callers. A selection with no native package journey adds no tests.
When a journey is selected, [RepositoryTestProducer](./RepositoryTestProducer.cs) uses the
[ordered selectors](../ForgeTrust.AppSurface.Coverage.Dogfood/README.md#linux-solution-collection)
to bind projects and filters to the plan. The same validator build must produce and verify the proof.

| Mode | Owner of the lifecycle tests |
| --- | --- |
| `all` | Standalone acceptance runs both Aspire and CLI selections. |
| `remaining` | Windows and macOS run only the cases outside the selected native coverage filter. A project wholly covered by that filter starts no additional host. |
| `solution` | Linux runs the entire inventory in [solution collection](../../guides/coverage-fan-in.md#linux-capture-from-solution-collection). Acceptance keeps its package proofs. |

The [repository workflow](./RepositoryEvidenceWorkflow.cs) uses the same coverage decision for
both lanes. When a scoped Keycloak route needs the solution collector for ARM64 supplements,
Linux can use `solution` even if the original package journey did not include that collector.
Selecting a package journey alone does not grant solution ownership.

Use `remaining` and `solution` only when the calling workflow requires the corresponding coverage jobs
for the same source. A supplemental manifest alone cannot prove that a companion job passed. A machine
or policy mismatch fails planning for selected journeys. Native acceptance has 25 minutes on Ubuntu
and 45 on Windows and macOS. Native coverage retains its 85-minute job limit and two-minute hang detector.

### Focused build checks

From the checkout root, run the validator with `validate-tests --suite config-contract --output <fresh-directory>`.
The other accepted names are `keycloak-theme` and `durable-transport`. The first two run the complete
Config.Testing and Auth.Aspire.Keycloak test projects respectively. The last runs only
[Durable transport](../ForgeTrust.AppSurface.PackageIndex.Tests/DurableTemplateWorkflowTransportTests.cs).
Each invocation creates one named profile without a diff or a package, resolves the SDK host,
and verifies the retained plan, manifest and receipt. Use [local evidence](#local-development) for
changed-path policy and patch coverage. A focused pass only covers that suite.

The build retains merge-checkout checks on pull requests and the Windows Config run. Linux
solution coverage owns the same checks on identical push source. Scoped coverage also owns Durable
transport whenever its selected projects include PackageIndex.Tests. If that inclusion is absent,
the focused check runs. Separate package, consumer and image checks still run independently.
The [proof retention action](https://github.com/forge-trust/AppSurface/blob/main/.github/actions/retain-test-proof/action.yml)
accepts the absolute output `directory` and an artifact `name` unique to the job and run attempt.
Call it after checkout when the focused check ran, including on failure. It keeps only the plan,
manifest and producer artifacts for seven days. Missing proof files produce a warning. Raw test
output remains on the runner.

The standalone suite map in [RepositoryTestProducer](./RepositoryTestProducer.cs) defines which checks
`validate-tests` accepts. Lifecycle IDs require a [native plan](#lifecycle-selection). Verification
recognizes both sets only after projection. Neither set extends the checked-in policy catalog.
The [command](./Commands/ValidateTestsCommand.cs) passes a `StandaloneTestRequest` with the suite and
output path to [`RepositoryEvidenceWorkflow.RunStandaloneAsync`](./RepositoryEvidenceWorkflow.cs).
The workflow resolves the named profile, owns the host and saves the manifest before verification.
A retained manifest can therefore describe failure. Check the verification result before using it.

For both commands, EvidenceHost restores locked inputs, builds each selected project once and starts
at most two test hosts together. Its SDK child uses `dotnet test --no-build` to run the xUnit adapter.
[ValidationProof](./ValidationProof.cs) reads one bounded JUnit report per declared project and
compares each suite’s counters to its descendant cases. A nonzero exit, missing or empty JUnit
report, inconsistent counts, failure or error prevents a pass.
Keycloak has architecture-specific facts. The [CLI lifecycle allowlist](./RepositoryTestProducer.cs)
matches exact class and test names. Windows permits the Unix-only newline-path test and two
linked-report tests. Linux and macOS permit two Windows-only sharing and handle tests.
Any other lifecycle skip fails verification, as does a report with no passing cases.
Output includes the JUnit files and an artifact receipt with project, filter, counts,
elapsed test milliseconds and the report digest. Each invocation requires fresh output.

### Native scratch directories

The native acceptance and [coverage fan-in](../../guides/coverage-fan-in.md#current-ci-path) jobs
select a fresh run-owned scratch root before building or testing. On Windows, they use the runner's
temporary directory if it is on a fixed NTFS volume and fall back to local application data on NTFS.
The native storage, reuse, and coverage proofs verify the selected filesystem through their normal
checks. Windows child processes inherit a temporary directory under that root, and diagnostics are
uploaded from the same root. The jobs resolve the paths before running the producers so the upload
can find partial diagnostics after a producer fails. A runner without a suitable directory fails at
scratch selection.

| Selected profile | Required producers | Selection |
| --- | --- | --- |
| `no-evidence` | None | Only explicitly reviewed Markdown paths in the policy. |
| `coverage` | `solution-coverage` | Test projects and shared test support. |
| `packages` | `package-checks` | Package metadata/tooling, packaged READMEs and release entries. |
| `code` | Coverage and package checks | Ordinary C# source, project files and web implementation. |
| `storage` | `packed-storage` and coverage | The packed storage producer implementation. |
| `consumer` | `installed-consumer` and coverage | The installed consumer producer, options, or checked-in fixture. |
| `native-acceptance` | All four | Unmatched files, policy/workflow/shared infrastructure and native coverage/CLI implementation. |
| `scoped-<area>` | One scoped coverage route and package checks | C# and other non-project files in a mapped source area. See [scoped patch coverage routes](#scoped-patch-coverage-routes). |
| `scoped-tests-<project>` | One scoped coverage route | Files in one solution test project directory. |

The [planner](../../Evidence/ForgeTrust.AppSurface.Evidence.Planner/README.md) considers both names in a
rename. This policy opts into `combineProfiles`: mixed changes select the union of their required
producers and obligations. Identical declarations are deduplicated. Conflicting IDs fail planning.
If scoped routes push the union above the [32-producer limit](../../Evidence/ForgeTrust.AppSurface.Evidence.Contracts/EvidenceContracts.cs),
the repository validator can select `native-acceptance` for the complete diff. For example, 29 scoped
routes plus the four repository producers would exceed that limit. Solution coverage can replace only
the [generated scoped obligations](ScopedCoverageRoutes.cs). The fallback must retain every other
selected producer and obligation, including requirements matched by the old name of a renamed file.
The validator checks this before projecting the coverage, package and native lanes. The root plan
records the matched rules and conservative selection. Resources, an obligation overflow, an oversized
individual profile or an incomplete fallback still fail planning.

Documentation plus a test edit therefore requires coverage without unrelated package checks. Keycloak
test-only coverage selects native fan-in on pull requests and pushes. The [replay fixtures](../../guides/coverage-fan-in.md#diagnosing-consecutive-keycloak-merges) also select it on pushes. The source-code profile combines coverage and package checks and does select native fan-in on CI pull requests.
Unmatched files still select the conservative profile, and policy edits cannot exempt themselves.
New exceptions deserve the same review as test exemptions. Packaged README changes require package
documentation verification; the root README and explicitly listed authored guides are exempt.

### Tool-manifest coverage selection

An update to the existing [local .NET tool manifest](https://github.com/forge-trust/AppSurface/blob/main/.config/dotnet-tools.json), by itself or with
new direct Markdown files under [`releases/unreleased.entries/`](../../releases/README.md#append-only-unreleased-entries),
uses the direct patch gate instead of the native coverage supplement. The manifest must have change kind
`modified`, each release entry must be `added`, and no path may have a previous rename/copy name. Paths
are matched exactly and case-sensitively; nested release paths and non-Markdown additions do not qualify.
Any other changed path, manifest addition/deletion, or rename retains the normal native selection.

This exception changes only `selection.json.requiresNativeCoverage`. It preserves the shared policy's
four producers, every obligation, full-solution coverage, package verification, and the native installed
consumer and storage journeys. Aggregate and applicable patch thresholds remain 95% line / 85% branch,
with 0.5-point tolerance and Codecov patch mode. The direct gate follows its documented
[no-measurable-patch behavior](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-coverage-gate).
A manifest-only patch has no Cobertura source lines. A tool update accompanied by C# implementation,
tests, policy changes, or broader infrastructure changes follows the normal [native fan-in selection](../../guides/coverage-fan-in.md#current-ci-path).

### Scoped patch coverage routes

Most pull requests touch one package or one test project, yet the repository-wide `solution-coverage`
producer runs all ~60 test projects (about 49 minutes of collection on CI). The policy can route
changes confined to a mapped source area or test project to the
[scoped patch coverage](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#scoped-patch-coverage)
claim instead. A route runs only the affected test projects and scores only the changed lines of the
assemblies it declares, with the same 95% line / 85% branch Codecov-mode patch thresholds and 0.5-point
tolerance. A Web.Push source change, measured locally, ran its two scoped routes in 31 s and 34 s.

**Reference.** The routes are generated, not hand-written. The only authored input is the area list in
[`.github/scoped-coverage-areas.json`](https://github.com/forge-trust/AppSurface/blob/main/.github/scoped-coverage-areas.json).
`scoped-routes` derives everything else from the tracked project files and rewrites the policy's
`scoped-` tail; hand-written profiles and rules are never touched:

```bash
dotnet run --project tools/ForgeTrust.AppSurface.Evidence.Validation --configuration Release -- scoped-routes --mode write
dotnet run --project tools/ForgeTrust.AppSurface.Evidence.Validation --configuration Release -- scoped-routes
```

The default `--mode check` exits 1 when the checked-in policy differs from the generated one, and
`ScopedCoverageRoutesTests.CheckedInPolicy_IsExactlyTheGeneratedRoutes` enforces the same thing in the test suite.
Generation fails without writing when an area directory is not exactly one project, contains another
project, has no affected test project, or holds an assembly its tests cannot put in the coverage report. It also
fails when an `extraTests` entry is not a solution test project or is already derived, when a solution test project
references no source project that its coverage report can name, or when a hand-written rule or profile uses a
generated route.

Each area has an `id`, its `directories`, and an optional `extraTests` list. Use `extraTests` only when a test
opens or runs an area file by path and the project graph cannot identify the dependency. Build-only project
references count for test selection. For example, [Config.Tests](../../Config/ForgeTrust.AppSurface.Config.Tests/ForgeTrust.AppSurface.Config.Tests.csproj)
builds the [console example](../../examples/console-app/README.md) and the [validation example](../../examples/config-validation/README.md)
before its smoke tests launch their DLLs. This lets Config.Tests run alongside other projects without nested
builds and includes it in `example-console` automatically.

Area profiles copy the policy's own `packages` profile producers and obligations, so package checks keep a
single definition.

The policy has two kinds of route:

- `scoped-<area>` covers a mapped source area, such as `scoped-web-push` for
  `Web/ForgeTrust.AppSurface.Web.Push/**`. It declares every test project that compiles, links or
  transitively references a routed directory, its `extraTests`, and `package-checks`. Rules for
  `<dir>/**/*.csproj` and `<dir>/**/packages*.lock.json` (profile `code`) and `<dir>/**/*.md` (profile
  `packages`) outrank the area rule. That keeps a project or lock file edit on the repository-wide gate and a
  README edit on package checks alone.
- `scoped-tests-<project>` covers one solution test project directory, such as `scoped-tests-cli-tests`.
  It runs that project and any test project that references it. As an anchor it declares the first
  non-test project the tests reference whose assembly can appear in the coverage report. Build-only references
  (`ReferenceOutputAssembly="false"`) and assemblies marked `ExcludeFromCodeCoverage` cannot. A change confined to tests usually has no measurable source
  lines, and the contract accepts that only because the changed path lies inside a declared test
  project. Project and lock files in the directory use the `coverage` profile instead, because
  repository-wide tests read every one of them.

Each route is a `coverage` producer whose ID starts with `scoped-` and that declares a `coverageScope`.
`ScopedCoverageProducer` runs it. The producer writes a one-rule nested policy holding that
declaration with a deadline five minutes shorter than its own. It matches selected filenames against
[the exclusive list](https://github.com/forge-trust/AppSurface/blob/main/scripts/coverage-exclusive-projects.txt) ignoring case.
Scoped runs also isolate the [Durable PostgreSQL tests](../../Durable/ForgeTrust.AppSurface.Durable.PostgreSql.Tests/ForgeTrust.AppSurface.Durable.PostgreSql.Tests.csproj)
because the scoped producer cannot use the [solution scheduler’s PostgreSQL reservation](../../guides/test-sharding.md#postgresql-in-solution-coverage).
For any matches it writes the [scoped schedule](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#isolating-scoped-projects)
with limit two and every matching repository-relative path in scope order. With no matches it writes integer `2`.
Automatic isolation remains active. The adapter explicitly selects `Release` for source and test-only
routes so their compiler configuration matches the repository-wide gate even with an older CLI.

The [testing packages](https://github.com/forge-trust/AppSurface/blob/main/.github/scoped-coverage-areas.json)
have separate routes because only PostgreSql.Testing has a CLI consumer.

| Source route | Isolated project | Remaining projects |
| --- | --- | --- |
| `scoped-durable-testing` | `Durable.PostgreSql.Tests` | `Durable.Testing.Tests` |
| `scoped-postgresql-testing` | `Durable.PostgreSql.Tests` | `Cli.Tests`, `PostgreSql.Testing.Tests` |

Changing both packages selects both claims and one set of package checks. Each claim runs its own
Durable PostgreSQL tests and produces its own report. A project or lock file edit still selects full coverage.

Only the nested policy and its plan bind the explicit selection. The outer route declaration stays fixed.
Upgrade the CLI and verifier to [contract 1.3](../../Evidence/ForgeTrust.AppSurface.Evidence.Contracts/README.md#scoped-project-isolation) before enabling the updated adapter. To roll back, restore the adapter's
integer `1` for routes with matches, rebuild it and rerun. The solution-wide exclusive policy file option
requires solution discovery and cannot be combined with the scoped run's explicit project list.

The producer pins the patch (`--diff-file` locally, `git diff <base>...HEAD` on CI), and runs
`appsurface evidence run` then `evidence verify --for-gate` with the installed candidate CLI on CI, or the
repository CLI project locally. It then republishes the verified `scoped-coverage-receipt.json`. Logs for
each nested command stay under `coverage-scoped/<producer-id>/`. A failure names its stage (`settings`,
`source`, `patch`, `evidence-run`, `evidence-verify` or `receipt`) and republishes the nested receipt
reason when one exists. The validator accepts a scoped declaration only when it digest-matches the
canonical template, so a policy edit cannot weaken the thresholds, timeout or receipt slot of one route.

`selection.json` reports `requiresSolutionCoverage`, `requiresScopedCoverage`, and `requiresCoverage`
(either one). When a change selects both `solution-coverage` and a scoped route, for example a Core edit
together with a Web.Push edit, the repository-wide gate covers both and the planner drops the scoped route.

While coverage stays scoped, `requiresNativeCoverage` is false even when package checks run.
If two scoped routes would repeat Aspire.Tests or Cli.Tests, the [coverage planner](RepositoryEvidenceWorkflow.cs)
promotes them to one `solution-coverage` run to avoid exceeding the
[build job](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml) deadline.
With package checks still selected, `requiresNativeCoverage` becomes true and the
[native matrix](../../guides/coverage-fan-in.md#current-ci-path) runs.

**Choosing a source route.** The [hosted Config comparison](https://github.com/forge-trust/AppSurface/issues/950#issuecomment-8056136055)
used the same Release schedule as the checked-in route. The affected projects include some long suites.
Check the generated project lists and compare their coverage with a full run before expanding these areas.

| Source | Generated route | Affected test projects |
| --- | --- | --- |
| [Config](../../Config/ForgeTrust.AppSurface.Config/README.md) | `scoped-config` | 21 including the provider tests, Aspire, CLI, Docs and RazorWire integration |
| [Google Secret Manager](../../Config/ForgeTrust.AppSurface.Config.GoogleSecretManager/README.md) | `scoped-config-google-secret-manager` | Google Secret Manager, Aspire, CLI and RazorWire integration |
| [Autofac](../../Dependency/ForgeTrust.AppSurface.Dependency.Autofac/README.md) | `scoped-dependency-autofac` | Autofac and Aspire |

Editing two Config source files selects `scoped-config` once. Editing Config source and Config.Tests
selects both `scoped-config` and `scoped-tests-config-tests`. Config.Tests runs twice, package checks
run once and coverage stays scoped. Editing Config and Google Secret Manager source together would
repeat both Aspire.Tests and Cli.Tests, so the pull request runs full coverage with the native matrix.

[LocalSecrets](../../Config/ForgeTrust.AppSurface.Config.LocalSecrets/README.md) retains native coverage for
platform-specific secret stores. Core, Web, Evidence, the CLI, Aspire, RazorWire, Docs and the validation tool
retain full coverage for their broad dependencies. The CLI, Docs and PackageIndex suites read
[the Durable PostgreSQL example](../../examples/durable-postgresql/README.md) by path, so that example also
keeps full coverage. Prefer `extraTests` for one fast reader and full coverage for several slow readers.

Pushes to `main`, schedules and
manual runs pass `--full-coverage true`. That projects the coverage lane onto `solution-coverage` from
the conservative profile, so the repository-wide aggregate gate still runs after every merge. Pull
requests pass `--full-coverage false`. The `coverage-evidence-plan` job makes that event decision once and
exports it as its `full_coverage` output; the build job reads the output instead of re-deriving it, because a
plan and run that disagree derive different lane policy IDs. Locally, `local` follows the policy selection; add
`--scope coverage --full-coverage true` to reproduce the single-host portion of the main-branch gate.

**Pitfalls.**

- Adding a project, a `ProjectReference` or a linked item can change a route. Rerun
  `scoped-routes --mode write` and commit the policy; the check fails until you do.
- The generator cannot see a test that opens or runs a routed file by path. Before adding an area, or a test that
  reads another project's files, search the test projects for the directory and file names. Add the reader to
  `extraTests`, drop the area, or add a hand-written `coverage` rule with precedence 50 for the shared files, as
  `path-policy-fixtures-docs` does. A missed reader passes the pull request and first fails in the
  repository-wide gate on `main`.
- The generator reads only tracked project files, so `git add` a new project before regenerating. It reads
  project XML literally: references, linked items and `AssemblyName` that depend on MSBuild conditions or
  properties are not evaluated, so keep such projects out of the area list.
- Do not point a hand-written rule or profile at a `scoped-` route. A route passes when its own sources do, so
  other paths sent to it would go unchecked; `scoped-routes` rejects the policy.
- Source patterns must be `<project directory>/**` for one non-nested project, and the declared
  `assembly` must equal the project's `AssemblyName`. A scoped run counts only that assembly's
  instrumented lines, and Coverlet excludes `*.Tests` assemblies by default.
- `--full-coverage` takes `true` or `false`; without a value it means `true`. `true` requires `--scope coverage`. Pass the same
  value to `plan`, `run` and `verify`, because it changes the derived policy ID that verification rederives.
- A scoped-only pull request skips Codecov coverage and test-result uploads, because no repository-wide
  report exists. The scoped receipts and logs are uploaded with the coverage gate reports. Browser failure
  files keep the `docs-outline-layout-evidence` artifact name.
- Scoped routes run their tests inside the `build` job, so that job installs pnpm, Node.js and the pinned
  Aspire CLI bundle when `requires_scoped_coverage` is true. The [RazorWire browser installer](../../Web/ForgeTrust.RazorWire.IntegrationTests/PlaywrightBrowserInstaller.cs)
  waits for Playwright to install Chromium and the headless shell before launching the browser. The browser
  executable alone can appear while another test host is still installing the shell.

### Coverage and package producers

`solution-coverage` invokes the collector over every solution test project and applies the gates to that complete result. CI supplies `--coverage-cli /absolute/installed/appsurface`, verified against its same-source candidate package, for both collection and gate commands. When omitted for a direct local run, the producer uses the repository CLI project; a supplied path must be absolute and name an existing executable. Native fan-in requires the explicit installed command. It runs the [Cloud Tasks transport tests](../../Durable/ForgeTrust.AppSurface.Durable.GoogleCloudTasks/README.md)
exclusively, matching the [compatibility coverage command](https://github.com/forge-trust/AppSurface/blob/main/scripts/coverage-solution.sh) so their
timing and transport fixtures do not compete with another test project. It verifies the complete
successful timing inventory, and requires 95% line / 85% branch coverage with 0.5-point tolerance. Applicable
patch gates retain 95/85 and Codecov mode. The [CLI patch gate](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-coverage-gate)
documents that a direct patch metric with no measurable changed lines or branches reports 100%. Local patch snapshots include current tracked and
untracked content, so uncommitted code participates. Pull requests that select
[native fan-in](../../guides/coverage-fan-in.md#current-ci-path) require Linux, Windows and macOS
coverage and independent aggregate acceptance.
The native producer inventory publishes `v3DiffPolicyId` for hosted capture steps. The receiving
producer uses that same [screenshot diff policy](../../guides/coverage-fan-in.md#screenshot-baseline-updates)
and checks its ID and the accepted patch hash in the verified diff metadata. Only v3 capture and fan-in
pass the policy ID to Dogfood.
The [hosted native route](../../guides/coverage-fan-in.md#current-ci-path) selects v3 with
`--native-coverage-contract-version 3`, paired with the full event PR base or Keycloak push `before` commit in AppSurface's 40-digit
lowercase SHA-1 format and the selected [evidence attempt](#rerunning-failed-coverage-jobs) capture set. One closed shared producer inventory defines the three Linux, Windows and macOS CLI baseline captures plus the two optional Keycloak ARM64 captures. It supplies the expected producer IDs and count, as well as Dogfood project and filter policy. The solution-collection job publishes the baseline Linux capture, and the workflow matrix runs the other selected producers. The installed CLI must accept the fan-in and
then verify it independently in read-only mode. The validator checks and retains the typed primary and
composed patch applicability with its bound diff and acceptance proof under the producer evidence. The
acceptance receipt must use the same schema version as the verified CLI result. For v3, the retained diff
metadata must name `appsurface-visual-baseline-png-v1` and carry the hash of the accepted patch. V3
`notApplicable` is valid only when the accepted collector reported no patch points for that dimension; it
does not certify that changed code is non-executable or allow a narrower producer inventory. The 95/85 thresholds, 0.5-point tolerance, Codecov mode and instrumentation apply on both routes.
On a selected Keycloak push, planning checks the collected head and base against the event SHA and `before`.
A missing or inconsistent range fails planning. The `before` commit must also be an ancestor of the head so
the v3 merge-base diff matches the push range. Other pushes and manual runs keep the primary aggregate gate alone. The reusable installed [schema-v2-default, v3-opt-in fan-in
commands](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-coverage-fan-in) and the repository
[Dogfood adapter](../ForgeTrust.AppSurface.Coverage.Dogfood/README.md) retain their v2 defaults and
historical behavior. See the [v3 rollout section](../../guides/coverage-fan-in.md#rollout-qualification) for deployment qualification requirements and status.
Reports and diagnostics live
under `coverage/`, with optional `coverage-fanin/` request/result files and `primary/`, `native-*`, `composed/` and `accepted/` children. Non-Keycloak test-only PRs and qualifying tool updates
run the direct patch gate and do not produce those fan-in directories; Keycloak test-only PRs and source-code-plus-package PRs require
the selected native captures and fan-in verification.
The native producer requires the adapter's delivered `accept-result.json` and separate
`verify-result.json` to report current-run patch acceptance and independent verification with completed
cleanup. Its `nativeFanInProofSha256` result field hashes the retained acceptance receipt, which binds
the two gate reports and composition receipt to the checked source and [evidence attempt](#rerunning-failed-coverage-jobs). This adapter
checks delivery and bindings; the installed verifier owns semantic composition, custody and measurable
denominator validation. Missing results or altered bound reports cannot close the coverage assertion.

Pass the download root as `--native-coverage-directory`. The [coverage adapter](../ForgeTrust.AppSurface.Coverage.Dogfood/README.md)
searches that directory tree and requires exactly one manifest per selected producer. The captures can
share an enclosing download folder.

CI coverage pins source identity and requires a clean, unchanged checkout before collection, after
collection and after gate verification, including direct runs without native fan-in. Supply a pinned
Git base for native fan-in; a local patch override cannot be combined with native CI captures. Dirty
local runs use their source digest and captured patch, with the local workflow checking that digest
around execution instead of requiring a clean checkout. The local workflow supplies that digest check
to each coverage checkpoint through an in-process callback. The `run` command therefore has no patch option;
use `local` to collect and verify a dirty working tree.

### CI collection overlap and scheduling

The [build workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml)
uses a single Ubuntu runner for solution collection once planning, CLI packaging and Observation
qualification succeed. Windows and macOS start their native coverage as soon as the candidate is ready.
Each native collector uses [`coverage run --build --parallelism 2 --test-host-parallelism 2`](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-coverage-run).
Building the selected projects before starting their test hosts prevents concurrent builds from writing
shared outputs. The native step disables Tailwind during both build and test and keeps the same test filter.
The [native inventory](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/native-coverage-test-projects.txt)
puts Aspire and CLI first. Docs export starts independently. The existing `build` job waits for collection,
packed consumers and every selected native lane before producing and verifying the final coverage manifest.
The [coverage routing script](https://github.com/forge-trust/AppSurface/blob/main/.github/scripts/coverage-plan-routing.ps1) publishes six boolean decisions
from `selection.json`. The `requires_coverage` output selects coverage. The `requires_solution_coverage` and
`requires_scoped_coverage` outputs distinguish full-solution collection from scoped collection in the receiving
job. The `requires_native_coverage` output selects the native matrix. The `use_v3_fanin` output governs capture
version, artifact download, final qualification, and report upload. The `include_keycloak_native_coverage`
output selects both Keycloak ARM64 producers and compiler-symbol collection. The receiving job replans from
its own checkout and uses the same script to compare all six decisions before importing coverage.
The workflow's `COVERAGE_COLLECTION_DIRECTORY_NAME` sets the collection directory beneath each runner's
temporary directory. The receiving job resolves its native capture input path on the runner before download.
The stable `Coverage evidence gate` names the first dependency whose result blocks the gate.
It requires successful planning, collection, packed consumers, and build. It checks the CLI candidate before
collection and expects success when coverage is selected and a skip otherwise. A selected native matrix must
succeed, and an unselected native matrix may succeed or be skipped. Pages deployment waits for docs export, `build` and
that coverage gate. Existing job IDs and required check names remain available. Collection also owns the bounded slow-test
summary and Codecov JUnit upload, so failed tests still publish diagnostics when final acceptance is skipped.
The full report remains in `coverage-collection-diagnostics`; coverage-report upload stays behind final acceptance.

The internal `collect-coverage --repository <checkout> --dotnet <absolute-host>
--output <fresh-directory>` command runs the same Release collector, complete solution inventory,
parallelism `2`, explicit exclusive list and automatic exclusivity rules as normal producer execution.
Supply `--coverage-cli <absolute-installed-appsurface>` to collect through the verified installed CLI;
without it, direct invocations use the source CLI through the selected SDK host. The CI collection job
requires its same-source candidate CLI, just as the final acceptance job does. The candidate uploader and
downloaders use the workflow's `COVERAGE_CLI_CANDIDATE_ARTIFACT_NAME`, which includes the run attempt.
It checks unchanged source before and after collection and writes `coverage/collection-receipt.json` only
after every test project and coverage artifact passes validation. It does **not** evaluate gates, write an
acceptance manifest or close any obligation. It requires `GITHUB_REPOSITORY`, `GITHUB_RUN_ID` and
`GITHUB_RUN_ATTEMPT`; local patches continue through the normal local workflow.
`--evidence-attempt <n>` selects the [attempt recorded in the receipt](#rerunning-failed-coverage-jobs).

The [collection job](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml)
allows 115 minutes, including time for the [shared Release build](#shared-release-build). The [validator](SolutionCoverageProducer.cs) gives solution collection and the
Observation merge a shared 90-minute budget. It reserves five minutes for validating and promoting
the merged report. A collection that reaches the merge after 75 minutes leaves ten minutes for
the merge. At 85 minutes or later the validator stops before starting the merge.

Keep at least 15 minutes outside that budget for setup, Linux capture and diagnostic uploads.
If GitHub cancels the job first, diagnostics can be lost. See the
[timing evidence and retry guidance](../../eng/ci-critical-path.md#coverage-time-limits-and-failed-job-reruns).
Coverage commands inside a `run`, including local collection, keep their 90-minute limit and the
producer deadline in the [evidence policy](https://github.com/forge-trust/AppSurface/blob/main/.github/evidence.policy.json).

Selected Keycloak PR and push lanes pass `--include-keycloak-native true` during collection. After the
complete Release suite succeeds and the checkout is rechecked, collection copies the three fixed Keycloak
assemblies and matching PDBs from the `Auth.Aspire.Keycloak.Tests` output into
`coverage/compiler-symbols`. Before publication, the receipt writer verifies the exact staged files
against the six source digests recorded during copying. The schema-v2 receipt binds those digests to
the successful same-run collection. Import requires the exact files and hashes in an unlinked directory
when the Keycloak profile is selected. The final fan-in receives that imported directory through
`--primary-compiler-symbols` and validates the `coverlet-collector-cobertura-async-v1` proof profile.

The CI collector can also accept `--observation-coverage-directory <absolute-directory>`. This option is
limited to `collect-coverage` and requires `--coverage-cli` so the already installed same-source candidate
CLI performs the merge. This baseline input contains exactly one unlinked
`observation-coverage-None-{runId}-{runAttempt}` directory. Its unlinked `receipt.json`, `result.json`, and
`coverage.cobertura.xml` bind one completed N01–N03 replay. The [schema-v2 receipt reader](ObservationReplayReceipt.cs)
binds the selector, commit, tree, SDK, repository, run, attempt, source capture hash, completed result hash,
and Cobertura report hash. On a [rerun](#rerunning-failed-coverage-jobs), the collector captures the current workflow identity once.
The replay must match that attempt even when `--evidence-attempt` selects an earlier attempt for the collection
receipt. The receipt, replay result and each case reject duplicate, missing or unexpected fields.
The result must list N01, N02, and N03 exactly once, in order, with successful case records. The SDK is
`10.0.405`. Intake is accepted only on a GitHub Linux runner whose `GITHUB_WORKSPACE` is the selected checkout.
Replay input, collection output and temporary merge staging must be disjoint. A trailing directory
separator does not change that check. Directories with a shared name prefix may be siblings.
The bounded XML reader rejects DTDs, processing instructions, external references, source paths outside the
checkout, and any module other than the exact Supervision and Qualification modules. Supervision classes
must resolve under the Supervision source tree, and Qualification classes must resolve to the existing
worker-execution source file. Both checks reject symbolic links or reparse points anywhere in the resolved
source path, including the file itself. Each module
must have positive source-line hits, and the Qualification hit must include the authenticated worker execution
state machine.

The collector verifies that the solution test-project inventory stays stable during collection. It validates
every project against one timings snapshot and resolves the canonical raw report paths from those same entries.
Only then does it copy those raw project shards plus the
single measured N01–N03 Observation report into a fresh temporary source tree and merges that set through the
[installed coverage CLI](../../guides/coverage-fan-in.md#installed-commands-and-request-schema). The
already-aggregated ReportGenerator report is never an input. Before promotion, the validator checks the
union of the original and replay source lines, including zero-hit lines. The branch denominator at each
source line must match the largest count reported by one input. Report totals may grow by those verified
line and branch points, and baseline covered counts must be preserved. The composed covered branch count
at each line is bounded by the hits reported by the inputs. The patch gate also reads method rows.
For a local function, Coverlet can report a branch under one method while ReportGenerator repeats
the same observation under multiple methods. The validator projects the replay's per-row hits onto
the baseline class and each distinct method only when each method matches its class observation,
the per-row branch denominators agree and the merged method names, classes and signatures match
the baseline. A repeated class or method disqualifies the projection. All rows still contribute to raw totals.
The class summary is still checked independently. The original aggregate remains
at `coverage/coverage-original.cobertura.xml`, and the retained N01–N03 result, report and receipt remain under
`coverage/observation-coverage-supplement/None/`. A source point or summary mismatch leaves the original report
in place. The `coverage-collection-diagnostics` artifact includes
`coverage/observation-composition-diagnostic.json` with the first failed check, expected and actual counts,
and, where applicable, the source line number and the upper bound on branch hits. For a branch hit range,
`expected` is the lower bound. The validator removes temporary staging on success or failure and
rejects a replacement link without following it. If both composition and cleanup fail, the cleanup
diagnostic takes priority and the inner aggregate retains both failures, including cancellation.
The composed report replaces `coverage/coverage.cobertura.xml`, so aggregate and patch
gates consume the same primary report. The unchanged timings file remains intact, and the ordinary
collection receipt is written afterward with the composed report hash. This intake adds observations only
to the existing full-solution collection and does not independently close a coverage obligation.

`run --scope coverage --coverage-collection <downloaded-directory>` imports that collection into fresh
producer output. The schema-v1 receipt binds source commit/tree, SDK, Release configuration, repository,
run and evidence attempt, plus SHA-256 hashes of `coverage.cobertura.xml` and `timings.json`. Import reads either
receipt schema within a 16 KiB limit and retains the exact validated bytes after verifying the copied inputs.
Import rejects linked paths, overlapping or occupied output, missing inputs, directories in place of files, malformed receipts,
changed identities and altered report/timing bytes. Overlap checks reject case aliases conservatively on
every host, including case-sensitive filesystems. Missing-file and JSON decoding errors raise
`InvalidDataException` with the original I/O or JSON exception for diagnostics. The producer revalidates
the exact solution inventory, unchanged current source and all normal aggregate, applicable
patch and selected native fan-in gates. The workflow downloads `solution-coverage-collection-<evidence-attempt>`
from its current run only. Other evidence attempts, other runs, caches and timing history cannot serve as
coverage proof. This receipt checks consistency between trusted workflow jobs; it does not authenticate
arbitrary artifact producers.

The internal `CoverageCollector` delegate accepted by `Program.RunAsync` is a test seam for option binding only; production
entrypoints always use `SolutionCoverageProducer.CollectAsync`. Replacing that callback in tests does
not produce a collection receipt or acceptance evidence.

Collection uses the CLI's [longest-first schedule](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-coverage-run)
for non-exclusive projects. The validator and the [shell coverage wrapper](https://github.com/forge-trust/AppSurface/blob/main/scripts/coverage-solution.sh)
forward [the repository exclusive project policy](https://github.com/forge-trust/AppSurface/blob/main/scripts/coverage-exclusive-projects.txt) to
`coverage run --exclusive-test-project-file`. The coverage run workflow parses the file as strict UTF-8
without a byte-order mark and LF or CRLF line endings. Each nonblank line contains one unique project
basename that must match exactly one discovered solution test project. Invalid files and project selections
fail with `ASCOV101` before test suites launch. Repeated `--exclusive-test-project` options remain supported
for external callers.
The validator builds once, then runs exclusive suites in solution order. It uses two slots on the
same runner for the remaining projects. The [priority list](https://github.com/forge-trust/AppSurface/blob/main/scripts/coverage-priority-projects.txt)
orders CLI and Durable PostgreSQL first, then Aspire and Docs. Keep one project filename per line.
The shell wrapper reads the list directly. The validator embeds it at build time and omits projects
absent from a reduced solution. Rebuild the validator after editing the list.
Starting CLI discovery early lets other hosts overlap the database queue
even without timing history. The validator and shell wrapper pass `--resource-capacity postgres=1`.
When a command waits for [PostgreSQL](../../guides/test-sharding.md#postgresql-in-solution-coverage),
other eligible commands can start. Check actual launch order and waits in
[`timings.json`](../../Cli/ForgeTrust.AppSurface.Cli/README.md#resource-data-in-timingsjson).
Each test host uses `--no-build` with its own results directory. Both solution and native runs use
`--parallelism 2 --test-host-parallelism 2`. Regular projects share the two slots. A sole or exclusive
project uses the second option to limit its own [test hosts](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-coverage-run).
The number of xUnit collections inside a process is independent of those limits.

The [Aspire collection orderer](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/AspireTestCollectionOrderer.cs)
queues the independent path-policy collections and candidate packaging first.
[Repository path-policy tests](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/RepositoryPathPolicyTests.cs)
use private Git repositories and scratch trees. They share the `path-policy` host with
[compiler context tests](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/PathPolicyCompilerContextTests.cs)
so both collections can run together after one discovery and instrumentation pass.
Keep any fixture that needs a shared file or fixed port in one host. The
[Aspire test assembly](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/AssemblyInfo.cs) limits xUnit
to two concurrent collections. Tests that change the process environment, current directory,
exit code, or console streams use non-parallel collections. The
[application builder collection](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/AppSurfaceDeploymentBuilderExtensionsTests.cs)
restores its synthetic Aspire paths at collection teardown. Tests that build or read the same candidate
package outputs share a [collection](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/NativeEvidenceValidationTests.cs)
so they run one at a time alongside independent tests. The Linux collector sets
`APPSURFACE_TAMPER_TEST_PACKAGE` to the verified CLI archive so [tamper tests](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/NativeConsumerTamperTests.cs)
can install a private copy without repeating the pack step. By default, a
[collection fixture](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/NativeCandidateFixture.cs)
packs the checkout CLI once for both validation and tamper cases. An explicit tamper package or
`APPSURFACE_TAMPER_TEST_REPOSITORY` applies only to tamper tests. The producer clones the committed
consumer into its own workspace. Give a test a separate writable source only when it edits that
source. The [fixture](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/NativeCandidateFixture.cs)
sets the author on each fixture commit. Installations, proof output and scratch remain private to each case.

The [report tamper and missing writer cases](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/NativeConsumerTamperTests.cs)
collect once per class for a fixed consumer commit, package hash and command. The fixture checks
the project reports and managed retention before saving the input. It copies the report bytes into
each fresh workspace, leaving leases and ownership markers behind. Each case runs its own installed
gate and checks the producer's rejection and cleanup. For missing writer coverage, confirm that
the installed gate passed before the producer tried to write artifacts.
Source and package mutations and successful consumer journeys still execute their own commands.

The [Docs redirect tests](../../Web/ForgeTrust.RazorWire.IntegrationTests/AppSurfaceDocsSourceRouteRedirectTests.cs),
[consumer layout tests](../../Web/ForgeTrust.RazorWire.IntegrationTests/AppSurfaceDocsConsumerLayoutPlaywrightTests.cs)
and [light-theme tests](../../Web/ForgeTrust.RazorWire.IntegrationTests/AppSurfaceDocsStyleTokenPlaywrightTests.cs)
share a read-only host within each group. Client and browser state stay private to each case. Lifetime
tests that measure startup and disposal continue to construct every host.

[Local workflow tests](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/LocalEvidenceWorkflowTests.cs)
copy a committed baseline, including the Git index, into a fresh directory per case. Each fixed-host
test workflow reads one real SDK report. Cases that change the selected SDK or exercise a probe
wrapper use `probeEverySdkRead`. Production always probes again. The
[path-policy tests](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/RepositoryPathPolicyTests.cs)
use production, test, nested and linked sources for cross-owner diagnostics. Only the violating
revision adds a file-based program. The SDK would otherwise evaluate it during every scan.
Separate tests cover edits to existing scripts and changes to their includes.
The broad-change case needs only the production owner, alias, linked source and unowned files.
The legacy-call tests group independent files under one production project. One Git comparison
checks that harmless edits pass. Another requires exactly one diagnostic per changed file, including
both UTF-8 and BOM-marked UTF-16 sources. The partial-type comparison changes only declarations
and requires a finding for each unchanged caller. It keeps an unrelated project that must never build
to catch scans that include every source. Keep cases that change ownership, compiler inputs or
exception validity in separate repositories so one failure cannot hide another. For new linked callers,
pair a shared binding with different bindings in the same comparison. Check the exact diagnostic
count, paths and owner guidance. A new caller has no base occurrence to compile. Use existing files
when the case needs to compare against legacy code.

The [Tailwind source fixture](../ForgeTrust.AppSurface.PackageIndex.Tests/TailwindRepositorySeed.cs)
owns one clean checkout per test class and verifies its commit and status. Each case creates its
own producer bundles and outputs. Use an independent checkout for any test that changes source.

[Fan-in fixtures](../../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInFixtureSource.cs) share
the expected SDK version across unpinned temporary projects. Every commit gets a new source identity.
[Applicability](../../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInApplicabilityTests.cs) and
[screenshot](../../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInVisualBaselineGitFixtureTests.cs)
cases can share an immutable history and its expected Git diff or hash. Acceptance and verification
still inspect the checkout. Give each source mutation its own repository.
[Native workflow tests](../../Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageFanInNativeWorkflowTests.cs)
copy a clean two-commit history and restore inside the copy for builds and executions. Cases that
require rejection before collection can omit the restore. One primary capture covers both the single-
and two-project native producers declared in its policy. Each producer still runs, projects the exact
collector bytes and imports into a separate directory. The stale-binary test also checks that a failing
rebuild leaves diagnostics without publishing a capture.

The [CLI test assembly](../../Cli/ForgeTrust.AppSurface.Cli.Tests/AssemblyInfo.cs) limits xUnit to two
concurrent collections. Its private `APPSURFACE_ARTIFACT_HOME` keeps synthetic runs out of the
developer's [coverage history](../../guides/coverage-storage.md) and is removed at normal process exit.
Tests overriding this variable must use an exclusive collection and restore the prior setting.
The [PostgreSQL preflight tests](../../Cli/ForgeTrust.AppSurface.Cli.Tests/DurablePreflightIntegrationTests.cs)
keep [second-pair drift](../../Cli/ForgeTrust.AppSurface.Cli.Tests/DurablePreflightIntegrationTests.SecondPairDrift.cs)
and [long-running scenarios](../../Cli/ForgeTrust.AppSurface.Cli.Tests/DurablePreflightIntegrationTests.LongRunning.cs)
in separate nested test classes. Partial files preserve their xUnit names and access to the private
[fixture](../../Cli/ForgeTrust.AppSurface.Cli.Tests/DurablePreflightIntegrationTests.Fixture.cs).
Database scenarios share one [PostgreSQL container](../../Cli/ForgeTrust.AppSurface.Cli.Tests/DurableTestContainer.cs)
per test process. Each fixture gets a [fresh database clone](../../Cli/ForgeTrust.AppSurface.Cli.Tests/DurableTemplateDatabase.cs)
from the migrated template. Fixtures take turns because roles belong to the whole server. Cleanup drops
the clone and its roles before releasing the next fixture. A failed reset discards the server. Tests that
change server settings need their own container. Socket tests count disconnect time against the same
30-second preflight budget.

The [Durable Doctor fixture](../../Cli/ForgeTrust.AppSurface.Cli.Tests/DurableDoctorFixture.cs)
uses the template's migrations and verifies compatibility after configuring the clone's roles and
runtime epoch. Each before-and-after check reads the catalog afresh, then reads the ordered rows,
sequences, prune function and store identity in one batch. Reusing an earlier observation could
hide a write by the command under test. An absent schema needs only the catalog read.

The [Durable Doctor package build](../../Cli/ForgeTrust.AppSurface.Cli.Tests/DurableDoctorInstalledToolTests.cs)
uses private build outputs, package cache and feed. Its candidate build produces the Release
dependency binaries. The test packs the CLI's declared first-party dependencies transitively with
`--no-build` against those same private outputs and version. When the CLI bundles PostgreSQL, only
the provider archive is needed to check the bundled DLL against the build and installed tool.
Its own dependencies enter the feed only when required by the CLI's install graph.

For Linux solution coverage the [candidate job](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml) performs the
locked restore and CLI pack once. It packs the PostgreSQL provider from those Release outputs
without rebuilding and records the provider DLL's SHA-512 plus both archive SHA-256 values in
`candidate.json`. Only the collection step exports `APPSURFACE_DOCTOR_CANDIDATE_FEED`. The installed
test checks the checkout commit and tree, SDK, version, package metadata and hashes before installing
from a private copy. The installed DLL must match the producer and both packages. A supplied stale
feed or new first-party install dependency fails the test. Update the producer and consumer together
if the CLI stops bundling the provider. The tamper fixture override cannot supply this proof.

The [child protocol tests](../../Cli/ForgeTrust.AppSurface.Cli.Tests/EvidenceChildProtocolCoverageTests.cs)
serialize real process and pipe checks.

The optional `--coverage-schedule-timings <timings.json>` forwards duration hints to the
[longest-first scheduler](../../Cli/ForgeTrust.AppSurface.Cli/README.md#longest-first-timing-estimates).
Preserve the listing and test command offsets so the next run can exclude queue time.
Both `run` and `collect-coverage` resolve relative hint paths against the caller's current directory before
starting collection in the selected repository. Use an absolute path when invoking from automation.
Without history, projects without a priority retain their input order.

### Rerunning failed coverage jobs

For a transient failure in [Build](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml), choose a
[GitHub rerun](https://docs.github.com/en/actions/managing-workflow-runs-and-deployments/managing-workflow-runs/re-running-workflows-and-jobs)
based on which jobs must run again. If the combined report shows a coverage shortfall, check for missing
measurements and uncovered code before retrying.

| What happened | Rerun choice | Why |
| --- | --- | --- |
| Evidence needed from a successful job is missing, expired or suspect | **Re-run all jobs** | Every producer generates fresh evidence. |
| Observation worker qualification failed | **Re-run failed jobs** | The worker runs again. If solution coverage is selected, it produces a replay for the new attempt. |
| The worker passed, but solution coverage collection failed or could not start | **Re-run all jobs** | Collection needs a replay from its own attempt. Retaining the successful worker job would leave only the earlier replay. |
| Collection passed and a downstream job failed transiently | **Re-run failed jobs** | The final gate can reuse the verified collection from the same run. |

**Re-run failed jobs** increments `github.run_attempt` and keeps successful jobs and their outputs.
When the plan requires solution coverage, the [Observation worker](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Observation.Qualification/native/README.md) publishes
`observation-coverage-None-{runId}-{runAttempt}` for one day. The collector always checks the current
`github.run_attempt` for this replay, even when the planning job succeeded on an earlier attempt.
The [Linux native capture](../../guides/coverage-fan-in.md#linux-capture-from-solution-collection)
runs inside `coverage-collection`, so retrying that capture also repeats solution collection.

The *evidence attempt* is the attempt that ran `coverage-evidence-plan`. That job publishes
`evidence_attempt` for the shared `coverage-cli-candidate-*`, `coverage-native-*` and
`solution-coverage-collection-*` artifacts, which are retained for seven days. The evidence attempt is
also part of the candidate CLI version, the native capture manifests, the collection receipt and the final
fan-in checks. Reuse stays within one run, so the source commit cannot change, and consumers still check
the commit, tree, SDK and hashes.

Pass it as `--evidence-attempt <n>` to `collect-coverage`, and to `run` with `--coverage-collection`.
Without the option, the validator uses `GITHUB_RUN_ATTEMPT`. The value must be a positive integer no greater
than `GITHUB_RUN_ATTEMPT`, and both commands must receive the same value or import rejects the collection.
Collection receipts store the selected value as `Run.GITHUB_RUN_ATTEMPT`, including when the gate is running
in a later attempt.

Download diagnostics you need before rerunning. A job can replace its own earlier artifacts.
Failed native captures and packed reuse diagnostics keep the actual attempt number in their names,
so each attempt has a distinct artifact.

This does not apply to release publication. The [release artifact transport](../../docs/tailwind-artifact-provenance.md#artifact-attempt-mismatch)
deliberately rejects receipts from an earlier attempt and requires a full rerun.

### Coverage scheduling history

The repository-only [`coverage-schedule-history.cs` file app](https://github.com/forge-trust/AppSurface/blob/main/.github/scripts/coverage-schedule-history.cs)
restores the newest valid `coverage-schedule-timings` artifact from successful push runs in the
[build workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml) on this
repository's default branch. Fork pull requests, other events and runs whose head repository differs from
the current repository are ineligible. The lookup uses `gh api` with a 45-second total API budget. It
downloads timing data only and never restores coverage results or changes project selection, exclusions,
parallelism, gates or thresholds.

On Ubuntu, a separate comparison measured Python's ZIP behavior against the .NET base-library
`ZipArchive` reader. Python accepts stored, deflate, BZIP2 and LZMA, while `ZipArchive` rejects BZIP2 and
LZMA and accepts method 9, which Python rejects. The production file app's sole ZIP reader is the
[SharpCompress implementation](https://github.com/forge-trust/AppSurface/blob/main/.github/scripts/CoverageHistoryData.cs),
using the [exact SharpCompress 0.50.12 pin](https://github.com/forge-trust/AppSurface/blob/main/Directory.Packages.props)
to address the [Zip64 reader advisory](https://github.com/adamhathcock/sharpcompress/security/advisories/GHSA-5rmx-wmjg-v3rg).
Its resolved [file-app package graph](https://github.com/forge-trust/AppSurface/blob/main/.github/scripts/packages.lock.json)
contains no `net10.0` transitive package entries. The SharpCompress reader explicitly limits ZIP methods
to the Python-supported set before decoding, so method 9 remains invalid. Stored and deflate archives remain
supported. The local entry must match the selected directory entry's name, method and uncompressed
size. The helper checks the decoded bytes against the directory entry's CRC before restoring them.

Run the offline [contracts](https://github.com/forge-trust/AppSurface/blob/main/tests/coverage-schedule-history/contracts.cs)
from the repository root with the SDK pinned by
[`global.json`](https://github.com/forge-trust/AppSurface/blob/main/global.json), currently `10.0.405` or a newer .NET 10 SDK.

```sh
dotnet run --file tests/coverage-schedule-history/contracts.cs
```

The codec contracts decode the Base64 fixtures for
[BZIP2](https://github.com/forge-trust/AppSurface/blob/main/tests/coverage-schedule-history/fixtures/bzip2.zip.b64),
[LZMA](https://github.com/forge-trust/AppSurface/blob/main/tests/coverage-schedule-history/fixtures/lzma.zip.b64),
and [method 9](https://github.com/forge-trust/AppSurface/blob/main/tests/coverage-schedule-history/fixtures/method-9-deflate64-stored-block.zip.b64).
They verify each archive's SHA-256 before testing it alongside stored, deflate and CRC cases.

For a live lookup, run from the repository root with `gh` installed and authenticated for the repository.
Set `GITHUB_REPOSITORY` to its `owner/name`, set `GITHUB_DEFAULT_BRANCH` to its default branch, and let
`gh` use the existing `GH_TOKEN` or login credentials. Give each invocation a new absolute output path.

```sh
output_dir="$(mktemp -d)"
GITHUB_REPOSITORY=forge-trust/AppSurface \
GITHUB_DEFAULT_BRANCH=main \
dotnet run --file .github/scripts/coverage-schedule-history.cs -- \
  restore --output "$output_dir/timings.json"
```

The restore command is advisory when no usable history is available. It exits `0`, writes the applicable
warning to stderr and creates neither the requested file nor its parent directory. This includes missing
eligible runs or artifacts, invalid artifact contents, GitHub API errors, authentication failures and
timeouts. `build.yml` supplies `--coverage-schedule-timings` to collection only when the file exists, so
collection proceeds without hints on these runs. The successful main-branch workflow publishes a new
artifact for a later eligible run.

Each advisory warning gives the recovery stage.

- `warning: GitHub workflow history is unavailable`, `warning: GitHub artifact history is unavailable`,
  and `warning: GitHub artifact download is unavailable` indicate a `gh api` or response failure. Check
  `gh auth status`, repository access and network availability, then retry on a later run.
- `warning: no successful completed build runs found on the default branch` means there is no eligible
  history yet. Complete a successful default-branch build, then retry after the workflow publishes its
  artifact.
- `warning: no valid coverage schedule timings artifact found` means eligible artifacts were expired,
  malformed or otherwise unusable. The restore skips invalid candidates. A later successful workflow can
  publish a fresh artifact.

Invalid arguments or required environment values, a relative output path, an already occupied output
path, and local write failures are fatal with exit code `2`. Path, occupancy and configuration errors are
reported before the GitHub request. Choose a fresh absolute output path and correct the named configuration
problem before retrying. A write failure after valid history reports `could not create --output`, removes
any partial file created by that invocation, and may leave newly created parent directories. It preserves
an existing or competing output file.

The restore validator and the CLI timing reader intentionally remain separate. Restore validates safe
relative `.csproj` paths and nonnegative bounded durations, then writes the artifact's original bytes unchanged.
Within the existing byte and nesting limits, the restore helper uses .NET's JSON reader for Unicode
and duplicate property names. An invalid Unicode escape in a decoded project path makes the candidate
ineligible. Ignored numeric fields retain their original bytes, including integers longer than 4,300 digits.
The 4,300-digit conversion bound still applies to GitHub IDs and sizes the helper reads.
The helper uses .NET ordinal case-insensitive comparison for duplicate project paths and repository names.
For example, `App.csproj` and `app.csproj` count as duplicates, while `Straße.csproj` and `Strasse.csproj` are distinct.
The CLI reader normalizes project keys and reads signed 64-bit seconds for scheduling. Sharing a parser would change one of those contracts. The single
[canonical fixture](https://github.com/forge-trust/AppSurface/blob/main/tests/coverage-schedule-history/fixtures/timings.json)
is consumed by both the restore contracts and the existing
[longest-first scheduler test](https://github.com/forge-trust/AppSurface/blob/main/Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageRunTests.cs),
which verifies the measured project order while retaining extra JSON fields and whitespace for the byte-preservation check.

Before the Python helper was retired, the
[hosted Ubuntu comparison](https://github.com/forge-trust/AppSurface/actions/runs/45081126217/job/137389961156)
ran both entry points against the same GitHub responses. It checked request order, exit codes, warnings,
file and directory creation, and exact restored bytes. The permanent C# suite retains all 14 baseline
tests and their subcases. For the original helper and its callers, see the
[revision-pinned script inventory](../../guides/script-inventory.md).

`package-checks` runs the existing [PackageIndex](../ForgeTrust.AppSurface.PackageIndex/README.md)
`gate`, `verify` and `verify-packages` commands, using a fresh exact version and an isolated NuGet cache.
The last command already restores, builds, packs and exercises installed consumers; the adapter avoids
the old duplicate solution restore/build and reuses the PackageIndex driver after the first command.
The driver's initial implicit restore explicitly selects [NuGet.package-gate.config](https://github.com/forge-trust/AppSurface/blob/main/NuGet.package-gate.config); the package workflow
also restores its solution with that source policy. Installed-consumer restores retain their own mapped
feeds rather than inheriting a global restore override.
When the package plan includes [Cloud Tasks](../../Durable/ForgeTrust.AppSurface.Durable.GoogleCloudTasks/README.md),
the installed consumer check also compares the neutral package closure with a committed source snapshot.
Commit edits to that closure or its shared build inputs before collecting package evidence; the check
rejects differences between the committed baseline and those working-tree inputs.
The [package gate workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/package-gate.yml)
retains full Git history for this proof and uploads its bounded Markdown report alongside the Durable template receipt.
It verifies the archive inventory and SHA-512 hashes before
closing its assertions, and retains the manifest, report and command transcript. Package consumer
proofs require their normal SDK, pnpm/Node and applicable platform prerequisites; missing capabilities
fail evidence rather than skipping requirements. Ignore status affects changed-path selection, not what
the existing PackageIndex checks inspect: ignored local artifacts in inspected paths can still affect or
fail package checks. Such failures are evidence failures, not an optional skip. Diagnostics are under
`package-checks/`.
Run installed-consumer proofs on a host with the required Docker, PostgreSQL and listener capabilities.
The Durable template's [test builders](../../Durable/ForgeTrust.AppSurface.Durable.Templates/content/durable-worker/README.md)
disable configuration file reload before creating default configuration sources. Without that setting,
native file watchers can stall builder construction in a restricted process after restore, build and
formatting succeed, leaving a timed-out `authored-tests` phase with no TRX observation. Keep the existing
180-second test budget; removing unused test-fixture watchers addresses the stall while preserving
application configuration defaults. The [PackageIndex proof reference](../ForgeTrust.AppSurface.PackageIndex/README.md#durable-worker-template-proof-806)
explains the phase receipt and its limits; missing test results never authorize a successful claim.
Both repository producers propagate the selected `--dotnet` host through `DOTNET_HOST_PATH` and the
child process search path, so nested SDK commands resolve the same host.
If either repository producer fails, it attempts its failure result and command transcript independently.
An occupied artifact slot or filesystem write failure leaves the original failed stage and empty assertion
set intact. The returned diagnostic names unavailable artifact slots and exception types; it never adds
raw exception messages, paths or child streams to the manifest. Existing artifacts are preserved, and a
failed diagnostic write cannot turn the producer outcome into a successful claim.
The successful package result is written only after its transcript, so a transcript failure cannot leave
a retained `completed: true` result beside a failed manifest.

The [build workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml) plans coverage before native collection and emits
a verified empty-lane manifest when coverage is unselected. The
[package gate](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/package-gate.yml) plans before web/package prerequisites and uses
the shared package producer. Existing artifact production, release policy and publishing workflows keep
their delivery responsibilities; this policy controls validation evidence, not publication.

The internal `RepositoryEvidenceWorkflow` adapter exposes three operations through this executable:

```bash
dotnet tools/ForgeTrust.AppSurface.Evidence.Validation/bin/Release/net10.0/ForgeTrust.AppSurface.Evidence.Validation.dll \
  plan --policy .github/evidence.policy.json \
  --changed-paths /absolute/changed-paths.json --output /absolute/fresh-plan

dotnet tools/ForgeTrust.AppSurface.Evidence.Validation/bin/Release/net10.0/ForgeTrust.AppSurface.Evidence.Validation.dll \
  run --policy .github/evidence.policy.json \
  --changed-paths /absolute/changed-paths.json --plan /absolute/fresh-plan/evidence-plan.json \
  --output /absolute/fresh-proof --package /absolute/feed/ForgeTrust.AppSurface.Cli.VERSION.nupkg \
  --version VERSION --source-commit COMMIT --dotnet /absolute/dotnet

dotnet tools/ForgeTrust.AppSurface.Evidence.Validation/bin/Release/net10.0/ForgeTrust.AppSurface.Evidence.Validation.dll \
  verify --policy .github/evidence.policy.json \
  --changed-paths /absolute/changed-paths.json --plan /absolute/fresh-plan/evidence-plan.json \
  --manifest /absolute/fresh-proof/evidence-manifest.json --artifact-root /absolute/fresh-proof/artifacts
```

`plan` writes `evidence-plan.json`, `selection.json` (`profileId`, `requiresPackage`, `hasProducers`,
`requiresCoverage`, `requiresSolutionCoverage`, `requiresScopedCoverage`, `scopedCoverageIncludesTransport`,
`requiresNativeCoverage`, `requiresKeycloakNativeCoverage`, `useV3FanIn`,
`includeKeycloakNativeCoverage`, `requiresPackageChecks`, `producerIds`) and
`evidence-summary.md` into a fresh directory. `requiresNativeCoverage` selects the matrix from the unforced root
plan after [scoped route promotion](#scoped-patch-coverage-routes). It is true for Keycloak coverage
or for solution coverage with a non-coverage producer outside
the [tool-manifest exception](#tool-manifest-coverage-selection). `--full-coverage` alone never selects the matrix.
`useV3FanIn` is true for PRs requiring native coverage and for pushes requiring Keycloak coverage.
`includeKeycloakNativeCoverage` selects the two ARM64 captures and primary symbols for Keycloak PRs and pushes.
The [Keycloak route](../../guides/coverage-fan-in.md#keycloak-native-coverage) checks both sides of renames.
It includes `tests/keycloak-identity-feasibility/` on pushes so that an older Codecov comparison base still
sees fresh native measurements. An absent event name or manual dispatch does not select v3.
`run` requires that exact plan and independently resolves
the policy and paths again before executing only its selected registrations through EvidenceHost. It
writes the same plan/selection/summary plus `evidence-manifest.json` and declared artifacts. For an explicit
empty profile, omit the package, version, source commit, dotnet and scratch options: no package is built,
no producer runs, and the host emits `NoEvidenceRequired`.

`verify` re-resolves the current policy/paths and requires the original plan to match, validates canonical
manifest binding and PR gate eligibility, and rehashes every retained artifact beneath its producer
directory. Missing/altered artifacts, links, failed cleanup, incomplete or observation claims fail the
gate. Both `TargetedComplete` and an explicitly selected `NoEvidenceRequired` may pass. JSON inputs are
capped at 16 MiB and empty changed-path inventories fail closed. Cancellation and invalid arguments return
nonzero. Failed execution retains a manifest when the host returned one; planning/preflight failures may
have no manifest and cannot pass the gate.

These operations accept the four producer declarations above with their exact implementation
contracts and require an obligation for every declared assertion. Unknown IDs, weakened declarations,
release profiles and resource declarations are rejected. `run` accepts the existing `--repository` and
`--scratch-parent` locations but keeps default workspace budgets and the checked-in consumer; `--mode`,
external consumer overrides and fan-in are available only in the separate explicit journey recipe below.

The adapter requires the conservative profile to retain all four producers and rejects a policy-file
change (including its rename) if it selects a narrower profile. A policy edit cannot exempt itself from
the full repository acceptance baseline. The executable and workflow remain reviewed repository code; this
is not a security boundary against a PR that rewrites the gate implementation itself.

The [C# changed-path collector](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Validation/RepositoryGitChanges.cs) reads the event file and obtains a
NUL-delimited Git inventory, including binary and mode-only files and rename provenance. PR runs use the
PR head with the merge base of the exact event base/head commits; the synthetic merge commit is not the
test source. Pushes use the event's before/after commits, and manual runs use the complete tracked file
inventory. Missing history and unrepresentable paths fail planning. CI invokes the same executable:

```bash
dotnet tools/ForgeTrust.AppSurface.Evidence.Validation/bin/Release/net10.0/ForgeTrust.AppSurface.Evidence.Validation.dll \
  collect --repository /absolute/checkout --event-file /absolute/event.json \
  --event-name pull_request --workflow-sha WORKFLOW_SHA --output /absolute/fresh-changes
```

`collect` writes `changed-paths.json` and `source-state.json`; it never selects a synthetic fallback path
for an empty CI diff. The [C# collector tests](https://github.com/forge-trust/AppSurface/blob/main/Aspire/ForgeTrust.AppSurface.Aspire.Tests/RepositoryGitChangesTests.cs)
exercise real Git repositories and malformed inputs, and the
[workflow contract tests](https://github.com/forge-trust/AppSurface/blob/main/Aspire/ForgeTrust.AppSurface.Aspire.Tests/RepositoryEvidenceWorkflowContractTests.cs)
verify the CI integration using the existing .NET test project. The
[focused job checks](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/RepositoryEvidenceWorkflowContractTests.FocusedTests.cs)
share the contract class so native and lifecycle filters still select them. Each case loads only
the workflow documents it reads and keeps mutable YAML nodes private. This path requires only Git and .NET.

`LocalEvidenceWorkflow` has internal package-command and execution delegates for deterministic orchestration
tests. The execution delegate replaces only the `run` operation: policy planning, source snapshots and the
final canonical manifest/artifact verification remain real. A nonzero delegate result fails the workflow;
source drift after a completed execution downgrades its manifest to `ObservationOnly`. These seams do not
change the executable's command-line inputs or permit production callers to supply their own claims.

Plans bind policy and normalized changed paths, not independent commit attestation. The workflow obtains
the checkout, event inputs, candidate package and manifests within the current run; verification detects
inconsistency, not artifact origin. It does not aggregate manifests across jobs or replace existing
[coverage fan-in](../../guides/coverage-fan-in.md).

## Run the direct package journeys

Use this mode to validate one candidate CLI package without selecting the repository policy or entering EvidenceHost. It runs only the selected fixed package producers and cannot satisfy the repository's EvidenceHost manifest gate.

Build a candidate CLI package with its real source commit in NuGet repository metadata. Select an absolute .NET SDK host path. Invoke the tool from the checkout:

```bash
dotnet run --project tools/ForgeTrust.AppSurface.Evidence.Validation --configuration Release -- \
  package-recipe --package /absolute/feed/ForgeTrust.AppSurface.Cli.VERSION.nupkg \
  --version VERSION --source-commit COMMIT \
  --dotnet /absolute/dotnet --output /absolute/fresh-evidence
```

`package-recipe` does not accept repository policy, plan or manifest inputs. On Windows, supply absolute Windows paths to the same options. The tool passes arguments directly to processes and does not interpolate a shell command. `package-recipe --help` lists all options. `--mode storage` selects the packed storage journey, `--mode consumer` selects the installed consumer, and the default `all` requires both to pass. `--repository` defaults to the current checkout; `--scratch-parent` defaults to the platform temporary directory; `--maximum-scratch-bytes` defaults to 2 GiB per producer and `--minimum-free-bytes` to 1 GiB. `--consumer-profile` and `--fan-in-request` add the explicitly supplied consumer or native fan-in input described below.

The storage producer has a 600-second declared deadline. It extracts the package into an owned workspace and verifies its package ID, exact version and source metadata. It then runs read-only status, first and repeated merge, invalid input, maintenance preview, pin, restore, overwrite refusal, unpin, and explicit expiry. Hashes of the published original-file inventory must match restored bytes; current and restored outputs must survive maintenance. Regenerated metadata is checked under its documented contract rather than treated as an original archived file.

The installed-consumer producer has a 1,800-second declared deadline. It installs the supplied package in an isolated tool directory and cache, verifies installed bytes, and collects fresh Release coverage and JUnit results from the checked-in two-project consumer. Every required project and test fragment must execute successfully. Overall coverage must pass 95% line and 85% branch with zero tolerance. Report, manifest, log and timing readers must still work, and source/settings integrity must remain unchanged. This fixture proves the repeatable consumer recipe; it does not claim to have executed an arbitrary external application's tests.

### Packed producer reuse package proof

Use `reuse-package-proof` to validate a packed candidate CLI and an independent package-only prepared host. It checks candidate archive identity and dependency closure, installs the packed tool, and runs the host and CLI reuse assertions. The [local producer reuse guide](../../guides/evidence-reuse.md) explains the reuse contract, adoption choices, and pitfalls.

The validator copies the [packed host fixture](./fixtures/packed-host/Program.cs) and its shared [PackedHostProof contract](./fixtures/packed-host/PackedHostProof.cs) into proof scratch and fills in the exact candidate version in its [project template](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/packed-host/PackedHost.csproj.template). The contract keeps the five flat named-host fields aligned across the package-only writer, validator, and tests while preserving canonical plan and manifest JSON. After restore, one framework-dependent Release `dotnet publish --no-restore` compiles the host and writes a separate publish directory. Run the normal build output and the published copy independently so both layouts must resolve the candidate assemblies. For each built and published host run, the validator constructs the exact `host-proof.json` path beneath its proof root with `PathUtils.PathUnder` under the [filesystem path policy](../../CONTRIBUTING.md#filesystem-paths), then passes that file path followed by the expected assembly IDs. The package-only host derives its run root from the proof file's parent and writes the proof to that exact path. The validator reads that same file, derives the run root from its parent for retained-artifact checks, and verifies the reported assembly paths and hashes against the candidate archives.

For #966, the prepared-host journey executes a real fresh HTTP run from a named plan after canonical JSON round-trip. Its warm prepared run uses the legacy path-selected 1.1 plan and must restore the first run's receipt. The proof checks the first manifest against the named plan, checks the retained HTTP artifact, and checks that the warm manifest is 1.1 and names the first manifest digest as its receipt origin. This establishes that named selection changes plan identity while leaving producer reuse keys unchanged. The fixture remains package-only and uses explicit resource and producer registrations.

Build the validator from the repository root. To build a nine-package candidate feed from the checkout, run:

```bash
dotnet build tools/ForgeTrust.AppSurface.Evidence.Validation --configuration Release
dotnet tools/ForgeTrust.AppSurface.Evidence.Validation/bin/Release/net10.0/ForgeTrust.AppSurface.Evidence.Validation.dll \
  pack-candidate-feed --mode reuse --repository . \
  --output /absolute/fresh-feed --version EXACT_VERSION --source-commit FULL_SOURCE_COMMIT --dotnet /absolute/dotnet
```

Pass `--no-restore true` after restoring every selected project. This alone still builds from source.
Add `--built-release-commit FULL_SOURCE_COMMIT` only after a successful Release build of those
projects in the same checkout at exactly `--source-commit`. The caller must establish the checkout
and SDK identity before building. The validator checks the informational version of **every** selected
`bin/Release/net10.0` assembly before writing to the feed. A missing or stale DLL stops preparation.
A matching revision alone cannot detect uncommitted edits. Rebuild after changes.

| Mode | Required input with `--built-release-commit` | Projects packed without rebuilding |
| --- | --- | --- |
| `reuse` | Fresh destination, omit `--package` | CLI and all eight libraries |
| `neutral` | Fresh destination and the exact CLI archive via `--package` | Four neutral libraries |
| `extend-neutral` | Existing neutral feed, omit `--package` | Four additional libraries |

On Windows and macOS the [build workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml) uses the locked restore
of the [Aspire test graph](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/ForgeTrust.AppSurface.Aspire.Tests.csproj).
Building the [CLI](../../Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj) and running
the [validator](./ForgeTrust.AppSurface.Evidence.Validation.csproj) builds all eight libraries.
Use `--mode reuse` to pack those outputs on the same runner. The coverage collector builds
the selected test projects before starting the two test hosts.

The [native acceptance workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/native-evidence-validation.yml) reuses the Release outputs of its validator and CLI builds. It uses `neutral` to prepare the CLI and four coverage libraries (Core, Evidence.Contracts, Evidence.Coverage and Coverage), then `extend-neutral` to add four reuse libraries to that same feed after the neutral consumer proof. In either fresh mode, `--package` supplies the existing CLI archive for the requested version. The [candidate package catalog](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Validation/PackedCandidatePackages.cs) supplies the exact archive IDs for both feed preparation and reuse admission. The consumer proofs independently verify the package contents and provenance.

In a fresh `reuse` feed built from source, [feed preparation](./PackedCandidateFeed.cs) orders packs by
build dependency independently of the [admission catalog](./PackedCandidatePackages.cs). The CLI packs first.
The six bundled libraries use `pack --no-build` against that same Release build before another project
can rebuild shared dependencies. The [package traversal](../ForgeTrust.AppSurface.PackageIndex/PackageProjectBatch.cs)
packs compatible libraries sequentially in one SDK process. A project with an automatic response file
keeps its own invocation. Each group has one `pack-*-batch.log` and every expected archive must exist
before the next invocation. [Evidence.Aspire](../../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/ForgeTrust.AppSurface.Evidence.Aspire.csproj)
then builds its direct Readiness dependency. Readiness packs last with `--no-build`. A failed pack
stops the sequence. A supplied archive, a neutral feed or a restore alone cannot establish these
build outputs. The [admission check](./EvidenceReusePackageAdmission.cs) compares the packaged DLLs
with the bundled bytes before accepting a feed.

During Linux solution coverage, the [packed journey](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/EvidencePackedReuseJourneyTests.cs)
receives `APPSURFACE_PACKED_JOURNEY_BUILT_COMMIT` for the completed Release solution build.
The fixture reads HEAD and sets `PackedCandidateFeed.Request.BuiltReleaseCommit` for a fresh
`Reuse` feed with `NoRestore` and no supplied tool. All three workflows use the same preflight
checks for the projects they pack. Compatible projects in each phase pack sequentially in one
`--no-build` invocation. Automatic response files still require separate commands. Consumer
admission independently verifies the archives, including the supplied tool.

Feed preparation checks the complete mode-specific archive inventory before writing. A missing neutral prerequisite or an existing reuse archive reports the affected package ID. Newly built packages are stamped with the supplied full commit. A pack command failure reports the stage and exit code and includes the redacted output retained under `pack-logs`.

Pass the candidate feed to the proof with all five required values:

```bash
dotnet tools/ForgeTrust.AppSurface.Evidence.Validation/bin/Release/net10.0/ForgeTrust.AppSurface.Evidence.Validation.dll \
  reuse-package-proof \
  --feed /absolute/candidate-feed \
  --version EXACT_VERSION \
  --source-commit FULL_SOURCE_COMMIT \
  --dotnet /absolute/dotnet \
  --output /absolute/fresh-proof
```

This command requires `--feed`, `--version`, `--source-commit`, `--dotnet`, and `--output`. Each option
requires an explicit value. The feed must contain same-version packages for `ForgeTrust.AppSurface.Cli`,
`ForgeTrust.AppSurface.Core`, `ForgeTrust.AppSurface.Evidence.Contracts`, `ForgeTrust.AppSurface.Evidence.Planner`,
`ForgeTrust.AppSurface.Evidence.Readiness`, `ForgeTrust.AppSurface.Evidence.Coverage`,
`ForgeTrust.AppSurface.Coverage`, and `ForgeTrust.AppSurface.Evidence.Aspire`. Core is required because
`ForgeTrust.AppSurface.Evidence.Coverage` depends on it. Admission also checks
`ForgeTrust.AppSurface.Evidence.Cli` when its separate archive is present.
The proof compares the Core archive's assembly bytes with the bundled and installed copies. The candidate
version and private dependency edges must match exactly, and every package's repository commit metadata
must match the supplied 40- or 64-character source commit.

The selected .NET host must have the exact SDK version declared in the validator's embedded copy of
[`global.json`](https://github.com/forge-trust/AppSurface/blob/main/global.json). The proof writes that
pin into scratch with roll-forward disabled and records the verified SDK version in `proof.json`.
The checkout [allows newer .NET 10 SDKs](../../CONTRIBUTING.md#local-setup) for ordinary development.

The output path must be fresh and outside both the checkout and candidate feed. Feed admission happens before output creation. A successful proof requires `proof.json`. For a caught failure after admission, the command prints the original diagnostic and attempts to write `proof.json`. If that write fails, it prints a second diagnostic and still exits with failure. Caller cancellation or external termination can leave only the stage logs. Each `<stage>.log` is first written immediately before process launch as JSON containing `stage`, `state: "starting"`, and `startedAtUtc`. If `Process.Start` fails, that marker is removed. For a launched stage, the marker remains during execution and is replaced with captured, redacted output only after the child exits and its output streams are collected. A starting marker is diagnostic only. It does not prove process settlement or acceptance by a gate. The operation returns zero only after all recorded assertions pass. Its audit journey requires `VerifiedReceiptCompared=true` in the CLI summary: a fresh run without a verified candidate cannot satisfy that assertion, even when its coverage gate passes.

An already-cancelled caller or a deadline that truncates to zero milliseconds stops the stage before it
writes a startup marker or launches a child process.

[Packed proof commands](PackedProofProcess.cs) disable MSBuild node reuse, the MSBuild server,
shared compilation and background workload update checks in the child environment. This reduces the
chance that an SDK helper keeps a redirected pipe open after the command exits. The proof still
requires both streams to reach EOF within the stage deadline, even when the exit code is zero.
Only candidate packing and the installed package proof use `CreatePackedStartInfo`.
The [path-policy compiler](PathPolicyCompilerBatch.cs) uses `CreateStartInfo` to retain the caller's
shared compilation settings when capturing a batch of projects. Both launchers disable MSBuild node
reuse and the CLI build server.

The runner captures up to 4 Mi characters per stream and caps the final redacted transcript at the combined
8 Mi-character budget. Redaction matches values in the original output and writes one marker for each
merged span of overlapping matches. If a command is interrupted, a trailing fragment at either stream
boundary is also masked when it matches the start of a configured sensitive value. Redaction markers
and truncation apply to the retained transcript.

The best-effort `packed-progress.jsonl` journal flushes each boundary as the proof observes it. It records UTC time, elapsed milliseconds, the stage, and the exit code when available. Read the last complete line after an external kill. Separate process, stdout, and stderr entries show what settled, followed by entries for CLI artifact validation and the final proof write. On interruption, cleanup records the process exit and whether each stream drained, was cancelled, or faulted. A failed tree termination triggers a separate request to stop the owned root. If both requests fail, cleanup keeps waiting for the root to exit. The command reports termination failures after joining the root and its streams. A missing journal or incomplete line conveys no acceptance result.

When a stage is interrupted, its `InterruptedWhile` field in `proof.json` records whether the process was still running or which output stream had yet to finish. A child exit code of zero can appear in a failed proof when output collection was interrupted. If writing a diagnostic log fails as well, the command's original exception or nonzero exit code takes precedence. A successful command still requires its redacted log.

Candidate dependency keys in the installed tool and prepared host must use a nonempty `package-id/version` with a single separator and exact casing. The tool may bundle a coherent build version that differs from the archive version, because the proof also verifies the bundled assembly bytes. The proof checks two mutated feeds through the same admission code before it installs the candidate CLI. Each negative case copies the package and updates only the selected dependency document or nuspec in that private archive. Leave the compressed tool payloads and original feed intact. Each entry in `proof.json` under `negatives` records the exact contract that rejected the feed.

For the [packed CLI reuse journey](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/EvidencePackedReuseJourneyTests.cs),
`system-out` in the coverage JUnit report records setup, consumer proof, report checks and
cleanup times in milliseconds. The subprocess times come from this same consumer proof and
are included in its elapsed time. The separate [native acceptance workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/native-evidence-validation.yml)
produces its own timings. Compare like stages from the same workflow and operating system.

`proof.json` records the producer key for each coverage run. The fresh, warm and audit stages share one key with
both reload variables absent. Two further coverage stages use the same store and inputs with explicit
`DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE` values of true and then false. Each must execute and publish
fresh evidence with a distinct key. Only the fixture processes receive these environment changes.

The [installed CLI test fixture](./fixtures/packed-cli/AlphaDecisionTests.cs) also checks the setting
inside the test process. It loads a real JSON value, checks the default sources and edits the file.
With reload enabled, the host must observe the edit. With reload disabled, a separate JSON provider
watches the same file and must see the edit within ten seconds. The host must still report the original
value after another provider reload delay. The probe records the observer's value in `observedEdit`.
The [test producer](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#test-producer-preview)
runs the same filtered test with each choice. Both runs require fresh discovery and execution.
The coverage warm hit restores the original reports without starting another test host.

After each CLI stage, the [validator](./EvidenceReusePackageProof.cs) enumerates and hashes the
authored inputs again, including hidden files and lock files. It skips the `.git`, `bin` and `obj`
trees at their roots. Retaining a previous file list would hide newly added inputs.

The [neutral and packed reuse proofs](../ForgeTrust.AppSurface.Coverage.Dogfood/README.md#installed-library-proof)
both require a single private dependency pin with exact ID casing and a closed version range in each framework
group, or in the ungrouped declaration. The packed proof checks the gate verdict, zero tolerance, and 95% line
and 85% branch configured and effective thresholds from the verified report bytes.

The packed proof reads each host proof, dependency document, assets document, CLI summary, gate report,
timings report, and JUnit report under a 16 MiB limit. The CLI manifest uses the canonical 20 MiB limit.
The validator checks the recorded length and SHA-256 of the exact gate, timings, and JUnit bytes it parses.
The verified timings document names one distinct JUnit report per fixture project. Each reference must match
an exact path in the manifest inventory. Other reports still receive custody checks and do not contribute test cases.
All CLI report hashes stop after the recorded length and one byte to check for EOF. The validator
keeps snapshots only for reports it parses. The CLI inventory retains its 128-file and 256 MiB limits.

The native [acceptance workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/native-evidence-validation.yml) runs this proof against its same-source candidate packages. The [packed journey test](../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/EvidencePackedReuseJourneyTests.cs) also supports the test-only `APPSURFACE_PACKED_JOURNEY_DIAGNOSTICS` environment variable. When set, its value must be an existing absolute parent physically outside the checkout. The test creates a random child directly under that parent with Unix mode `0700`, or a protected Windows ACL granting the current user FullControl with file and directory inheritance. It does not move the directory from platform temporary storage, so the parent needs no same-filesystem relationship to the temp directory. When unset, the test keeps its existing BCL temporary-directory behavior. Successful journeys delete their scratch child; failed or interrupted journeys preserve it. The existing two-minute VSTest [per-test hang timeout](https://learn.microsoft.com/dotnet/core/tools/dotnet-test-vstest#options) is unchanged.

The [build workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml) exposes the selected diagnostics parent through the `packed-reuse-diagnostics` step output. On Unix, it creates the directory under `runner.temp`. On Windows, it uses `runner.temp` when that location is on a fixed NTFS drive. Otherwise, it selects the runner user's local application-data directory when that location is on a fixed NTFS drive. If neither location qualifies, setup fails before the proof starts. The receipt store independently checks the filesystem of the opened handle before publishing durable metadata. The coverage diagnostics artifact includes staged feed logs from `APPSURFACE_NATIVE_SCRATCH/packed-reuse-journey-feed/pack-logs/pack-*.log`. A separate packed reuse journey artifact collects `pack-*.log`, `source.log`, `proof/*.log`, `proof/proof.json`, and both progress journals from the selected diagnostics parent, keeping those uploaded files on one volume. Packing and source lookup use the same child-process logging rules as the proof. The outer `fixture-progress.jsonl` records entry to and return from the in-process validator, test-side proof checks, and fixture cleanup. The journal stays outside the payload being deleted, so an interruption during cleanup can still leave a marker.

The [native EvidenceHost acceptance workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/native-evidence-validation.yml) uses the same volume selection for its standalone packed reuse proof. It retains the shared feed's `pack-logs/pack-*.log` in the native evidence artifact and uploads the proof and its `packed-progress.jsonl` in a separate packed reuse artifact.

### Packed named-profile package proof

The named-profile proof archives the fixture subtree into an isolated checkout. Its only test project pins the SDK test runner, coverage collector, and test logger so the archived solution can restore independently. [Named-profile test project](./fixtures/named-profile/tests/NamedProfile.Tests/NamedProfile.Tests.csproj)

Use the [candidate feed preparation command](#packed-producer-reuse-package-proof) with version `0.2.0-issue966.1` and the exact candidate source commit. The [named-profile fixture](https://github.com/forge-trust/AppSurface/blob/5f9d16b08550919bf03ec2460d7c51f3dbd84ae0/tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/named-profile/evidence.policy.json) uses a real test project and an overall coverage gate. The [protected workflow recipe](../../guides/evidencehost-cookbook.md#named-full-runs-on-protected-main) defines scheduled and manual `workflow_dispatch` triggers for `refs/heads/main`. Locally, the proof uses those event names as scenario labels for CLI journeys against empty and docs-only comparisons. For each comparison, it generates both prospective plans from separate verifier checkouts before running the packed named profile once, then verifies the shared bundle against both plans. Both receipt rows identify the paired scenario IDs that share the verified bundle. The recipe applies the same verification to admitted workflow artifacts.

```bash
bash tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/named-profile/prove.sh \
  /absolute/candidate-feed 0.2.0-issue966.1 "$(git rev-parse HEAD)" /absolute/dotnet \
  /absolute/fresh-named-proof \
  /absolute/ForgeTrust.AppSurface.Cli.0.2.0-preview.15.nupkg \
  /absolute/prior-1.1-build/ForgeTrust.AppSurface.Cli.dll
```

Run from the committed candidate checkout on a Bash host with Git, jq, unzip, strings, and shasum. The last two arguments identify the released `0.2.0-preview.15` archive and the 1.1-capable CLI built from base `48395083`. The fixture installs the preview reader from a source containing only that archive and records its SHA-256. Use a fresh scratch directory. Keep `proof.json` and the stage logs, which record the comparison revisions, claims, attempt-admission results, reader identities and diagnostics, and exact candidate version. The [packed producer reuse proof](#packed-producer-reuse-package-proof) exercises named selection and cross-selection receipts in the package-only prepared Aspire host.

## External consumer profile

Pass `--consumer-profile /absolute/profile.json` to run a consumer you own. A profile supplies these fields:

```json
{
  "sourceDirectory": "/absolute/consumer-repository",
  "expectedCommit": "PINNED_COMMIT",
  "solutionPath": "Consumer.slnx",
  "testProjects": [],
  "expectedRequiredTestFragments": ["CriticalBehaviorTests"],
  "permittedSkipPatterns": {
    "KnownPlatformOnlyTest": "Requires unavailable native platform capability on this runner"
  },
  "diffBase": "PINNED_DIFF_BASE",
  "environment": {}
}
```

The source repository is read for identity/integrity and cloned into scratch. The original remains caller-owned. External profiles must provide a nonblank `expectedCommit`; the producer compares source HEAD with this explicit pin before cloning. The built-in fixture does not require this field. An explicit project list must contain the complete intended acceptance inventory; otherwise the solution determines it. `testProjects` is a scoped acceptance declaration, so it must list every intended test project for that profile; it does not silently claim full repository coverage. `.sln` and `.slnx` inputs are parsed before execution and must resolve to at least one test project. When `diffBase` is supplied, the consumer also requires 95/85 patch coverage with zero tolerance. Provide required test fragments so a successful exit cannot hide a missing critical suite; required fragments must be present in non-skipped, passing JUnit cases. Skips are rejected by default. External profiles may explicitly allow a skip only when `permittedSkipPatterns` contains a matching testcase attribute fragment and a nonempty rationale; those skips remain part of the declared profile scope. The checked-in fixture has no permitted skips. JUnit acceptance reads exactly one top-level `junit-*.xml` report per declared project, capped at 16 MiB per report, 64 MiB total and 100,000 testcases. Oversized evidence fails acceptance; it never silently drops tests. DTDs are prohibited, and retained testcase summaries omit output bodies and parent-document references to bound memory. For larger applications, compose separate Evidence obligations that together retain the full intended test inventory. These report bounds never waive the repository coverage gate or allow a missing required suite to pass. Resource-backed applications should compose explicit readiness probes through the [Aspire Evidence package](../../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/README.md); this tool does not infer or provision their databases. Keep secrets out of profile files and durable evidence.

If a Git command cannot confirm that its child process stopped, the installed-consumer journey fails
even during an optional source probe.

## Storage and lifetime

`--maximum-scratch-bytes` defaults to 2 GiB per producer and `--minimum-free-bytes` to 1 GiB. The native [workspace budget](../../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/README.md#owned-workspaces-and-command-budgets) checks before commands and during execution. Measurements are sampled, so a child can allocate between checks; this is not an operating-system disk quota. A budget failure stops the affected journey. Entry/depth limits also bound filesystem inspection.

Candidate JSON readers also enforce cumulative byte limits: 1 MiB for the consumer's `coverage-gate.json` and 16 MiB for the storage run's `.appsurface-coverage-run.json`. Missing, empty, linked, oversized or invalid JSON fails acceptance. These bounds apply before parsing and throughout reading, with cancellation checks; they do not trim evidence or relax coverage requirements.

`--scratch-parent` must already exist and defaults to the platform temporary directory. Each direct recipe producer owns a fresh random child. Cleanup removes only that child after checking its ownership and rejecting links. Durable `--output` must be fresh and outside scratch, and remains caller-owned. Cleanup failure makes the direct receipt unsuccessful; policy-backed EvidenceHost execution records an incomplete manifest when it can safely finish. Use trusted local workspaces; path checks do not provide an adversarial filesystem sandbox.

The direct runner executes selected producers sequentially. Built-in deadlines are 600 seconds for `packed-storage` and 1,800 seconds for `installed-consumer`; an optional `native-fan-in` producer has a 300-second deadline. After cancellation or a deadline, it allows up to 10 seconds for the running callback to join. It disposes producers in reverse registration order, with up to 10 seconds per disposal, then verifies the declared artifacts and their hashes. If producer or disposal work remains live past its allowance, the runner stops further disposal, artifact hashing, and receipt publication because live work could still mutate its artifacts. A completed cleanup failure is recorded and makes the receipt unsuccessful.

Within [`NativeValidationExecution`](NativeValidationExecution.cs), `ExecuteAsync` supervises the full lifetime and reverse-order disposal. Its private `ExecuteJourneyAsync` helper owns one producer's deadline, cancellation join, result checks and token-source cleanup. Only an actual unjoined callback notifies the supervisor to withhold disposal; a settled callback throwing the same exception type does not imply live work. After disposal, `BuildJourneyReceiptAsync` verifies the finalized artifacts and maps that journey into the receipt schema. Caller cancellation is still sampled when the aggregate receipt is finalized.

Each final artifact verification has its own 10-second deadline, independent of caller cancellation so an interrupted recipe can still finalize its receipt. The limit covers synchronous file opening as well as asynchronous reads. A verification failure or deadline marks that journey's artifacts invalid and prevents a passed receipt. A stalled read may settle later; its cancellation state remains owned until completion, and any late fault is observed. Verification only reads the finalized artifacts and cannot turn an invalid result into a pass. Use trusted local storage: this bounds the CLI's wait, not the operating system's lifetime for an uninterruptible filesystem operation.

If a producer or disposal join times out just before its work settles, the runner observes the settled task's original fault. The final artifact verifier also observes a task already settled when its wait fails. Fatal faults still propagate. Successful completion after the wait has timed out does not turn that timeout into a pass. The internal `JoinAsync` and `VerifyArtifactsAsync` wait seams let tests force this ordering without timing-dependent races; production always uses the actual bounded task waits.

## Direct receipt and exit status

The direct recipe writes `evidence-plan.json`, its declared journey artifacts under `artifacts/`, and `native-validation-receipt.json`; it does not write `evidence-manifest.json`. The plan describes the fixed package recipe but does not grant a claim. The version-1 receipt explicitly records `EvidenceHostClaim: "none"`, `EvidenceHostEligibility: "none"`, and `EvidenceHostProofProduced: false`. It is internally digest-checked; the receipt reader rejects inputs larger than 4 MiB, and each journey diagnostic is capped at 2,048 characters. The `native-fan-in` failure artifact keeps its existing 1,024-character diagnostic payload cap; the larger receipt field preserves that payload together with the fixed context prefix.

The internal `NativeValidationReceiptCodec` seals and verifies this format against the original selection plan. Receipt fields are:

| Fields | Meaning and constraints |
| --- | --- |
| `SchemaVersion`, `ReceiptType` | Exactly `1` and `appsurface-native-validation-receipt`. The reader requires every constructor member, exact PascalCase property names, null only for nullable constructor parameters, and no duplicate properties. Unknown versions or members are rejected. |
| `RunOutcome` | `passed`, `failed`, or `cancelled`, consistent with every selected journey, cleanup, and caller cancellation. |
| `ProfileId`, `PlanDigest`, `InputDigest` | Nonblank selected profile plus SHA-256 identities for the canonical plan and supplied package/settings. They describe recipe inputs, not authenticated provenance. |
| `Journeys` | One ordered row per declared producer: declared/satisfied assertions, declared slots, written artifacts, terminal outcome, bounded diagnostic, and nonnegative elapsed milliseconds. A pass requires every declared assertion and required slot. |
| `CleanupCompleted`, `CleanupDiagnostic`, `CallerCancellationRequested` | Final ownership/cancellation results. Successful cleanup has no diagnostic; failed cleanup prevents a passed run. |
| `EvidenceHostClaim`, `EvidenceHostEligibility`, `EvidenceHostProofProduced` | Always `none`, `none`, and `false`. Verification rejects authority-bearing values. |
| `ReceiptDigest` | SHA-256 of canonical receipt JSON with this field empty. Verification also checks the original plan and declaration identities. |

The exit code follows the finalized receipt: `passed` returns 0, `failed` returns 1, and `cancelled` returns 130. Exit zero requires every selected journey, declared assertion, required artifact, and cleanup to pass. Cancellation during a running recipe records a cancelled receipt after joined work and cleanup when possible; an interrupt after receipt finalization does not change that recorded outcome or its exit code. Cancellation during preflight can return 130 before receipt publication. Work that does not join is a failure: it returns 1 and prevents receipt publication, including when caller cancellation initiated the stop. This receipt is not accepted by `appsurface evidence verify` or the repository manifest gate; use the [policy-backed commands](#policy-backed-evidencehost-manifests-and-claims) for those claims.

## Policy-backed EvidenceHost manifests and claims

For policy-backed execution, the output contains `evidence-plan.json`, `evidence-manifest.json` and bounded declared artifacts beneath `artifacts/PRODUCER/`. The manifest includes artifact hashes, producer assertions, lifecycle timing and cleanup status. Verify it through [the native contracts](../../Evidence/ForgeTrust.AppSurface.Evidence.Contracts/README.md) or `appsurface evidence verify`. Verification detects internal inconsistency; obtain artifacts and trusted inputs through an appropriate CI channel because hashes are not independent attestation.

A verified `TargetedComplete` result or an explicitly selected `NoEvidenceRequired` profile returns exit zero. Missing prerequisites, failed assertions, incomplete output capture, timeouts and failed cleanup prevent success. Cancellation returns a nonzero exit. Each journey retains its scope: passing the fixture is not a replacement for the full solution or an external consumer's required gates.

## Verified native coverage fan-in

`--fan-in-request /absolute/trusted-request.json` adds a required producer using [native fan-in verification](../../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/README.md#verified-coverage-fan-in). Supply the trusted expected source commit/tree, SDK, Release/Debug configuration, workflow run and attempt, full solution project inventory, primary capture, exactly three native captures, composed reports and gate JSON. The request is trusted configuration, not an automatically authenticated attestation.

The verifier checks every input hash and recomputes composition. The independently required full-solution 95/85 aggregate gate and historical v1 patch gate retain the repository's 0.5-point tolerance, Codecov patch mode and nonempty, nondecreasing measurable patch denominators. Native-only points cannot be discarded. Restored or historical reports cannot be relabeled as current evidence. This `--fan-in-request` option retains the historical schema-v1 compatibility contract. For the checked-in [build.yml native path](../../guides/coverage-fan-in.md#current-ci-path), the repository validator selects v3 with `--native-coverage-contract-version 3` and pairs it with the full pinned event base and the selected current-attempt native captures. Keycloak coverage requires the three CLI captures and two ARM64 captures. The installed CLI acceptance and separate read-only verification must agree on the complete typed applicability and retained diff proof. The validator option defaults to v2 for compatibility callers; the installed CLI and Dogfood defaults and historical v1/v2 behavior also remain unchanged. V1, v2 and v3 captures cannot mix or be relabeled.

The packed-storage fixture writes its explicit retention policy with owner-only access: mode `0600` on Unix and a protected current-user ACL on Windows. This satisfies the existing [private storage contract](../../guides/coverage-storage.md); it does not relax policy-file access validation. Failure artifacts redact the owned workspace path and retain at most 16 KiB of UTF-8 bytes per captured output stream, keeping the most recent complete UTF-8 text. External consumer output remains withheld. A size cap is not general secret redaction: do not pass secrets to fixture commands, because other failure details can appear in CI logs. Installed CLI assembly identity is checked only beneath the installed tool path private `.store`; at least one candidate must exist and every matching assembly must match the package archive hash, so workspace decoys cannot mask a mismatch.

If the first merge leaves no current storage inventory, the packed-storage producer fails and attempts one read-only [storage status](../../guides/coverage-storage.md) probe in the same domain. The transcript retains the bounded output and whether it was truncated, or the probe's failure code. If any packed-storage command reports `cleanup_failed`, the journey keeps its failure diagnostic and preserves its [producer workspace](../../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/README.md#owned-workspaces-and-command-budgets) beneath `--scratch-parent`. Both the direct recipe receipt and the policy-backed manifest record `CleanupCompleted: false` with a cleanup diagnostic. Verify child settlement before removing retained scratch. If the packed prepared host fails its first run, `host-run.log` records the execution verdict, producer outcome, bounded [receipt reuse decision](../../Evidence/ForgeTrust.AppSurface.Evidence.Aspire/README.md), and the execution diagnostic when available.

The internal `PackedStorageProducer.WritePrivateRetentionPolicyAsync` seam writes that policy only inside freshly owned journey scratch, before maintenance reads it; it is not a consumer-policy repair API. The [native coverage regression](https://github.com/forge-trust/AppSurface/blob/main/Cli/ForgeTrust.AppSurface.Cli.Tests/CoverageArtifactFixturePolicyTests.cs) checks policy bytes, Unix permissions or Windows ownership and protected access rules, cancellation, and unrelated-file preservation. Its CLI test-project reference and friend access let the existing [native coverage selection](../../guides/coverage-fan-in.md) instrument the same implementation as the acceptance journey without changing filters or coverage policy.
