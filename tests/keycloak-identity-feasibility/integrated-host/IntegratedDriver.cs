using System.Runtime.InteropServices;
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
    /// <summary>Run in the process holding the verified launch. Return this exit code from its entry point.
    /// Waiting for the observer grants no operator authority. Failure before start creates no owner.</summary>
    internal static async Task<int> RunAsync(string directory, CombinedRun input, CombinedBindings bindings,
        InspectedLaunch launch, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            stop.Cancel();
        });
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

            await launch.Inspection.WriteAsync(PathUnder(directory, "inspection.json"), stop.Token);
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

    /// <summary>One SIGTERM path requests the supervisor's single bounded stop.</summary>
    private sealed class ControlledLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
