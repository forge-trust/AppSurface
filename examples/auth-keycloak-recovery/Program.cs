using System.Text.Json;
using AlpineRecovery;
using ForgeTrust.AppSurface.Auth.Keycloak;

// A one-job host. The owner mounts the job file and independent authority read-only.
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) =>
{
    args.Cancel = true;
    stop.Cancel();
};
try
{
    var job = RetentionStore.Read<RecoveryJob>(Environment.GetEnvironmentVariable("APPSURFACE_RECOVERY_JOB")!);
    var report = await Recovery.RunAsync(job, stop.Token);
    Console.WriteLine(JsonSerializer.Serialize(report));
    return 0;
}
catch (Exception error)
{
    var code = error switch
    {
        KeycloakSecurityException known => known.Code.ToString(),
        OperationCanceledException => "Cancelled",
        IOException or UnauthorizedAccessException => "StorageUnavailable",
        _ => "InvalidEvidence"
    };
    Console.WriteLine(JsonSerializer.Serialize(new { SchemaVersion = 1, Status = "Rejected", Code = code }));
    return 1;
}
