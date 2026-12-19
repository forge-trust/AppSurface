using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Keycloak;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests;

public sealed class AppSurfaceKeycloakSupervisedApiTests
{
    [Theory]
    [InlineData("sample$$word", @"sample\\$\\$word")]
    [InlineData("sample${placeholder}", @"sample\\${placeholder}")]
    [InlineData(@"value\text", @"value\\text")]
    [InlineData("  value", @"\  value")]
    public void KeycloakConfigPreservesPropertiesAndExpressionCharacters(string input, string encoded)
    {
        Assert.Equal(encoded, SupervisedKeycloakRunStager.EscapeKeycloakConfigValue(input));
    }

    [Theory]
    [InlineData("anchor")]
    [InlineData("server")]
    [InlineData("worker")]
    [InlineData("workloads")]
    public void WorkloadPrivateMountLivesInADedicatedDirectory(string name)
    {
        using var run = new TempDirectory();
        var plan = new SupervisedKeycloakRunLayout.WorkloadPlan(Workload(run.Path, name), web: false);
        var input = Assert.IsType<SupervisedKeycloakRunLayout.MountedFile>(plan.PrivateInput);
        var workloadPath = input.Mount.HostPath(run.Path);

        Assert.Equal(TestPathUtils.PathUnder(run.Path, "payload-" + name), plan.Payload.HostPath(run.Path));
        Assert.Equal(TestPathUtils.PathUnder(run.Path, "private-workloads", name), workloadPath);
        Assert.Equal("/proof/private/input.json", input.ContainerPath);
        foreach (var reservedPath in new[]
                 {
                     SupervisedKeycloakRunLayout.AnchorPrivate,
                     SupervisedKeycloakRunLayout.ServerPrivate,
                     SupervisedKeycloakRunLayout.WorkerPrivate
                 }.Select(reserved => reserved.HostPath(run.Path)))
        {
            Assert.NotEqual(reservedPath, workloadPath);
            Assert.False(workloadPath.StartsWith(reservedPath + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("observation", true, false)]
    [InlineData("initialization", true, true)]
    [InlineData("observation", false, false)]
    [InlineData("initialization", false, false)]
    public void OnlyIsolatedVolumeHelpersMayUseReservedRoles(string role, bool isolated, bool mayInitialize)
    {
        var intent = new SupervisedKeycloakOwnership.OwnedContainer(role, "fixture", null, "fixture-image", "fixture-id",
            isolated ? null : "joined-anchor", isolated, false, [], []);
        var profile = new SupervisedKeycloakContainerProfile(intent);

        Assert.Equal(isolated, profile.HasValidRole);
        Assert.Equal(isolated, profile.VolumeHelper);
        if (!isolated) return;

        var arguments = profile.CreateArguments("fixture-owner", false, ["fixture-operation"], null);
        Assert.Contains("--read-only", arguments);
        Assert.Contains("none", arguments);
        Assert.Contains("0:0", arguments);
        Assert.Equal(mayInitialize, arguments.Contains("CHOWN", StringComparer.Ordinal));
        Assert.Equal(mayInitialize, arguments.Contains("FOWNER", StringComparer.Ordinal));
    }

    [Fact]
    public void ProfileMatchChecksObservedExecutionSettingsAndLimits()
    {
        var expected = new SupervisedKeycloakOwnership.OwnedContainer(
            "observation", "fixture", "fixture-id", "fixture-image", "image-id", null, Init: true, Server: false, [], []);
        var profile = new SupervisedKeycloakContainerProfile(expected);
        var execution = new SupervisedContainerExecutionSettings("fixture-image", "image-id", "private", "none",
            Init: true, RestartPolicy: "no", Privileged: false, ReadonlyRoot: true, User: "0:0");
        var proof = new SupervisedContainerProfileProof(execution, null, ["ALL"], ["no-new-privileges"],
            256, 512L * 1024 * 1024, 0, [], []);
        Assert.True(profile.Matches(proof));
        Assert.False(profile.Matches(proof with { ProcessLimit = 0 }));
        Assert.False(profile.Matches(proof with { Execution = execution with { User = "1000" } }));
    }

    [Theory]
    [InlineData(false, false, false, 0, "exited", true)]
    [InlineData(false, false, false, 0, "created", true)]
    [InlineData(true, false, false, 42, "running", false)]
    [InlineData(false, true, false, 0, "exited", false)]
    [InlineData(false, false, true, 0, "exited", false)]
    [InlineData(false, false, false, 42, "exited", false)]
    [InlineData(false, false, false, 0, "dead", false)]
    public void DefiniteStoppedObservationRejectsUncertainStates(bool running, bool paused, bool restarting, int pid, string status, bool accepted)
    {
        var snapshot = new SupervisedContainerState("id", "name", running, paused, restarting, pid, status, null);
        if (accepted) snapshot.RequireStoppedState();
        else
        {
            Assert.Throws<IOException>(snapshot.RequireStoppedState);
            Assert.Throws<IOException>(() => snapshot.GetStoppedExitCode());
        }
    }

    [Theory]
    [InlineData("created", 0, null)]
    [InlineData("exited", null, null)]
    [InlineData("exited", 0, 0)]
    [InlineData("exited", 7, 7)]
    public void StoppedExitCodeRequiresAnExplicitExit(string status, int? recordedCode, int? expectedCode)
    {
        var snapshot = new SupervisedContainerState("id", "name", Running: false, Paused: false,
            Restarting: false, HostPid: 0, Status: status, ExitCode: recordedCode);

        Assert.Equal(expectedCode, snapshot.GetStoppedExitCode());
    }

    [Theory]
    [InlineData(KeycloakClientMode.Public)]
    [InlineData(KeycloakClientMode.Confidential)]
    public async Task RegistrationAndBuildDoNotResolveOrStageAndPreserveCompletionChain(KeycloakClientMode mode)
    {
        using var folder = new TempDirectory();
        var builder = Builder();
        var resolutions = 0;
        var user = builder.AddParameter("user", () => { resolutions++; return "admin"; });
        var password = builder.AddParameter("password", () => { resolutions++; return "private"; }, secret: true);
        var client = mode == KeycloakClientMode.Confidential
            ? builder.AddParameter("client", () => { resolutions++; return "private-client"; }, secret: true)
            : null;
        var execution = new AppSurfaceKeycloakSupervisedOptions { LeaseRoot = TestPathUtils.PathUnder(folder.Path, "leases"), RunRoot = TestPathUtils.PathUnder(folder.Path, "runs") };
        var wrapper = builder.AddAppSurfaceKeycloak("identity", user, password, new() { ClientSecret = client }, o =>
        {
            Configure(o, execution);
            o.ClientMode = mode;
        });
        var run = Assert.IsType<AppSurfaceKeycloakSupervisedRun>(wrapper.SupervisedRun);
        var expectedDirectory = run.RunDirectory;
        execution.RunRoot = TestPathUtils.PathUnder(folder.Path, "mutated");
        var seed = run.WithSeed(Workload(folder.Path, "required-seed") with
        {
            PrivateInputs = new Dictionary<string, IResourceBuilder<ParameterResource>> { ["AdminUsername"] = user, ["AdminPassword"] = password }.ToImmutableDictionary()
        });
        var web = run.WithWeb(Workload(folder.Path, "real-web"));

        await using var app = builder.Build();

        Assert.Equal(0, resolutions);
        Assert.False(Directory.Exists(expectedDirectory));
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Path));
        Assert.StartsWith(TestPathUtils.PathUnder(folder.Path, "runs"), expectedDirectory, StringComparison.Ordinal);
        Assert.Same(wrapper.RealmReady(), run.RealmReady);
        var readinessError = Assert.Throws<InvalidOperationException>(() => wrapper.Readiness);
        var importError = Assert.Throws<InvalidOperationException>(() => wrapper.RealmImportFile);
        Assert.Contains("RealmReady()", readinessError.Message, StringComparison.Ordinal);
        Assert.Contains("RealmReady()", importError.Message, StringComparison.Ordinal);
        Assert.Same(run.RealmReady.Resource.Resource, Assert.Single(seed.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        Assert.Same(seed.Resource, Assert.Single(web.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        Assert.Empty(wrapper.Resource.Resource.Annotations.OfType<EnvironmentCallbackAnnotation>());
        Assert.Throws<AppSurfaceKeycloakException>(() => run.WithSeed(Workload(folder.Path, "late-seed")));
        Assert.Throws<AppSurfaceKeycloakException>(() => wrapper.WithLocalSeed("legacy", _ => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void NonlocalEnvironmentRejectsBeforeResourcesOrEffects(string environment)
    {
        using var folder = new TempDirectory();
        var builder = Builder(environment);
        var user = builder.AddParameter("user", () => throw new InvalidOperationException());
        var password = builder.AddParameter("password", () => throw new InvalidOperationException(), secret: true);
        var client = builder.AddParameter("client", () => throw new InvalidOperationException(), secret: true);

        Assert.Throws<AppSurfaceKeycloakException>(() => builder.AddAppSurfaceKeycloak("identity", user, password,
            new() { ClientSecret = client }, o => Configure(o, new() { LeaseRoot = folder.Path, RunRoot = folder.Path })));

        Assert.DoesNotContain(builder.Resources, resource => resource is ContainerResource or ExecutableResource);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Path));
    }

    [Theory]
    [InlineData("public-with-secret", AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding, "credential bindings")]
    [InlineData("missing-seed", AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, nameof(AppSurfaceKeycloakOptions.SeededUsers))]
    [InlineData("unbound-profile", AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding, nameof(AppSurfaceKeycloakOptions.SupervisedExecution))]
    [InlineData("bad-pin", AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding, "SupervisedExecution.RuntimeImage")]
    public void UnsupportedProfilesFailWithoutCreatingResources(string invalid, string code, string setting)
    {
        using var folder = new TempDirectory();
        var builder = Builder();
        var user = builder.AddParameter("user", () => "admin");
        var password = builder.AddParameter("password", () => "private", secret: true);
        var client = builder.AddParameter("client", () => "private-client", secret: true);

        var error = Assert.Throws<AppSurfaceKeycloakException>(() => builder.AddAppSurfaceKeycloak("identity", user, password, new() { ClientSecret = client }, o =>
        {
            var execution = new AppSurfaceKeycloakSupervisedOptions { LeaseRoot = folder.Path, RunRoot = folder.Path };
            Configure(o, execution);
            if (invalid == "public-with-secret") o.ClientMode = KeycloakClientMode.Public;
            if (invalid == "missing-seed") o.RequireIdentitySeed = false;
            if (invalid == "unbound-profile") o.SupervisedExecution = null;
            if (invalid == "bad-pin") execution.RuntimeImage = "example.invalid/image@sha256:bad";
        }));
        Assert.Equal(code, error.Code);
        Assert.Contains(setting, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("example.invalid/image@sha256:bad", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(builder.Resources, resource => resource is ContainerResource or ExecutableResource);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Path));
    }

    [Theory]
    [InlineData("invalid-name", "resource name", "ASCII letters, digits, or hyphens")]
    [InlineData("seeded-users", nameof(AppSurfaceKeycloakOptions.SeededUsers), "Clear SeededUsers")]
    [InlineData("missing-required-seed", nameof(AppSurfaceKeycloakOptions.RequireIdentitySeed), "Set RequireIdentitySeed to true")]
    public void DirectRegistrationRejectsUnsupportedSnapshotsBeforeAddingResources(string invalid, string setting, string fix)
    {
        using var folder = new TempDirectory();
        var builder = Builder();
        var (registration, bindings) = RegistrationSnapshot(builder, folder.Path, options =>
        {
            if (invalid == "seeded-users")
                options.SeededUsers.Add(new("fixture-user", "fixture-password", "fixture-subject", "Fixture User"));
        });
        var name = invalid == "invalid-name" ? "identity_with_underscore" : "identity";
        if (invalid == "missing-required-seed") registration.Options.RequireIdentitySeed = false;
        var resources = builder.Resources.ToArray();

        var error = Assert.Throws<AppSurfaceKeycloakException>(() =>
            AppSurfaceKeycloakSupervisedRun.Register(builder, name, registration, bindings));

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding, error.Code);
        Assert.Contains(setting, error.Message, StringComparison.Ordinal);
        Assert.Contains(fix, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("identity_with_underscore", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-password", error.Message, StringComparison.Ordinal);
        Assert.Equal(resources, builder.Resources.ToArray());
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Path));
    }

    [Theory]
    [InlineData("http://localhost:18443/realms/fixture-realm")]
    [InlineData("https://localhost:18444/realms/fixture-realm")]
    [InlineData("https://localhost:18443/realms/another-realm")]
    [InlineData("https://unapproved.example.net/realms/fixture-realm")]
    [InlineData("https://user@localhost:18443/realms/fixture-realm")]
    [InlineData("https://localhost:18443/realms/fixture-realm?query=1")]
    [InlineData("https://localhost:18443/realms/fixture-realm#fragment")]
    public void DirectRegistrationRefusesUnsupportedIssuerSnapshots(string authority)
    {
        using var folder = new TempDirectory();
        var builder = Builder();
        var (registration, bindings) = RegistrationSnapshot(builder, folder.Path, options =>
        {
            options.Realm = "fixture-realm";
            options.KeycloakPort = 18443;
        });
        registration.Options.Authority = new Uri(authority);
        var resources = builder.Resources.ToArray();

        var error = Assert.Throws<AppSurfaceKeycloakException>(() =>
            AppSurfaceKeycloakSupervisedRun.Register(builder, "identity", registration, bindings));

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding, error.Code);
        Assert.Contains(nameof(AppSurfaceKeycloakOptions.Authority), error.Message, StringComparison.Ordinal);
        Assert.Contains("approved HTTPS origin", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(authority, error.Message, StringComparison.Ordinal);
        Assert.Equal(resources, builder.Resources.ToArray());
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Path));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("https://localhost:18443/realms/fixture-realm", true)]
    [InlineData("https://127.0.0.1:18443/realms/fixture-realm", false)]
    [InlineData("http://localhost:18443/realms/fixture-realm", false)]
    [InlineData("https://localhost:18444/realms/fixture-realm", false)]
    [InlineData("https://localhost:18443/realms/another-realm", false)]
    public void LocalIssuerMustMatchTheConfiguredRealmAndTransport(string? authority, bool accepted)
    {
        using var folder = new TempDirectory();
        var builder = Builder();
        AppSurfaceKeycloakResource Register() => RegisterPublicKeycloak(builder, folder.Path, options =>
        {
            options.Realm = "fixture-realm";
            options.KeycloakPort = 18443;
            options.Authority = authority is null ? null : new Uri(authority);
        });

        if (accepted)
        {
            var wrapper = Register();
            Assert.NotNull(wrapper.SupervisedRun);
            Assert.Equal("https://localhost:18443/realms/fixture-realm", wrapper.Configuration.Authority);
        }
        else
        {
            var error = Assert.Throws<AppSurfaceKeycloakException>(() => Register());
            Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidOptions, error.Code);
            Assert.DoesNotContain(builder.Resources, resource => resource is ContainerResource or ExecutableResource);
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Path));
    }

    [Theory]
    [InlineData("theme-source", true)]
    [InlineData("theme,source", false)]
    public void SupervisedThemeSourceMustBeSafeForMountArguments(string directoryName, bool accepted)
    {
        using var folder = new TempDirectory();
        using var themeFolder = new TempDirectory();
        var source = TestPathUtils.PathUnder(themeFolder.Path, directoryName);
        Directory.CreateDirectory(TestPathUtils.PathUnder(source, "login"));
        File.WriteAllText(TestPathUtils.PathUnder(source, "login", "theme.properties"), "parent=keycloak\n");
        var image = $"quay.io/keycloak/keycloak:26.6@sha256:{new string('a', 64)}";
        var builder = Builder();
        AppSurfaceKeycloakResource Register() => RegisterPublicKeycloak(builder, folder.Path, options =>
        {
            options.SupervisedExecution!.KeycloakImage = image;
            options.LoginTheme = AppSurfaceKeycloakThemeOptions.Login(
                "fixture-theme", source, AppSurfaceKeycloakImageReference.Parse(image));
            options.LoginTheme.Platform = "linux/arm64";
        });

        if (accepted)
        {
            var theme = Assert.IsType<AppSurfaceKeycloakThemeRegistration>(Register().Theme);
            Assert.Equal("fixture-theme", theme.Name);
        }
        else
        {
            var error = Assert.Throws<AppSurfaceKeycloakException>(() => Register());
            Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding, error.Code);
            Assert.Contains("LoginTheme.SourceDirectory", error.Message, StringComparison.Ordinal);
            Assert.Contains("without commas or control characters", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(source, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(builder.Resources, resource => resource is ContainerResource or ExecutableResource);
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Path));
    }

    [Theory]
    [InlineData("relative-lease", nameof(AppSurfaceKeycloakSupervisedOptions.LeaseRoot))]
    [InlineData("relative-run", nameof(AppSurfaceKeycloakSupervisedOptions.RunRoot))]
    [InlineData("comma-in-root", nameof(AppSurfaceKeycloakSupervisedOptions.RunRoot))]
    [InlineData("control-in-root", nameof(AppSurfaceKeycloakSupervisedOptions.LeaseRoot))]
    [InlineData("empty-image", nameof(AppSurfaceKeycloakSupervisedOptions.RuntimeImage))]
    [InlineData("image-with-space", nameof(AppSurfaceKeycloakSupervisedOptions.RuntimeImage))]
    [InlineData("image-with-control", nameof(AppSurfaceKeycloakSupervisedOptions.RuntimeImage))]
    [InlineData("image-without-name", nameof(AppSurfaceKeycloakSupervisedOptions.RuntimeImage))]
    [InlineData("image-without-digest", nameof(AppSurfaceKeycloakSupervisedOptions.KeycloakImage))]
    [InlineData("image-with-duplicate-digest", nameof(AppSurfaceKeycloakSupervisedOptions.KeycloakImage))]
    [InlineData("image-with-short-digest", nameof(AppSurfaceKeycloakSupervisedOptions.KeycloakImage))]
    [InlineData("image-with-invalid-digest", nameof(AppSurfaceKeycloakSupervisedOptions.KeycloakImage))]
    [InlineData("unbounded-ready-timeout", nameof(AppSurfaceKeycloakSupervisedOptions.TransportReadyTimeout))]
    [InlineData("unbounded-seed-timeout", nameof(AppSurfaceKeycloakSupervisedOptions.LocalSeedTimeout))]
    [InlineData("zero-ready-timeout", nameof(AppSurfaceKeycloakSupervisedOptions.TransportReadyTimeout))]
    [InlineData("zero-seed-timeout", nameof(AppSurfaceKeycloakSupervisedOptions.LocalSeedTimeout))]
    public void SupervisedExecutionRejectsUnsafeRootsImagesAndDeadlines(string input, string optionName)
    {
        using var directory = new TempDirectory();
        var execution = new AppSurfaceKeycloakSupervisedOptions
        {
            LeaseRoot = TestPathUtils.PathUnder(directory.Path, "leases"),
            RunRoot = TestPathUtils.PathUnder(directory.Path, "runs")
        };
        switch (input)
        {
            case "relative-lease": execution.LeaseRoot = "leases"; break;
            case "relative-run": execution.RunRoot = "runs"; break;
            case "comma-in-root": execution.RunRoot += ",invalid-execution-value"; break;
            case "control-in-root": execution.LeaseRoot += "\ninvalid-execution-value"; break;
            case "empty-image": execution.RuntimeImage = ""; break;
            case "image-with-space": execution.RuntimeImage += " "; break;
            case "image-with-control": execution.RuntimeImage += "\0"; break;
            case "image-without-name": execution.RuntimeImage = "@sha256:" + new string('a', 64); break;
            case "image-without-digest": execution.KeycloakImage = "registry.invalid/invalid-execution-value:latest"; break;
            case "image-with-duplicate-digest": execution.KeycloakImage += "@sha256:" + new string('a', 64); break;
            case "image-with-short-digest": execution.KeycloakImage = "quay.io/keycloak/keycloak@sha256:a"; break;
            case "image-with-invalid-digest": execution.KeycloakImage = "quay.io/keycloak/keycloak@sha256:" + new string('g', 64); break;
            case "unbounded-ready-timeout": execution.TransportReadyTimeout = TimeSpan.FromMinutes(11); break;
            case "unbounded-seed-timeout": execution.LocalSeedTimeout = TimeSpan.FromMinutes(11); break;
            case "zero-ready-timeout": execution.TransportReadyTimeout = TimeSpan.Zero; break;
            case "zero-seed-timeout": execution.LocalSeedTimeout = TimeSpan.Zero; break;
            default: throw new ArgumentOutOfRangeException(nameof(input));
        }

        var error = Assert.Throws<AppSurfaceKeycloakException>(() => execution.Snapshot());

        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding, error.Code);
        Assert.Contains($"SupervisedExecution.{optionName} is invalid", error.Message, StringComparison.Ordinal);
        var guidance = optionName switch
        {
            nameof(AppSurfaceKeycloakSupervisedOptions.LeaseRoot) or nameof(AppSurfaceKeycloakSupervisedOptions.RunRoot) =>
                "fully qualified path",
            nameof(AppSurfaceKeycloakSupervisedOptions.KeycloakImage) or nameof(AppSurfaceKeycloakSupervisedOptions.RuntimeImage) =>
                "64 lowercase hexadecimal characters",
            _ => "greater than zero and at most 10 minutes"
        };
        Assert.Contains(guidance, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("invalid-execution-value", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory.Path));
    }

