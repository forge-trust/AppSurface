using System.Collections.Immutable;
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
        var fixture = new SyntheticDockerFixture(new(WorkloadFailure.None, true, false, "new"), lifetime, settings.KeycloakPort, null);
        var pgId = new string('e', 64);
        var initializing = mode == "healthy";
        var unhealthy = mode == "unhealthy";
        var docker = new SupervisedDocker(DockerEndpoint(), async (ct, args) =>
        {
            if (args[0] == "ps" && args[^1] == "volume=" + VolumeName + "-pg")
                return fixture.AnchorId is null || fixture.AnchorStopped.IsCompleted && mode != "attached" ? "" : pgId;
            if (args[0] == "inspect" && args[^1] == pgId)
            {
                if (mode == "timeout") throw new OperationCanceledException();
                var health = initializing ? "starting" : unhealthy ? "unhealthy" : "healthy";
                initializing = false;
                return $"{pgId} /mixed-pg-{fixture.OwnerId} true 0 {health}";
            }
            return await fixture.Docker.RunAsync(ct, args);
        });
        using var http = new HttpClient(new TransportReadinessHandler(false, false));
        var run = AppSurfaceKeycloakSupervisedRun.Register(builder, "identity", snapshot, bindings, docker, () => http).SupervisedRun!;
        var migration = new AppSurfaceKeycloakSupervisedWorkload("migrate", payload, "App.dll", [])
        {
            PrivateInputs = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty
                .Add("DatabasePassword", Secret("database")).Add("ReaderPassword", Secret("reader"))
        };
        run.WithSeed(migration);
        run.WithSeed(new("seed-workload", payload, "App.dll", []));
        run.WithSeed(migration with { Name = "mapping" });
        run.WithWeb(new("web-workload", payload, "App.dll", []));
        run.ComposePostgres();
        if (mode == "unrelated") builder.AddExecutable("other", "unused", root);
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
        Assert.Equal(code, result.Code);
        if (mode == "lost-during-monitoring") Assert.Contains("First failure phase: Monitoring.", diagnostics.ToString());
        Assert.Equal(mode == "attached", result.ActiveRetained);
        Assert.Equal(webExpected, phases.Contains("web-workload-intent"));
        if (webExpected)
            Assert.Equal(new[] { "worker-completed", "postgres-ready", "migrate-started", "seed-workload-started",
                "mapping-started", "web-workload-started" }, phases.Where(p => p is "worker-completed" or "postgres-ready"
                or "migrate-started" or "seed-workload-started" or "mapping-started" or "web-workload-started"));
        else Assert.DoesNotContain("migrate-intent", phases);
        Assert.DoesNotContain("synthetic-reader", diagnostics.ToString());
        Assert.Equal(mode == "attached", Directory.Exists(TestPathUtils.PathUnder(run.RunDirectory, "private-reader")));
    }
}
