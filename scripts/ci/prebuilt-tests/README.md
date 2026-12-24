# Protected test pilot smoke

This fixture creates a standalone Git checkout with one Release VSTest project,
a locked flat package feed and four selected cases out of six. The managed
control is packaged before the checkout is committed. The native control and
the unsafe transitive `RUNPATH` control are compiled outside the checkout.
The source templates stay outside repository project discovery.

## Local run

Use a Linux ARM64 host with .NET 10, Python 3, Git, GCC and Docker access as a
non-root user. Pull the pinned SDK image before running. The controller runs on
the host and owns the Docker daemon; fixture containers receive no daemon socket.
On an ARM64 Mac, `create-fixture.sh` uses a pinned GCC container to create the
fixture. The protected gate still requires the Linux ARM64 worker proof.

The [native resolver test](https://github.com/forge-trust/AppSurface/blob/main/Cli/ForgeTrust.AppSurface.Cli.Tests/NativeDependencyResolverTests.cs)
checks the real ARM64 apphost and its libraries against the pinned image, then checks that a one-byte
change is rejected. After pulling the image below, run
`APPSURFACE_TEST_PINNED_ARM64_IMAGE=1 dotnet test Cli/ForgeTrust.AppSurface.Cli.Tests --filter FullyQualifiedName~PinnedArm64ImageResolvesApphost`.
The separate sandbox probe uses `APPSURFACE_TEST_PROTECTED_DOCKER=1`. Both report a skip by default.

With absolute paths to the candidate CLI and the installed preview.15 CLI, run
the following from the repository root. The root must be absent and its parent
must already exist.

```bash
docker pull --platform linux/arm64 mcr.microsoft.com/dotnet/sdk@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e
scripts/ci/prebuilt-tests/run.sh /absolute/fresh/pilot-root "$CANDIDATE_CLI" "$OLD_CLI"
```

To exercise a root already created by the fixture script, use
`scripts/ci/prebuilt-tests/exercise.sh /absolute/pilot-root "$CANDIDATE_CLI" "$OLD_CLI"`.
Each exercise needs fresh state and output directories, so use a newly created
fixture root for another attempt. The scripts retain the root and rejection
logs for inspection. The old executable is the `appsurface` tool installed from
`ForgeTrust.AppSurface.Cli` version `0.2.0-preview.15`.

The [host-side observer](https://github.com/forge-trust/AppSurface/blob/main/scripts/ci/prebuilt-tests/observe-docker.sh) forwards calls to the real Docker executable.
It records only the project command names and checks the test flags. After teardown it reads
the synthetic markers from the completed phase before the controller removes scratch.
This instrumentation stays outside the packaged product. For a protected rehearsal, use
the [manual workflow](https://github.com/forge-trust/AppSurface/blob/main/.github/workflows/prebuilt-test-pilot.yml) from protected main.

The exercise checks the baseline gate, the four private case markers and unchanged
build outputs after execution. It clones the sealed source at the same path while
retaining the original record, pins, result and expected plan. The clone must pass
before the observer confirms a single changed native library. Both verification
and a new run must reject the substitution.

With the pristine files in place, the [handoff control](https://github.com/forge-trust/AppSurface/blob/main/scripts/ci/prebuilt-tests/handoff.py) starts a retry
and pauses its host observer after discovery. A second CLI process must fail to
acquire the same worker for the same output. The control interrupts only its own
child and checks teardown, absence of execution and rejection of the old gate.
Removing the controller directory from its original path must also block admission.
These destructive controls use disposable fixture files only.

The unsafe native control must produce `ASEVD223` at the native dependencies check.
The observer must record only restore and build, with no discovery, execution or case
markers. An earlier Docker or restore failure fails the exercise. The exercise also
checks old-reader compatibility and ordinary-policy rollback. The controller checks
the MSBuild observation for each phase. Stage timings are printed to the console.
The protected workflow must retain independent pins and use a reviewed controller
and protected revision.
The pull-request workflow is untrusted candidate smoke and cannot supply trusted
rollout proof.
