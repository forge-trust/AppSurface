# Durable slice 4 reference workload

This is the first-success and conformance workload for the PostgreSQL Flow engine (slice 4). It proves atomic
Flow instance creation, transition step evaluation, external event delivery, timer expiry, child Work activity integration,
recovery invariants across 11 protocol boundaries, options reuse, RLS scope isolation, and operator release/disable safety.
The timer-winner boundary is certified by force-terminating a separate process after the database commit; the other
Flow boundaries use transaction rollback and fresh processor instances. The existing slice-3 workload separately
certifies child Work process loss after an effect permit.

> Slice 4 starts no background worker, polling loop, scheduler, hosted service, or automatic migration. The test harness manually
> drives each step and operation. Production activation remains slice 6.

## Success target and prerequisites

- At most 5 minutes warm with PostgreSQL ready; at most 10 minutes cold with Docker.
- .NET 10 SDK and either Docker or a dedicated PostgreSQL 16+ connection in `APPSURFACE_POSTGRES_TEST_CONNECTION`.
- Filtered test run executing `DurableSlice4ReferenceWorkloadTests`. A skipped or zero-test run is not success.

Historically, this workload also executes against
`postgres:17.5@sha256:aadf2c0696f5ef357aa7a68da995137f0cf17bad0bf6e1f17de06ae5c769b302` for preserved evidence.
Current default strict verification uses `postgres:16.16@sha256:8c56a5f8982cf54400049fdfa1887ac6c3894f9a3c2e1c96646a69a7b9751084`.
Use a disposable database. The workload exercises the forward-only Flow protocol introduced through `0003_flow_protocol`,
but the current provider schema must be applied through `0012_work_execution_policy.sql` and the compatible package
reader/writer floor is schema 12; child Work discovery remains the capability introduced by
`0009_work_contract_discovery.sql`. This workload does not exercise every later protocol fact and supplies no
destructive down migration. The current role recipe requires schema 12; older-schema runs must use the recipe matching
the historical package under test.

## Run the proof

From the repository root using .NET:

```bash
dotnet restore ForgeTrust.AppSurface.slnx --locked-mode
dotnet test \
  Durable/ForgeTrust.AppSurface.Durable.PostgreSql.Tests/ForgeTrust.AppSurface.Durable.PostgreSql.Tests.csproj \
  --configuration Release \
  --no-restore \
  --filter FullyQualifiedName~DurableSlice4ReferenceWorkloadTests \
  --logger "console;verbosity=normal"
```

From the repository root using the verification shell script with the `--flow` flag:

```bash
./Durable/verify-postgresql.sh --quick --flow
```

For strict CI verification across all PostgreSQL integration tests including Flow:

```bash
./Durable/verify-postgresql.sh --ci --flow
```

`APPSURFACE_POSTGRES_TEST_ALLOW_SKIP=true` is a local-only escape hatch and is rejected when `CI=true`.

## What the workload proves

1. **Schema Deployment**: Migration owner checks status, applies the current reviewed forward migrations (including `0001_work_shared.sql`, `0002_forced_rls.sql`, `0003_flow_protocol.sql`,
   `0009_work_contract_discovery.sql`, `0010_runtime_health_observation.sql`, `0011_runtime_heartbeat_retention.sql`, and `0012_work_execution_policy.sql`), reads `StoreId`,
   and explicitly initializes the runtime epoch.
