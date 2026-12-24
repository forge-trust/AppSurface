# Changelog

This changelog is the compact release ledger for AppSurface. The monorepo ships in unison, so each tagged version covers packages, CLI tooling, examples, and docs-facing behavior from this repository together.

## Reading guide

- `Unreleased` tracks the next coordinated version and points to the living release note.
- Versioned sections use the shape `## x.y.z - YYYY-MM-DD`.
- Every versioned section links to a matching narrative release note in [`releases/`](./releases/README.md).
- Breaking or behavior-changing updates must record migration guidance here and in the matching release note.

## Unreleased

- Narrative release note: [Upcoming release note](./releases/unreleased.md)
- Upgrade policy: [Pre-1.0 upgrade policy](./releases/upgrade-policy.md)
- Authoring workflow: [Release authoring checklist](./releases/release-authoring-checklist.md)

## 0.2.0-preview.16 - 2026-12-23

- Narrative release note: [v0.2.0-preview.16](./releases/v0.2.0-preview.16.md)
- Release manifest: `releases/v0.2.0-preview.16.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.16.evidence.json`
- [CVE-2026-142212](https://github.com/advisories/GHSA-r5w3-c3gf-w53h) affects the CLI bundled in earlier images. [Update the tool and rebuild those images](./releases/v0.2.0-preview.16.md#replace-the-bundled-cli) to pick up YamlDotNet 18.1.2.
- [Migration guidance](./releases/v0.2.0-preview.16.md#migration-guidance) covers the new defaults of two coverage test processes and Release builds for Evidence tests. Use `--parallelism 1` and `--configuration Debug`, respectively, to retain the earlier behavior.

## 0.2.0-preview.15 - 2026-11-24

- Narrative release note: [v0.2.0-preview.15](./releases/v0.2.0-preview.15.md)
- Release manifest: `releases/v0.2.0-preview.15.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.15.evidence.json`

## 0.2.0-preview.14 - 2026-10-15

- Narrative release note: [v0.2.0-preview.14](./releases/v0.2.0-preview.14.md)
- Release manifest: `releases/v0.2.0-preview.14.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.14.evidence.json`

## 0.2.0-preview.13 - 2026-10-04

- Narrative release note: [v0.2.0-preview.13](./releases/v0.2.0-preview.13.md)
- Release manifest: `releases/v0.2.0-preview.13.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.13.evidence.json`
- Carries forward the changes prepared for [preview.12](./releases/v0.2.0-preview.12.md), whose NuGet publication stopped before packages were pushed, and repairs native producer-inventory verification.
- Migration: `appsurface durable schema preflight` now requires `--role-pairs-file` and `--migration-owner-role`, including for single-pair stores; update existing invocations. See the [CLI contract](./Cli/ForgeTrust.AppSurface.Cli/README.md#durable-postgresql-schema-commands).

## 0.2.0-preview.12 - 2026-10-02

- Narrative release note: [v0.2.0-preview.12](./releases/v0.2.0-preview.12.md)
- Release manifest: `releases/v0.2.0-preview.12.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.12.evidence.json`
- Migration: `appsurface durable schema preflight` now requires `--role-pairs-file` and `--migration-owner-role`, including for single-pair stores; update existing invocations. See the [CLI contract](./Cli/ForgeTrust.AppSurface.Cli/README.md#durable-postgresql-schema-commands).

## 0.2.0-preview.11 - 2026-09-29

- Narrative release note: [v0.2.0-preview.11](./releases/v0.2.0-preview.11.md)
- Release manifest: `releases/v0.2.0-preview.11.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.11.evidence.json`

## 0.2.0-preview.10 - 2026-09-28

- Narrative release note: [v0.2.0-preview.10](./releases/v0.2.0-preview.10.md)
- Release manifest: `releases/v0.2.0-preview.10.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.10.evidence.json`

## 0.2.0-preview.9 - 2026-09-27

- Narrative release note: [v0.2.0-preview.9](./releases/v0.2.0-preview.9.md)
- Release manifest: `releases/v0.2.0-preview.9.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.9.evidence.json`

## 0.2.0-preview.8 - 2026-08-22

- Narrative release note: [v0.2.0-preview.8](./releases/v0.2.0-preview.8.md)
- Release manifest: `releases/v0.2.0-preview.8.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.8.evidence.json`

## 0.2.0-preview.7 - 2026-08-15

- Narrative release note: [v0.2.0-preview.7](./releases/v0.2.0-preview.7.md)
- Release manifest: `releases/v0.2.0-preview.7.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.7.evidence.json`

## 0.2.0-preview.6 - 2026-08-11

- Narrative release note: [v0.2.0-preview.6](./releases/v0.2.0-preview.6.md)
- Release manifest: `releases/v0.2.0-preview.6.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.6.evidence.json`

## 0.2.0-preview.5 - 2026-07-31

- Narrative release note: [v0.2.0-preview.5](./releases/v0.2.0-preview.5.md)
- Release manifest: `releases/v0.2.0-preview.5.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.5.evidence.json`

## 0.2.0-preview.4 - 2026-07-18

- Narrative release note: [v0.2.0-preview.4](./releases/v0.2.0-preview.4.md)
- Release manifest: `releases/v0.2.0-preview.4.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.4.evidence.json`

## 0.2.0-preview.3 - 2026-07-17

- Narrative release note: [v0.2.0-preview.3](./releases/v0.2.0-preview.3.md)
- Release manifest: `releases/v0.2.0-preview.3.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.3.evidence.json`

## 0.2.0-preview.2 - 2026-07-02

- Narrative release note: [v0.2.0-preview.2](./releases/v0.2.0-preview.2.md)
- Release manifest: `releases/v0.2.0-preview.2.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.2.evidence.json`

## 0.2.0-preview.1 - 2026-06-28

- Narrative release note: [v0.2.0-preview.1](./releases/v0.2.0-preview.1.md)
- Release manifest: `releases/v0.2.0-preview.1.release.json`
- Release evidence bundle: `releases/v0.2.0-preview.1.evidence.json`

## 0.1.0 - 2026-06-27

- Narrative release note: [v0.1.0](./releases/v0.1.0.md)
- Release manifest: `releases/v0.1.0.release.json`
- Release evidence bundle: `releases/v0.1.0.evidence.json`
- Release-candidate history:
  - `0.1.0-rc.1` - 2026-05-29
  - `0.1.0-rc.2` - 2026-06-03
  - `0.1.0-rc.3` - 2026-06-08
  - `0.1.0-rc.4` - 2026-06-16
