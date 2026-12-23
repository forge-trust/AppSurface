using System.Collections.Immutable;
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
    [InlineData("missing")]
    [InlineData("same")]
    [InlineData("different")]
    [InlineData("wrong-key")]
    [InlineData("valid")]
    public async Task OnlyExplicitMatchingBindingsCanAddTheDatabaseEdge(string mode)
    {
        using var root = new TempDirectory();
        var builder = SyntheticAspireHostFixture.CreateBuilder(root.Path);
        IResourceBuilder<ParameterResource> Secret(string name) =>
            builder.AddParameter(name, () => throw new InvalidOperationException(), secret: true);
        var run = builder.AddAppSurfaceKeycloak("identity", builder.AddParameter("user", "admin"), Secret("admin"),
            new() { ClientSecret = Secret("client") }, options =>
            {
                options.PersistentVolumeName = Volume;
                options.ClientMode = KeycloakClientMode.Confidential;
                options.RequireIdentitySeed = true;
                options.SeededUsers.Clear();
                options.SupervisedExecution = new() { RunRoot = root.Path, LeaseRoot = root.Path };
            }).SupervisedRun!;

        Assert.Throws<AppSurfaceKeycloakException>(run.ComposePostgres);
        var database = Secret("database");
        var inputs = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty.Add("DatabasePassword", database);
        if (mode != "missing") inputs = inputs.Add("ReaderPassword", mode == "same" ? database : Secret("reader"));
        var step = new AppSurfaceKeycloakSupervisedWorkload("migrate", root.Path, "App.dll", []) { PrivateInputs = inputs };
        var migration = run.WithSeed(step);
        var seed = run.WithSeed(new("seed", root.Path, "Seed.dll", []));
        if (mode == "different") inputs = inputs.SetItem("DatabasePassword", Secret("replacement"));
        if (mode == "wrong-key") inputs = inputs.Remove("ReaderPassword").Add("Unknown", Secret("other"));
        var mapping = run.WithSeed(step with { Name = "mapping", PrivateInputs = inputs });
        var web = run.WithWeb(new("web", root.Path, "Web.dll", []));
        if (mode == "valid") run.ComposePostgres();
        Assert.Throws<AppSurfaceKeycloakException>(run.ComposePostgres);
        await using var app = builder.Build();
        Assert.False(Directory.Exists(run.RunDirectory));
        var databases = builder.Resources.Where(resource => resource.Name == "app-postgres");
        if (mode != "valid")
        {
            Assert.Empty(databases);
            return;
        }

        var postgres = Assert.IsType<ContainerResource>(Assert.Single(databases));
        Assert.Empty(postgres.Annotations.OfType<EndpointAnnotation>());
        Assert.Contains(migration.Resource.Annotations.OfType<WaitAnnotation>(), edge =>
            edge.WaitType == WaitType.WaitUntilHealthy && edge.Resource == postgres);
        var chain = new[] { run.RealmReady.Resource, migration, seed, mapping, web };
        for (var index = 1; index < chain.Length; index++)
            Assert.Same(chain[index - 1].Resource, Assert.Single(chain[index].Resource.Annotations.OfType<WaitAnnotation>(),
                edge => edge.WaitType == WaitType.WaitForCompletion).Resource);
    }

    [Fact]
    public async Task OnlyNamedConsumersReceiveTheReadOnlySocketAndOnlyWebGetsTheReader()
    {
        using var root = new TempDirectory();
        var builder = SyntheticAspireHostFixture.CreateBuilder(root.Path);
        var migration = builder.AddExecutable("migration", "unused", root.Path);
        var mapping = builder.AddExecutable("mapping", "unused", root.Path);
        var web = builder.AddExecutable("web", "unused", root.Path);
        var postgres = new SupervisedPostgresDependency(builder, Owner, root.Path, Volume, migration, mapping.Resource, web.Resource);
        var mounts = new List<OwnedMount>();
        postgres.AddMounts(new ExecutableResource("seed", "unused", root.Path), mounts);
        Assert.Empty(mounts);
        foreach (var consumer in new[] { migration, mapping })
        {
            postgres.AddMounts(consumer.Resource, mounts);
            Assert.Equal(new OwnedMount("mixed-socket-" + Owner, "/var/run/postgresql", false, true), Assert.Single(mounts));
            mounts.Clear();
        }
        postgres.AddMounts(web.Resource, mounts);
        Assert.Equal(2, mounts.Count);
        Assert.Contains(new OwnedMount(TestPathUtils.PathUnder(root.Path, "private-reader"), "/proof/database", false, false), mounts);
        var inputs = new Dictionary<string, string> { ["DatabasePassword"] = "same", ["ReaderPassword"] = "same" };
        if (OperatingSystem.IsMacOS())
        {
            Assert.Throws<InvalidOperationException>(() => postgres.Stage(inputs));
            inputs["ReaderPassword"] = "reader-only";
            postgres.Stage(inputs);
            var path = TestPathUtils.PathUnder(root.Path, "private-reader", "password");
            Assert.Equal("reader-only", await File.ReadAllTextAsync(path));
            Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(path));
        }
        else Assert.Throws<PlatformNotSupportedException>(() => postgres.Stage(inputs));
    }

    [Theory]
    [InlineData("replace-mount")]
    [InlineData("override-args")]
    [InlineData("override-image")]
    public async Task ModifiedLaunchDeclarationIsRejectedBeforeInventory(string change)
    {
        using var root = new TempDirectory();
        var builder = SyntheticAspireHostFixture.CreateBuilder(root.Path);
        var migration = builder.AddExecutable("migration", "unused", root.Path);
        var mapping = builder.AddExecutable("mapping", "unused", root.Path);
        var web = builder.AddExecutable("web", "unused", root.Path);
        var postgres = new SupervisedPostgresDependency(builder, Owner, root.Path, Volume, migration, mapping.Resource, web.Resource);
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

        var docker = new SupervisedDocker("unix:///var/run/docker.sock", (_, _) => throw new IOException());
        await Assert.ThrowsAsync<InvalidOperationException>(() => postgres.PreflightAsync(docker, CancellationToken.None));
    }

    [Theory]
    [InlineData("unhealthy")]
    [InlineData("starting")]
    [InlineData("changed-id")]
    [InlineData("changed-name")]
    [InlineData("published-port")]
    [InlineData("healthy")]
    public async Task OnlyTheExpectedRunningServerCanReleaseTheGate(string state)
    {
        using var root = new TempDirectory();
        var builder = SyntheticAspireHostFixture.CreateBuilder(root.Path);
        var migration = builder.AddExecutable("migration", "unused", root.Path);
        var mapping = builder.AddExecutable("mapping", "unused", root.Path);
        var web = builder.AddExecutable("web", "unused", root.Path);
        var postgres = new SupervisedPostgresDependency(builder, Owner, root.Path, Volume, migration, mapping.Resource, web.Resource);
        var attached = false;
        var status = "starting";
        var docker = new SupervisedDocker("unix:///var/run/docker.sock", (_, args) => Task.FromResult(args[0] switch
        {
            "ps" => attached ? Id : "",
            "volume" => "",
            "inspect" => status,
            _ => throw new InvalidOperationException()
        }));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = deadline.Token;
        await Assert.ThrowsAsync<InvalidOperationException>(() => postgres.RequireHealthyAsync(docker, ct));
        await postgres.PreflightAsync(docker, ct);
        await postgres.VerifyDetachedAsync(docker, ct);
        attached = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => postgres.PreflightAsync(docker, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => postgres.VerifyDetachedAsync(docker, ct));
        var healthy = $"{Id} /mixed-pg-{Owner} true 0 healthy";
        status = healthy;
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
}
