# Untimed EvidenceHost package replay

[Issue #780](https://github.com/forge-trust/AppSurface/issues/780) uses the ordinary CI reference from [PR #960](https://github.com/forge-trust/AppSurface/pull/960). The [replay workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/evidence-profile-replay.yml) checks out that exact fixture, feeds the original PR base and head to the existing validator, and runs the package job on a GitHub-hosted runner. It also rederives the coverage and native plans to confirm that both select zero producers.

The package job preserves the action versions, restore, package prerequisites, validation and artifact upload from the [ordinary package gate](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/package-gate.yml). Its differences are the pinned checkout and explicit PR input, followed by a separate receipt upload. The replay does not publish packages or affect PR required checks.

The workflow uses `workflow_dispatch` only. After it lands on the default branch, dispatch it from the default branch or a reviewed ref. The dispatch ref selects the workflow definition while the package job checks out the pinned PR #960 fixture. Use the exact replay run and attempt when collecting artifacts. A successful job provides a replay observation. The verifier must independently match that observation to the ordinary reference before it establishes parity. Keep timing admission closed while any identity, environment, plan, job, step or proof requirement differs.

Any replay workflow change requires a fresh dispatched attempt and verification against its exact workflow commit. Changes to the ordinary package gate, runner image, SDK, actions, cache behavior or evidence producer also require a matching ordinary reference before the new replay can establish parity.

## Retain and verify the ordinary reference

The repository copy at `.github/studies/issue-780/ordinary-reference.json` preserves the historical source file byte-for-byte. It is 39,049 bytes, below the verifier's 256 KiB reference limit, and its SHA-256 is `ef83f594244f3b02a757ef67d908f91abb60b2c727a7e6910503145009f3e0be`.

The fixture contains bounded public CI metadata for the coverage, package and native workflows, including run, job and step identities, conclusions, runner image and toolchain details, commit and digest identities, and proof-file names, sizes and hashes. It contains no raw logs, artifact contents, environment values, credentials or personal data. Keep the checked-in bytes unchanged because historical reports verify this digest.

## Verify an exact replay attempt

Run the repository verifier from the checkout that contains it. It uses Python 3 and the authenticated GitHub CLI. The report destination must be new so retries preserve earlier results. This command verifies indexed run 46169069579, attempt 1, against workflow commit `235e8d8c26e2ab5099b3a26d2c2caeffe2538144` and the checked-in reference.

```sh
report_path="/tmp/issue-780-replay-46169069579-$(date -u +%Y%m%dT%H%M%SZ).json"
python3 .github/scripts/verify_evidence_profile_replay.py \
  --ordinary-reference .github/studies/issue-780/ordinary-reference.json \
  --ordinary-sha256 ef83f594244f3b02a757ef67d908f91abb60b2c727a7e6910503145009f3e0be \
  --run 46169069579 --attempt 1 \
  --workflow-sha 235e8d8c26e2ab5099b3a26d2c2caeffe2538144 \
  --report "$report_path"
```

`--ordinary-pr` is the expected pull request number in the digest-pinned ordinary reference. It must be positive and defaults to `960` for the pilot. For another package-only fixture, supply its qualified ordinary reference, SHA-256, and PR number together. Update the [replay workflow's fixture pins](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/evidence-profile-replay.yml) for that reference and verify the resulting run at its exact workflow SHA. A PR number mismatch stops verification before the verifier requests CI evidence. The verifier accepts JSON archive members up to 256 KiB each after decompression.

The verifier writes a schema-v2 report. After validating the ordinary reference bytes, it records their `ordinaryReferenceSha256` in the report. The study requires that digest to match its frozen definition before releasing the timing matrix. The archived schema-v1 report remains valid for the exact pilot receipt and reference digests. Re-running the command above produces a schema-v2 report for the same historical attempt.

The verifier checks exact provider attempt and archive identities, the deploy revision, the original and replay runner image, effective SDK and tooling, pnpm cache observation, selected steps, scoped plans, package manifest and declared proof bytes. It checks the ordinary package job's labels, conclusion, and ordered step names and outcomes against GitHub before comparing the replay to the qualified reference. It reads the retained ordinary package archive and checks the manifest digest and each proof file's recorded length and SHA-256 against the reference. It compares proof roles and paths across the ordinary and replay runs. Both runs must record successful `gate`, `verify`, and `verify-packages` stages in that order. The [timed observation writer](https://github.com/forge-trust/AppSurface/blob/main/.github/studies/issue-780/receipt.py) applies the same stage sequence to the baseline arm. Fresh executions can have different generated package versions, manifest digests and artifact hashes. Each run's archive and proof bytes must still verify against its own retained evidence.

Exit status zero means this untimed replay matched the qualified reference. Exit status one records a mismatch or missing evidence and leaves parity unverified. The report always records zero admitted timing samples. A replay that needs a different image, checkout identity, or restored cache state must qualify a matching ordinary reference before its observation can establish parity. Ordinary-run logs and archives must still be available to independently verify the report.

[Shared evidence policy and validation](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#shared-policy-and-ci)
