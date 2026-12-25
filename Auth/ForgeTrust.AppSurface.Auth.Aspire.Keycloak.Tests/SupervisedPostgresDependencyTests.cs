using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Keycloak;
using static ForgeTrust.AppSurface.Auth.Aspire.Keycloak.SupervisedKeycloakOwnership;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

/// <summary>
/// protects: explicit admission, dependency ordering and least-privilege input delivery.
/// fails_when: an extra executable is accepted, a binding is shared accidentally or a gate trusts ambiguous inventory.
/// no_claim: live Docker shutdown and SQL behavior are covered separately by the mixed-resource replay.
/// </summary>
public sealed class SupervisedPostgresDependencyTests
{
    private const string Owner = "1234567890abcdef1234567890abcdef";
    private const string Volume = "test-keycloak";
    private static readonly string Id = new('a', 64);

    [Fact]
    public void DockerDesktopTranslationIsLimitedToTheExactReaderBind()
    {
        using var root = new TempDirectory();
        var source = TestPathUtils.PathUnder(root.Path, "private-reader");
        var mount = new OwnedMount(source, "/proof/database", false, false);
        var translated = "/host_mnt" + source;
        Assert.True(SupervisedKeycloakContainerProfile.MountSourceMatches(mount, translated));
        Assert.False(SupervisedKeycloakContainerProfile.MountSourceMatches(mount with { Writable = true }, translated));
        Assert.False(SupervisedKeycloakContainerProfile.MountSourceMatches(mount with { Volume = true }, translated));
        Assert.False(SupervisedKeycloakContainerProfile.MountSourceMatches(mount with { Target = "/proof/private" }, translated));
        Assert.False(SupervisedKeycloakContainerProfile.MountSourceMatches(mount, translated + "-other"));
    }

