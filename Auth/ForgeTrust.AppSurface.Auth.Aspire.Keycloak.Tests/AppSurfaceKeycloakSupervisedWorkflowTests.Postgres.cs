using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Keycloak;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

public sealed partial class AppSurfaceKeycloakSupervisedWorkflowTests
{
    // protects: The real supervisor joins both gates, then fences before permitting DCP cleanup.
    // fails_when: A failed dependency launches web or an attached database permits private cleanup.
    // no_claim: The separate mixed-resource replay exercises actual DCP, SQL, Chromium and owner loss.
    [MacOSArm64Theory]
    [InlineData("healthy", "Completed", true)]
    [InlineData("failed-start", "ASKEYC031", false)]
    [InlineData("unhealthy", "ASKEYC031", false)]
    [InlineData("lost-during-monitoring", "ASKEYC031", true)]
    [InlineData("timeout", "ASKEYC032", false)]
    [InlineData("attached", "ASKEYC034", true)]
    [InlineData("unrelated", "ASKEYC028", false)]
    [InlineData("shared-password", "ASKEYC028", false)]
    [InlineData("changed-graph", "ASKEYC028", false)]
    [InlineData("removed-role", "ASKEYC028", false)]
    [InlineData("changed-volume", "ASKEYC034", true)]
    [InlineData("foreign-socket", "ASKEYC034", true)]
    [InlineData("worker-failed", "ASKEYC031", false)]
    [InlineData("seed-failed", "ASKEYC031", false)]
    [InlineData("mapping-failed", "ASKEYC031", false)]
    [InlineData("migration-failed", "ASKEYC031", false)]
    [InlineData("cancel-migration", "ASKEYC032", false)]
    [InlineData("cancel-readiness", "ASKEYC032", false)]
    public async Task MixedGraphRequiresDatabaseAndFiniteCompletionBeforeWeb(string mode, string code, bool webExpected)
    {
        using var temp = new TempDirectory();
        var root = PhysicalTempRoot(temp.Path);
        var payload = Directory.CreateDirectory(TestPathUtils.PathUnder(root, "payload")).FullName;
        File.WriteAllText(TestPathUtils.PathUnder(payload, "App.dll"), "synthetic");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var builder = SyntheticAspireHostFixture.CreateBuilder(root);
        builder.Services.AddSingleton<IHostLifetime>(new RuntimeLifetime(false, false));
        var settings = new AppSurfaceKeycloakOptions
        {
            KeycloakPort = FreePort(),
            WebProofPort = FreePort(),
            ClientMode = KeycloakClientMode.Confidential,
            RequireIdentitySeed = true,
            PersistentVolumeName = VolumeName,
            SupervisedExecution = new()
            {
                RunRoot = TestPathUtils.PathUnder(root, "runs"),
                LeaseRoot = TestPathUtils.PathUnder(root, "leases"),
                DockerEndpoint = DockerEndpoint()
            }
        };
        settings.SeededUsers.Clear();
        var snapshot = settings.CreateRegistrationSnapshot();
        IResourceBuilder<ParameterResource> Secret(string name) => builder.AddParameter(name, () => "synthetic-" + name, secret: true);
        var credentials = new AppSurfaceKeycloakCredentialBindings { ClientSecret = Secret("client") };
        var bindings = credentials.CreateSnapshot(builder, snapshot.Desired, builder.AddParameter("admin", () => "admin"), Secret("admin-pass"));
        var failure = mode switch
        {
            "worker-failed" => WorkloadFailure.WorkerNonzero,
            "seed-failed" => WorkloadFailure.SeedNonzero,
            _ => WorkloadFailure.None
        };
        var fixture = new SyntheticDockerFixture(new(failure, true, false, "new"), lifetime, settings.KeycloakPort, null);
        var pgId = new string('e', 64);
        var initializing = mode == "healthy";
        var unhealthy = mode == "unhealthy";
        string? binding = null;
        const string data = "school-portal-data";
        var docker = new SupervisedDocker(DockerEndpoint(), async (ct, args) =>
        {
            if (args is ["volume", "create", "--label", var label, data])
            {
                binding = label.Split('=')[1];
                return data;
            }
            if (args is ["volume", "ls", ..] && binding is not null) return VolumeName + "\n" + data;
            if (args is ["volume", "inspect", data])
                return SyntheticDockerVolumeInspection.Serialize(data, "/docker/pg",
                    mode == "changed-volume" && fixture.AnchorStopped.IsCompleted ? "later" : "created", binding);
            if (args[0] == "ps" && args[^1].StartsWith("volume=mixed-socket-", StringComparison.Ordinal))
                return mode == "foreign-socket" ? pgId : "";
            if (args[0] == "ps" && args[^1] == "volume=" + data)
                return fixture.AnchorId is null || fixture.AnchorStopped.IsCompleted && mode != "attached" ? "" : pgId;
            if (args[0] == "inspect" && args[^1] == pgId)
            {
                if (mode == "timeout") throw new OperationCanceledException();
                if (mode == "cancel-readiness")
                {
                    stop.Cancel();
                    await Task.Delay(Timeout.Infinite, ct);
                }
                var health = initializing ? "starting" : unhealthy ? "unhealthy" : "healthy";
                initializing = false;
                return $"{pgId} /mixed-pg-{fixture.OwnerId} true 0 {health}";
            }
            var response = await fixture.Docker.RunAsync(ct, args);
            if (args is ["start", var id])
            {
                var container = fixture.Containers[id];
                if ((mode, container.Role) is ("migration-failed", "migrate") or ("mapping-failed", "mapping"))
                    container.ExitCode = 1;
                if (mode == "cancel-migration" && container.Role == "migrate")
                {
                    container.Running = true;
                    stop.Cancel();
                }
            }
            return response;
        });
        using var http = new HttpClient(new TransportReadinessHandler(false, false));
        var run = AppSurfaceKeycloakSupervisedRun.Register(builder, "identity", snapshot, bindings, docker, () => http).SupervisedRun!;
        run.WithPostgres(new()
        {
            DatabaseName = "school_portal",
            DataVolume = AppSurfaceKeycloakPostgresVolume.Create(data),
            DatabasePassword = Secret("database"),
            ReaderPassword = mode == "shared-password"
                ? builder.AddParameter("reader", () => "synthetic-admin-pass", secret: true)
                : Secret("reader"),
            Migration = new("migrate", payload, "App.dll", []),
            IdentitySeed = new("seed-workload", payload, "App.dll", []),
            SubjectMapping = new("mapping", payload, "App.dll", []),
            Web = new("web-workload", payload, "App.dll", [])
        });
        if (mode == "unrelated") builder.AddExecutable("other", "unused", root);
        if (mode == "changed-graph")
            builder.Resources.Single(r => r.Name == "app-postgres").Annotations.Add(new CommandLineArgsCallbackAnnotation(args => args.Add("unsafe")));
        if (mode == "removed-role") builder.Resources.Remove(builder.Resources.Single(r => r.Name == "mapping"));
        var app = builder.Build();
        var phases = new List<string>();
        run.LifecycleObservation = async (phase, ct) =>
        {
            phases.Add(phase);
            if (phase == "worker-completed")
            {
                var resource = builder.Resources.Single(r => r.Name == "app-postgres");
                var notifications = app.Services.GetRequiredService<ResourceNotificationService>();
                var state = mode == "failed-start" ? KnownResourceStates.FailedToStart : KnownResourceStates.Running;
                await notifications.PublishUpdateAsync(resource, previous => previous with
                {
                    State = new ResourceStateSnapshot(state, null)
                });
            }
            if (phase == "ready")
            {
                if (mode == "lost-during-monitoring") unhealthy = true;
                else stop.Cancel();
            }
        };
        using var diagnostics = new StringWriter();
        var result = await run.RunAsync(app, stop.Token, TimeProvider.System, diagnostics);
        Assert.False(lifetime.IsCancellationRequested, string.Join(", ", phases));
        Assert.True(result.Code == code, $"{mode}: {result.Code} {diagnostics} {string.Join(", ", phases)}");
        Assert.InRange(result.StopSeconds, 0, 30);
        if (mode == "shared-password")
        {
            // The owner reserves and stages worker files before resolving private parameters.
            Assert.Contains("reserved", phases);
            Assert.Null(binding);
            Assert.DoesNotContain("synthetic-admin-pass", diagnostics.ToString());
            Assert.DoesNotContain("staged", phases);
            Assert.Empty(Directory.EnumerateDirectories(run.RunDirectory, "private-*"));
        }
        else if (code == "ASKEYC028")
        {
            Assert.Empty(fixture.Commands);
            Assert.False(Directory.Exists(run.RunDirectory));
        }
        if (mode == "lost-during-monitoring") Assert.Contains("First failure phase: Monitoring.", diagnostics.ToString());
        Assert.Equal(code == "ASKEYC034", result.ActiveRetained);
        Assert.Equal(webExpected, phases.Contains("web-workload-intent"));
        if (webExpected)
            Assert.Equal(new[] { "worker-completed", "postgres-ready", "migrate-started", "seed-workload-started",
                "mapping-started", "web-workload-started" }, phases.Where(p => p is "worker-completed" or "postgres-ready"
                or "migrate-started" or "seed-workload-started" or "mapping-started" or "web-workload-started"));
        else if (mode == "mapping-failed") Assert.Contains("mapping-started", phases);
        else if (mode == "seed-failed") Assert.DoesNotContain("mapping-intent", phases);
        else if (mode is "migration-failed" or "cancel-migration") Assert.DoesNotContain("seed-workload-intent", phases);
        else Assert.DoesNotContain("migrate-intent", phases);
        Assert.DoesNotContain("synthetic-reader", diagnostics.ToString());
        Assert.Equal(code == "ASKEYC034", Directory.Exists(TestPathUtils.PathUnder(run.RunDirectory, "private-reader")));
    }
}
