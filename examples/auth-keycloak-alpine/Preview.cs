#:property PublishAot=false
#:property PublishTrimmed=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
#:project ../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/ForgeTrust.AppSurface.Auth.Keycloak.csproj
#:project ../../Console/ForgeTrust.AppSurface.Console/ForgeTrust.AppSurface.Console.csproj

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CliFx;
using CliFx.Binding;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Auth.Keycloak;
using ForgeTrust.AppSurface.Console;
using ForgeTrust.AppSurface.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

await ConsoleApp<PreviewModule>.RunAsync(args, options => options.OutputMode = ConsoleOutputMode.CommandFirst);
return PreviewCommand.Result ?? (Environment.ExitCode == 0 ? 0 : 2);

[Command("alpine", Description = "Verify one approved local Alpine snapshot without capturing or accepting it.")]
public sealed partial class PreviewCommand : ICommand
{
    internal static int? Result { get; private set; }

    [CommandOption("preview")] public bool Preview { get; set; }
    [CommandOption("seed")] public required string Seed { get; set; }
    [CommandOption("trust")] public required string Trust { get; set; }
    [CommandOption("update")] public required string Update { get; set; }
    [CommandOption("materials")] public required string Materials { get; set; }
    [CommandOption("receipt-sha256")] public required string ReceiptSha256 { get; set; }
    [CommandOption("journal")] public required string Journal { get; set; }
    [CommandOption("application")] public required string Application { get; set; }
    [CommandOption("first-use")] public bool FirstUse { get; set; }
    [CommandOption("previous")] public string? Previous { get; set; }

    public async ValueTask ExecuteAsync(IConsole console)
    {
        if (!Preview || FirstUse == (Previous is not null))
        {
            Result = 2;
            console.Error.WriteLine("Supply --preview and one of --first-use or --previous.");
            return;
        }

        string? platform = null, policyDigest = null, snapshotDigest = null;
        try
        {
            var seed = KeycloakCanonicalJson.ReadRecipe(Read(Seed));
            var trust = KeycloakCanonicalJson.ReadPolicy(Read(Trust));
            var update = RuntimeUpdatePolicy.Read(Read(Update));
            platform = update.Platform;
            policyDigest = Convert.ToHexStringLower(SHA256.HashData(update.Write()));
            var receiptBytes = Read(PathUtils.PathUnder(Materials, "receipt.json"));
            var receipt = RuntimeAcquisitionReceipt.Read(receiptBytes, ReceiptSha256);
            using var json = JsonDocument.Parse(receiptBytes);
            snapshotDigest = json.RootElement.GetProperty("snapshotDigest").GetString();
            var profile = seed.Operations.OfType<KeycloakOperation.RuntimeProfileOperation>().Single().Profile.Id;
            var acceptance = FirstUse ? RuntimeAcceptance.FirstUse(Journal, Application, profile, platform)
                : RuntimeAcceptance.Resume(Journal, Application, profile, platform, Previous!);
            var bindings = KeycloakCaptureInputs.Create(update.SeedRecipeSha256, seed.MaterialReferences.Select(m =>
                new KeycloakLocalInputBinding(m.Id, PathUtils.PathUnder(Materials, m.Id), m.Sha256, m.MaxBytes)));
            using var candidate = await KeycloakSecurity.ResolveRuntimePackagesAsync(seed, trust, bindings, update,
                acceptance, receipt, console.RegisterCancellationHandler());
            console.Output.WriteLine(Encoding.UTF8.GetString(candidate.WritePreview()));
            Result = 0;
        }
        catch (Exception ex)
        {
            var failure = ex switch
            {
                KeycloakSecurityException known => known.Code,
                IOException or UnauthorizedAccessException => KeycloakFailureCode.MaterialUnavailable,
                OperationCanceledException => KeycloakFailureCode.Cancelled,
                _ => KeycloakFailureCode.Invalid
            };
            console.Output.WriteLine(JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                platform,
                policyDigest,
                snapshotDigest,
                outcome = "Rejected",
                packages = Array.Empty<object>(),
                failureCode = failure.ToString()
            }));
            Result = 1;
        }
    }

    private static byte[] Read(string file)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length > 1024 * 1024)
            throw new JsonException();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw new JsonException();
        return bytes;
    }
}

internal sealed class PreviewModule : IAppSurfaceHostModule
{
    public void RegisterDependentModules(ModuleDependencyBuilder builder) { }
    public void ConfigureServices(StartupContext context, IServiceCollection services) { }
    public void ConfigureHostBeforeServices(StartupContext context, IHostBuilder builder) { }
    public void ConfigureHostAfterServices(StartupContext context, IHostBuilder builder) { }
}
