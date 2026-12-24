using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Testing;

// A finite, container-owned workload. Its inputs are mounted files and its mode is supplied by Aspire.
var stage = "configuration";
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
{
    signal.Cancel = true;
    stop.Cancel();
});
using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, signal =>
{
    signal.Cancel = true;
    stop.Cancel();
});

try
{
    var step = Environment.GetEnvironmentVariable("FIXTURE_STEP");
    if (step is not ("migrate" or "fail" or "timeout" or "map" or "verify-map" or "map-failure"))
        throw new InvalidDataException();

    var databaseName = Environment.GetEnvironmentVariable("PGDATABASE");
    if (string.IsNullOrWhiteSpace(databaseName)
        || string.Equals(databaseName, "postgres", StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException();

    var input = await FixtureFiles.ReadAsync<DatabaseInput>(
        TestPathUtils.PathUnder("/proof", "private", "input.json"), stop.Token);
    if (string.IsNullOrWhiteSpace(input.DatabasePassword)
        || input.ReaderPassword is not { Length: >= 32 and <= 128 } readerPassword
        || readerPassword.Length % 2 != 0 || !readerPassword.All(Uri.IsHexDigit))
        throw new InvalidDataException();

    var config = await FixtureFiles.ReadAsync<PublicConfiguration>(
        TestPathUtils.PathUnder("/proof", "public", "config.json"), stop.Token);
    var (issuer, runId, keycloakPort, _, profile) = config.ReadIdentity();
    if (!IsSupportedIssuer(issuer, keycloakPort, profile))
        throw new InvalidDataException();

    stage = "connect";
    await using var connection = await FixtureDatabase.ConnectAsync(input.DatabasePassword, databaseName, stop.Token);
    if (step is "map" or "verify-map" or "map-failure")
    {
        stage = "seed-receipt";
        var seed = await FixtureFiles.ReadAsync<SeedReceipt>(
            TestPathUtils.PathUnder("/proof", "state", "seed-result.json"), stop.Token);
        if (!seed.CreatedOrPreserved || seed.Code != "Seeded" || seed.ExpectedRunId != runId
            || seed.Issuer != issuer || seed.Username != SupervisedFixtureIdentity.Username
            || seed.ClientId != profile.ClientId || seed.Realm != profile.Realm
            || seed.ExpectedAppSubject != profile.ApplicationSubject
            || string.IsNullOrWhiteSpace(seed.ExpectedSubject) || seed.ExpectedSubject.Length > 1024)
            throw new InvalidDataException();

        stage = step;
        await FixtureDatabase.MapAsync(connection, issuer, seed.ExpectedSubject,
            seed.ExpectedAppSubject ?? FixtureDatabase.ApplicationId, step == "verify-map",
            step == "map-failure", runId, stop.Token);
        await ReplayState.WriteRunMarkerAsync("mapping-completed", runId, stop.Token);
        stage = "seed-read-checkpoint";
        await ReplayState.WaitForReleaseAsync("seed-read.release", stop.Token);
    }
    else
    {
        await ReplayState.WriteRunMarkerAsync("migration-entered", runId, stop.Token);
        stage = "worker-read-checkpoint";
        await ReplayState.WaitForReleaseAsync("worker-read.release", stop.Token);

        stage = step == "migrate" ? "migrate" : "migration-" + step;
        await FixtureDatabase.MigrateAsync(connection, readerPassword, step, stop.Token);
        await ReplayState.WriteRunMarkerAsync("migration-completed", runId, stop.Token);
    }

    Console.WriteLine(JsonSerializer.Serialize(new { status = "completed", stage }));
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { status = "cancelled", stage }));
    return 124;
}
catch (Exception error)
{
    // Exception messages and SQL details can contain connection or server information.
    Console.Error.WriteLine(JsonSerializer.Serialize(new { status = "failed", stage, errorType = error.GetType().Name }));
    return 2;
}

static bool IsSupportedIssuer(string issuer, int keycloakPort, SupervisedFixtureProfile profile) =>
    SupervisedFixtureIdentity.IsLocalIssuer(issuer, keycloakPort, profile.Realm)
    || SupervisedFixtureIdentity.IsPublicIssuer(issuer, profile);

sealed class DatabaseInput
{
    public string? DatabasePassword { get; init; }
    public string? ReaderPassword { get; init; }
}

sealed class PublicConfiguration : SupervisedFixtureConfiguration
{
}

/// <summary>Reads bounded fixture files without exposing their contents in diagnostics.</summary>
static class FixtureFiles
{
    private const int MaximumBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    internal static async Task<T> ReadAsync<T>(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        var length = stream.Length;
        if (length is < 1 or > MaximumBytes) throw new InvalidDataException();
        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        if (await stream.ReadAsync(new byte[1], cancellationToken) != 0) throw new InvalidDataException();
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, Options) ?? throw new InvalidDataException();
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        }
    }
}

/// <summary>Publishes run-bound public checkpoints and waits for exact harness release files.</summary>
static class ReplayState
{
    private static readonly TimeSpan CheckpointTimeout = TimeSpan.FromSeconds(25);
    private static readonly byte[] UnchangedRelease = Encoding.ASCII.GetBytes("unchanged");

    internal static async Task WriteRunMarkerAsync(string name, string runId, CancellationToken cancellationToken)
    {
        if (runId.Length != 32 || !runId.All(Uri.IsHexDigit)) throw new InvalidDataException();
        var content = Encoding.ASCII.GetBytes(runId);
        if (content.Length != 32) throw new InvalidDataException();

        var path = TestPathUtils.PathUnder("/proof", "state", name);
        var temporaryPath = TestPathUtils.PathUnder("/proof", "state", $".{name}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(
                temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await stream.WriteAsync(content, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            // A same-directory rename publishes complete content atomically and permits idempotent retries.
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    internal static async Task WaitForReleaseAsync(string name, CancellationToken cancellationToken)
    {
        var path = TestPathUtils.PathUnder("/proof", "state", name);
        var started = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(path))
            {
                var bytes = new byte[UnchangedRelease.Length + 1];
                await using var stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
                var count = 0;
                while (count < bytes.Length)
                {
                    var read = await stream.ReadAsync(bytes.AsMemory(count), cancellationToken);
                    if (read == 0) break;
                    count += read;
                }

                if (count != UnchangedRelease.Length
                    || !bytes.AsSpan(0, count).SequenceEqual(UnchangedRelease))
                    throw new InvalidDataException();
                return;
            }

            if (started.Elapsed >= CheckpointTimeout) throw new TimeoutException();
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }
    }
}
