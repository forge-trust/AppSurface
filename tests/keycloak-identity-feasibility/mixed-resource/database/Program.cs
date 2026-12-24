using System.Runtime.InteropServices;
using System.Text.Json;
using ForgeTrust.AppSurface.Testing;

// A finite, container-owned workload. Its inputs are mounted files and its mode is supplied by Aspire.
var stage = "configuration";
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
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
    if (step is not ("migrate" or "fail" or "timeout" or "map" or "verify-map"))
        throw new InvalidDataException();

    var input = await FixtureFiles.ReadAsync<DatabaseInput>(
        TestPathUtils.PathUnder("/proof", "private", "input.json"), stop.Token);
    if (string.IsNullOrWhiteSpace(input.DatabasePassword)
        || input.ReaderPassword is not { Length: >= 32 and <= 128 } readerPassword
        || readerPassword.Length % 2 != 0 || !readerPassword.All(Uri.IsHexDigit))
        throw new InvalidDataException();

    stage = "connect";
    await using var connection = await FixtureDatabase.ConnectAsync(input.DatabasePassword, stop.Token);
    if (step is "map" or "verify-map")
    {
        stage = "seed-receipt";
        var config = await FixtureFiles.ReadAsync<PublicConfiguration>(
            TestPathUtils.PathUnder("/proof", "public", "config.json"), stop.Token);
        var seed = await FixtureFiles.ReadAsync<SeedReceipt>(
            TestPathUtils.PathUnder("/proof", "state", "seed-result.json"), stop.Token);
        var (issuer, runId, keycloakPort, _, profile) = config.ReadIdentity();
        if (!SupervisedFixtureIdentity.IsLocalIssuer(issuer, keycloakPort, profile.Realm)
            || !seed.CreatedOrPreserved || seed.Code != "Seeded" || seed.ExpectedRunId != runId
            || seed.Issuer != issuer || seed.Username != SupervisedFixtureIdentity.Username
            || seed.ClientId != profile.ClientId || seed.Realm != profile.Realm
            || seed.ExpectedAppSubject != profile.ApplicationSubject
            || string.IsNullOrWhiteSpace(seed.ExpectedSubject) || seed.ExpectedSubject.Length > 1024)
            throw new InvalidDataException();

        stage = step;
        await FixtureDatabase.MapAsync(connection, issuer, seed.ExpectedSubject, step == "verify-map", stop.Token);
    }
    else
    {
        stage = step == "migrate" ? "migrate" : "migration-" + step;
        await FixtureDatabase.MigrateAsync(connection, readerPassword, step, stop.Token);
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