2. **Atomic Flow Start**: `PostgreSqlDurableFlowClient` commits each Flow start atomically in its own short transaction. Slice 4 exposes no caller-owned Flow transaction API. Re-using `start_idempotency_key` with identical payload returns `Duplicate`; divergent definition or a new start identity targeting an existing Flow instance returns `ASDUR206`.
3. **Step Evaluation & Determinism**: Step evaluation advances Flow state machine (`ready` -> `evaluating`) and verifies definition fingerprint SHA-256 against registered code.
4. **Child Work Activity Lifecycle**: Flow enqueues child activity Work item in `appsurface_durable.work` and enters `waiting_activity`. Work engine claims item, acquires effect permit, executes provider I/O, and commits terminal fact. Completion handler resolves `flow_wait` (`activity_completed`) and returns Flow to `ready`.
5. **External Event Delivery**: Incoming event delivers atomically via `flow_command`, resolves active wait (`event_won`), supersedes scheduled timer (`timer_won` lost), and updates state to `ready`. Exact command/event retries return `Duplicate`; divergent reuse returns `ASDUR207`.
6. **Timer Expiry**: Scheduled timer fires when `due_at <= clock_timestamp()`, resolves wait (`timer_won`), supersedes event wait, and updates state to `ready`.
7. **11 Recovery Boundaries** (boundary 9 is a forced child-process termination; the others are transactional/fresh-processor proofs):
   - Boundary 1 (Start pre-commit): Transaction rollback leaves no state; safe caller retry.
   - Boundary 2 (Start post-commit): `flow_instance` durable in `ready` state at revision 1.
   - Boundary 3 (Evaluation in-flight): Crash before child accept rolls back step transaction; state remains `ready`.
   - Boundary 4 (Child activity accepted): Work item durable in `dispatch`; Flow durable in `waiting_activity`.
   - Boundary 5 (Child activity permit acquired): Work effect permit committed; Flow remains in `waiting_activity`.
   - Boundary 6 (Child activity completed, Flow evaluation pending): Work completion committed (`activity_completed`); Flow state `ready` with result payload ready for next step evaluation.
   - Boundary 7 (Event delivery pre-commit): Rollback leaves `event_id` unconsumed and wait active.
   - Boundary 8 (Event delivered, Flow evaluation pending): Event command accepted (`event_won`), Flow state `ready` awaiting step evaluation.
   - Boundary 9 (Timer fired, Flow evaluation pending): Timer updated to `fired` (`timer_won`), Flow state `ready` awaiting step evaluation.
   - Boundary 10 (Flow suspended): Instance durable in `suspended` state with `suspended_from_state` preserved.
   - Boundary 11 (Flow terminal): Instance durable in `completed`, `faulted`, or `canceled` state; subsequent commands fail `already_terminal` / `ASDUR110`.
8. **Safety Suspension & Operator Release**: Non-restorable child activity failure or code mismatch causes safety suspension (`suspended`). Operator release command (`release`) validates authorized epoch, clears suspension, and restores state.
9. **Scope Disabling**: Disabling scope tombstones scope (`state = 'disabled'`) and suspends all non-terminal Flow instances in scope.

## Application sequence

The compiled reference workload requires:

1. Construct `PostgreSqlDurableRuntimeSchemaManager` with a migration-owner data source.
2. Call `GetStatusAsync`, `ApplyAsync` (applying current reviewed forward migrations through `0012_work_execution_policy.sql`; Slice 4 exercises Flow facts introduced through `0003_flow_protocol.sql`), and `InitializeRuntimeEpochAsync`; capture StoreId and active epoch.
3. Construct `PostgreSqlDurableWorkOptions` with `RuntimeEpoch` and `ExpectedStoreId`.
4. Construct `PostgreSqlDurableFlowClient` with the scoped data source, Flow registry, payload codec registry, and shared PostgreSQL options.
5. Invoke `IDurableFlowClient.StartAsync` or `IDurableFlowClient.RaiseEventAsync`. The manually driven Slice 4 processor discovers and evaluates steps through `PostgreSqlDurableFlowProcessor.DiscoverAsync` and `TryProcessAsync`; no public `ExecuteStepAsync` API exists.

## Failure interpretation

- Preflight/domain outcomes preserve caller transaction usability as specified by the [Flow protocol](flow-protocol-v1.md).
- `ASDUR200` means definition unavailable; `ASDUR201` means history/definition mismatch; `ASDUR203` means aggregate revision race lost; `ASDUR204` means duplicate event ID; `ASDUR206` means start conflict; `ASDUR207` means command or event identity conflict.
- `ASDUR400`-`ASDUR403` require deployment correction via schema manager, not runtime DDL.
- [`ASDUR119`](../troubleshooting/durable-diagnostics.md#asdur119) means PostgreSQL worker activation could not snapshot its custom Work registry; correct
  `RegisteredContracts` and restart the host.

See the [`diagnostics catalog`](../troubleshooting/durable-diagnostics.md),
[`Flow protocol`](flow-protocol-v1.md), and [`slice 4 reconstruction ledger`](slice4-reconstruction.md).

## Slice 6 comparison gate

Slice 6 must run this workload through hosted activation with identical safety evidence and fewer manual steps. If that path is not materially simpler or safer than established workflow alternatives, pause for an explicit go/no-go decision before publication or further scope expansion.
