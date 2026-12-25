using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Keycloak;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

public sealed partial class AppSurfaceKeycloakSupervisedWorkflowTests
{
    private const string PostgresDataVolume = "school-portal-data";

    private static AppSurfaceKeycloakRegistrationSnapshot CreatePostgresSnapshot(string root)
    {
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
        return settings.CreateRegistrationSnapshot();
    }

    private static AppSurfaceKeycloakSupervisedPostgres DeclarePostgres(string payload,
        IResourceBuilder<ParameterResource> database, IResourceBuilder<ParameterResource> reader) => new()
        {
            DatabaseName = "school_portal",
            DataVolume = AppSurfaceKeycloakPostgresVolume.Create(PostgresDataVolume),
            DatabasePassword = database,
            ReaderPassword = reader,
            Migration = new("migrate", payload, "App.dll", []),
            IdentitySeed = new("seed-workload", payload, "App.dll", []),
            SubjectMapping = new("mapping", payload, "App.dll", []),
            Web = new("web-workload", payload, "App.dll", [])
        };

    // protects: the registered graph and the database boundary before ownership or credential resolution.
    // fails_when: a changed mount, a database used as Keycloak storage, or a late registration is accepted.
    // no_claim: the daemon observations are synthetic and the Aspire host has no DCP executor.
    [MacOSArm64Theory]
    [InlineData("changed-keycloak-mount")]
    [InlineData("postgres-as-keycloak")]
    [InlineData("removed-explicit-start")]
    [InlineData("late-registration")]
    public async Task PostgresRejectsAmbiguousOwnershipBeforeReservingOrResolvingSecrets(string scenario)
    {
        using var temp = new TempDirectory();
        var root = PhysicalTempRoot(temp.Path);
        var builder = SyntheticAspireHostFixture.CreateBuilder(root);
        builder.Services.AddSingleton<IHostLifetime>(new RuntimeLifetime(false, false));
        var snapshot = CreatePostgresSnapshot(root);
        var resolutions = 0;
        IResourceBuilder<ParameterResource> Secret(string name) =>
            builder.AddParameter(name, () => { resolutions++; return "synthetic-" + name; }, secret: true);
        var credentials = new AppSurfaceKeycloakCredentialBindings { ClientSecret = Secret("client") };
        var bindings = credentials.CreateSnapshot(builder, snapshot.Desired, builder.AddParameter("admin", "admin"), Secret("password"));
        var calls = new List<string[]>();
        var docker = new SupervisedDocker(DockerEndpoint(), (_, args) =>
        {
            calls.Add(args);
            return Task.FromResult(args switch
            {
                ["info", ..] => DaemonId,
                ["image", "inspect", _] => "[{\"Id\":\"" + ImageId + "\"}]",
                ["volume", "ls", ..] => VolumeName,
                ["volume", "inspect", VolumeName] => SyntheticDockerVolumeInspection.Serialize(
                    VolumeName, SyntheticDockerFixture.VolumeRoot,
                    postgresBinding: $"v1:other-keycloak:{VolumeName}:school_portal:1234567890abcdef1234567890abcdef"),
                ["ps", ..] => "",
                _ => throw new InvalidOperationException("Unexpected command during ownership preflight.")
            });
        });
        var registration = AppSurfaceKeycloakSupervisedRun.Register(builder, "identity", snapshot, bindings, docker);
        var run = registration.SupervisedRun!;
        var declaration = DeclarePostgres(root, Secret("database"), Secret("reader"));
        var phases = new List<string>();
        run.LifecycleObservation = (phase, _) =>
        {
            phases.Add(phase);
            return Task.CompletedTask;
        };
        if (scenario != "late-registration") run.WithPostgres(declaration);
        if (scenario == "changed-keycloak-mount")
        {
            var annotations = registration.Resource.Resource.Annotations;
            var mount = Assert.Single(annotations.OfType<ContainerMountAnnotation>(), m => m.Source == VolumeName);
            annotations.Remove(mount);
            registration.Resource.WithVolume("foreign-volume", mount.Target);
        }
        if (scenario == "removed-explicit-start")
        {
            var annotations = builder.Resources.Single(r => r.Name == "mapping").Annotations;
            annotations.Remove(Assert.Single(annotations.OfType<ExplicitStartupAnnotation>()));
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var result = await run.RunAsync(builder.Build(), timeout.Token);
        Assert.Equal("ASKEYC028", result.Code);
        Assert.False(result.ActiveRetained);
        Assert.DoesNotContain("reserved", phases);
        Assert.Equal(0, resolutions);
        Assert.False(Directory.Exists(run.RunDirectory));
        if (scenario == "postgres-as-keycloak")
        {
            Assert.Contains(calls, call => call is ["volume", "inspect", VolumeName]);
            Assert.All(calls, call => Assert.True(call is ["info", ..] or ["image", "inspect", ..]
                or ["volume", "ls" or "inspect", ..] or ["ps", ..]));
        }
        else
        {
            Assert.False(Directory.Exists(snapshot.Options.SupervisedExecution!.LeaseRoot));
            if (scenario == "changed-keycloak-mount")
            {
                Assert.Contains(calls, call => call[0] == "info");
                Assert.All(calls, call => Assert.True(call is ["info", ..] or ["image", "inspect", ..]));
            }
            else Assert.Empty(calls);
        }
        if (scenario == "late-registration")
        {
            var error = Assert.Throws<AppSurfaceKeycloakException>(() => run.WithPostgres(declaration));
            Assert.Equal("ASKEYC027", error.Code);
            Assert.DoesNotContain(builder.Resources, r => r.Name == "app-postgres");
        }
    }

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
    [InlineData("replaced-before-migration", "ASKEYC034", false)]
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
        var snapshot = CreatePostgresSnapshot(root);
        IResourceBuilder<ParameterResource> Secret(string name) => builder.AddParameter(name, () => "synthetic-" + name, secret: true);
        var credentials = new AppSurfaceKeycloakCredentialBindings { ClientSecret = Secret("client") };
        var bindings = credentials.CreateSnapshot(builder, snapshot.Desired, builder.AddParameter("admin", () => "admin"), Secret("admin-pass"));
        var failure = mode switch
        {
            "worker-failed" => WorkloadFailure.WorkerNonzero,
            "seed-failed" => WorkloadFailure.SeedNonzero,
            _ => WorkloadFailure.None
        };
        var fixture = new SyntheticDockerFixture(new(failure, true, false, "new"), lifetime, snapshot.Options.KeycloakPort, null);
        var pgId = new string('e', 64);
        var initializing = mode == "healthy";
        var unhealthy = mode == "unhealthy";
        string? binding = null;
        const string data = PostgresDataVolume;
        var docker = new SupervisedDocker(DockerEndpoint(), async (ct, args) =>
        {
            if (args is ["volume", "create", "--label", var label, data])
            {
                binding = label.Split('=')[1];
                return data;
            }
            if (args is ["volume", "ls", ..] && binding is not null) return VolumeName + "\n" + data;
            if (args is ["volume", "inspect", data])
            {
                var replaced = mode == "changed-volume" && fixture.AnchorStopped.IsCompleted
                    || mode == "replaced-before-migration" && fixture.AnchorId is not null;
                return SyntheticDockerVolumeInspection.Serialize(data, "/docker/pg",
                    replaced ? "later" : "created", binding);
            }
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
        var database = Secret("database");
        var reader = mode == "shared-password"
            ? builder.AddParameter("reader", () => "synthetic-admin-pass", secret: true)
            : Secret("reader");
        run.WithPostgres(DeclarePostgres(payload, database, reader));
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
        if (mode == "replaced-before-migration")
        {
            Assert.Contains("worker-completed", phases);
            Assert.DoesNotContain("postgres-ready", phases);
            Assert.DoesNotContain("seed-workload-intent", phases);
            Assert.Contains("First failure phase: DatabaseReadiness.", diagnostics.ToString());
        }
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
