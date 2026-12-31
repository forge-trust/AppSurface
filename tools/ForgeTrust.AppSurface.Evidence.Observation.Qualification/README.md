# Empty Observation worker qualification

The [Linux qualification runner](native/README.md) builds this nonpackable executable with fourteen fixed selections in [ObservationQualification.props](ObservationQualification.props). The default `EvidencePrivateQualification=None` runs N01–N03. Private builds N04 through N16 each exercise one protected broker, allocation, shutdown or owner lifecycle case in a separate Linux job. N04 checks [post-READY broker replacement](../../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/README.md#protected-broker-replacement). Only the `None` baseline supplies a coverage replay. The [supervision library](../../Evidence/ForgeTrust.AppSurface.Evidence.Supervision/README.md) starts it as an isolated worker.

The supervisor and worker roles each take one launcher-supplied input. The runner's fixed procedures own the request, runtime image, native identities, and control socket. Help is available without running either role:

```text
dotnet ForgeTrust.AppSurface.Evidence.Observation.Qualification.dll evidence supervise --help
dotnet ForgeTrust.AppSurface.Evidence.Observation.Qualification.dll evidence worker --help
```

The worker authenticates the supervisor, resolves the bound policy and diff again, allocates the output slot, settles owned work, and writes an informational result. The supervisor verifies the retained bytes after worker exit and joins before reporting the result. In N04, after real READY, the worker connects for STOP to a passive second test peer and rejects the changed PID before writing any request bytes. N05 and N06 prepare an occupied directory or a symlink before worker startup. N07 exchanges the output parent after descriptor sealing and before the worker receives READY. N08 and N09 send SIGINT to the worker at the exact pre-allocation and pre-activation phases, invoking its original cancellation handler. [N10–N12](native/procedures/slot/README.md#protected-worker-shutdown) exercise a pending start, a stalled callback and an output holder that outlives the worker leader. [N13–N15](native/procedures/slot/README.md#protected-owner-lifecycle) check that the worker stops when its owner exits or times out, including while a start is pending. [N16](native/procedures/slot/README.md#protected-accepted-work) holds an accepted request open while the worker sends STOP and WAIT. The build rejects other selections. No command-line flag or serialized record can enroll a verifier.

The N12 test fixture starts one copy of its own image after successful collection. Its fixed internal role only holds the inherited output handles and reports a PID. It takes no request, socket or path. The role is absent from ordinary builds. The supervisor and worker exit with zero on success and one on rejection. For N10 and N11 the job requires a rejected execution with the exact expected observations.

The executable has no NuGet package and uses the public manifest contract and builder. Observation remains informational when execution succeeds. The [repository evidence policy](https://github.com/forge-trust/AppSurface/blob/main/.github/evidence.policy.json) selects the solution and patch coverage gates independently, while the public CLI and Aspire SDK retain their existing entrypoints.

The [native harness](native/README.md) publishes its [N03 peer broker](native/procedures/helpers/peer/NativePeerBroker.csproj) separately. The qualifier excludes the harness from its default build inputs so the broker cannot become a second entrypoint.

Portable tests exercise parsing, input checks, ownership decisions, and output verification. Native qualification requires the hosted Linux runner, which observes the actual process lifecycle under systemd. A portable pass or an archived result for a different commit cannot establish current native qualification.
