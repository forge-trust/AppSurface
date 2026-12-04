# Issue #780 paired package selection study

The study compares the ordinary package selection for [PR #960](https://github.com/forge-trust/AppSurface/pull/960) with two exact path rules. The rules opt the authored CI evidence guide and its matching release entry out of `package-checks`. The docs export and release contract run independently. The package-index, mixed, fallback, and ordinary authored-doc cases test selection boundaries. The [frozen definition](definition.json) pins the two policies, source and tree identities, the ordinary and untimed run references, the runner build, the pair schedule, and the arm job contract. The byte-preserved [ordinary reference fixture](ordinary-reference.json) supports historical replay verification.

## Run and admission

The [study workflow](../../workflows/evidence-profile-study.yml) uses `workflow_dispatch` only. After it lands on the default branch, dispatch it from `main` or the reviewed pilot ref `codex/issue-780-paired-study`. The selected ref supplies the workflow definition and study orchestration. Use one complete attempt. Re-run all jobs to regenerate that attempt's warm seed, untimed probes, qualification, and samples.

Any change to the study workflow or its reusable arm and pair workflows requires full requalification in a fresh attempt. That attempt must regenerate the warm seed, all four untimed probes, qualification, and the full pair schedule in the frozen definition. The current schedule has 24 warm and 24 cold pairs. Keep every phase within the same run attempt. A different fixture, policy, runner image, producer or cache behavior also requires new qualification.

1. Before emitting any setup values, the seed job validates the frozen schedule and job-step contract and checks the [ordinary CI reference](ordinary-reference.json) against the definition's SHA-256, fixture, package run, and all three baseline plan digests. It then restores the locked validator and web install into an archive of the NuGet global packages and pnpm store. Use the same SHA-256-checked bytes in both warm arms. Start both cold arms with empty restore directories. The separate NuGet HTTP cache and the package producer's private consumer caches start empty in both states. All caches and outputs are runner-local. Evidence receipts are never reused.
2. Four untimed probes check the planned warm and cold execution paths. The baseline must reproduce package, coverage, and native plan digests and close the ordinary package obligations. The [observation writer](receipt.py) checks successful custody verification, the three package stages, and the baseline obligation IDs and proof roles and paths from the verified ordinary reference. Update that reference and its pinned identities together when qualifying a new ordinary fixture. These checks also run with optimized Python. The [qualifier](qualify.py) checks each candidate probe against the frozen candidate policy digest before releasing timed jobs. Candidate and baseline use the same pinned tool and producer source, with timing instrumentation applied to the checkout after the Git identity checks. Probe and timed receipts use the same checks for schema, run and fixture identity, cache seed, runner, zero resources, and arm toolchain. Both readers reject duplicate JSON keys before validating the observation. Probe receipts must include the qualification flag and omit phase durations. Timed receipts include the measured durations. A parity mismatch stops qualification before it writes a receipt or releases a timing matrix. The error names the failed check.
3. Successful qualification requires the independently verified replay receipt and then opens the scheduled pairs on separate runners. The definition must list `warm` then `cold`, plan at most 128 pairs per state, and require at least 20 admitted pairs per state within the planned count. It assigns opposite first arms to odd and even pairs. The current schedule runs baseline first for odd pairs and candidate first for even pairs. A failed or mismatched arm excludes the pair.


Keep the replay verifier's raw schema-v2 JSON beside the study definition as [untimed-replay-parity.json](untimed-replay-parity.json). Its `ordinaryReferenceSha256` must match the definition's ordinary reference pin. If the ordinary reference changes, verify it again and update both pins. The original schema-v1 receipt is accepted only with the exact archived pilot receipt and ordinary reference digests. The [replay runbook](../../../docs/plans/issue-780-untimed-replay.md) shows how to generate it. Update its SHA-256 and replay run and attempt pins together. Seed setup and matrix qualification verify the receipt's digest, successful parity result, exact attempts, fixture, runner, toolchain, and three plan digests. The receipt must use unambiguous JSON with unique keys and match the current replay workflow bytes. The first hosted replay also accepts the exact reviewed workflow revision that removed its pilot push trigger and event guard. Changes elsewhere in the replay workflow require a new verified receipt.

When the scheduling label or a step name, order, or condition changes in the [arm workflow](../../workflows/evidence-profile-study-arm.yml), update `jobSteps` in the [study definition](definition.json) in the same change. Set `runnerLabel` to the exact scalar `runs-on` value. Each `workflowSteps` entry has a step name and the exact YAML `if` expression, or `null` for an unconditional step. The [workflow contract test](../../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/PairedStudyArmWorkflowContractTests.cs) checks the label and the ordered step definitions. The [step parser](../../scripts/evidence_study_job_steps.py) derives which steps run for each restore state, arm, and timing mode. Review the parser and its tests when introducing a new condition.

The [repository build workflow](../../workflows/build.yml) runs the Python evidence tests, including the [SDK producer test](../../tests/evidence_profile_study_sdk_tests.py). That test invokes `arm.sh configure` with distinct tool versions and checks the SDK written to `GITHUB_OUTPUT`. It also verifies that an invalid schedule leaves that output empty. The [repository workflow contract tests](../../../Aspire/ForgeTrust.AppSurface.Aspire.Tests/RepositoryEvidenceWorkflowContractTests.cs) check that the workflow forwards the output to both arms.

After freezing the warm seed, the study runs the [timing contract check](verify-timing.sh) before allowing any probes. It uses an isolated copy of the pinned fixture checkout and runs the arm's Git change collection, candidate planning, evidence verification, and log capture. The receipt's timing parser must find all nine markers in that captured log. Run the same check locally with `bash .github/studies/issue-780/verify-timing.sh /path/to/pinned/checkout` with the frozen SDK on `PATH`. The checkout must contain the pinned head and its base history. The check uses separate build and restore directories and leaves the seed archive and original checkout untouched.

The [reporter](../../scripts/report_evidence_profile_study.py) reads the scheduling label, step inventory, replay receipt, and replay workflow at the requested study commit. It uses the same [replay validator](../../scripts/evidence_study_replay.py) as seed setup and qualification. Both replay files are limited to 64 KiB. Missing, stale, or oversized replay evidence stops reporting before the reporter collects samples or writes an output file. Keep the receipt and its definition pins together at the committed study revision.

The compatibility path applies to [run 46171759317, attempt 1](https://github.com/forge-trust/AppSurface/actions/runs/46171759317/attempts/1) at its exact workflow SHA. That attempt predates the committed replay receipt and the current definition fields. To reproduce its report, the reporter checks the SHA-256 digests of the archived definition, [quality review](pr-960-reviewed-quality.json), and [step inventory](pr-960-job-steps.json). Preserve those fixture bytes when updating rules for future studies.

The historical workflow retained qualification and timed sample artifacts for seven days after upload. Reproducing the report requires those hosted artifacts as well as the three committed fixtures. Save the report and any receipts needed for audit before the artifacts expire. [Historical qualification workflow](https://github.com/forge-trust/AppSurface/blob/747b30b762adc6b7b58f4c82e081c6b98a22049f/.github/workflows/evidence-profile-study.yml) · [Historical sample workflow](https://github.com/forge-trust/AppSurface/blob/747b30b762adc6b7b58f4c82e081c6b98a22049f/.github/workflows/evidence-profile-study-arm.yml)

The timed job boundary is the standalone package gate. Sibling coverage and native projections remain empty for the fixture. The independent docs export and release-contract results belong to selection quality. Each arm checks its package proof on the runner and retains a bounded study receipt. The ordinary terminal diagnostics archive has no downstream consumer for this fixture. Study occupancy includes the study checkout, restore-state setup, bounded receipt upload, and runner teardown. Use these measurements for the paired comparison under the study setup.

## Interpret the report

Phase measurements use a monotonic clock in the existing validator and host. Each timing marker identifies the validator operation and the phase it measured. The observation writer requires every expected marker exactly once before it sums the durations. The planner total includes plan writes and replanning during run and verification. The manifest total spans construction and canonical serialization/write. The zero-resource package fixture records zero startup. A separate disposable resource-backed host proof must exercise nonzero readiness and cleanup before promotion.

Generate that proof locally by setting `APPSURFACE_780_RESOURCE_PROOF_PATH` while running the existing resource integration test. The test writes the serialized receipt directly to that path and keeps the `APPSURFACE_780_RESOURCE_PROOF=` test-output line for local log use. The path is interpreted relative to the test process working directory when it is relative. Its parent directory must exist, and an existing file is replaced.

```sh
resource_proof=/tmp/issue-780-resource-proof.json
APPSURFACE_780_RESOURCE_PROOF_PATH="$resource_proof" \
  dotnet test examples/aspire-apphost.Tests/AspireAppHostExample.Tests.csproj \
    --filter "FullyQualifiedName~EvidenceReadinessMeasurementIntegrationTests.ResourceBackedHost_ReportsMonotonicStartupAndOwnedCleanupMeasurements"
```

The output file contains the exact schema-v1 JSON receipt without a log prefix or extra wrapper. The reporter requires the complete field set, successful readiness and cleanup, positive EvidenceHost measurements, and one producer run, HTTP request and resource disposal. Each elapsed tick count must match its recorded interval, and cleanup must start at or after readiness. The reporter accepts proof files up to 64 KiB. Pass the path through `--resource-proof` in the report command below.

Use the local reporting script with the exact workflow run ID, attempt, and full workflow commit SHA. The report takes nearest-rank p50 and p95 from the same admitted pairs used to sum runner occupancy. Failed arm verification excludes the affected pair. A non-finite individual duration or planner-plus-manifest total excludes that pair with the `sample-metric` reason. Reporting continues for the remaining pairs. Each state must have enough admitted pairs, candidate planner-plus-manifest p95 below 30 seconds, and candidate occupied runner minutes no more than 10% above baseline. Failed qualification or too few pairs yields `insufficient-evidence`. Missed risks, a missing or invalid resource proof, or an over-budget state block eligibility even when both states have enough admitted pairs.

A failed candidate evidence step excludes its pair. With enough admitted pairs in both states and the other checks satisfied, a single candidate evidence-step failure still permits the `eligible-for-maintainer-review` verdict. Two or more candidate evidence-step failures across the attempt block that verdict. Candidate adoption in ordinary CI requires separate maintainer approval.

Run the report from the repository root after the workflow attempt reaches a terminal state. Authenticate `gh` with read access to the run and artifacts.

```sh
python3 .github/scripts/report_evidence_profile_study.py \
  --run 46171759317 --attempt 1 \
  --workflow-sha 747b30b762adc6b7b58f4c82e081c6b98a22049f \
  --output /tmp/issue-780-report.json \
  --retained-dir /tmp/issue-780-observations \
  --resource-proof "$resource_proof"
```

Use fresh output paths. You can collect cost and selection results without the separate receipt. Eligibility requires the reporter to validate the receipt supplied through `--resource-proof`. The historical qualification flag is retained in the report for audit. If qualification fails, `reasonCounts` records both `qualification-invalid` and the specific reason. A definition digest mismatch and a missing or ambiguous qualification artifact have distinct reasons.

## First study result

Attempt 1 admitted all 24 warm and all 24 cold pairs. Both untimed baseline probes matched PR #960's package plan and completed its three package obligations. The study qualified for maintainer review. [Exact hosted attempt](https://github.com/forge-trust/AppSurface/actions/runs/46171759317/attempts/1)

| Restore state | Pairs | Baseline runner minutes | Candidate runner minutes | Matched change | Candidate planner + manifest p95 |
| --- | ---: | ---: | ---: | ---: | ---: |
| Warm | 24 | 229.13 | 19.02 | −91.70% | 597.67 ms |
| Cold | 24 | 237.50 | 17.23 | −92.74% | 594.16 ms |

The five reviewed cases had zero missed risks out of 11 for both policies. Unnecessary package selections went from one of four to zero of three. The strict docs export reproduced `RWEXPORT004` for the two broken internal links on the historical source tree. The fixed source passed docs export and the release contract in ordinary CI. [Regression job](https://github.com/forge-trust/AppSurface/actions/runs/46166882315/job/141046375492) · [Fixed docs export](https://github.com/forge-trust/AppSurface/actions/runs/46167211798/job/141047376078) · [Release contract](https://github.com/forge-trust/AppSurface/actions/runs/46167211768/job/141047303258)

The separate [resource integration test](../../../examples/aspire-apphost.Tests/EvidenceReadinessMeasurementIntegrationTests.cs) verified 34.96 ms from creation to HTTP readiness and 1.32 ms from cleanup start to settlement with one disposal.
