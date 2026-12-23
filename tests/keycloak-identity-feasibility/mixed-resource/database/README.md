# Mixed-resource database payload

`Database.csproj` builds the finite `Database.dll` workload for the mixed-resource proof. The graph launches it twice with no arguments. Both launches read the private, bounded JSON file `/proof/private/input.json`, whose `DatabasePassword` and `ReaderPassword` fields contain synthetic credentials. The reader password must be an even-length hexadecimal string of 32 to 128 characters. No credential is supplied through an argument or environment variable.

The workload connects as `postgres` to the test-owned PostgreSQL instance at `/var/run/postgresql`, port 5432, database `postgres`, with pooling disabled. `FIXTURE_STEP=migrate` creates `public.app_subjects` and the `fixture_reader` login in one transaction. The role has connection and schema usage permissions and SELECT access to the table. The migration checks for unexpected role privileges and refuses to proceed if they are present. PostgreSQL creates the SCRAM password from a transaction-local parameter. The session suppresses parameter logging and error context before setting that parameter. This proof assumes a dedicated PostgreSQL instance using the standard server logging configuration, with no external instrumentation recording secrets.

`FIXTURE_STEP=map` checks the successful seed receipt against the current public configuration and run ID. It inserts the issuer and subject with the fixed synthetic application ID `mixed-resource-app-user`, then verifies the stored value in the same transaction. The primary key uses exact `C` collation for the issuer and subject. A separate `UNIQUE (app_id)` constraint deliberately makes the fixture one-to-one. A conflict leaves the existing account untouched and fails the step. On restart and after recovery, `FIXTURE_STEP=verify-map` skips the insert and requires the original row. The [web payload](../web/README.md) reads this mapping with the separate reader credential.

The normal command and lock timeouts are bounded. `FIXTURE_STEP=fail` records SQLSTATE `22012` only after PostgreSQL reports the injected division by zero. `FIXTURE_STEP=timeout` marks the open transaction before a 15-second SQL sleep, allowing the [driver](../replay.py) to cancel a connected migration or observe the supervisor's three-second timeout. SIGTERM and SIGINT cancel the workload. Successful phases emit a JSON status and exit zero. Invalid input, SQL failure, or conflicting data exits 2. Cancellation exits 124. Diagnostics contain a stage and exception type only.

## Test cards

| Case | protects | fails_when | no_claim |
| --- | --- | --- | --- |
| Repeated migration | Atomic creation and reuse of the restricted login and table | The role gains elevated privileges or the migration cannot complete | Production database provisioning |
| Injected SQL error | The graph observes a failed finite workload | A failed migration reports success or starts dependent work | Database recovery after a host failure |
| SQL sleep | The supervisor can enforce its 3-second deadline | The command finishes before the deadline or survives shutdown | General query performance |
| Repeated mapping | Current seed identity is mapped idempotently | The receipt is stale, the issuer differs, or an existing mapping conflicts | General identity migration or ownership transfer |
