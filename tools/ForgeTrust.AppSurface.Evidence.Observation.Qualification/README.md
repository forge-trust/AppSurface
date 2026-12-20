# Empty Observation worker qualification

This nonpackable executable is the N01–N03 baseline used by the [Linux qualification runner](native/README.md). It accepts only the `EvidencePrivateQualification=None` build selection. The [supervision library](../../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/README.md) starts it as an isolated worker.

The supervisor and worker roles each take one launcher-supplied input. The runner's fixed procedures own the request, runtime image, native identities, and control socket. Help is available without running either role:

```text
dotnet ForgeTrust.AppSurface.Evidence.Observation.Qualification.dll evidence supervise --help
dotnet ForgeTrust.AppSurface.Evidence.Observation.Qualification.dll evidence worker --help
```

The worker authenticates the supervisor, resolves the bound policy and diff again, allocates the output slot, settles owned work, and writes an informational result. The supervisor verifies the retained bytes after worker exit and joins before reporting the result. Other build selections are rejected; neither a command-line flag nor a serialized record can enroll a verifier.

The executable has no NuGet package and uses the public manifest contract and builder. Observation remains informational when execution succeeds. The [repository evidence policy](https://github.com/forge-trust/AppSurface/blob/main/.github/evidence.policy.json) selects the solution and patch coverage gates independently, while the public CLI and Aspire SDK retain their existing entrypoints.

The [native harness](native/README.md) publishes its [N03 peer broker](native/procedures/helpers/peer/NativePeerBroker.csproj) separately. The qualifier excludes the harness from its default build inputs so the broker cannot become a second entrypoint.

Portable tests exercise parsing, input checks, ownership decisions, and output verification. Native qualification requires the hosted Linux runner, which observes the actual process lifecycle under systemd. A portable pass or an archived result for a different commit cannot establish current native qualification.