    [Theory]
    [InlineData("database")]
    [InlineData("reader")]
    [InlineData("same")]
    [InlineData("seed-aliased")]
    [InlineData("client-aliased")]
    [InlineData("admin-aliased")]
    [InlineData("username-aliased")]
    [InlineData("provider-aliased")]
    [InlineData("public-parameter")]
    [InlineData("public-reader")]
    [InlineData("foreign")]
    [InlineData("wrong-key")]
    [InlineData("missing-role")]
    [InlineData("duplicate")]
    [InlineData("reserved")]
    [InlineData("existing-server")]
    [InlineData("override-database")]
    [InlineData("existing-seed")]
    [InlineData("volume-alias")]
    [InlineData("socket-alias")]
    [InlineData("unnamed")]
    [InlineData("public-client")]
    [InlineData("valid")]
    public async Task OnlyCompleteIndependentRoleDeclarationsRegisterTheGroup(string mode)
    {
        using var root = new TempDirectory();
        var builder = SyntheticAspireHostFixture.CreateBuilder(root.Path);
        IResourceBuilder<ParameterResource> Secret(string name) =>
            builder.AddParameter(name, () => throw new InvalidOperationException(), secret: true);
        var client = Secret("client");
        var admin = Secret("admin");
        var user = mode == "username-aliased" ? Secret("user") : builder.AddParameter("user", "admin");
        var provider = Secret("provider");
        var credentials = new AppSurfaceKeycloakCredentialBindings { ClientSecret = mode == "public-client" ? null : client };
        credentials.IdentityProviderSecrets.Add("google", provider);
        var run = builder.AddAppSurfaceKeycloak("identity", user, admin, credentials, options =>
            {
                options.IdentityProviders.Add(new("google", "synthetic-provider-client"));
                options.PersistentVolumeName = mode == "unnamed" ? null : Volume;
                options.ClientMode = mode == "public-client" ? KeycloakClientMode.Public : KeycloakClientMode.Confidential;
                options.RequireIdentitySeed = true;
                options.SeededUsers.Clear();
                options.SupervisedExecution = new() { RunRoot = root.Path, LeaseRoot = root.Path };
            }).SupervisedRun!;

        var database = Secret("database");
        var reader = Secret("reader");
        var step = new AppSurfaceKeycloakSupervisedWorkload("migrate", root.Path, "App.dll", []);
        if (mode == "existing-seed") run.WithSeed(step with { Name = "extra" });
        if (mode == "existing-server") builder.AddContainer("app-postgres", "postgres", "16.16");
        var declaration = new AppSurfaceKeycloakSupervisedPostgres
        {
            DatabaseName = "school_portal",
            DataVolume = AppSurfaceKeycloakPostgresVolume.Create(mode switch
            {
                "volume-alias" => Volume,
                "socket-alias" => SupervisedPostgresDependency.SocketVolume(run.OwnerId),
                _ => "portal-data"
            }),
            DatabasePassword = mode switch
            {
                "database" => null!,
                "client-aliased" => client,
                "admin-aliased" => admin,
                "username-aliased" => user,
                "public-parameter" => builder.AddParameter("not-secret", "abc"),
                "foreign" => SyntheticAspireHostFixture.CreateBuilder(root.Path).AddParameter("outside", "foreign", secret: true),
                _ => database
            },
            ReaderPassword = mode switch
            {
                "reader" => null!,
                "same" => database,
                "provider-aliased" => provider,
                "public-reader" => builder.AddParameter("not-secret", "abc"),
                _ => reader
            },
            Migration = step,
            IdentitySeed = step with
            {
                Name = "seed",
                PrivateInputs = step.PrivateInputs.Add("UserPassword", mode == "seed-aliased" ? reader : Secret("seed-user"))
            },
            SubjectMapping = step with
            {
                Name = "mapping",
                PrivateInputs = mode == "wrong-key" ? step.PrivateInputs.Add("Unknown", reader) : step.PrivateInputs
            },
            Web = mode == "missing-role" ? null! : step with
            {
                Name = mode switch { "duplicate" => "seed", "reserved" => "app-postgres", _ => "web" },
                Environment = mode == "override-database" ? step.Environment.Add("PGDATABASE", "other") : step.Environment
            }
        };

        var initial = builder.Resources.ToArray();
        if (mode != "valid")
        {
            var error = Assert.Throws<AppSurfaceKeycloakException>(() => run.WithPostgres(declaration));
            Assert.Equal("ASKEYC027", error.Code);
            Assert.Equal(initial, builder.Resources);
            return;
        }
        Assert.Same(run, run.WithPostgres(declaration));
        Assert.Throws<AppSurfaceKeycloakException>(() => run.WithPostgres(declaration));
        Assert.Throws<AppSurfaceKeycloakException>(() => run.WithSeed(step));
        Assert.Throws<AppSurfaceKeycloakException>(() => run.WithWeb(step));
        await using var app = builder.Build();
        Assert.False(Directory.Exists(run.RunDirectory));
        var postgres = Assert.IsType<ContainerResource>(builder.Resources.Single(r => r.Name == "app-postgres"));
        Assert.Empty(postgres.Annotations.OfType<EndpointAnnotation>());
        Assert.Contains(postgres.Annotations.OfType<ContainerMountAnnotation>(), mount => mount.Source == "portal-data");
        var chain = new[] { "identity-realm-ready", "migrate", "seed", "mapping", "web" }
            .Select(name => builder.Resources.Single(r => r.Name == name)).ToArray();
        Assert.Contains(chain[1].Annotations.OfType<WaitAnnotation>(), edge =>
            edge.WaitType == WaitType.WaitUntilHealthy && edge.Resource == postgres);
        for (var index = 1; index < chain.Length; index++)
            Assert.Same(chain[index - 1], Assert.Single(chain[index].Annotations.OfType<WaitAnnotation>(),
                edge => edge.WaitType == WaitType.WaitForCompletion).Resource);
    }

