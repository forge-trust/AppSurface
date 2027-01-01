using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Aspire.Hosting;
using ForgeTrust.AppSurface.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static ForgeTrust.AppSurface.Testing.TestPathUtils;

/// <summary>File protocol between the live inspection host and independent Python observer.
/// Use a new private directory per attempt and keep all credentials in callbacks.</summary>
internal static class IntegratedDriver
{
    internal const string HarborImageReferencePrefix = "registry.example/harbor/keycloak:26.8.4@";

    /// <summary>Build the callback awaited by the branded inspection host. Supply an independent
    /// imageReviewInputs object and one fresh private case directory. Returns the supervised exit code
    /// or 1 on protocol failure. Reuse requires a fresh case and inspection.</summary>
    /// <remarks>Keep all eight live launch inputs alive until the callback returns. The copied comparison
    /// object neither constructs inspection evidence nor approves a volume. No operator state enters this process.
    /// The callback captures <paramref name="cancellationToken"/> once and links it to SIGTERM when invoked.
    /// A cancellation exception during inspection or execution returns 1. If the supervisor returns a stop
    /// result, the callback publishes it and returns its exit code.</remarks>
    internal static Func<InspectedLaunch, Task<int>> CreateConsumer(string directory, CombinedRun input,
        CombinedBindings bindings, JsonElement imageReviewInputs, CancellationToken cancellationToken)
    {
        var reviewed = imageReviewInputs.Clone();
        return launch => RunAsync(directory, input, bindings, launch, reviewed, cancellationToken);
    }

    private static async Task<int> RunAsync(string directory, CombinedRun input, CombinedBindings bindings,
        InspectedLaunch launch, JsonElement imageReviewInputs, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            stop.Cancel();
        });
        var inspection = PathUnder(directory, "inspection.json");
        try
        {
            var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
            {
                Args = TestHostDefaults.GenericArguments(),
                DisableDashboard = true,
                ProjectDirectory = directory
            });
            builder.Services.AddSingleton<IHostLifetime, ControlledLifetime>();
            builder.Services.AddLogging(logging => logging.ClearProviders());

            await launch.Inspection.WriteAsync(inspection, stop.Token);
            var result = await IntegratedHost.RunAsync(builder, input, bindings, launch, BeforeStartAsync, stop.Token);
            Publish("result.json", result);
            return result.ExitCode;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("Combined host failed. Inspect private launch and stop evidence before retry.");
            return 1;
        }

        async Task BeforeStartAsync(JsonElement projection, CancellationToken token)
        {
            await using (var stream = File.OpenRead(inspection))
            {
                var sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
                RequireImageReview(imageReviewInputs, projection, sha256, launch.Review.Image.Value);
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            var path = PathUnder(directory, "start.release");
            if (File.Exists(path)) throw new InvalidDataException();
            Publish("registration.json", projection);
            while (!File.Exists(path)) await Task.Delay(50, deadline.Token);
            if (new FileInfo(path) is not { LinkTarget: null, Length: 32 }
                || !File.ReadAllBytes(path).AsSpan().SequenceEqual(
                    System.Text.Encoding.ASCII.GetBytes(projection.GetProperty("owner").GetString()!)))
                throw new InvalidDataException();
        }

        void Publish(string name, object value)
        {
            var pending = PathUnder(directory, name + ".pending");
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, value);
            File.Move(pending, PathUnder(directory, name));
        }
    }

    /// <summary>Compare all image fields, including ordered layers and the three repair identities,
    /// before advertising registration. Exclude only host-specific fields checked by the observer.</summary>
    internal static void RequireImageReview(JsonElement reviewed, JsonElement registration, string inspectionSha256,
        string themeReference)
    {
        var observed = registration.EnumerateObject()
            .Where(field => field.Name is not ("owner" or "volume" or "issuer" or "webPort" or "databaseCreator"))
            .ToDictionary(field => field.Name, field => field.Value);
        observed.Add("inspectionSha256", JsonSerializer.SerializeToElement(inspectionSha256));
        var manifest = reviewed.GetProperty("image").GetProperty("ManifestDigest").GetString();
        if (themeReference != HarborImageReferencePrefix + manifest
            || !JsonElement.DeepEquals(reviewed, JsonSerializer.SerializeToElement(observed)))
            throw new InvalidDataException("Inspected launch differs from the independent image review.");
    }

    /// <summary>One SIGTERM path requests the supervisor's single bounded stop.</summary>
    private sealed class ControlledLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
