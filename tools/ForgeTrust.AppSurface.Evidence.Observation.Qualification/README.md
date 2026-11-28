# Empty Observation worker qualification

The [Linux qualification workflow](../../.github/workflows/issue779-checkpoint1-worker.yml) builds this nonpackable executable from the exact pull-request head. The [supervision library](../../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/README.md) starts the same executable as an isolated worker. The workflow retains bounded results for N01–N16 so reviewers can verify the worker lifecycle before integrating a coverage producer.

The supervisor and worker roles take one launcher-supplied input. The workflow's fixed procedures own the request, runtime image, native identities, and control socket. Help is available without running either role.

```text
dotnet ForgeTrust.AppSurface.Evidence.Observation.Qualification.dll evidence supervise --help
dotnet ForgeTrust.AppSurface.Evidence.Observation.Qualification.dll evidence worker --help
```

Only a selected, empty Targeted Observation profile can run. The worker resolves the bound policy and diff again after authenticating the supervisor. It allocates the output slot, settles owned work, and writes the informational result. The supervisor verifies the retained bytes after worker exit and joins before reporting the result. The ordinary build uses `EvidencePrivateQualification=None`. The fixed native failure controls use compile-selected images of the same project. Neither a command-line flag nor a serialized record can enroll a verifier.

The qualification executable has no NuGet package and uses the same public manifest contract and builder as the main tree. The private retained file adds a fixed `Mode` marker checked by exact canonical comparison. Observation stays informational even when execution succeeds. The [repository evidence policy](../../.github/evidence.policy.json) continues to select the existing solution and patch coverage gates independently. The public CLI and Aspire SDK keep their existing entrypoints.

Portable tests exercise the parser, data checks, ownership decisions, and output verification. Native qualification requires the hosted Linux workflow, which observes the actual process lifecycle under systemd. A portable pass or an archived result for a different commit cannot establish current native qualification.