    // A malformed role must leave the builder and the run available for a corrected declaration.
    [Theory]
    [InlineData("database", "reserved-name")]
    [InlineData("database", "missing-volume")]
    [InlineData("migration", "missing")]
    [InlineData("migration", "missing-inputs")]
    [InlineData("migration", "extra-secret")]
    [InlineData("seed", "missing")]
    [InlineData("seed", "missing-inputs")]
    [InlineData("seed", "unbound-secret")]
    [InlineData("mapping", "missing")]
    [InlineData("mapping", "missing-inputs")]
    [InlineData("mapping", "missing-environment")]
    [InlineData("web", "missing-inputs")]
    [InlineData("web", "extra-secret")]
    public void InvalidPostgresDeclarationCanBeCorrectedWithoutRebuildingTheHost(string role, string defect)
    {
        using var root = new TempDirectory();
        var builder = SyntheticAspireHostFixture.CreateBuilder(root.Path);
        var resolutions = 0;
        IResourceBuilder<ParameterResource> Secret(string name) =>
            builder.AddParameter(name, () => { resolutions++; return "fixture-" + name; }, secret: true);
        var run = builder.AddAppSurfaceKeycloak("identity", builder.AddParameter("user", "admin"), Secret("admin"),
            new() { ClientSecret = Secret("client") }, options =>
            {
                options.PersistentVolumeName = Volume;
                options.ClientMode = KeycloakClientMode.Confidential;
                options.RequireIdentitySeed = true;
                options.SeededUsers.Clear();
                options.SupervisedExecution = new() { RunRoot = root.Path, LeaseRoot = root.Path };
            }).SupervisedRun!;
        var database = Secret("database");
        var reader = Secret("reader");
        var extra = Secret("custom-secret");
        var volume = AppSurfaceKeycloakPostgresVolume.Create("portal-data");
        var initial = builder.Resources.ToArray();

        var error = Assert.Throws<AppSurfaceKeycloakException>(() => run.WithPostgres(Declaration(defect)));
        Assert.Equal("ASKEYC027", error.Code);
        Assert.Equal(initial, builder.Resources);
        Assert.Same(run, run.WithPostgres(Declaration(null)));
        Assert.Equal(0, resolutions);
        Assert.False(Directory.Exists(run.RunDirectory));

        AppSurfaceKeycloakSupervisedPostgres Declaration(string? fault) => new()
        {
            DatabaseName = fault == "reserved-name" ? "postgres" : "school_portal",
            DataVolume = fault == "missing-volume" ? null! : volume,
            DatabasePassword = database,
            ReaderPassword = reader,
            Migration = Workload("migration", fault),
            IdentitySeed = Workload("seed", fault),
            SubjectMapping = Workload("mapping", fault),
            Web = Workload("web", fault)
        };

        AppSurfaceKeycloakSupervisedWorkload Workload(string name, string? fault)
        {
            var step = new AppSurfaceKeycloakSupervisedWorkload(name, root.Path, "App.dll", []);
            if (name != role || fault is null) return step;
            return fault switch
            {
                "missing" => null!,
                "missing-inputs" => step with { PrivateInputs = null! },
                "missing-environment" => step with { Environment = null! },
                "extra-secret" => step with { PrivateInputs = step.PrivateInputs.Add("Extra", extra) },
                "unbound-secret" => step with { PrivateInputs = step.PrivateInputs.Add("Unknown", null!) },
                _ => throw new ArgumentOutOfRangeException(nameof(fault))
            };
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("postgres")]
    [InlineData("template0")]
    [InlineData("template1")]
    [InlineData("0account")]
    [InlineData("school;pass")]
    [InlineData("School")]
    public void ApplicationDatabaseIsExplicitAndBounded(string? name)
    {
        Assert.False(AppSurfaceKeycloakSupervisedPostgres.ValidDatabaseName(name));
    }

    [Fact]
    public void DatabaseAndVolumeNamesRequireAnExplicitLocalIdentity()
    {
        Assert.True(AppSurfaceKeycloakSupervisedPostgres.ValidDatabaseName("school_2"));
        Assert.False(AppSurfaceKeycloakSupervisedPostgres.ValidDatabaseName(new string('a', 64)));
        Assert.Throws<AppSurfaceKeycloakException>(() => AppSurfaceKeycloakPostgresVolume.Create("bad/name"));
        Assert.Throws<AppSurfaceKeycloakException>(() => AppSurfaceKeycloakPostgresVolume.Reuse("portal-data", "invalid"));
    }

    [Fact]
    public async Task OnlyNamedConsumersReceiveTheReadOnlySocketAndOnlyWebGetsTheReader()
    {
        using var root = new TempDirectory();
        var (postgres, migration, mapping, web) = CreateDependency(root.Path);
        var mounts = new List<OwnedMount>();
        postgres.AddMounts(new ExecutableResource("seed", "unused", root.Path), mounts);
        Assert.Empty(mounts);
        foreach (var consumer in new[] { migration, mapping })
        {
            postgres.AddMounts(consumer, mounts);
            Assert.Equal(new OwnedMount("mixed-socket-" + Owner, "/var/run/postgresql", false, true), Assert.Single(mounts));
            mounts.Clear();
        }
        postgres.AddMounts(web, mounts);
        Assert.Equal(2, mounts.Count);
        Assert.Contains(new OwnedMount(TestPathUtils.PathUnder(root.Path, "private-reader"), "/proof/database", false, false), mounts);
        var inputs = new Dictionary<string, string> { ["DatabasePassword"] = "same", ["ReaderPassword"] = "same" };
        if (OperatingSystem.IsMacOS())
        {
            Assert.Throws<InvalidOperationException>(() => postgres.Stage(inputs, ["same", "same"]));
            inputs["ReaderPassword"] = "reader-only";
            Assert.Throws<InvalidOperationException>(() => postgres.Stage(inputs, ["same", "reader-only", "reader-only"]));
            Assert.Throws<InvalidOperationException>(() => postgres.Stage(inputs, ["same", "reader-only", "same"]));
            Assert.False(Directory.Exists(TestPathUtils.PathUnder(root.Path, "private-reader")));
            postgres.Stage(inputs, ["same", "reader-only", "identity"]);
            var path = TestPathUtils.PathUnder(root.Path, "private-reader", "password");
            Assert.Equal("reader-only", await File.ReadAllTextAsync(path));
            Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(path));
        }
        else Assert.Throws<PlatformNotSupportedException>(() => postgres.Stage(inputs, []));
    }