    [Theory]
    [InlineData("keycloak")]
    [InlineData("registry.invalid/team/keycloak:custom")]
    public void SupervisedOptionsPreserveTheSuppliedDockerReference(string name)
    {
        var image = name + "@sha256:" + new string('a', 64);
        var options = new AppSurfaceKeycloakSupervisedOptions { KeycloakImage = image, RuntimeImage = image };

        var snapshot = options.Snapshot();

        Assert.Equal(image, snapshot.KeycloakImage);
        Assert.Equal(image, snapshot.RuntimeImage);
        Assert.Equal(image, options.SnapshotOwnership().RuntimeImage);
    }

    [Theory]
    [InlineData("blank")]
    [InlineData("space")]
    [InlineData("ambiguous-digest")]
    [InlineData("invalid-registry")]
    public void SupervisedThemeRejectsAnInvalidExecutionImageBeforeAccessingAssets(string input)
    {
        using var directory = new TempDirectory();
        var pin = "@sha256:" + new string('a', 64);
        var theme = AppSurfaceKeycloakThemeOptions.Login("fixture-theme", directory.Path,
            AppSurfaceKeycloakImageReference.Parse("quay.io/keycloak/keycloak:26.6" + pin));
        theme.Platform = "linux/arm64";
        var execution = new AppSurfaceKeycloakSupervisedOptions
        {
            KeycloakImage = input switch
            {
                "blank" => "",
                "space" => "quay.io/keycloak/key cloak" + pin,
                "ambiguous-digest" => "quay.io/keycloak/keycloak" + pin + pin,
                "invalid-registry" => "keycloak" + pin,
                _ => throw new ArgumentOutOfRangeException(nameof(input))
            }
        };

        var error = Assert.Throws<AppSurfaceKeycloakException>(() => theme.CreateSupervisedRegistration(directory.Path, execution));

        Assert.Contains("SupervisedExecution.KeycloakImage", error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory.Path));
    }

    [Theory]
    [InlineData(null, true, true, false)]
    [InlineData("https://app.example.net", true, true, true)]
    [InlineData("https://app.example.net/", true, true, false)]
    [InlineData("https://unapproved.example.net", true, true, false)]
    [InlineData("https://app.example.net", false, true, false)]
    [InlineData("https://app.example.net", true, false, false)]
    public void PublicWebOriginRequiresExactApprovedCallbacks(
        string? webOrigin, bool hasSignIn, bool hasSignOut, bool accepted)
    {
        const string approved = "https://app.example.net";
        var options = new AppSurfaceKeycloakOptions
        {
            Realm = "example-realm",
            Authority = new Uri("https://auth.example.net/realms/example-realm")
        };
        options.ApprovedHttpsOrigins.Add(new Uri("https://auth.example.net"));
        options.ApprovedHttpsOrigins.Add(new Uri(approved));
        if (hasSignIn) options.RedirectUris.Add(new Uri(approved + options.CallbackPath));
        if (hasSignOut) options.PostLogoutRedirectUris.Add(new Uri(approved + options.SignedOutCallbackPath));
        var inputs = new Dictionary<string, string>();
        if (webOrigin is not null) inputs.Add("PublicWebOrigin", webOrigin);

        if (accepted) AppSurfaceKeycloakSupervisedRun.ValidatePublicWebOrigin(options, inputs);
        else Assert.Throws<AppSurfaceKeycloakException>(() =>
            AppSurfaceKeycloakSupervisedRun.ValidatePublicWebOrigin(options, inputs));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PayloadLinksAreRejectedBeforeAnyCopy(bool directoryLink)
    {
        using var folder = new TempDirectory();
        var source = TestPathUtils.PathUnder(folder.Path, "source");
        var outside = TestPathUtils.PathUnder(folder.Path, "outside");
        var destination = TestPathUtils.PathUnder(folder.Path, "destination");
        Directory.CreateDirectory(source); Directory.CreateDirectory(outside); Directory.CreateDirectory(destination);
        File.WriteAllText(TestPathUtils.PathUnder(outside, "private"), "must-not-copy");
        if (directoryLink) Directory.CreateSymbolicLink(TestPathUtils.PathUnder(source, "nested"), outside);
        else File.CreateSymbolicLink(TestPathUtils.PathUnder(source, "linked"), TestPathUtils.PathUnder(outside, "private"));

        await Assert.ThrowsAsync<IOException>(() =>
            SupervisedKeycloakRunStager.CopyPayloadAsync(source, destination, CancellationToken.None));

        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
        Assert.Equal("must-not-copy", File.ReadAllText(TestPathUtils.PathUnder(outside, "private")));
    }

    [Fact]
    public async Task PayloadCopyPreservesNestedClosureOnTheQualifiedHost()
    {
        using var folder = new TempDirectory();
        var source = TestPathUtils.PathUnder(folder.Path, "source"); var destination = TestPathUtils.PathUnder(folder.Path, "destination");
        Directory.CreateDirectory(TestPathUtils.PathUnder(source, "nested")); Directory.CreateDirectory(destination);
        var original = TestPathUtils.PathUnder(source, "nested", "data.bin");
        File.WriteAllBytes(original, [0, 10, 255]);

        if (!IsQualifiedPayloadCopyHost)
        {
            await Assert.ThrowsAsync<PlatformNotSupportedException>(() =>
                SupervisedKeycloakRunStager.CopyPayloadAsync(source, destination, CancellationToken.None));
            Assert.Empty(Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories));
            Assert.Equal(new byte[] { 0, 10, 255 }, File.ReadAllBytes(original));
            return;
        }

        await SupervisedKeycloakRunStager.CopyPayloadAsync(source, destination, CancellationToken.None);

        Assert.Equal(new byte[] { 0, 10, 255 }, File.ReadAllBytes(TestPathUtils.PathUnder(destination, "nested", "data.bin")));
        Assert.Equal(new byte[] { 0, 10, 255 }, File.ReadAllBytes(original));
    }

    [Fact]
    public async Task PayloadCopyRejectsFifoWithoutWaitingForAWriter()
    {
        if (!IsQualifiedPayloadCopyHost) return;
        using var folder = new TempDirectory();
        var source = TestPathUtils.PathUnder(folder.Path, "source");
        var destination = TestPathUtils.PathUnder(folder.Path, "destination");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destination);
        var fifo = TestPathUtils.PathUnder(source, "leftover.pipe");
        Assert.Equal(0, mkfifo(fifo, 0x180u));

        await Assert.ThrowsAsync<IOException>(() =>
            SupervisedKeycloakRunStager.CopyPayloadAsync(source, destination, CancellationToken.None));
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
    }

    [Fact]
    public async Task PayloadFileCopyObservesCancellationAfterWritingTheFirstByte()
    {
        using var folder = new TempDirectory();
        using var cancellation = new CancellationTokenSource();
        using var input = new CancelOnSecondReadStream(cancellation);
        using var output = File.Create(TestPathUtils.PathUnder(folder.Path, "payload"));

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SupervisedKeycloakRunStager.CopyFileContentsAsync(input, output, cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(1, input.Position);
        Assert.Equal(1, output.Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(128 * 1024 + 3)]
    public async Task StagedAssemblyMatchesPackagedBytes(int length)
    {
        var bytes = new byte[length];
        Array.Fill(bytes, (byte)0xa5);
        using var staged = new MemoryStream(bytes);
        using var packaged = new MemoryStream(bytes);

        Assert.True(await SupervisedKeycloakRunStager.HaveSameAssemblyBytesAsync(staged, packaged, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StagedAssemblyRejectsDifferentLengthOrFinalByte(bool sameLength)
    {
        var bytes = new byte[128 * 1024 + 3];
        var stagedBytes = sameLength ? (byte[])bytes.Clone() : bytes[..^1];
        if (sameLength) stagedBytes[^1] = 1;
        using var staged = new MemoryStream(stagedBytes);
        using var packaged = new MemoryStream(bytes);

        Assert.False(await SupervisedKeycloakRunStager.HaveSameAssemblyBytesAsync(staged, packaged, CancellationToken.None));
    }

    [Fact]
    public async Task StagedAssemblyComparisonObservesCancellationDuringRead()
    {
        using var cancellation = new CancellationTokenSource();
        using var staged = new CancelOnSecondReadStream(cancellation);
        using var packaged = new MemoryStream([1, 2]);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SupervisedKeycloakRunStager.HaveSameAssemblyBytesAsync(staged, packaged, cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(1, staged.Position);
    }

    private sealed class CancelOnSecondReadStream(CancellationTokenSource cancellation) : MemoryStream([1, 2])
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position != 0) cancellation.Cancel();
            return base.ReadAsync(buffer[..1], cancellationToken);
        }
    }

    private static bool IsQualifiedPayloadCopyHost =>
        OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    [DllImport("libSystem.B.dylib", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int mkfifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [Theory]
    [InlineData("a:b.dll")]
    [InlineData(@"\data.bin")]
    public async Task PayloadCopyPreservesNativeUnixNames(string fileName)
    {
        if (!IsQualifiedPayloadCopyHost) return;

        using var folder = new TempDirectory();
        var source = TestPathUtils.PathUnder(folder.Path, "source");
        var destination = TestPathUtils.PathUnder(folder.Path, "destination");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destination);
        // The fixture must use native filesystem semantics for names the shared helper rejects.
        var original = Path.GetFullPath(fileName, source);
        File.WriteAllText(original, "payload");

        await SupervisedKeycloakRunStager.CopyPayloadAsync(source, destination, CancellationToken.None);

        var copy = Assert.Single(Directory.EnumerateFiles(destination));
        Assert.Equal(fileName, Path.GetFileName(copy));
        Assert.Equal("payload", File.ReadAllText(copy));
        Assert.Equal("payload", File.ReadAllText(original));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BoundAuthenticationSecretsCannotBecomePublicMetadata(bool key)
    {
        const string secret = "synthetic-authentication-credential";
        var input = new Dictionary<string, string> { [key ? "prefix-" + secret : "PublicName"] = key ? "safe" : "prefix-" + secret + "-suffix" };
        var error = Assert.Throws<AppSurfaceKeycloakException>(() => SupervisedKeycloakRunStager.EnsurePublicInputsSafe(input, [secret]));
        Assert.DoesNotContain(secret, error.ToString(), StringComparison.Ordinal);
        SupervisedKeycloakRunStager.EnsurePublicInputsSafe(new Dictionary<string, string> { { "Username", "synthetic-user" } }, [secret]);
    }

    [Fact]
    public void PublicInputsRejectAmbiguousNamesAndUnboundedMetadataBeforeStaging()
    {
        using var folder = new TempDirectory();
        var run = PublicRun(Builder(), folder.Path);
        var inputsAtLimit = Enumerable.Range(0, 31).ToDictionary(number => $"Field{number}", _ => "value");
        inputsAtLimit.Add(new string('x', 128), new string('x', 4096));
        Assert.Same(run, run.WithPublicInputs(inputsAtLimit));
        Assert.Throws<ArgumentNullException>(() => run.WithPublicInputs(null!));

        IReadOnlyDictionary<string, string>[] invalidInputs =
        [
            new Dictionary<string, string> { ["Caption"] = "one", ["caption"] = "two" },
            new Dictionary<string, string> { [" "] = "value" },
            new Dictionary<string, string> { [new string('x', 129)] = "value" },
            new Dictionary<string, string> { ["Caption"] = null! },
            new Dictionary<string, string> { ["Caption"] = new string('x', 4097) },
            Enumerable.Range(0, 33).ToDictionary(number => $"Field{number}", _ => "value")
        ];

        foreach (var inputs in invalidInputs)
        {
            var error = Assert.Throws<AppSurfaceKeycloakException>(() => run.WithPublicInputs(inputs));
            Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding, error.Code);
            Assert.Contains("WithPublicInputs", error.Message, StringComparison.Ordinal);
        }
        Assert.False(Directory.Exists(run.RunDirectory));
    }

    [Fact]
    public void WorkloadRejectionLeavesTheCompletionGraphAndBindingsUntouched()
    {
        using var folder = new TempDirectory();
        var builder = Builder();
        var run = PublicRun(builder, folder.Path);
        var seed = Workload(folder.Path, "required-seed");
        var otherBuilder = Builder();
        var foreignSecret = otherBuilder.AddParameter("foreign", () => throw new InvalidOperationException(), secret: true);
        var ordinary = builder.AddParameter("ordinary", () => throw new InvalidOperationException());
        var localSecret = builder.AddParameter("local-secret", () => throw new InvalidOperationException(), secret: true);
        Assert.Throws<ArgumentNullException>(() => run.WithSeed(null!));
        var sequenceError = Assert.Throws<AppSurfaceKeycloakException>(() => run.WithWeb(Workload(folder.Path, "web")));
        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding, sequenceError.Code);

        AppSurfaceKeycloakSupervisedWorkload[] invalidWorkloads =
        [
            seed with { PayloadDirectory = "relative" },
            seed with { PayloadDirectory = TestPathUtils.PathUnder(folder.Path, "payload,unexpected") },
            seed with { Name = "" },
            seed with { Name = "xy" },
            seed with { Name = "Uppercase" },
            seed with { AssemblyName = "" },
            seed with { AssemblyName = "nested/File.dll" },
            seed with { AssemblyName = "File.txt" },
            seed with { Arguments = default },
            seed with { Arguments = Enumerable.Repeat("arg", 33).ToImmutableArray() },
            seed with { Arguments = [null!] },
            seed with { Arguments = [new string('x', 4097)] },
            seed with { Arguments = ["invalid\nargument"] },
            seed with { Environment = Enumerable.Range(0, 33).ToImmutableDictionary(i => $"FIELD_{i}", _ => "value") },
            seed with { Environment = ImmutableDictionary<string, string>.Empty.Add("ILLEGAL-NAME", "value") },
            seed with { Environment = ImmutableDictionary<string, string>.Empty.Add("VALID", "invalid\nvalue") },
            seed with { PrivateInputs = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty.Add("Password", foreignSecret) },
            seed with { PrivateInputs = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty.Add("Password", ordinary) },
            seed with { PrivateInputs = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty.Add("AdminUsername", ordinary) }
        ];

        foreach (var workload in invalidWorkloads)
        {
            var error = Assert.Throws<AppSurfaceKeycloakException>(() => run.WithSeed(workload));
            Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding, error.Code);
        }
        Assert.DoesNotContain(builder.Resources, resource => resource.Name == seed.Name);

        var handle = run.WithSeed(seed with
        {
            PrivateInputs = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty.Add("Password", localSecret)
        });
        Assert.Throws<AppSurfaceKeycloakException>(() => run.WithSeed(seed));
        Assert.Throws<AppSurfaceKeycloakException>(() => run.WithWeb(Workload(folder.Path, "web") with
        {
            PrivateInputs = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty.Add("Password", localSecret)
        }));
        Assert.Same(handle.Resource, Assert.Single(run.WithWeb(Workload(folder.Path, "web"))
            .Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        Assert.False(Directory.Exists(run.RunDirectory));
    }

    [Theory]
    [InlineData("NUGET_PACKAGES")]
    [InlineData("HOME")]
    public void PackageEnvironmentKeysAreRejectedBeforeRegisteringSeedsOrWeb(string key)
    {
        using var folder = new TempDirectory();
        var builder = Builder();
        var run = PublicRun(builder, folder.Path);
        var environment = ImmutableDictionary<string, string>.Empty.Add(key, "fixture-value");
        var seed = Workload(folder.Path, "required-seed");
        var web = Workload(folder.Path, "real-web");

        Assert.Throws<AppSurfaceKeycloakException>(() => run.WithSeed(seed with { Environment = environment }));
        Assert.DoesNotContain(builder.Resources, resource => resource.Name == seed.Name);

        run.WithSeed(seed);
        Assert.Throws<AppSurfaceKeycloakException>(() => run.WithWeb(web with { Environment = environment }));
        Assert.DoesNotContain(builder.Resources, resource => resource.Name == web.Name);
        Assert.False(Directory.Exists(run.RunDirectory));
    }

    [Fact]
    public void WebClosesTheWorkloadChainToFurtherSeedsAndWebMembers()
    {
        using var folder = new TempDirectory();
        var builder = Builder();
        var run = PublicRun(builder, folder.Path);
        var seed = run.WithSeed(Workload(folder.Path, "required-seed"));
        var web = run.WithWeb(Workload(folder.Path, "first-web"));
        var resources = builder.Resources.ToArray();

        Assert.Throws<AppSurfaceKeycloakException>(() => run.WithSeed(Workload(folder.Path, "late-seed")));
        Assert.Throws<AppSurfaceKeycloakException>(() => run.WithWeb(Workload(folder.Path, "second-web")));

        Assert.Equal(resources, builder.Resources.ToArray());
        Assert.Same(seed.Resource, Assert.Single(web.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Path));
    }

    [Theory]
    [InlineData("anchor")]
    [InlineData("keycloak")]
    [InlineData("worker")]
    [InlineData("observation")]
    [InlineData("initialization")]
    [InlineData("initialize")]
    [InlineData("observe-0123456789abcdef0123456789abcdef")]
    public void ReservedWorkloadNamesAreRejectedBeforeRegisteringSeedsOrWeb(string name)
    {
        using var folder = new TempDirectory();
        var builder = Builder();
        var run = PublicRun(builder, folder.Path);
        var resolutions = 0;
        var binding = builder.AddParameter("seed-secret", () => { resolutions++; return "fixture-value"; }, secret: true);
        var workload = Workload(folder.Path, name);
        var resources = builder.Resources.ToArray();

        var seedError = Assert.Throws<AppSurfaceKeycloakException>(() => run.WithSeed(workload with
        {
            PrivateInputs = workload.PrivateInputs.Add("SeedCredential", binding)
        }));
        Assert.Equal(AppSurfaceKeycloakDiagnosticCodes.InvalidCredentialBinding, seedError.Code);
        Assert.Contains("Name", seedError.Message, StringComparison.Ordinal);
        Assert.Equal(resources, builder.Resources.ToArray());

        var seed = run.WithSeed(Workload(folder.Path, "observe-application-seed"));
        resources = builder.Resources.ToArray();
        var webError = Assert.Throws<AppSurfaceKeycloakException>(() => run.WithWeb(workload));
        Assert.Equal(seedError.Code, webError.Code);
        Assert.Equal(seedError.Message, webError.Message);
        Assert.Equal(resources, builder.Resources.ToArray());

        var web = run.WithWeb(Workload(folder.Path, "real-web"));
        Assert.Same(seed.Resource, Assert.Single(web.Resource.Annotations.OfType<WaitAnnotation>()).Resource);
        Assert.Equal(0, resolutions);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder.Path));
    }

    [Fact]
    public void WorkloadCountIsBoundedIncludingTheWebMember()
    {
        using var folder = new TempDirectory();
        var run = PublicRun(Builder(), folder.Path);

        for (var index = 0; index < 8; index++)
        {
            run.WithSeed(Workload(folder.Path, $"seed-{index}"));
        }

        Assert.Throws<AppSurfaceKeycloakException>(() => run.WithSeed(Workload(folder.Path, "seed-overflow")));
        Assert.Throws<AppSurfaceKeycloakException>(() => run.WithWeb(Workload(folder.Path, "web")));
    }

    [Theory]
    [InlineData(63, true)]
    [InlineData(64, false)]
    public void WorkloadNameAcceptsTheMaximumLengthAndRejectsTheNextCharacter(int length, bool accepted)
    {
        using var folder = new TempDirectory();
        var run = PublicRun(Builder(), folder.Path);
        var workloadName = new string('a', length);

        if (accepted)
        {
            var handle = run.WithSeed(Workload(folder.Path, workloadName));
            Assert.Equal(workloadName, handle.Resource.Name);
        }
        else
        {
            Assert.Throws<AppSurfaceKeycloakException>(() => run.WithSeed(Workload(folder.Path, workloadName)));
        }

        Assert.False(Directory.Exists(run.RunDirectory));
    }

    [Fact]
    public async Task EmptyAndOversizedPayloadsFailBeforeCopyingAnyEntry()
    {
        using var folder = new TempDirectory();
        var source = TestPathUtils.PathUnder(folder.Path, "source");
        var destination = TestPathUtils.PathUnder(folder.Path, "destination");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destination);
        await Assert.ThrowsAsync<IOException>(() =>
            SupervisedKeycloakRunStager.CopyPayloadAsync(source, destination, CancellationToken.None));

        File.WriteAllText(TestPathUtils.PathUnder(source, "App.dll"), "payload");
        for (var index = 0; index < 4096; index++)
        {
            Directory.CreateDirectory(TestPathUtils.PathUnder(source, $"folder-{index}"));
        }
        await Assert.ThrowsAsync<IOException>(() =>
            SupervisedKeycloakRunStager.CopyPayloadAsync(source, destination, CancellationToken.None));
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
    }

    private static AppSurfaceKeycloakSupervisedRun PublicRun(IDistributedApplicationBuilder builder, string root) =>
        Assert.IsType<AppSurfaceKeycloakSupervisedRun>(RegisterPublicKeycloak(builder, root).SupervisedRun);

    private static (AppSurfaceKeycloakRegistrationSnapshot Registration, AppSurfaceKeycloakCredentialSnapshot Bindings)
        RegistrationSnapshot(IDistributedApplicationBuilder builder, string root, Action<AppSurfaceKeycloakOptions>? configure = null)
    {
        var user = builder.AddParameter("user", () => throw new InvalidOperationException());
        var password = builder.AddParameter("password", () => throw new InvalidOperationException(), secret: true);
        var options = new AppSurfaceKeycloakOptions();
        Configure(options, new()
        {
            LeaseRoot = TestPathUtils.PathUnder(root, "leases"),
            RunRoot = TestPathUtils.PathUnder(root, "runs")
        });
        options.ClientMode = KeycloakClientMode.Public;
        configure?.Invoke(options);
        var registration = options.CreateRegistrationSnapshot();
        var bindings = new AppSurfaceKeycloakCredentialBindings().CreateSnapshot(builder, registration.Desired, user, password);
        return (registration, bindings);
    }

    private static AppSurfaceKeycloakResource RegisterPublicKeycloak(
        IDistributedApplicationBuilder builder, string root, Action<AppSurfaceKeycloakOptions>? configure = null)
    {
        var user = builder.AddParameter("user", () => throw new InvalidOperationException());
        var password = builder.AddParameter("password", () => throw new InvalidOperationException(), secret: true);
        return builder.AddAppSurfaceKeycloak("identity", user, password, new(), options =>
        {
            Configure(options, new()
            {
                LeaseRoot = TestPathUtils.PathUnder(root, "leases"),
                RunRoot = TestPathUtils.PathUnder(root, "runs")
            });
            options.ClientMode = KeycloakClientMode.Public;
            configure?.Invoke(options);
        });
    }

    private static AppSurfaceKeycloakSupervisedWorkload Workload(string directory, string name) => new(name, directory, "App.dll", []);
    private static IDistributedApplicationBuilder Builder(string environment = "Testing") => DistributedApplication.CreateBuilder(new DistributedApplicationOptions
    { Args = ["--environment", environment], DisableDashboard = true });
    private static void Configure(AppSurfaceKeycloakOptions options, AppSurfaceKeycloakSupervisedOptions execution)
    {
        options.ClientMode = KeycloakClientMode.Confidential;
        options.RequireIdentitySeed = true;
        options.SeededUsers.Clear();
        options.SupervisedExecution = execution;
    }
}
