using ForgeTrust.AppSurface.Testing;
using Npgsql;

/// <summary>Owns the finite PostgreSQL migration and identity mapping for the mixed fixture.</summary>
static class FixtureDatabase
{
    internal const string ApplicationId = "mixed-resource-app-user";
    private const int CommandTimeoutSeconds = 6;

    internal static async Task<NpgsqlConnection> ConnectAsync(
        string password, string databaseName, CancellationToken cancellationToken)
    {
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = "/var/run/postgresql",
            Port = 5432,
            Database = databaseName,
            Username = "postgres",
            Password = password,
            Pooling = false,
            Timeout = 5,
            CommandTimeout = CommandTimeoutSeconds,
            CancellationTimeout = 1000,
            IncludeErrorDetail = false,
            ApplicationName = "appsurface-mixed-database"
        };
        var connection = new NpgsqlConnection(settings.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Creates the table and restricted reader atomically, or injects a bounded failure.</summary>
    internal static async Task MigrateAsync(
        NpgsqlConnection connection, string readerPassword, string step, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // Suppress bind values and error context before passing the password to PostgreSQL.
        await ExecuteAsync(connection, transaction, """
            SET LOCAL log_parameter_max_length = 0;
            SET LOCAL log_parameter_max_length_on_error = 0;
            SET LOCAL log_statement = 'none';
            SET LOCAL log_min_duration_statement = -1;
            SET LOCAL log_min_duration_sample = -1;
            SET LOCAL log_min_error_statement = 'panic';
            SET LOCAL log_error_verbosity = 'terse';
            SET LOCAL password_encryption = 'scram-sha-256';
            SET LOCAL statement_timeout = '4s';
            SET LOCAL lock_timeout = '2s';
            SELECT pg_advisory_xact_lock(1007001);
            """, cancellationToken);

        if (step == "fail")
        {
            try { await ExecuteAsync(connection, transaction, "SELECT 1 / 0", cancellationToken); }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.DivisionByZero)
            {
                await File.WriteAllTextAsync(TestPathUtils.PathUnder("/proof", "state", "sql-failed"), error.SqlState, cancellationToken);
                throw;
            }
            throw new InvalidOperationException();
        }
        if (step == "timeout")
        {
            // Keep every SQL limit beyond the supervisor's 40-second deadline, even on an immediate release.
            await ExecuteAsync(connection, transaction, "SET LOCAL statement_timeout = '55s'", cancellationToken);
            await File.WriteAllTextAsync(TestPathUtils.PathUnder("/proof", "state", "sql-wait"), "connected", cancellationToken);
            await ExecuteAsync(connection, transaction, "SELECT pg_sleep(50)", cancellationToken, timeoutSeconds: 55);
            throw new TimeoutException();
        }

        await ExecuteAsync(connection, transaction, """
            CREATE TABLE IF NOT EXISTS public.app_subjects (
                issuer text COLLATE "C" NOT NULL,
                subject text COLLATE "C" NOT NULL,
                app_id text COLLATE "C" NOT NULL,
                PRIMARY KEY (issuer, subject),
                UNIQUE (app_id)
            );
            REVOKE CREATE ON SCHEMA public FROM PUBLIC;
            REVOKE ALL ON TABLE public.app_subjects FROM PUBLIC;
            """, cancellationToken);

        await using (var setPassword = new NpgsqlCommand(
            "SELECT set_config('fixture.reader_password', $1, true)", connection, transaction))
        {
            setPassword.Parameters.AddWithValue(readerPassword);
            await setPassword.ExecuteNonQueryAsync(cancellationToken);
        }

        await ExecuteAsync(connection, transaction, """
            DO $role$
            DECLARE
                reader_oid oid;
                database_name text := current_database();
            BEGIN
                EXECUTE format('REVOKE CREATE, TEMPORARY ON DATABASE %I FROM PUBLIC', database_name);

                SELECT oid INTO reader_oid FROM pg_roles WHERE rolname = 'portal_reader';
                IF reader_oid IS NOT NULL THEN
                    IF EXISTS (
                        SELECT 1 FROM pg_roles WHERE oid = reader_oid AND
                            (rolsuper OR rolcreatedb OR rolcreaterole OR rolinherit OR rolreplication
                             OR rolbypassrls OR NOT rolcanlogin)
                    ) OR EXISTS (
                        SELECT 1 FROM pg_auth_members WHERE member = reader_oid
                    ) OR EXISTS (
                        SELECT 1 FROM pg_shdepend WHERE refclassid = 'pg_authid'::regclass
                            AND refobjid = reader_oid AND deptype = 'o'
                    ) THEN
                        RAISE EXCEPTION 'Unsafe fixture reader role';
                    END IF;
                    EXECUTE format('ALTER ROLE %I PASSWORD %L', 'portal_reader',
                        current_setting('fixture.reader_password'));
                ELSE
                    EXECUTE format('CREATE ROLE %I LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE '
                        'NOINHERIT NOREPLICATION NOBYPASSRLS PASSWORD %L',
                        'portal_reader', current_setting('fixture.reader_password'));
                END IF;

                EXECUTE format('REVOKE ALL ON DATABASE %I FROM %I', database_name, 'portal_reader');
                EXECUTE format('GRANT CONNECT ON DATABASE %I TO %I', database_name, 'portal_reader');
            END $role$;
            REVOKE ALL ON TABLE public.app_subjects FROM portal_reader;
            GRANT USAGE ON SCHEMA public TO portal_reader;
            GRANT SELECT ON TABLE public.app_subjects TO portal_reader;
            DO $verify$
            BEGIN
                IF NOT has_table_privilege('portal_reader', 'public.app_subjects', 'SELECT')
                    OR has_table_privilege('portal_reader', 'public.app_subjects',
                        'INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER')
                    OR has_schema_privilege('portal_reader', 'public', 'CREATE')
                    OR has_database_privilege('portal_reader', current_database(), 'CREATE,TEMPORARY')
                THEN
                    RAISE EXCEPTION 'Unsafe fixture reader privileges';
                END IF;
            END $verify$;
            """, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Creates a mapping on first use. Restarts must find the original row without inserting it again.</summary>
    internal static async Task MapAsync(
        NpgsqlConnection connection, string issuer, string subject, string applicationId, bool requireExisting,
        bool failBeforeCommit, string runId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(applicationId) || applicationId.Length > 1024)
            throw new InvalidDataException();

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync(connection, transaction, """
            SET LOCAL statement_timeout = '4s';
            SET LOCAL lock_timeout = '2s';
            SET LOCAL log_parameter_max_length = 0;
            SET LOCAL log_parameter_max_length_on_error = 0;
            """, cancellationToken);

        if (!requireExisting)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO public.app_subjects (issuer, subject, app_id) VALUES ($1, $2, $3)
                ON CONFLICT DO NOTHING
                """, connection, transaction);
            insert.Parameters.AddWithValue(issuer);
            insert.Parameters.AddWithValue(subject);
            insert.Parameters.AddWithValue(applicationId);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var verify = new NpgsqlCommand("""
            SELECT app_id FROM public.app_subjects WHERE issuer = $1 AND subject = $2
            """, connection, transaction))
        {
            verify.Parameters.AddWithValue(issuer);
            verify.Parameters.AddWithValue(subject);
            if (await verify.ExecuteScalarAsync(cancellationToken) is not string actual || actual != applicationId)
                throw new InvalidDataException();
        }

        if (failBeforeCommit)
        {
            await ReplayState.WriteRunMarkerAsync("map-failed", runId, cancellationToken);
            throw new InvalidOperationException();
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken,
        int timeoutSeconds = CommandTimeoutSeconds)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = timeoutSeconds };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