    [Theory]
    [InlineData("replace-mount")]
    [InlineData("override-args")]
    [InlineData("override-image")]
    public void ModifiedLaunchDeclarationIsRejectedBeforeInventory(string change)
    {
        using var root = new TempDirectory();
        var postgres = CreateDependency(root.Path).Database;
        var annotations = postgres.Resource.Annotations;
        if (change == "replace-mount")
        {
            var original = annotations.OfType<ContainerMountAnnotation>().First();
            annotations.Remove(original);
            annotations.Add(new ContainerMountAnnotation("foreign", original.Target, original.Type, false));
        }
        else if (change == "override-args")
            annotations.Add(new CommandLineArgsCallbackAnnotation(args => args.Add("listen_addresses=*")));
        else
            annotations.OfType<ContainerImageAnnotation>().Single().Registry = "example.invalid";

        Assert.Throws<InvalidOperationException>(postgres.ValidateLaunch);
    }

    [Theory]
    [InlineData("unhealthy")]
    [InlineData("starting")]
    [InlineData("changed-id")]
    [InlineData("changed-name")]
    [InlineData("published-port")]
    [InlineData("replaced-volume")]
    [InlineData("missing-volume")]
    [InlineData("lost-binding")]
    [InlineData("healthy")]
    public async Task OnlyTheExpectedRunningServerCanReleaseTheGate(string state)
    {
        using var root = new TempDirectory();
        const string data = "portal-data";
        const string creator = "9876543210abcdef9876543210abcdef";
        var postgres = CreateDependency(root.Path, AppSurfaceKeycloakPostgresVolume.Reuse(data, creator)).Database;
        var attached = false;
        var status = "starting";
        var binding = $"v1:{Volume}:{data}:school_portal:{creator}";
        var healthObserved = false;
        var docker = new SupervisedDocker("unix:///var/run/docker.sock", (_, args) => Task.FromResult(args switch
        {
            ["ps", ..] => attached ? Id : "",
            ["volume", "ls", ..] => healthObserved && state == "missing-volume" ? "" : data,
            ["volume", "inspect", data] => SyntheticDockerVolumeInspection.Serialize(data, "/fixture/pg",
                healthObserved && state == "replaced-volume" ? "later" : "created",
                healthObserved && state == "lost-binding" ? null : binding),
            ["image", ..] => JsonSerializer.Serialize(new[] { new { Id } }),
            ["inspect", ..] => ObserveHealth(),
            _ => throw new InvalidOperationException()
        }));
        string ObserveHealth()
        {
            Assert.True(attached);
            healthObserved = true;
            return status;
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        await Assert.ThrowsAsync<InvalidOperationException>(() => postgres.RequireHealthyAsync(docker, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => postgres.WaitForPostmasterAsync(docker, ct));
        attached = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => postgres.PreflightAsync(docker, ct));
        attached = false;
        await postgres.PreflightAsync(docker, ct);
        postgres.ValidateLaunch();
        await postgres.PrepareVolumeAsync(docker, [], ct);
        attached = true;
        var healthy = $"{Id} /mixed-pg-{Owner} true 0 healthy";
        status = healthy;
        if (state is "replaced-volume" or "missing-volume" or "lost-binding")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => postgres.WaitForPostmasterAsync(docker, ct));
            Assert.True(healthObserved);
            await Assert.ThrowsAsync<InvalidOperationException>(() => postgres.RequireHealthyAsync(docker, ct));
            return;
        }
        await postgres.WaitForPostmasterAsync(docker, ct);
        status = state switch
        {
            "changed-id" => healthy.Replace(Id, new string('b', 64)),
            "changed-name" => healthy.Replace(Owner, "other"),
            "published-port" => healthy.Replace("true 0", "true 1"),
            _ => healthy.Replace("healthy", state)
        };
        if (state == "healthy") await postgres.RequireHealthyAsync(docker, ct);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => postgres.RequireHealthyAsync(docker, ct));
    }

    [Theory]
    [InlineData("create", "staged")]
    [InlineData("reuse", "staged")]
    [InlineData("missing", "preflight")]
    [InlineData("unlabelled", "preflight")]
    [InlineData("existing", "preflight")]
    [InlineData("different-creator", "preflight")]
    [InlineData("different-keycloak", "preflight")]
    [InlineData("different-database", "preflight")]
    [InlineData("socket-exists", "preflight")]
    [InlineData("replaced", "prepare")]
    [InlineData("disappeared", "prepare")]
    [InlineData("attached-after-preflight", "prepare")]
    [InlineData("create-race", "prepare")]
    [InlineData("secret-name", "prepare")]
    public async Task OnlyDeliberateCreationOrExactDetachedReuseCanStage(string mode, string expected)
    {
        using var root = new TempDirectory();
        const string data = "school-portal-data";
        const string creator = "9876543210abcdef9876543210abcdef";
        var create = mode is "create" or "create-race" or "existing" or "secret-name";
        var volume = create ? AppSurfaceKeycloakPostgresVolume.Create(data) : AppSurfaceKeycloakPostgresVolume.Reuse(data, creator);
        var postgres = CreateDependency(root.Path, volume).Database;
        var existing = mode == "existing" || !create && mode != "missing";
        var binding = mode switch
        {
            "unlabelled" => null,
            "different-keycloak" => $"v1:other:{data}:school_portal:{creator}",
            "different-creator" => $"v1:{Volume}:{data}:school_portal:{Owner}",
            "different-database" => $"v1:{Volume}:{data}:other:{creator}",
            _ => $"v1:{Volume}:{data}:school_portal:{creator}"
        };
        var commands = new List<string[]>();
        var createdAt = "created";
        var attached = false;
        var docker = new SupervisedDocker("unix:///var/run/docker.sock", (_, args) =>
        {
            commands.Add(args);
            if (args is ["volume", "create", "--label", var label, data])
            {
                existing = true;
                binding = mode == "create-race" ? null : label.Split('=')[1];
                return Task.FromResult(data);
            }
            return Task.FromResult(args switch
            {
                ["volume", "ls", ..] => (existing ? data : "") + (mode == "socket-exists" ? "\nmixed-socket-" + Owner : ""),
                ["volume", "inspect", var name] => SyntheticDockerVolumeInspection.Serialize(name, "/fixture/pg", createdAt, binding),
                ["image", "inspect", _] => JsonSerializer.Serialize(new[] { new { Id } }),
                ["ps", ..] => attached ? Id : "",
                _ => throw new InvalidOperationException()
            });
        });
        if (expected == "preflight")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => postgres.PreflightAsync(docker, default));
            Assert.DoesNotContain(commands, command => command[1] == "create");
            return;
        }
        await postgres.PreflightAsync(docker, default);
        if (mode == "replaced") createdAt = "changed";
        if (mode == "disappeared") existing = false;
        if (mode == "attached-after-preflight") attached = true;
        if (expected == "prepare")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                postgres.PrepareVolumeAsync(docker, mode == "secret-name" ? ["portal"] : [], default));
            if (mode != "create-race") Assert.DoesNotContain(commands, command => command[1] == "create");
            if (attached) Assert.Equal(2, commands.Count(command => command[0] == "ps"));
            return;
        }
        Assert.Equal("staged", expected);
        var observed = await postgres.PrepareVolumeAsync(docker, [], default);
        Assert.Equal($"v1:{Volume}:{data}:school_portal:{volume.CreatorOwnerId ?? Owner}", observed.PostgresBinding);
        Assert.Equal(create ? 1 : 0, commands.Count(command => command[1] == "create"));
    }

    [Fact]
    public void DatabaseMarkerRetainsBrandedLaunchProofAndFailsClosedOnIncompleteEvidence()
    {
        var manifest = "sha256:" + new string('b', 64);
        var server = new OwnedContainer(ServerRole, "branded", Id, manifest, manifest,
            "anchor", false, true, [], [])
        { BrandedLaunchDigest = new string('c', 64) };
        var data = new SupervisedVolume("portal-data", "local", "local", "created", "/fixture/pg")
        {
            PostgresBinding = $"v1:{Volume}:portal-data:school_portal:{Owner}"
        };
        var record = ActiveRecord.CreateReservation(Owner, "daemon", Volume, "/fixture", 2, 1) with
        {
            Schema = ActiveRecord.PostgresSchemaVersion,
            Volume = new(Volume, "created", "/fixture", new(1, 2, 3, 4, 5)),
            Postgres = data,
            Containers = [server],
            StagingComplete = true
        };
        Assert.True(JsonSerializer.Deserialize<ActiveRecord>(JsonSerializer.Serialize(record))!.IsEligibleForRecovery());
        Assert.False((record with { Containers = [server with { BrandedLaunchDigest = null }] }).IsEligibleForRecovery());
        Assert.False((record with { Containers = [server with { ImageId = "different" }] }).IsEligibleForRecovery());
        Assert.False((record with { Schema = ActiveRecord.BrandedSchemaVersion }).IsEligibleForRecovery());
        Assert.False((record with { Postgres = null }).IsEligibleForRecovery());
        Assert.False((record with { Postgres = data with { PostgresBinding = null } }).IsEligibleForRecovery());
        Assert.False((record with { Postgres = data with { Mountpoint = null! } }).IsEligibleForRecovery());
        Assert.False((record with { Postgres = data with { Mountpoint = "relative" } }).IsEligibleForRecovery());
        var socket = SupervisedPostgresDependency.SocketVolume(Owner);
        Assert.False((record with
        {
            Postgres = data with { Name = socket, PostgresBinding = $"v1:{Volume}:{socket}:school_portal:{Owner}" }
        }).IsEligibleForRecovery());
        Assert.False((record with
        {
            VolumeName = socket,
            Postgres = data with { PostgresBinding = $"v1:{socket}:portal-data:school_portal:{Owner}" }
        }).IsEligibleForRecovery());
        Assert.False((record with { Postgres = data with { Name = Volume } }).IsEligibleForRecovery());
        Assert.False((record with { Postgres = data with { CreatedAt = "" } }).IsEligibleForRecovery());
        Assert.False((record with { Postgres = data with { Scope = "global" } }).IsEligibleForRecovery());
        Assert.False((record with { Postgres = data with { Driver = "other" } }).IsEligibleForRecovery());
        Assert.False((record with { Postgres = data with { Name = "other" } }).IsEligibleForRecovery());
        Assert.False((record with { VolumeName = "other" }).IsEligibleForRecovery());
    }

    private static (SupervisedPostgresDependency Database, ExecutableResource Migration, ExecutableResource Mapping, ExecutableResource Web)
        CreateDependency(string root, AppSurfaceKeycloakPostgresVolume? volume = null)
    {
        var builder = SyntheticAspireHostFixture.CreateBuilder(root);
        var migration = builder.AddExecutable("migration", "unused", root);
        var mapping = builder.AddExecutable("mapping", "unused", root).Resource;
        var web = builder.AddExecutable("web", "unused", root).Resource;
        var database = new SupervisedPostgresDependency(builder, Owner, root, Volume, "school_portal",
            volume ?? AppSurfaceKeycloakPostgresVolume.Create("portal-data"), migration, mapping, web);
        return (database, migration.Resource, mapping, web);
    }
}
