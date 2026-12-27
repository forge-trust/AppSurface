using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Npgsql;
using NpgsqlTypes;

/// <summary>Checks the authenticated fixture identity against the private application mapping.</summary>
internal static class MixedResourceSubjectProof
{
    private const string PasswordPath = "/proof/database/password";
    private const string ExpectedAppId = "mixed-resource-app-user";
    private const int MaximumPasswordBytes = 4096;
    private static readonly Encoding PasswordEncoding = new UTF8Encoding(false, true);

    /// <summary>Looks up the validated ticket identity using the fixture's reader-only socket connection.</summary>
    internal static Task<bool> MatchesAsync(AuthenticateResult ticket, CancellationToken cancellationToken) =>
        MatchesAsync(ticket, ReadApplicationIdAsync, ReadExpectedApplicationIdAsync, cancellationToken);

    /// <summary>Runs the same fail-closed check with an isolated lookup for verification.</summary>
    internal static async Task<bool> MatchesAsync(
        AuthenticateResult ticket,
        Func<string, string, CancellationToken, Task<string?>> lookup,
        CancellationToken cancellationToken) =>
        await MatchesAsync(ticket, lookup, static _ => Task.FromResult(ExpectedAppId), cancellationToken);

    private static async Task<bool> MatchesAsync(
        AuthenticateResult ticket,
        Func<string, string, CancellationToken, Task<string?>> lookup,
        Func<CancellationToken, Task<string>> expectedApplicationId,
        CancellationToken cancellationToken)
    {
        var properties = ticket.Properties;
        if (!ticket.Succeeded || properties is null
            || !properties.Items.TryGetValue("supervised.validated-issuer", out var issuer)
            || string.IsNullOrWhiteSpace(issuer)
            || !properties.Items.TryGetValue("supervised.validated-subject", out var subject)
            || string.IsNullOrWhiteSpace(subject))
            return false;

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            deadline.Token.ThrowIfCancellationRequested();
            var expected = await expectedApplicationId(deadline.Token);
            if (string.IsNullOrWhiteSpace(expected) || expected.Length > 1024) return false;
            var appId = await lookup(issuer, subject, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return string.Equals(appId, expected, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            // File, database, cancellation, and unexpected failures all deny the proof.
            // Exception messages can contain credentials or server details.
            return false;
        }
    }

    private static async Task<string?> ReadApplicationIdAsync(string issuer, string subject, CancellationToken cancellationToken)
    {
        var password = await ReadPasswordAsync(cancellationToken);
        var databaseName = RequiredApplicationDatabase();
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = "/var/run/postgresql",
            Port = 5432,
            Database = databaseName,
            Username = "portal_reader",
            Password = password,
            Pooling = false,
            PersistSecurityInfo = false,
            IncludeErrorDetail = false,
            SslMode = SslMode.Disable,
            Timeout = 3,
            CommandTimeout = 3
        };

        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return await ReadApplicationIdAsync(connection, issuer, subject, cancellationToken);
    }

    private static async Task<string> ReadExpectedApplicationIdAsync(CancellationToken cancellationToken)
    {
        const string configurationPath = "/proof/public/config.json";
        await using var stream = new FileStream(
            configurationPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        var length = stream.Length;
        if (length is < 1 or > 64 * 1024) throw new InvalidDataException();
        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        if (await stream.ReadAsync(new byte[1], cancellationToken) != 0) throw new InvalidDataException();

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var configuration = JsonSerializer.Deserialize<MixedResourcePublicConfiguration>(bytes, options)
            ?? throw new InvalidDataException();
        var (issuer, _, keycloakPort, _, profile) = configuration.ReadIdentity();
        if (!SupervisedFixtureIdentity.IsLocalIssuer(issuer, keycloakPort, profile.Realm)
            && !SupervisedFixtureIdentity.IsPublicIssuer(issuer, profile))
            throw new InvalidDataException();
        return profile.ApplicationSubject ?? ExpectedAppId;
    }

    private static string RequiredApplicationDatabase()
    {
        var databaseName = Environment.GetEnvironmentVariable("PGDATABASE");
        if (string.IsNullOrWhiteSpace(databaseName)
            || string.Equals(databaseName, "postgres", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        return databaseName;
    }

    /// <summary>Reads exactly one mapping for the issuer and subject using exact text comparisons.</summary>
    internal static async Task<string?> ReadApplicationIdAsync(
        NpgsqlConnection connection, string issuer, string subject, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT app_id
            FROM public.app_subjects
            WHERE issuer COLLATE "C" = @issuer AND subject COLLATE "C" = @subject
            LIMIT 2
            """;
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 3 };
        command.Parameters.AddWithValue("issuer", NpgsqlDbType.Text, issuer);
        command.Parameters.AddWithValue("subject", NpgsqlDbType.Text, subject);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || await reader.IsDBNullAsync(0, cancellationToken))
            return null;

        var appId = reader.GetString(0);
        return await reader.ReadAsync(cancellationToken) ? null : appId;
    }

    private static async Task<string> ReadPasswordAsync(CancellationToken cancellationToken)
    {
        await using var file = new FileStream(
            PasswordPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        var bytes = new byte[MaximumPasswordBytes + 1];
        try
        {
            var count = 0;
            while (count < bytes.Length)
            {
                var read = await file.ReadAsync(bytes.AsMemory(count), cancellationToken);
                if (read == 0) break;
                count += read;
            }

            if (count is 0 or > MaximumPasswordBytes) throw new InvalidDataException();
            var password = PasswordEncoding.GetString(bytes, 0, count);
            if (password.EndsWith("\r\n", StringComparison.Ordinal)) password = password[..^2];
            else if (password.EndsWith('\n')) password = password[..^1];
            if (string.IsNullOrWhiteSpace(password) || password.IndexOfAny(['\r', '\n', '\0']) >= 0)
                throw new InvalidDataException();
            return password;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}

sealed class MixedResourcePublicConfiguration : SupervisedFixtureConfiguration
{
}
