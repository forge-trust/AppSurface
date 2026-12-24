# AGENTS.md

In a [prepared Codex Cloud environment](https://github.com/forge-trust/AppSurface/blob/main/.github/codex-cloud.md#start-a-task),
use the isolated checkout provided for the task. Create another worktree only when requested.
Run `source "${APPSURFACE_HOME:-$HOME/.local/share/appsurface}/env.sh"` in each new Bash shell.
Check `$APPSURFACE_PROFILE` before using Web or Aspire tooling, which requires Full.
If the Start skill is unavailable, follow “Start a task” in the linked guide. When the sandbox adds
`/workspace/.git`, apply the guide's `TMPDIR` override only to the Core test host.

## Modification Guidelines

These guidelines apply to all changes made in this repository.

### Documentation

- Fully document all API surface areas affected by a change, including both external and internal APIs.
- Treat documentation as part of the feature, not as optional follow-up work.
- Include reference content that explains the API shape, behavior, defaults, constraints, and expected usage.
- Include decision content that explains why an API exists, when it should be used, and when a different approach is the better choice.
- Include pitfall content that calls out sharp edges, ordering requirements, surprising behavior, and common mistakes.
- Update package-level and repository-level documentation when a change affects discoverability or adoption, not just inline XML comments.
- Link named concepts to their canonical documentation instead of only mentioning them. When prose names a package, guide, example, workflow, policy, diagnostic family, CLI command, or cross-package concept, add a nearby link to the best start-here or reference page unless the same paragraph already defines it completely.
- Prefer a small set of useful cross-links over scattered repeats. Link the first meaningful mention in a section, and link again only when the reader is likely to need the destination without scrolling back.

### Filesystem paths

- Use the shared path utility whenever it provides the operation. For every new or changed path built beneath a known root, use `PathUtils.PathUnder` in framework code and `TestPathUtils.PathUnder` in test fixtures and assertions. This includes literal children, generated filenames, and expected paths.
- Review direct `Path.Combine`, `Path.Join`, two-argument `Path.GetFullPath`, and hand-built path strings against that rule. Use `System.IO.Path` directly for operations the utilities do not cover, such as extracting a filename. See the [filesystem path policy](./CONTRIBUTING.md#filesystem-paths).

### Command-line tools

- Build first-party CLIs, including executables under `tools/`, on `ForgeTrust.AppSurface.Console` with named commands and typed options. Do not parse `args` by hand. See the [command-line tool policy](./CONTRIBUTING.md#command-line-tools).

### Tests

- Aim for nearly 100% branch verification coverage, especially in changed code and critical execution paths.
- Test both success paths and failure or edge-case branches.
- Test behavior through public APIs and internal APIs that are intentionally exposed for testing.
- Do not use reflection in tests to access private members.
- If code is difficult to verify without reflection, improve the design or add an appropriate test seam instead of breaking encapsulation.
- Add regression tests for bug fixes.
- During ordinary iteration, build the affected projects and run focused tests using the existing worktree build outputs and shared developer caches. Follow [local verification](./CONTRIBUTING.md#local-verification) for final proof and output retention.
- Run the repository-selected final evidence after the last relevant edit. Use `task evidence` to execute the selected checks or confirm that the worktree’s prior verified pass still matches. Use a fresh proof output only when running a command that requires one. See the [validation tool reference](./tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#local-development).

### Code Quality

- Run code formatting before pushing changes.
- Follow the repository `.editorconfig` and established formatting conventions rather than personal preferences.
- Resolve all compiler, analyzer, and documentation warnings introduced by a change before pushing.
- Prefer changes that reduce existing warnings in touched areas instead of working around them or suppressing them without strong justification.
- Follow current C# and .NET best practices so code is clear, idiomatic, and maintainable.
