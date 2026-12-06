# Empty Observation worker qualification

The [Linux qualification workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/issue779-checkpoint1-worker.yml) builds this nonpackable executable from the exact Build workflow source commit. The [supervision library](../../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/README.md) starts the same executable as an isolated worker. The workflow retains bounded results for N01–N16 so reviewers can verify the worker lifecycle before integrating a coverage producer.

The supervisor and worker roles take one launcher-supplied input. The workflow's fixed procedures own the request, runtime image, native identities, and control socket. Help is available without running either role.

```text
dotnet ForgeTrust.AppSurface.Evidence.Observation.Qualification.dll evidence supervise --help
dotnet ForgeTrust.AppSurface.Evidence.Observation.Qualification.dll evidence worker --help
```

Only a selected, empty Targeted Observation profile can run. The worker resolves the bound policy and diff again after authenticating the supervisor. It allocates the output slot, settles owned work, and writes the informational result. The supervisor verifies the retained bytes after worker exit and joins before reporting the result. The ordinary build uses `EvidencePrivateQualification=None`. The fixed native failure controls use compile-selected images of the same project. Neither a command-line flag nor a serialized record can enroll a verifier.

The qualification executable has no NuGet package and uses the same public manifest contract and builder as the main tree. The private retained file adds a fixed `Mode` marker checked by exact canonical comparison. Observation stays informational even when execution succeeds. The [repository evidence policy](https://github.com/forge-trust/AppSurface/blob/main/.github/evidence.policy.json) continues to select the existing solution and patch coverage gates independently. The public CLI and Aspire SDK keep their existing entrypoints.

Portable tests exercise the parser, data checks, ownership decisions, and output verification. Native qualification requires the hosted Linux workflow, which observes the actual process lifecycle under systemd. A portable pass or an archived result for a different commit cannot establish current native qualification.

## Native coverage in Build

After the pristine `None` selector passes and its receipts are retained, the
[coverage replay](https://github.com/forge-trust/AppSurface/blob/main/.github/issue779-checkpoint1/observation-coverage.py) uses
the matching Coverlet version to measure fixed supervisor and worker types in
two separate runs of the same procedure. The supervisor probes begin after the
root platform guard. Worker control probes begin after the original peer and
descriptor checks. Each run has its own bound instrumented image and generation.
The worker writes its counters inside its existing
systemd-private temporary directory. A read-only kernel close notification gives
the CI observer a descriptor that survives temporary-directory cleanup. After the
fixture joins, the observer checks the writer PID and file ownership against the
recorded N01 worker, checks the counters, and passes the verified bytes back to
Coverlet. The original qualification receipts retain their original claims.

The [Build workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/build.yml) downloads the Cobertura
report from the same run attempt. The [solution coverage collector](../ForgeTrust.AppSurface.Evidence.Validation/README.md)
verifies the report hash and source identity and merges it into the solution
report before sealing the collection. The aggregate gate and the downstream
patch gate both use that primary report. The three existing platform capture
lanes still supply their normal patch inputs. A failed replay, missing report,
or mismatched source or run identity blocks a coverage-selected Build.
