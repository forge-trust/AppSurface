# Ordinary public capture consumer

`PublicCaptureProbe.cs` is compiled outside the checkout against only the extracted pure-library DLL, under an
ordinary non-friend assembly name. See the [checkpoint](../../../docs/plans/issue-888-keycloak-identity-readiness.md#feasibility-results)
and [driver usage](../README.md#public-captureasync-from-the-extracted-payload). The fixture-generation project is
[preparation only](../public-capture-fixture-generator/README.md).

The [shared offline NuGet setup](../replay_environment.py) clears sources and fallback folders. After restore, the
driver checks the mounted assets file for zero sources, zero package libraries, and `/nuget` as the only package
folder. Build starts only after that check passes and the host cache mounted at `/nuget` is still empty.

Fixture protocol: `probe <variant-directory> <private-case-output> <scenario>`. Every output directory is fresh and
caller-owned. Success returns `0`, typed public rejection `20`, unexpected probe infrastructure failure `70`, and
bad arguments `64`. Results include safe typed fields and public stage events, canonical identities, snapshot
assertions, elapsed time and loaded assembly/direct-reference inventory. Raw public failure causes are deliberately
not recovered with reflection or private seams. Removing a dependency is assessed by the known one-file payload
change, passing positive control, typed `CaptureInvalid` and no committed snapshot; that diagnostic alone is not
a unique cause classification. A missing pure assembly is reported by an allowlisted top-level missing-file field.

The `signal-cancel` observer pauses only at public Capture/Started before acquisition until SIGTERM or the bounded
experiment timer cancels. Its result must confirm actual signal receipt. It is not a mid-copy cancellation test.
All snapshot and bound-input files stay in the case root until the driver confirms a stopped container state and an
empty stopped-process census for every owned container within the 30-second stop deadline. The
`stop-under-30-seconds` assertion uses the unrounded monotonic observation. The receipt's `shutdownSeconds`
field reports elapsed time rounded to six decimal places. Disposing the public plan intentionally preserves
the caller-owned snapshot. The driver verifies the exact bytes it published
for the active marker before each removal and again before clearing it. A changed marker halts further cleanup
and is retained. The receipt reports `cleaned` after both removals and the marker clear.
No product ownership/recovery helper or package publication is implemented here.
