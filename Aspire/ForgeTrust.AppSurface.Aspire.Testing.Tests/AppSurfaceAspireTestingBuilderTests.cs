using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using CliFx.Binding;
using FakeItEasy;
using ForgeTrust.AppSurface.Aspire;
using ForgeTrust.AppSurface.Aspire.Testing;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

[Collection(AspireEnvironmentCollection.Name)]
public sealed class AppSurfaceAspireTestingBuilderTests : IDisposable
{
    private const string AspireProfileActivatorCategory = "ForgeTrust.AppSurface.Aspire.AspireProfileActivator";
    private const string UsePollingFileWatcherEnvironmentVariable = "DOTNET_USE_POLLING_FILE_WATCHER";
    private readonly string? _originalDcpPath = Environment.GetEnvironmentVariable("ASPIRE_DCP_PATH");
    private readonly string? _originalDashboardPath = Environment.GetEnvironmentVariable("ASPIRE_DASHBOARD_PATH");
    private readonly string? _originalUsePollingFileWatcher = Environment.GetEnvironmentVariable(UsePollingFileWatcherEnvironmentVariable);

    public AppSurfaceAspireTestingBuilderTests()
    {
        Environment.SetEnvironmentVariable("ASPIRE_DCP_PATH", "dummy");
        Environment.SetEnvironmentVariable("ASPIRE_DASHBOARD_PATH", "dummy");
        // Coverlet writes beneath the AppHost test directory; polling prevents recursive native watcher callbacks.
        Environment.SetEnvironmentVariable(UsePollingFileWatcherEnvironmentVariable, "1");
        TestModule.LastProbe = null;
        TestModule.LastActivationArgs = null;
        CancellationTriggerComponent.Source = null;
        SelectiveFailureLoggerFactory.Reset();
    }

    [Fact]
    public async Task CreateAsync_UsesPinnedIdentityPassThroughArgsAndSharedComposition()
    {
        await using var builder = await AppSurfaceAspireTestingBuilder.CreateAsync<TestAppHost, TestModule, TestProfile>();

        Assert.Same(typeof(TestAppHost).Assembly, builder.AppHostAssembly);
        Assert.Equal(Path.GetFullPath(TestAppHost.ProjectPath), builder.AppHostDirectory);
        Assert.Equal("profile-value", builder.Configuration["profile-setting"]);
        Assert.Contains(builder.Resources, resource => resource.Name == "typed-profile-value");
        Assert.NotNull(TestModule.LastProbe);
        Assert.False(TestModule.LastProbe!.IsDisposed);
        Assert.Empty(Assert.IsType<string[]>(TestModule.LastActivationArgs));
        Assert.NotNull(builder.Environment);
        Assert.NotNull(builder.ExecutionContext);
        Assert.NotNull(builder.Eventing);
        Assert.NotNull(builder.Pipeline);
        Assert.NotNull(builder.FileSystemService);
        Assert.NotNull(builder.UserSecretsManager);
    }

    [Fact]
    public async Task CreateAsync_TypedFactoryResolvesSkoolitAssetsFromNestedGitFileRepository()
    {
        var temporaryDirectory = TestPathUtils.PathUnder(Path.GetTempPath(), $"appsurface-apphost-paths-{Guid.NewGuid():N}");
        var repositoryRoot = temporaryDirectory;
        var appHostDirectory = TestPathUtils.PathUnder(repositoryRoot, "src", "Skoolit.AppHost");
        var realmPath = TestPathUtils.PathUnder(repositoryRoot, "src", "Skoolit.AppHost", "keycloak", "skoolit-realm.json");
        var themePath = TestPathUtils.PathUnder(repositoryRoot, "src", "Skoolit.KeycloakTheme", "theme", "skoolit");
        var gitMarkerPath = TestPathUtils.PathUnder(repositoryRoot, ".git");

        try
        {
            Directory.CreateDirectory(appHostDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(realmPath)!);
            Directory.CreateDirectory(themePath);
            File.WriteAllText(gitMarkerPath, "gitdir: ../.git/worktrees/apphost-paths");
            File.WriteAllText(realmPath, "{}");
            TypedFactoryAppHost.ProjectPath = appHostDirectory;
            TypedFactoryPathComponent.Reset();

            Assert.True(File.Exists(gitMarkerPath));
            Assert.False(Directory.Exists(gitMarkerPath));
            Assert.False(Path.GetFullPath(appHostDirectory).StartsWith(
                Path.GetFullPath(AppContext.BaseDirectory),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

            await using var builder = await AppSurfaceAspireTestingBuilder.CreateAsync<
                TypedFactoryAppHost,
                TestModule,
                TypedFactoryPathProfile>();

            Assert.Equal(Path.GetFullPath(appHostDirectory), builder.AppHostDirectory);
            Assert.Equal(repositoryRoot, TypedFactoryPathComponent.RepositoryRoot);
            Assert.Equal(realmPath, TypedFactoryPathComponent.RealmPath);
            Assert.Equal(themePath, TypedFactoryPathComponent.ThemePath);
            Assert.True(File.Exists(TypedFactoryPathComponent.RealmPath));
            Assert.True(Directory.Exists(TypedFactoryPathComponent.ThemePath));
            Assert.Contains(builder.Resources, resource => resource.Name == "typed-factory-skoolit-paths");
        }
        finally
        {
            TypedFactoryAppHost.ProjectPath = AppContext.BaseDirectory;
            TypedFactoryPathComponent.Reset();
            if (Directory.Exists(temporaryDirectory))
            {
                Directory.Delete(temporaryDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task BuildAsync_AllowsOneBuildAndRejectsPostBuildAccess()
    {
        await using var builder = await AppSurfaceAspireTestingBuilder.CreateAsync<TestAppHost, TestModule, EmptyProfile>();
        builder.Configuration["test-customization"] = "visible";
        builder.Services.AddSingleton<BuilderCustomizationProbe>();
        await using var application = await builder.BuildAsync();

        Assert.Equal(
            "visible",
            application.Services.GetRequiredService<IConfiguration>()["test-customization"]);
        Assert.NotNull(application.Services.GetRequiredService<BuilderCustomizationProbe>());
        Assert.Throws<InvalidOperationException>(() => _ = builder.AppHostAssembly);
        await Assert.ThrowsAsync<InvalidOperationException>(() => builder.BuildAsync());
        Assert.Throws<InvalidOperationException>(() => builder.AddParameter("late"));
    }

    [Fact]
    public async Task DisposeAsync_IsIdempotentAndDisposesActivationServicesOnce()
    {
        var builder = await AppSurfaceAspireTestingBuilder.CreateAsync<TestAppHost, TestModule, EmptyProfile>();
        var probe = Assert.IsType<DisposalProbe>(TestModule.LastProbe);

        await builder.DisposeAsync();
        await builder.DisposeAsync();

        Assert.True(probe.IsDisposed);
        Assert.Equal(1, probe.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => _ = builder.Configuration);
        Assert.Throws<ObjectDisposedException>(() => builder.AddParameter("disposed"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => builder.BuildAsync());
    }

    [Fact]
    public async Task DisposeAsync_ConcurrentCallsJoinActivationCleanup()
    {
        var activation = new GatedAsyncDisposalProbe();
        var builder = CreateTestingBuilder(A.Fake<IDistributedApplicationBuilder>(), activation);

        var firstDispose = builder.DisposeAsync().AsTask();
        await activation.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var secondDispose = builder.DisposeAsync().AsTask();

        Assert.False(secondDispose.IsCompleted);
        activation.Release.SetResult();
        await Task.WhenAll(firstDispose, secondDispose);
        Assert.Equal(1, activation.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAsync_RejectsCommandBoundProfileMembers(bool configured)
    {
        var optionException = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<TestAppHost, TestModule, BoundProfile>(configured));
        var parameterException = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<TestAppHost, TestModule, ParameterBoundProfile>(configured));

        Assert.Contains(nameof(BoundProfile.Value), optionException.Message, StringComparison.Ordinal);
        Assert.Contains("CliFx", optionException.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(ParameterBoundProfile.Value), parameterException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateAsync_RejectsMissingCommandMetadata()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppSurfaceAspireTestingBuilder.CreateAsync<TestAppHost, TestModule, MissingCommandProfile>());

        Assert.Contains("[Command]", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAsync_RejectsMissingProjectDirectory(bool configured)
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<MissingDirectoryAppHost, TestModule, EmptyProfile>(configured));

        Assert.Contains("existing directory", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateAsync_HonorsCancellationBeforeActivation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AppSurfaceAspireTestingBuilder.CreateAsync<TestAppHost, TestModule, EmptyProfile>(cancellation.Token));

        Assert.Null(TestModule.LastProbe);
    }

    [Fact]
    public async Task CreateAsync_RejectsCrossAssemblyTypes()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppSurfaceAspireTestingBuilder.CreateAsync<string, TestModule, EmptyProfile>());

        Assert.Contains("same AppHost assembly", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAsync_RejectsNonPublicAndAbstractTypes(bool configured)
    {
        var moduleException = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<TestAppHost, NonPublicModule, EmptyProfile>(configured));
        var profileException = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<TestAppHost, TestModule, AbstractProfile>(configured));

        Assert.Contains("module", moduleException.Message, StringComparison.Ordinal);
        Assert.Contains("profile", profileException.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAsync_RejectsInvalidProjectPathMetadata(bool configured)
    {
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<MissingProjectPathAppHost, TestModule, EmptyProfile>(configured));
        var wrongType = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<WrongProjectPathTypeAppHost, TestModule, EmptyProfile>(configured));
        var empty = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<EmptyProjectPathAppHost, TestModule, EmptyProfile>(configured));
        var getter = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<ThrowingProjectPathAppHost, TestModule, EmptyProfile>(configured));
        var invalid = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<InvalidProjectPathAppHost, TestModule, EmptyProfile>(configured));

        Assert.Contains("ProjectPath", missing.Message, StringComparison.Ordinal);
        Assert.Contains("ProjectPath", wrongType.Message, StringComparison.Ordinal);
        Assert.Contains("must not be empty", empty.Message, StringComparison.Ordinal);
        Assert.IsType<MarkerGetterException>(getter.InnerException);
        Assert.Contains("ProjectPath is invalid", invalid.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateAsync_WrapsActivationAndCompositionFailuresAndCleansUp()
    {
        var activation = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppSurfaceAspireTestingBuilder.CreateAsync<TestAppHost, TestModule, MissingDependencyProfile>());

        Assert.Contains("Profile activation failed", activation.Message, StringComparison.Ordinal);

        TestModule.LastProbe = null;
        var composition = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppSurfaceAspireTestingBuilder.CreateAsync<TestAppHost, TestModule, ThrowingProfile>());

        Assert.Contains("Profile composition failed", composition.Message, StringComparison.Ordinal);
        Assert.IsType<CompositionException>(composition.InnerException);
        Assert.True(Assert.IsType<DisposalProbe>(TestModule.LastProbe).IsDisposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAsync_ProcessFatalCompositionFailureDisposesActivation(bool configured)
    {
        TestModule.LastProbe = null;

        var exception = await Assert.ThrowsAsync<OutOfMemoryException>(() =>
            CreateFactoryAsync<TestAppHost, TestModule, FatalThrowingProfile>(configured));

        Assert.Equal("fatal composition failure", exception.Message);
        Assert.True(Assert.IsType<DisposalProbe>(TestModule.LastProbe).IsDisposed);
    }

    [Fact]
    public async Task CreateAsync_CancellationDuringCompositionDisposesActivation()
    {
        using var cancellation = new CancellationTokenSource();
        CancellationTriggerComponent.Source = cancellation;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AppSurfaceAspireTestingBuilder.CreateAsync<TestAppHost, TestModule, CancellationProfile>(cancellation.Token));

        Assert.True(Assert.IsType<DisposalProbe>(TestModule.LastProbe).IsDisposed);
    }

    [Fact]
    public async Task CreateAsync_CancellationDuringActivationDisposesBuiltHost()
    {
        using var cancellation = new CancellationTokenSource();
        CancelingModule.Source = cancellation;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AppSurfaceAspireTestingBuilder.CreateAsync<TestAppHost, CancelingModule, EmptyProfile>(cancellation.Token));

        Assert.True(Assert.IsType<DisposalProbe>(CancelingModule.LastProbe).IsDisposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAsync_OperationCanceledWithoutCancelledTokenReturnsCancelledTask(bool configured)
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateFactoryAsync<TestAppHost, TestModule, UnboundCancellationProfile>(configured));

        Assert.True(Assert.IsType<DisposalProbe>(TestModule.LastProbe).IsDisposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAsync_CleanupFailureDoesNotReplaceCompositionFailure(bool configured)
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<TestAppHost, ThrowingCleanupModule, ThrowingCleanupProfile>(configured));

        Assert.IsType<CompositionException>(exception.InnerException);
        Assert.Equal(1, Assert.IsType<ThrowingDisposalProbe>(ThrowingCleanupModule.LastProbe).DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAsync_ProcessFatalCleanupFailureDoesNotReplaceCompositionFailure(bool configured)
    {
        FatalCleanupModule.LastProbe = null;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<TestAppHost, FatalCleanupModule, FatalCleanupProfile>(configured));

        Assert.IsType<CompositionException>(exception.InnerException);
        Assert.Equal(1, Assert.IsType<FatalThrowingDisposalProbe>(FatalCleanupModule.LastProbe).DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAsync_CleanupFailureDoesNotReplaceActivationFailure(bool configured)
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<
                TestAppHost,
                ThrowingActivationCleanupModule,
                ThrowingActivationProfile>(configured));

        Assert.Contains("Profile activation failed", exception.Message, StringComparison.Ordinal);
        Assert.IsType<ActivationException>(exception.InnerException);
        Assert.Equal(1, Assert.IsType<ThrowingDisposalProbe>(ThrowingActivationCleanupModule.LastProbe).DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAsync_LoggerAcquisitionFailureDoesNotReplaceActivationFailure(bool configured)
    {
        SelectiveFailureLoggerFactory.CreateFailureCategory = AspireProfileActivatorCategory;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<
                TestAppHost,
                ThrowingActivationCleanupModule,
                ThrowingActivationProfile>(configured));

        Assert.IsType<ActivationException>(exception.InnerException);
        Assert.Equal(1, SelectiveFailureLoggerFactory.CreateFailureCount);
        Assert.Equal(1, Assert.IsType<ThrowingDisposalProbe>(ThrowingActivationCleanupModule.LastProbe).DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAsync_LoggerFailureDoesNotReplaceActivationFailure(bool configured)
    {
        SelectiveFailureLoggerFactory.LogFailureCategory = AspireProfileActivatorCategory;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<
                TestAppHost,
                ThrowingActivationCleanupModule,
                ThrowingActivationProfile>(configured));

        Assert.IsType<ActivationException>(exception.InnerException);
        Assert.Equal(1, SelectiveFailureLoggerFactory.LogFailureCount);
        Assert.Equal(1, Assert.IsType<ThrowingDisposalProbe>(ThrowingActivationCleanupModule.LastProbe).DisposeCount);
    }

    [Fact]
    public async Task CreateAsync_LoggerAcquisitionFailureDoesNotReplaceCompositionFailure()
    {
        SelectiveFailureLoggerFactory.CreateFailureCategory = typeof(AppSurfaceAspireTestingBuilder).FullName;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppSurfaceAspireTestingBuilder.CreateAsync<TestAppHost, ThrowingCleanupModule, ThrowingCleanupProfile>());

        Assert.IsType<CompositionException>(exception.InnerException);
        Assert.Equal(1, SelectiveFailureLoggerFactory.CreateFailureCount);
        Assert.Equal(1, Assert.IsType<ThrowingDisposalProbe>(ThrowingCleanupModule.LastProbe).DisposeCount);
    }

    [Fact]
    public async Task CreateAsync_LoggerFailureDoesNotReplaceCompositionFailure()
    {
        SelectiveFailureLoggerFactory.LogFailureCategory = typeof(AppSurfaceAspireTestingBuilder).FullName;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppSurfaceAspireTestingBuilder.CreateAsync<TestAppHost, ThrowingCleanupModule, ThrowingCleanupProfile>());

        Assert.IsType<CompositionException>(exception.InnerException);
        Assert.Equal(1, SelectiveFailureLoggerFactory.LogFailureCount);
        Assert.Equal(1, Assert.IsType<ThrowingDisposalProbe>(ThrowingCleanupModule.LastProbe).DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAsync_ProcessFatalActivationFailureDisposesBuiltHost(bool configured)
    {
        FatalActivationModule.LastProbe = null;

        var exception = await Assert.ThrowsAsync<OutOfMemoryException>(() =>
            CreateFactoryAsync<TestAppHost, FatalActivationModule, FatalActivationProfile>(configured));

        Assert.Equal("fatal activation failure", exception.Message);
        Assert.True(Assert.IsType<DisposalProbe>(FatalActivationModule.LastProbe).IsDisposed);
    }

    [Fact]
    public async Task DisposeAsync_DisposesAsyncOnlyActivationServices()
    {
        var builder = await AppSurfaceAspireTestingBuilder.CreateAsync<TestAppHost, AsyncActivationModule, AsyncActivationProfile>();

        await builder.DisposeAsync();

        Assert.True(Assert.IsType<AsyncActivationDisposalProbe>(AsyncActivationModule.LastProbe).IsDisposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAsync_CompositionFailureDisposesAsyncOnlyActivationServices(bool configured)
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateFactoryAsync<TestAppHost, AsyncActivationModule, AsyncActivationThrowingProfile>(configured));

        Assert.IsType<CompositionException>(exception.InnerException);
        Assert.True(Assert.IsType<AsyncActivationDisposalProbe>(AsyncActivationModule.LastProbe).IsDisposed);
    }

    [Fact]
    public async Task BuildAsync_FailureIsTerminalAndDisposesActivation()
    {
        var inner = A.Fake<IDistributedApplicationBuilder>();
        var activation = A.Fake<IAsyncDisposable>();
        A.CallTo(() => inner.Build()).Throws(new InvalidOperationException("build failed"));
        var builder = CreateTestingBuilder(inner, activation);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => builder.BuildAsync());

        Assert.Equal("build failed", exception.Message);
        A.CallTo(() => activation.DisposeAsync()).MustHaveHappenedOnceExactly();
        Assert.Throws<InvalidOperationException>(() => _ = builder.Configuration);
        await Assert.ThrowsAsync<InvalidOperationException>(() => builder.BuildAsync());
        await builder.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => _ = builder.Configuration);
    }

    [Fact]
    public async Task BuildAsync_CleanupFailureDoesNotReplaceBuildFailure()
    {
        var inner = A.Fake<IDistributedApplicationBuilder>();
        A.CallTo(() => inner.Build()).Throws(new InvalidOperationException("primary build failure"));
        var activation = new AsyncOnlyDisposalProbe(throwOnDispose: true);
        var builder = CreateTestingBuilder(inner, activation);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => builder.BuildAsync());

        Assert.Equal("primary build failure", exception.Message);
        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public async Task BuildAsync_ProcessFatalCleanupFailurePropagatesAndLeavesTerminalState()
    {
        var inner = A.Fake<IDistributedApplicationBuilder>();
        A.CallTo(() => inner.Build()).Throws(new InvalidOperationException("primary build failure"));
        var activation = new AsyncOnlyDisposalProbe(new OutOfMemoryException("fatal cleanup failure"));
        var builder = CreateTestingBuilder(inner, activation);

        var exception = await Assert.ThrowsAsync<OutOfMemoryException>(() => builder.BuildAsync());

        Assert.Equal("fatal cleanup failure", exception.Message);
        Assert.Equal(1, activation.DisposeCount);
        await builder.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => _ = builder.Configuration);
    }

    [Fact]
    public async Task BuildAsync_ProcessFatalPrimaryFailurePropagatesAndLeavesDisposableTerminalState()
    {
        var inner = A.Fake<IDistributedApplicationBuilder>();
        A.CallTo(() => inner.Build()).Throws(new OutOfMemoryException("fatal build failure"));
        var activation = new AsyncOnlyDisposalProbe();
        var builder = CreateTestingBuilder(inner, activation);

        var exception = await Assert.ThrowsAsync<OutOfMemoryException>(() => builder.BuildAsync());

        Assert.Equal("fatal build failure", exception.Message);
        Assert.Equal(0, activation.DisposeCount);
        await builder.DisposeAsync();
        Assert.Equal(1, activation.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => _ = builder.Configuration);
    }

    [Fact]
    public async Task BuildAsync_FailureCleanupRemainsInProgressUntilActivationDisposalCompletes()
    {
        var inner = A.Fake<IDistributedApplicationBuilder>();
        A.CallTo(() => inner.Build()).Throws(new InvalidOperationException("primary build failure"));
        var activation = new GatedAsyncDisposalProbe();
        var builder = CreateTestingBuilder(inner, activation);

        var buildTask = builder.BuildAsync();
        await activation.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<InvalidOperationException>(() => builder.DisposeAsync().AsTask());
        activation.Release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => buildTask);
        await builder.DisposeAsync();
        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public async Task BuildAsync_RealAspireFailureDisposesCapturedPartialHostProvider()
    {
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        OwnedBuildProbe? partialHostProbe = null;
        actualBuilder.Services.AddSingleton<OwnedBuildProbe>();
        actualBuilder.Services.AddSingleton<IHostLifetime>(services =>
        {
            partialHostProbe = services.GetRequiredService<OwnedBuildProbe>();
            throw new PartialHostBuildException();
        });
        var activation = new AsyncOnlyDisposalProbe();
        var builder = new AppSurfaceAspireProfileTestingBuilder(actualBuilder, activation);

        await Assert.ThrowsAsync<PartialHostBuildException>(() => builder.BuildAsync());

        Assert.True(Assert.IsType<OwnedBuildProbe>(partialHostProbe).IsDisposed);
        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public async Task BuildAsync_RealAspireFailureDisposesAsyncOnlyPartialHostService()
    {
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        AsyncOwnedBuildProbe? partialHostProbe = null;
        actualBuilder.Services.AddSingleton<AsyncOwnedBuildProbe>();
        actualBuilder.Services.AddSingleton<IHostLifetime>(services =>
        {
            partialHostProbe = services.GetRequiredService<AsyncOwnedBuildProbe>();
            throw new PartialHostBuildException();
        });
        var activation = new AsyncOnlyDisposalProbe();
        var builder = new AppSurfaceAspireProfileTestingBuilder(actualBuilder, activation);

        await Assert.ThrowsAsync<PartialHostBuildException>(() => builder.BuildAsync());

        Assert.True(Assert.IsType<AsyncOwnedBuildProbe>(partialHostProbe).IsDisposed);
        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public async Task BuildAsync_PartialProviderCleanupFailureDoesNotReplaceBuildFailure()
    {
        var disposalOrder = new List<string>();
        var warnings = new List<string>();
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        OrderedThrowingProviderDisposalProbe? partialHostProbe = null;
        actualBuilder.Services.AddSingleton(_ => new OrderedThrowingProviderDisposalProbe(
            disposalOrder,
            new FormattingThrowingCleanupException()));
        actualBuilder.Services.AddSingleton<IHostLifetime>(services =>
        {
            partialHostProbe = services.GetRequiredService<OrderedThrowingProviderDisposalProbe>();
            throw new PartialHostBuildException();
        });
        var activation = new OrderedActivationDisposalProbe(disposalOrder);
        var builder = new AppSurfaceAspireProfileTestingBuilder(actualBuilder, activation, warnings.Add);

        await Assert.ThrowsAsync<PartialHostBuildException>(() => builder.BuildAsync());

        Assert.Equal(1, Assert.IsType<OrderedThrowingProviderDisposalProbe>(partialHostProbe).DisposeCount);
        Assert.Equal(["provider", "activation"], disposalOrder);
        var warning = Assert.Single(warnings);
        Assert.Contains("partial-provider cleanup failed", warning, StringComparison.Ordinal);
        Assert.Contains(nameof(FormattingThrowingCleanupException), warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildAsync_SuccessTransfersCapturedProviderOwnershipToApplication()
    {
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        actualBuilder.Services.AddSingleton<OwnedBuildProbe>();
        var activation = new AsyncOnlyDisposalProbe();
        var builder = new AppSurfaceAspireProfileTestingBuilder(actualBuilder, activation);

        var application = await builder.BuildAsync();
        var ownedProbe = application.Services.GetRequiredService<OwnedBuildProbe>();

        Assert.False(ownedProbe.IsDisposed);
        await application.DisposeAsync();
        Assert.True(ownedProbe.IsDisposed);
        await builder.DisposeAsync();
        Assert.Equal(1, ownedProbe.DisposeCount);
        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public void ProviderLease_MissingHostRegistrationWarnsAndSkipsCleanup()
    {
        var warnings = new List<string>();

        var lease = AspireBuildServiceProviderLease.TryInstall(new ServiceCollection(), warnings.Add);

        Assert.Null(lease);
        Assert.Contains("Build will continue", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildAsync_UnexpectedAspireHostRegistrationStillDelegatesBuild()
    {
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        var inner = A.Fake<IDistributedApplicationBuilder>();
        A.CallTo(() => inner.Services).Returns(new ServiceCollection());
        A.CallTo(() => inner.Build()).ReturnsLazily(() => actualBuilder.Build());
        var activation = new AsyncOnlyDisposalProbe();
        var builder = new AppSurfaceAspireProfileTestingBuilder(
            inner,
            activation,
            _ => throw new CleanupException());

        var application = await builder.BuildAsync();

        Assert.NotNull(application);
        A.CallTo(() => inner.Build()).MustHaveHappenedOnceExactly();
        await builder.DisposeAsync();
        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public void ProviderLease_NullServiceCollectionIsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => AspireBuildServiceProviderLease.TryInstall(null!));
    }

    [Fact]
    public void ProviderLease_KeyedHostRegistrationSkipsCleanup()
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IHost>("host", (_, _) => A.Fake<IHost>());

        Assert.Null(AspireBuildServiceProviderLease.TryInstall(services));
    }

    [Fact]
    public async Task ProviderLease_IgnoresKeyedHostRegistrationAfterVerifiedFactory()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_ => A.Fake<IHost>());
        services.AddKeyedSingleton<IHost>("host", (_, _) => A.Fake<IHost>());
        var lease = Assert.IsType<AspireBuildServiceProviderLease>(
            AspireBuildServiceProviderLease.TryInstall(services));
        var provider = new SynchronousServiceProviderProbe();
        var descriptor = Assert.Single(services, candidate =>
            candidate.ServiceType == typeof(IHost) && !candidate.IsKeyedService);

        _ = Assert.IsAssignableFrom<Func<IServiceProvider, object>>(descriptor.ImplementationFactory)(provider);
        await lease.DisposeAsync();

        Assert.Single(services, candidate => candidate.ServiceType == typeof(IHost) && candidate.IsKeyedService);
        Assert.Equal(1, provider.DisposeCount);
    }

    [Fact]
    public void ProviderLease_NonSingletonHostFactorySkipsCleanup()
    {
        var services = new ServiceCollection();
        services.AddTransient(_ => A.Fake<IHost>());

        Assert.Null(AspireBuildServiceProviderLease.TryInstall(services));
    }

    [Fact]
    public void ProviderLease_NonFactoryHostRegistrationSkipsCleanup()
    {
        var services = new ServiceCollection();
        services.AddSingleton(A.Fake<IHost>());

        Assert.Null(AspireBuildServiceProviderLease.TryInstall(services));
    }

    [Fact]
    public async Task ProviderLease_DisposesSynchronousCapturedProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_ => A.Fake<IHost>());
        var lease = Assert.IsType<AspireBuildServiceProviderLease>(
            AspireBuildServiceProviderLease.TryInstall(services));
        var provider = new SynchronousServiceProviderProbe();

        var descriptor = Assert.Single(services, candidate => candidate.ServiceType == typeof(IHost));

        _ = Assert.IsAssignableFrom<Func<IServiceProvider, object>>(descriptor.ImplementationFactory)(provider);
        await lease.DisposeAsync();

        Assert.Equal(1, provider.DisposeCount);
    }

    [Fact]
    public async Task ProviderLease_RepeatedHostFactoryInvocationIsRejected()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_ => A.Fake<IHost>());
        var lease = Assert.IsType<AspireBuildServiceProviderLease>(
            AspireBuildServiceProviderLease.TryInstall(services));
        var provider = new SynchronousServiceProviderProbe();
        var descriptor = Assert.Single(services, candidate => candidate.ServiceType == typeof(IHost));
        var hostFactory = Assert.IsAssignableFrom<Func<IServiceProvider, object>>(descriptor.ImplementationFactory);

        _ = hostFactory(provider);
        var exception = Assert.Throws<InvalidOperationException>(() => hostFactory(provider));
        await lease.DisposeAsync();

        Assert.Contains("more than once", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, provider.DisposeCount);
    }

    [Fact]
    public void ProviderLease_ThrowingWarningSinkDoesNotReplaceCompatibilityFallback()
    {
        var lease = AspireBuildServiceProviderLease.TryInstall(
            new ServiceCollection(),
            _ => throw new CleanupException());

        Assert.Null(lease);
    }

    [Fact]
    public void ProviderLease_ProcessFatalWarningSinkFailurePropagates()
    {
        Assert.Throws<OutOfMemoryException>(() => AspireBuildServiceProviderLease.TryInstall(
            new ServiceCollection(),
            _ => throw new OutOfMemoryException("fatal diagnostic failure")));
    }

    [Fact]
    public void Diagnostics_TraceWarningAcceptsCompatibilityWarning()
    {
        AspireTestingDiagnostics.TraceWarning("compatibility fallback test");
    }

    [Fact]
    public async Task BuildAsync_RealAspireProcessFatalFailureDefersPartialProviderCleanupToAsyncDispose()
    {
        var actualBuilder = CreateProcessFatalAspireBuilder(out var getPartialHostProbe);
        var activation = new AsyncOnlyDisposalProbe();
        var builder = new AppSurfaceAspireProfileTestingBuilder(actualBuilder, activation);

        var exception = await Assert.ThrowsAsync<OutOfMemoryException>(() => builder.BuildAsync());

        Assert.Equal("fatal host construction failure", exception.Message);
        Assert.False(getPartialHostProbe().IsDisposed);
        Assert.Equal(0, activation.DisposeCount);
        await builder.DisposeAsync();
        Assert.True(getPartialHostProbe().IsDisposed);
        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public async Task BuildAsync_RealAspireProcessFatalFailureDefersPartialProviderCleanupToSynchronousDispose()
    {
        var actualBuilder = CreateProcessFatalAspireBuilder(out var getPartialHostProbe);
        var activation = new DualDisposalProbe();
        var builder = new AppSurfaceAspireProfileTestingBuilder(actualBuilder, activation);

        await Assert.ThrowsAsync<OutOfMemoryException>(() => builder.BuildAsync());

        Assert.False(getPartialHostProbe().IsDisposed);
        builder.Dispose();
        Assert.True(getPartialHostProbe().IsDisposed);
        Assert.Equal(1, activation.SyncDisposeCount);
        Assert.Equal(0, activation.AsyncDisposeCount);
    }

    // Test value: protects=configured factory retains partial Aspire and activation ownership after fatal Build until disposal;
    // fails_when=either provider is released early or leaked after synchronous/asynchronous builder disposal;
    // why_new=existing fatal Build tests directly construct ready wrappers; seam=none;
    // no_claim=actual process exhaustion or Skoolit application startup.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_ConfiguredFactoryFatalFailureRetainsOwnershipUntilDisposal(bool synchronousDispose)
    {
        OwnedBuildProbe? partialHostProbe = null;
        await using var builder = await AppSurfaceAspireTestingBuilder.CreateConfiguredAsync<
            TestAppHost, TestModule, EmptyProfile>(new AppSurfaceAspireTestingOptions
            {
                ConfigureAspireBuilder = aspire =>
                {
                    aspire.Services.AddSingleton<OwnedBuildProbe>();
                    aspire.Services.AddSingleton<IHostLifetime>(services =>
                    {
                        partialHostProbe = services.GetRequiredService<OwnedBuildProbe>();
                        throw new OutOfMemoryException("fatal configured host construction failure");
                    });
                }
            });
        var activation = Assert.IsType<DisposalProbe>(TestModule.LastProbe);

        var exception = await Assert.ThrowsAsync<OutOfMemoryException>(() => builder.BuildAsync());

        Assert.Equal("fatal configured host construction failure", exception.Message);
        var partialProvider = Assert.IsType<OwnedBuildProbe>(partialHostProbe);
        Assert.False(partialProvider.IsDisposed);
        Assert.Equal(0, activation.DisposeCount);
        if (synchronousDispose)
        {
            builder.Dispose();
        }
        else
        {
            await builder.DisposeAsync();
        }

        Assert.Equal(1, partialProvider.DisposeCount);
        Assert.Equal(1, activation.DisposeCount);
        await builder.DisposeAsync();
        Assert.Equal(1, partialProvider.DisposeCount);
        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public async Task DisposeAsync_DeferredPartialProviderFailureStillDisposesActivation()
    {
        var disposalOrder = new List<string>();
        var actualBuilder = CreateProcessFatalAspireBuilderWithThrowingProvider(
            disposalOrder,
            out var getPartialHostProbe);
        var activation = new OrderedActivationDisposalProbe(disposalOrder);
        var builder = new AppSurfaceAspireProfileTestingBuilder(actualBuilder, activation);

        await Assert.ThrowsAsync<OutOfMemoryException>(() => builder.BuildAsync());

        await Assert.ThrowsAsync<CleanupException>(() => builder.DisposeAsync().AsTask());
        Assert.Equal(1, getPartialHostProbe().DisposeCount);
        Assert.Equal(["provider", "activation"], disposalOrder);
    }

    [Fact]
    public async Task Dispose_DeferredPartialProviderFailureStillDisposesActivation()
    {
        var disposalOrder = new List<string>();
        var actualBuilder = CreateProcessFatalAspireBuilderWithThrowingProvider(
            disposalOrder,
            out var getPartialHostProbe);
        var activation = new OrderedSynchronousActivationDisposalProbe(disposalOrder);
        var builder = new AppSurfaceAspireProfileTestingBuilder(actualBuilder, activation);

        await Assert.ThrowsAsync<OutOfMemoryException>(() => builder.BuildAsync());

        Assert.Throws<CleanupException>(builder.Dispose);
        Assert.Equal(1, getPartialHostProbe().DisposeCount);
        Assert.Equal(["provider", "activation"], disposalOrder);
    }

    [Fact]
    public async Task DisposeDuringBuild_IsRejectedUntilBuildFailureSettles()
    {
        using var enteredBuild = new ManualResetEventSlim();
        using var releaseBuild = new ManualResetEventSlim();
        var inner = A.Fake<IDistributedApplicationBuilder>();
        var activation = A.Fake<IAsyncDisposable>();
        A.CallTo(() => inner.Build()).ReturnsLazily(() =>
        {
            enteredBuild.Set();
            releaseBuild.Wait(TimeSpan.FromSeconds(10));
            throw new InvalidOperationException("expected failure");
        });
        var builder = CreateTestingBuilder(inner, activation);

        var buildTask = Task.Run(async () => await builder.BuildAsync());
        Assert.True(enteredBuild.Wait(TimeSpan.FromSeconds(10)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => builder.DisposeAsync().AsTask());
        Assert.Throws<InvalidOperationException>(() => builder.Dispose());
        await Assert.ThrowsAsync<InvalidOperationException>(() => builder.BuildAsync());
        Assert.Throws<InvalidOperationException>(() => _ = builder.Services);

        releaseBuild.Set();
        await Assert.ThrowsAsync<InvalidOperationException>(() => buildTask);
        await builder.DisposeAsync();
        A.CallTo(() => activation.DisposeAsync()).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public void DelegatedMutationAndSynchronousDispose_UseInnerContracts()
    {
        var inner = A.Fake<IDistributedApplicationBuilder>();
        var activation = new DualDisposalProbe();
        var resource = new ParameterResource("delegated", _ => "value", secret: false);
        var resourceBuilder = A.Fake<IResourceBuilder<ParameterResource>>();
        A.CallTo(() => inner.AddResource(resource)).Returns(resourceBuilder);
        A.CallTo(() => inner.CreateResourceBuilder(resource)).Returns(resourceBuilder);
        var builder = CreateTestingBuilder(inner, activation);

        Assert.Same(resourceBuilder, builder.AddResource(resource));
        Assert.Same(resourceBuilder, builder.CreateResourceBuilder(resource));
        builder.Dispose();
        builder.Dispose();

        Assert.Equal(1, activation.SyncDisposeCount);
        Assert.Equal(0, activation.AsyncDisposeCount);
    }

    [Fact]
    public void SynchronousDispose_FallsBackToAsyncAndPreservesCleanupFailure()
    {
        var activation = new AsyncOnlyDisposalProbe(throwOnDispose: true);
        var builder = CreateTestingBuilder(A.Fake<IDistributedApplicationBuilder>(), activation);

        Assert.Throws<CleanupException>(() => builder.Dispose());
        Assert.Equal(1, activation.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => _ = builder.Configuration);
    }

    [Fact]
    public async Task DisposeAsync_PropagatesAndSharesCleanupFailure()
    {
        var activation = new AsyncOnlyDisposalProbe(throwOnDispose: true);
        var builder = CreateTestingBuilder(A.Fake<IDistributedApplicationBuilder>(), activation);

        await Assert.ThrowsAsync<CleanupException>(() => builder.DisposeAsync().AsTask());
        await Assert.ThrowsAsync<CleanupException>(() => builder.DisposeAsync().AsTask());

        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public async Task DisposeAsync_ProcessFatalFailurePropagatesAndIsSharedWithRepeatedCallers()
    {
        var activation = new AsyncOnlyDisposalProbe(new OutOfMemoryException("fatal disposal failure"));
        var builder = CreateTestingBuilder(A.Fake<IDistributedApplicationBuilder>(), activation);

        var ownerException = await Assert.ThrowsAsync<OutOfMemoryException>(() => builder.DisposeAsync().AsTask());
        var repeatedException = await Assert.ThrowsAsync<OutOfMemoryException>(() => builder.DisposeAsync().AsTask());

        Assert.Equal("fatal disposal failure", ownerException.Message);
        Assert.Equal("fatal disposal failure", repeatedException.Message);
        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public void Dispose_ProcessFatalFailurePropagatesAndIsSharedWithRepeatedCallers()
    {
        var activation = new AsyncOnlyDisposalProbe(new OutOfMemoryException("fatal disposal failure"));
        var builder = CreateTestingBuilder(A.Fake<IDistributedApplicationBuilder>(), activation);

        var ownerException = Assert.Throws<OutOfMemoryException>(() => builder.Dispose());
        var repeatedException = Assert.Throws<OutOfMemoryException>(() => builder.Dispose());

        Assert.Equal("fatal disposal failure", ownerException.Message);
        Assert.Equal("fatal disposal failure", repeatedException.Message);
        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public async Task DisposeAsync_ApplicationFailureStillDisposesActivationAndRemainsShared()
    {
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        actualBuilder.Services.AddSingleton<ThrowingAsyncApplicationDisposalProbe>();
        var activation = new AsyncOnlyDisposalProbe();
        var builder = new AppSurfaceAspireProfileTestingBuilder(actualBuilder, activation);
        var application = await builder.BuildAsync();
        _ = application.Services.GetRequiredService<ThrowingAsyncApplicationDisposalProbe>();

        await Assert.ThrowsAsync<CleanupException>(() => builder.DisposeAsync().AsTask());
        await Assert.ThrowsAsync<CleanupException>(() => builder.DisposeAsync().AsTask());

        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public async Task DisposeAsync_ProcessFatalApplicationFailureStillDisposesActivationAndRemainsShared()
    {
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        actualBuilder.Services.AddSingleton<ThrowingAsyncApplicationDisposalProbe>(_ =>
            new ThrowingAsyncApplicationDisposalProbe(
                new OutOfMemoryException("fatal application disposal failure")));
        var activation = new AsyncOnlyDisposalProbe();
        var builder = new AppSurfaceAspireProfileTestingBuilder(actualBuilder, activation);
        var application = await builder.BuildAsync();
        _ = application.Services.GetRequiredService<ThrowingAsyncApplicationDisposalProbe>();

        var ownerException = await Assert.ThrowsAsync<OutOfMemoryException>(() => builder.DisposeAsync().AsTask());
        var repeatedException = await Assert.ThrowsAsync<OutOfMemoryException>(() => builder.DisposeAsync().AsTask());

        Assert.Equal("fatal application disposal failure", ownerException.Message);
        Assert.Equal("fatal application disposal failure", repeatedException.Message);
        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public async Task BuildAsync_PreCancellationIsTerminalAndCleansUp()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var inner = A.Fake<IDistributedApplicationBuilder>();
        var activation = new AsyncOnlyDisposalProbe();
        var builder = CreateTestingBuilder(inner, activation);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => builder.BuildAsync(cancellation.Token));

        A.CallTo(() => inner.Build()).MustNotHaveHappened();
        Assert.Equal(1, activation.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_PostBuildCancellationDisposesUnreturnedApplication(bool configured)
    {
        using var cancellation = new CancellationTokenSource();
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        // Value: protects=post-build cancellation preserves application ownership and native disposal policy;
        // fails_when=configured cleanup leaks or double-disposes resources after ownership transfer;
        // why_new=the configured creation branch was absent from the legacy cancellation case;
        // seam=none; no_claim=application startup is not exercised.
        var nativeFileProvider = new SynchronousTrackingFileProvider("native-file-provider", new List<string>());
        var nativeBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        nativeBuilder.Environment.ContentRootFileProvider = nativeFileProvider;
        await nativeBuilder.Build().DisposeAsync();
        Assert.True(nativeFileProvider.DisposeCount > 0);

        var disposalOrder = new List<string>();
        var configurationProvider = new TrackingConfigurationProvider("configuration", disposalOrder);
        actualBuilder.Configuration.Sources.Add(new TrackingConfigurationSource(configurationProvider));
        var fileProvider = new SynchronousTrackingFileProvider("file-provider", disposalOrder);
        actualBuilder.Environment.ContentRootFileProvider = fileProvider;
        actualBuilder.Services.AddSingleton<OwnedBuildProbe>();
        OwnedBuildProbe? ownedProbe = null;
        var inner = A.Fake<IDistributedApplicationBuilder>();
        A.CallTo(() => inner.Configuration).Returns(actualBuilder.Configuration);
        A.CallTo(() => inner.Environment).Returns(actualBuilder.Environment);
        A.CallTo(() => inner.Services).Returns(actualBuilder.Services);
        A.CallTo(() => inner.Build()).ReturnsLazily(() =>
        {
            var application = actualBuilder.Build();
            ownedProbe = application.Services.GetRequiredService<OwnedBuildProbe>();
            cancellation.Cancel();
            return application;
        });
        var activation = new AsyncOnlyDisposalProbe();
        var builder = new AppSurfaceAspireProfileTestingBuilder(inner, activation, isPreparing: configured);
        if (configured)
        {
            builder.CompletePreparation();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => builder.BuildAsync(cancellation.Token));

        Assert.Equal(1, Assert.IsType<OwnedBuildProbe>(ownedProbe).DisposeCount);
        Assert.Equal(1, configurationProvider.DisposeCount);
        Assert.Equal(nativeFileProvider.DisposeCount, fileProvider.DisposeCount);
        Assert.Equal(1, activation.DisposeCount);

        await builder.DisposeAsync();

        Assert.Equal(1, ownedProbe.DisposeCount);
        Assert.Equal(1, configurationProvider.DisposeCount);
        Assert.Equal(nativeFileProvider.DisposeCount, fileProvider.DisposeCount);
        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public async Task BuildAsync_ApplicationCleanupFailureDoesNotReplacePostBuildCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        actualBuilder.Services.AddSingleton<ThrowingAsyncApplicationDisposalProbe>();
        var inner = A.Fake<IDistributedApplicationBuilder>();
        A.CallTo(() => inner.Build()).ReturnsLazily(() =>
        {
            var application = actualBuilder.Build();
            _ = application.Services.GetRequiredService<ThrowingAsyncApplicationDisposalProbe>();
            cancellation.Cancel();
            return application;
        });
        var activation = new AsyncOnlyDisposalProbe();
        var builder = CreateTestingBuilder(inner, activation, actualBuilder.Services);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => builder.BuildAsync(cancellation.Token));

        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public async Task ExplicitInterfaceBuild_UsesOneBuildContract()
    {
        await using var builder = await AppSurfaceAspireTestingBuilder.CreateAsync<TestAppHost, TestModule, EmptyProfile>();
        await using var application = ((IDistributedApplicationBuilder)builder).Build();

        Assert.Throws<InvalidOperationException>(() => _ = builder.Resources);
    }

    [Fact]
    public void MissingPinnedAssemblyFromInnerBuilderIsRejected()
    {
        var inner = A.Fake<IDistributedApplicationBuilder>();
        A.CallTo(() => inner.AppHostAssembly).Returns(null!);
        var builder = CreateTestingBuilder(inner, new AsyncOnlyDisposalProbe());

        Assert.Throws<InvalidOperationException>(() => _ = builder.AppHostAssembly);
        builder.Dispose();
    }

    [Fact]
    public async Task DisposeAsync_DisposesApplicationBeforeActivationAsFallback()
    {
        var disposalOrder = new List<string>();
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        actualBuilder.Services.AddSingleton(_ => new OrderedApplicationDisposalProbe(disposalOrder));
        var activation = new OrderedActivationDisposalProbe(disposalOrder);
        var builder = new AppSurfaceAspireProfileTestingBuilder(actualBuilder, activation);
        var application = await builder.BuildAsync();
        _ = application.Services.GetRequiredService<OrderedApplicationDisposalProbe>();

        await builder.DisposeAsync();

        Assert.Equal(["application", "activation"], disposalOrder);
    }

    [Fact]
    public async Task Dispose_SynchronouslyWaitsForApplicationBeforeActivationAsFallback()
    {
        var disposalOrder = new List<string>();
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        actualBuilder.Services.AddSingleton(_ => new OrderedAsyncApplicationDisposalProbe(disposalOrder));
        var activation = new OrderedSynchronousActivationDisposalProbe(disposalOrder);
        var builder = new AppSurfaceAspireProfileTestingBuilder(actualBuilder, activation);
        var application = await builder.BuildAsync();
        _ = application.Services.GetRequiredService<OrderedAsyncApplicationDisposalProbe>();

        builder.Dispose();

        Assert.Equal(["application", "activation"], disposalOrder);
    }

    [Fact]
    public async Task Dispose_ApplicationFailureStillDisposesActivation()
    {
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        actualBuilder.Services.AddSingleton<ThrowingAsyncApplicationDisposalProbe>();
        var activation = new DualDisposalProbe();
        var builder = new AppSurfaceAspireProfileTestingBuilder(actualBuilder, activation);
        var application = await builder.BuildAsync();
        _ = application.Services.GetRequiredService<ThrowingAsyncApplicationDisposalProbe>();

        Assert.Throws<CleanupException>(() => builder.Dispose());

        Assert.Equal(1, activation.SyncDisposeCount);
    }

    [Fact]
    public async Task Dispose_ProcessFatalApplicationFailureStillDisposesActivationAndRemainsShared()
    {
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        actualBuilder.Services.AddSingleton<ThrowingAsyncApplicationDisposalProbe>(_ =>
            new ThrowingAsyncApplicationDisposalProbe(
                new OutOfMemoryException("fatal application disposal failure")));
        var activation = new DualDisposalProbe();
        var builder = new AppSurfaceAspireProfileTestingBuilder(actualBuilder, activation);
        var application = await builder.BuildAsync();
        _ = application.Services.GetRequiredService<ThrowingAsyncApplicationDisposalProbe>();

        var ownerException = Assert.Throws<OutOfMemoryException>(() => builder.Dispose());
        var repeatedException = Assert.Throws<OutOfMemoryException>(() => builder.Dispose());

        Assert.Equal("fatal application disposal failure", ownerException.Message);
        Assert.Equal("fatal application disposal failure", repeatedException.Message);
        Assert.Equal(1, activation.SyncDisposeCount);
        Assert.Equal(0, activation.AsyncDisposeCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConfiguredUnbuiltDispose_ReleasesConfigurationAndOriginalAndCurrentFileProviders(
        bool replaceCurrentFileProvider,
        bool useAsyncDispose)
    {
        var disposalOrder = new List<string>();
        var configurationProvider = new TrackingConfigurationProvider("configuration", disposalOrder);
        using var configuration = new ConfigurationManager();
        configuration.Sources.Add(new TrackingConfigurationSource(configurationProvider));
        var creationFileProvider = new AsyncOnlyTrackingFileProvider("creation-file-provider", disposalOrder);
        TrackingFileProvider currentFileProvider = replaceCurrentFileProvider
            ? new SynchronousTrackingFileProvider("current-file-provider", disposalOrder)
            : creationFileProvider;
        var environment = new TrackingHostEnvironment(creationFileProvider);
        var activation = new TrackingActivationProbe(disposalOrder);
        var builder = CreatePreparingTestingBuilder(configuration, environment, activation);
        environment.ContentRootFileProvider = currentFileProvider;
        builder.CompletePreparation();

        if (useAsyncDispose)
        {
            await builder.DisposeAsync();
        }
        else
        {
            builder.Dispose();
        }

        Assert.Equal(
            replaceCurrentFileProvider
                ? ["configuration", "current-file-provider", "creation-file-provider", "activation"]
                : ["configuration", "creation-file-provider", "activation"],
            disposalOrder);
        Assert.Equal(1, configurationProvider.DisposeCount);
        Assert.Equal(1, currentFileProvider.DisposeCount);
        Assert.Equal(1, creationFileProvider.DisposeCount);
        Assert.Equal(1, activation.DisposeCount);

        await builder.DisposeAsync();

        Assert.Equal(1, configurationProvider.DisposeCount);
        Assert.Equal(1, currentFileProvider.DisposeCount);
        Assert.Equal(1, creationFileProvider.DisposeCount);
        Assert.Equal(1, activation.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispose_ReentrantSynchronousCallReturnsToItsOwningCleanup(bool useAsyncDispose)
    {
        var activation = new ReentrantDisposalProbe();
        var builder = CreateTestingBuilder(A.Fake<IDistributedApplicationBuilder>(), activation);
        activation.Reenter = () => Task.Run(builder.Dispose).WaitAsync(TimeSpan.FromSeconds(2));

        if (useAsyncDispose)
        {
            await builder.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }
        else
        {
            await Task.Run(builder.Dispose).WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(1, activation.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => _ = builder.Configuration);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfiguredUnbuiltDispose_PropagatesFirstFailureAfterDrainingResourcesAndActivation(
        bool useAsyncDispose)
    {
        var disposalOrder = new List<string>();
        var configurationFailure = new CleanupException();
        var configurationProvider = new TrackingConfigurationProvider(
            "configuration",
            disposalOrder,
            configurationFailure);
        using var configuration = new ConfigurationManager();
        configuration.Sources.Add(new TrackingConfigurationSource(configurationProvider));
        var creationFileProvider = new AsyncOnlyTrackingFileProvider(
            "creation-file-provider",
            disposalOrder,
            new CleanupException());
        var currentFileProvider = new SynchronousTrackingFileProvider(
            "current-file-provider",
            disposalOrder,
            new CleanupException());
        var environment = new TrackingHostEnvironment(creationFileProvider);
        var activation = new TrackingActivationProbe(disposalOrder, new CleanupException());
        var builder = CreatePreparingTestingBuilder(configuration, environment, activation);
        environment.ContentRootFileProvider = currentFileProvider;
        builder.CompletePreparation();

        if (useAsyncDispose)
        {
            var exception = await Assert.ThrowsAsync<CleanupException>(() => builder.DisposeAsync().AsTask());
            Assert.Same(configurationFailure, exception);
        }
        else
        {
            var exception = Assert.Throws<CleanupException>(() => builder.Dispose());
            Assert.Same(configurationFailure, exception);
        }

        Assert.Equal(
            ["configuration", "current-file-provider", "creation-file-provider", "activation"],
            disposalOrder);
        Assert.Equal(1, configurationProvider.DisposeCount);
        Assert.Equal(1, currentFileProvider.DisposeCount);
        Assert.Equal(1, creationFileProvider.DisposeCount);
        Assert.Equal(1, activation.DisposeCount);
    }

    [Fact]
    public async Task CreateConfiguredAsync_HookFailurePreservesPrimaryAfterAcquiredGraphCleanupFailures()
    {
        ThrowingCleanupModule.LastProbe = null;
        var disposalOrder = new List<string>();
        var configurationProvider = new TrackingConfigurationProvider(
            "configuration",
            disposalOrder,
            new CleanupException());
        var currentFileProvider = new AsyncOnlyTrackingFileProvider(
            "current-file-provider",
            disposalOrder,
            new CleanupException());
        var hookFailure = new InvalidOperationException("primary Aspire hook failure");
        var options = new AppSurfaceAspireTestingOptions
        {
            ConfigureAspireBuilder = builder =>
            {
                builder.Configuration.Sources.Add(new TrackingConfigurationSource(configurationProvider));
                builder.Environment.ContentRootFileProvider = currentFileProvider;
                throw hookFailure;
            }
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppSurfaceAspireTestingBuilder.CreateConfiguredAsync<
                TestAppHost,
                ThrowingCleanupModule,
                ThrowingCleanupProfile>(options));

        Assert.Contains("Aspire builder failed", exception.Message, StringComparison.Ordinal);
        Assert.Same(hookFailure, exception.InnerException);
        Assert.Equal(["configuration", "current-file-provider"], disposalOrder);
        Assert.Equal(1, configurationProvider.DisposeCount);
        Assert.Equal(1, currentFileProvider.DisposeCount);
        Assert.Equal(1, Assert.IsType<ThrowingDisposalProbe>(ThrowingCleanupModule.LastProbe).DisposeCount);
    }

    [Fact]
    public async Task BuildAsync_ConfiguredFailureKeepsBuildErrorAfterUnbuiltCleanupFailures()
    {
        var disposalOrder = new List<string>();
        var configurationProvider = new TrackingConfigurationProvider(
            "configuration",
            disposalOrder,
            new CleanupException());
        using var configuration = new ConfigurationManager();
        configuration.Sources.Add(new TrackingConfigurationSource(configurationProvider));
        var creationFileProvider = new AsyncOnlyTrackingFileProvider(
            "creation-file-provider",
            disposalOrder,
            new CleanupException());
        var currentFileProvider = new SynchronousTrackingFileProvider(
            "current-file-provider",
            disposalOrder,
            new CleanupException());
        var environment = new TrackingHostEnvironment(creationFileProvider);
        var buildFailure = new InvalidOperationException("primary build failure");
        var services = new ServiceCollection();
        services.AddSingleton<IHost>(_ => A.Fake<IHost>());
        var activation = new TrackingActivationProbe(disposalOrder, new CleanupException());
        var builder = CreatePreparingTestingBuilder(
            configuration,
            environment,
            activation,
            services,
            buildFailure);
        environment.ContentRootFileProvider = currentFileProvider;
        builder.CompletePreparation();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => builder.BuildAsync());

        Assert.Same(buildFailure, exception);
        Assert.Equal(
            ["configuration", "current-file-provider", "creation-file-provider", "activation"],
            disposalOrder);
        Assert.Equal(1, configurationProvider.DisposeCount);
        Assert.Equal(1, currentFileProvider.DisposeCount);
        Assert.Equal(1, creationFileProvider.DisposeCount);
        Assert.Equal(1, activation.DisposeCount);
        await builder.DisposeAsync();
    }

    [Fact]
    public async Task CompletePreparation_OutsidePreparingRejectsWithoutChangingLifecycleState()
    {
        var innerBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        var builder = new AppSurfaceAspireProfileTestingBuilder(
            innerBuilder,
            new AsyncOnlyDisposalProbe(),
            isPreparing: true);
        await using var ownedBuilder = builder;

        builder.CompletePreparation();
        Assert.Throws<InvalidOperationException>(builder.CompletePreparation);
        Assert.Same(innerBuilder.Configuration, builder.Configuration);

        _ = await builder.BuildAsync();

        Assert.Throws<InvalidOperationException>(builder.CompletePreparation);
        Assert.Throws<InvalidOperationException>(() => _ = builder.Configuration);
    }

    private static AppSurfaceAspireProfileTestingBuilder CreateTestingBuilder(
        IDistributedApplicationBuilder inner,
        IAsyncDisposable activation,
        IServiceCollection? services = null)
    {
        services ??= new ServiceCollection();
        if (!services.Any(descriptor => descriptor.ServiceType == typeof(IHost)))
        {
            services.AddSingleton(_ => A.Fake<IHost>());
        }

        A.CallTo(() => inner.Services).Returns(services);
        return new AppSurfaceAspireProfileTestingBuilder(inner, activation);
    }

    private static AppSurfaceAspireProfileTestingBuilder CreatePreparingTestingBuilder(
        ConfigurationManager configuration,
        TrackingHostEnvironment environment,
        IAsyncDisposable activation,
        IServiceCollection? services = null,
        Exception? buildFailure = null)
    {
        var inner = A.Fake<IDistributedApplicationBuilder>();
        A.CallTo(() => inner.Configuration).Returns(configuration);
        A.CallTo(() => inner.Environment).Returns(environment);
        if (services is not null)
        {
            A.CallTo(() => inner.Services).Returns(services);
        }

        if (buildFailure is not null)
        {
            A.CallTo(() => inner.Build()).Throws(buildFailure);
        }

        return new AppSurfaceAspireProfileTestingBuilder(inner, activation, isPreparing: true);
    }

    private static IDistributedApplicationBuilder CreateProcessFatalAspireBuilder(
        out Func<OwnedBuildProbe> getPartialHostProbe)
    {
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        OwnedBuildProbe? partialHostProbe = null;
        actualBuilder.Services.AddSingleton<OwnedBuildProbe>();
        actualBuilder.Services.AddSingleton<IHostLifetime>(services =>
        {
            partialHostProbe = services.GetRequiredService<OwnedBuildProbe>();
            throw new OutOfMemoryException("fatal host construction failure");
        });
        getPartialHostProbe = () => Assert.IsType<OwnedBuildProbe>(partialHostProbe);
        return actualBuilder;
    }

    private static IDistributedApplicationBuilder CreateProcessFatalAspireBuilderWithThrowingProvider(
        ICollection<string> disposalOrder,
        out Func<OrderedThrowingProviderDisposalProbe> getPartialHostProbe)
    {
        var actualBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = TestHostDefaults.GenericArguments(),
            AssemblyName = typeof(TestAppHost).Assembly.GetName().Name,
            ProjectDirectory = TestAppHost.ProjectPath,
            DisableDashboard = true
        });
        OrderedThrowingProviderDisposalProbe? partialHostProbe = null;
        actualBuilder.Services.AddSingleton(_ => new OrderedThrowingProviderDisposalProbe(disposalOrder));
        actualBuilder.Services.AddSingleton<IHostLifetime>(services =>
        {
            partialHostProbe = services.GetRequiredService<OrderedThrowingProviderDisposalProbe>();
            throw new OutOfMemoryException("fatal host construction failure");
        });
        getPartialHostProbe = () => Assert.IsType<OrderedThrowingProviderDisposalProbe>(partialHostProbe);
        return actualBuilder;
    }

    [Fact]
    public async Task CreateConfiguredAsync_BuilderCreationFailureDisposesActivationBeforeWrapperTransfer()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppSurfaceAspireTestingBuilder.CreateConfiguredAsync<
                TestAppHost, TestModule, FailingAspireArgumentsProfile>(
                new AppSurfaceAspireTestingOptions
                {
                    ConfigureActivationServices = services => services.AddSingleton<FailingAspireArgumentsProfile>(),
                    ConfigureAspireBuilder = _ => throw new InvalidOperationException("Aspire hook must not run.")
                }));

        Assert.Contains("Aspire builder failed", error.Message, StringComparison.Ordinal);
        Assert.Contains("PassThroughArgs", error.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(error.InnerException);
        Assert.Equal("Aspire arguments getter failure", error.InnerException.Message);
        Assert.Equal(1, Assert.IsType<DisposalProbe>(TestModule.LastProbe).DisposeCount);
    }

    private static Task<AppSurfaceAspireProfileTestingBuilder> CreateFactoryAsync<TAppHost, TModule, TProfile>(
        bool configured)
        where TAppHost : class
        where TModule : IAppSurfaceHostModule, new()
        where TProfile : AspireProfile =>
        configured
            ? AppSurfaceAspireTestingBuilder.CreateConfiguredAsync<TAppHost, TModule, TProfile>(
                new AppSurfaceAspireTestingOptions())
            : AppSurfaceAspireTestingBuilder.CreateAsync<TAppHost, TModule, TProfile>();

    private sealed class TrackingConfigurationSource(
        TrackingConfigurationProvider provider) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => provider;
    }

    private sealed class TrackingConfigurationProvider(
        string name,
        ICollection<string> disposalOrder,
        Exception? disposeFailure = null) : IConfigurationProvider, IDisposable
    {
        public int DisposeCount { get; private set; }

        public IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath) => earlierKeys;

        public IChangeToken GetReloadToken() => NullChangeToken.Singleton;

        public void Load()
        {
        }

        public void Set(string key, string? value)
        {
        }

        public bool TryGet(string key, out string? value)
        {
            value = null;
            return false;
        }

        public void Dispose()
        {
            DisposeCount++;
            disposalOrder.Add(name);
            if (disposeFailure is not null)
            {
                throw disposeFailure;
            }
        }
    }

    private sealed class TrackingHostEnvironment(IFileProvider contentRootFileProvider) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";

        public string ApplicationName { get; set; } = typeof(TestAppHost).Assembly.GetName().Name!;

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = contentRootFileProvider;
    }

    private abstract class TrackingFileProvider(
        string name,
        ICollection<string> disposalOrder,
        Exception? disposeFailure) : IFileProvider
    {
        public int DisposeCount { get; private set; }

        public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;

        public IFileInfo GetFileInfo(string subpath) => new NotFoundFileInfo(subpath);

        public IChangeToken Watch(string filter) => NullChangeToken.Singleton;

        protected void RecordDisposal()
        {
            DisposeCount++;
            disposalOrder.Add(name);
            if (disposeFailure is not null)
            {
                throw disposeFailure;
            }
        }
    }

    private sealed class AsyncOnlyTrackingFileProvider(
        string name,
        ICollection<string> disposalOrder,
        Exception? disposeFailure = null)
        : TrackingFileProvider(name, disposalOrder, disposeFailure), IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            RecordDisposal();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SynchronousTrackingFileProvider(
        string name,
        ICollection<string> disposalOrder,
        Exception? disposeFailure = null)
        : TrackingFileProvider(name, disposalOrder, disposeFailure), IDisposable
    {
        public void Dispose() => RecordDisposal();
    }

    private sealed class TrackingActivationProbe(
        ICollection<string> disposalOrder,
        Exception? disposeFailure = null) : IAsyncDisposable
    {
        public int DisposeCount { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            disposalOrder.Add("activation");
            return disposeFailure is null
                ? ValueTask.CompletedTask
                : ValueTask.FromException(disposeFailure);
        }
    }

    private sealed class ReentrantDisposalProbe : IAsyncDisposable
    {
        public Func<Task>? Reenter { get; set; }

        public int DisposeCount { get; private set; }

        public async ValueTask DisposeAsync()
        {
            DisposeCount++;
            if (Reenter is not null)
            {
                await Reenter().ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("ASPIRE_DCP_PATH", _originalDcpPath);
        Environment.SetEnvironmentVariable("ASPIRE_DASHBOARD_PATH", _originalDashboardPath);
        Environment.SetEnvironmentVariable(UsePollingFileWatcherEnvironmentVariable, _originalUsePollingFileWatcher);
        TestModule.LastProbe = null;
        TestModule.LastActivationArgs = null;
        CancelingModule.Source = null;
        CancelingModule.LastProbe = null;
        ThrowingCleanupModule.LastProbe = null;
        ThrowingActivationCleanupModule.LastProbe = null;
        AsyncActivationModule.LastProbe = null;
        CancellationTriggerComponent.Source = null;
        SelectiveFailureLoggerFactory.Reset();
    }

    private sealed class NonPublicModule : IAppSurfaceHostModule
    {
        public void ConfigureServices(StartupContext context, IServiceCollection services)
        {
        }

        public void RegisterDependentModules(ModuleDependencyBuilder builder)
        {
        }

        public void ConfigureHostBeforeServices(StartupContext context, IHostBuilder builder)
        {
        }

        public void ConfigureHostAfterServices(StartupContext context, IHostBuilder builder)
        {
        }
    }
}

public sealed class TestAppHost
{
    private TestAppHost()
    {
    }

    public static string ProjectPath => AppContext.BaseDirectory;
}

public sealed class TypedFactoryAppHost
{
    public static string ProjectPath { get; set; } = AppContext.BaseDirectory;
}

public sealed class MissingDirectoryAppHost
{
    private MissingDirectoryAppHost()
    {
    }

    public static string ProjectPath => Path.Join(AppContext.BaseDirectory, "missing-apphost-directory");
}

public sealed class MissingProjectPathAppHost
{
}

public sealed class WrongProjectPathTypeAppHost
{
    public static int ProjectPath => 42;
}

public sealed class EmptyProjectPathAppHost
{
    public static string ProjectPath => " ";
}

public sealed class ThrowingProjectPathAppHost
{
    public static string ProjectPath => throw new MarkerGetterException();
}

public sealed class InvalidProjectPathAppHost
{
    public static string ProjectPath => "\0";
}

public sealed class MarkerGetterException : Exception
{
}

public sealed class TestModule : IAppSurfaceHostModule
{
    public static DisposalProbe? LastProbe { get; set; }

    public static string[]? LastActivationArgs { get; set; }

    public void ConfigureServices(StartupContext context, IServiceCollection services)
    {
        LastActivationArgs = context.Args;
        services.AddSingleton(_ =>
        {
            var probe = new DisposalProbe();
            LastProbe = probe;
            return probe;
        });
    }

    public void RegisterDependentModules(ModuleDependencyBuilder builder)
    {
    }

    public void ConfigureHostBeforeServices(StartupContext context, IHostBuilder builder)
    {
    }

    public void ConfigureHostAfterServices(StartupContext context, IHostBuilder builder)
    {
    }
}

public sealed class CancelingModule : IAppSurfaceHostModule
{
    public static CancellationTokenSource? Source { get; set; }

    public static DisposalProbe? LastProbe { get; set; }

    public void ConfigureServices(StartupContext context, IServiceCollection services)
    {
        services.AddSingleton(_ =>
        {
            var probe = new DisposalProbe();
            LastProbe = probe;
            Source?.Cancel();
            return probe;
        });
    }

    public void RegisterDependentModules(ModuleDependencyBuilder builder)
    {
    }

    public void ConfigureHostBeforeServices(StartupContext context, IHostBuilder builder)
    {
    }

    public void ConfigureHostAfterServices(StartupContext context, IHostBuilder builder)
    {
    }
}

public sealed class ThrowingCleanupModule : IAppSurfaceHostModule
{
    public static ThrowingDisposalProbe? LastProbe { get; set; }

    public void ConfigureServices(StartupContext context, IServiceCollection services)
    {
        services.AddSingleton<ILoggerFactory, SelectiveFailureLoggerFactory>();
        services.AddSingleton(_ =>
        {
            var probe = new ThrowingDisposalProbe();
            LastProbe = probe;
            return probe;
        });
    }

    public void RegisterDependentModules(ModuleDependencyBuilder builder)
    {
    }

    public void ConfigureHostBeforeServices(StartupContext context, IHostBuilder builder)
    {
    }

    public void ConfigureHostAfterServices(StartupContext context, IHostBuilder builder)
    {
    }
}

public sealed class ThrowingActivationCleanupModule : IAppSurfaceHostModule
{
    public static ThrowingDisposalProbe? LastProbe { get; set; }

    public void ConfigureServices(StartupContext context, IServiceCollection services)
    {
        services.AddSingleton<ILoggerFactory, SelectiveFailureLoggerFactory>();
        services.AddSingleton(_ =>
        {
            var probe = new ThrowingDisposalProbe();
            LastProbe = probe;
            return probe;
        });
        services.AddSingleton<ThrowingActivationProfile>(serviceProvider =>
        {
            _ = serviceProvider.GetRequiredService<ThrowingDisposalProbe>();
            throw new ActivationException();
        });
    }

    public void RegisterDependentModules(ModuleDependencyBuilder builder)
    {
    }

    public void ConfigureHostBeforeServices(StartupContext context, IHostBuilder builder)
    {
    }

    public void ConfigureHostAfterServices(StartupContext context, IHostBuilder builder)
    {
    }
}

public sealed class FatalCleanupModule : IAppSurfaceHostModule
{
    public static FatalThrowingDisposalProbe? LastProbe { get; set; }

    public void ConfigureServices(StartupContext context, IServiceCollection services)
    {
        services.AddSingleton(_ =>
        {
            var probe = new FatalThrowingDisposalProbe();
            LastProbe = probe;
            return probe;
        });
    }

    public void RegisterDependentModules(ModuleDependencyBuilder builder)
    {
    }

    public void ConfigureHostBeforeServices(StartupContext context, IHostBuilder builder)
    {
    }

    public void ConfigureHostAfterServices(StartupContext context, IHostBuilder builder)
    {
    }
}

public sealed class FatalActivationModule : IAppSurfaceHostModule
{
    public static DisposalProbe? LastProbe { get; set; }

    public void ConfigureServices(StartupContext context, IServiceCollection services)
    {
        services.AddSingleton(_ =>
        {
            var probe = new DisposalProbe();
            LastProbe = probe;
            return probe;
        });
        services.AddSingleton<FatalActivationProfile>(serviceProvider =>
        {
            _ = serviceProvider.GetRequiredService<DisposalProbe>();
            throw new OutOfMemoryException("fatal activation failure");
        });
    }

    public void RegisterDependentModules(ModuleDependencyBuilder builder)
    {
    }

    public void ConfigureHostBeforeServices(StartupContext context, IHostBuilder builder)
    {
    }

    public void ConfigureHostAfterServices(StartupContext context, IHostBuilder builder)
    {
    }
}

public sealed class AsyncActivationModule : IAppSurfaceHostModule
{
    public static AsyncActivationDisposalProbe? LastProbe { get; set; }

    public void ConfigureServices(StartupContext context, IServiceCollection services)
    {
        services.AddSingleton(_ =>
        {
            var probe = new AsyncActivationDisposalProbe();
            LastProbe = probe;
            return probe;
        });
    }

    public void RegisterDependentModules(ModuleDependencyBuilder builder)
    {
    }

    public void ConfigureHostBeforeServices(StartupContext context, IHostBuilder builder)
    {
    }

    public void ConfigureHostAfterServices(StartupContext context, IHostBuilder builder)
    {
    }
}

public sealed class DisposalProbe : IDisposable
{
    public bool IsDisposed { get; private set; }

    public int DisposeCount { get; private set; }

    public void Dispose()
    {
        IsDisposed = true;
        DisposeCount++;
    }
}

public sealed class BuilderCustomizationProbe
{
}

public sealed class OwnedBuildProbe : IDisposable
{
    public bool IsDisposed { get; private set; }

    public int DisposeCount { get; private set; }

    public void Dispose()
    {
        IsDisposed = true;
        DisposeCount++;
    }
}

public sealed class AsyncOwnedBuildProbe : IAsyncDisposable
{
    public bool IsDisposed { get; private set; }

    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        return ValueTask.CompletedTask;
    }
}

public sealed class SynchronousServiceProviderProbe : IServiceProvider, IDisposable
{
    public int DisposeCount { get; private set; }

    public object? GetService(Type serviceType) => null;

    public void Dispose() => DisposeCount++;
}

public sealed class ThrowingDisposalProbe : IDisposable
{
    public int DisposeCount { get; private set; }

    public void Dispose()
    {
        DisposeCount++;
        throw new CleanupException();
    }
}

public sealed class OrderedThrowingProviderDisposalProbe : IDisposable
{
    private readonly ICollection<string> _order;
    private readonly Exception _exception;

    public OrderedThrowingProviderDisposalProbe(ICollection<string> order, Exception? exception = null)
    {
        _order = order;
        _exception = exception ?? new CleanupException();
    }

    public int DisposeCount { get; private set; }

    public void Dispose()
    {
        DisposeCount++;
        _order.Add("provider");
        throw _exception;
    }
}

public sealed class FormattingThrowingCleanupException : Exception
{
    public override string ToString() => throw new InvalidOperationException("Exception formatting failed.");
}

public sealed class FatalThrowingDisposalProbe : IDisposable
{
    public int DisposeCount { get; private set; }

    public void Dispose()
    {
        DisposeCount++;
        throw new OutOfMemoryException("fatal cleanup failure");
    }
}

public sealed class OrderedApplicationDisposalProbe : IDisposable
{
    private readonly ICollection<string> _order;

    public OrderedApplicationDisposalProbe(ICollection<string> order)
    {
        _order = order;
    }

    public void Dispose() => _order.Add("application");
}

public sealed class OrderedActivationDisposalProbe : IAsyncDisposable
{
    private readonly ICollection<string> _order;

    public OrderedActivationDisposalProbe(ICollection<string> order)
    {
        _order = order;
    }

    public ValueTask DisposeAsync()
    {
        _order.Add("activation");
        return ValueTask.CompletedTask;
    }
}

public sealed class OrderedAsyncApplicationDisposalProbe : IAsyncDisposable
{
    private readonly ICollection<string> _order;

    public OrderedAsyncApplicationDisposalProbe(ICollection<string> order)
    {
        _order = order;
    }

    public ValueTask DisposeAsync()
    {
        _order.Add("application");
        return ValueTask.CompletedTask;
    }
}

public sealed class OrderedSynchronousActivationDisposalProbe : IDisposable, IAsyncDisposable
{
    private readonly ICollection<string> _order;

    public OrderedSynchronousActivationDisposalProbe(ICollection<string> order)
    {
        _order = order;
    }

    public void Dispose() => _order.Add("activation");

    public ValueTask DisposeAsync() => throw new InvalidOperationException("Synchronous disposal was expected.");
}

public sealed class AsyncActivationDisposalProbe : IAsyncDisposable
{
    public bool IsDisposed { get; private set; }

    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        return ValueTask.CompletedTask;
    }
}

public sealed class ThrowingAsyncApplicationDisposalProbe : IAsyncDisposable
{
    private readonly Exception _exception;

    public ThrowingAsyncApplicationDisposalProbe()
        : this(new CleanupException())
    {
    }

    public ThrowingAsyncApplicationDisposalProbe(Exception exception)
    {
        _exception = exception;
    }

    public ValueTask DisposeAsync() => ValueTask.FromException(_exception);
}

public sealed class DualDisposalProbe : IDisposable, IAsyncDisposable
{
    public int SyncDisposeCount { get; private set; }

    public int AsyncDisposeCount { get; private set; }

    public void Dispose() => SyncDisposeCount++;

    public ValueTask DisposeAsync()
    {
        AsyncDisposeCount++;
        return ValueTask.CompletedTask;
    }
}

public sealed class AsyncOnlyDisposalProbe : IAsyncDisposable
{
    private readonly Exception? _disposeException;

    public AsyncOnlyDisposalProbe(bool throwOnDispose = false)
    {
        _disposeException = throwOnDispose ? new CleanupException() : null;
    }

    public AsyncOnlyDisposalProbe(Exception disposeException)
    {
        _disposeException = disposeException;
    }

    public int DisposeCount { get; private set; }

    public ValueTask DisposeAsync()
    {
        DisposeCount++;
        return _disposeException is not null
            ? ValueTask.FromException(_disposeException)
            : ValueTask.CompletedTask;
    }
}

public sealed class GatedAsyncDisposalProbe : IAsyncDisposable
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int DisposeCount { get; private set; }

    public async ValueTask DisposeAsync()
    {
        DisposeCount++;
        Entered.SetResult();
        await Release.Task.ConfigureAwait(false);
    }
}

public sealed class CleanupException : Exception
{
}

public sealed class CleanupDiagnosticsException : Exception
{
}

public sealed class SelectiveFailureLoggerFactory : ILoggerFactory
{
    public static string? CreateFailureCategory { get; set; }

    public static string? LogFailureCategory { get; set; }

    public static int CreateFailureCount { get; private set; }

    public static int LogFailureCount { get; private set; }

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public ILogger CreateLogger(string categoryName)
    {
        if (string.Equals(categoryName, CreateFailureCategory, StringComparison.Ordinal))
        {
            CreateFailureCount++;
            throw new CleanupDiagnosticsException();
        }

        return new SelectiveFailureLogger(categoryName);
    }

    public void Dispose()
    {
    }

    public static void Reset()
    {
        CreateFailureCategory = null;
        LogFailureCategory = null;
        CreateFailureCount = 0;
        LogFailureCount = 0;
    }

    private sealed class SelectiveFailureLogger : ILogger
    {
        private readonly string _categoryName;

        public SelectiveFailureLogger(string categoryName)
        {
            _categoryName = categoryName;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (string.Equals(_categoryName, LogFailureCategory, StringComparison.Ordinal))
            {
                LogFailureCount++;
                throw new CleanupDiagnosticsException();
            }
        }
    }
}

public sealed class ActivationException : Exception
{
}

public sealed class PartialHostBuildException : Exception
{
}

public sealed class TestComponent : IAspireComponent<ParameterResource>
{
    public IResourceBuilder<ParameterResource> Generate(
        AspireStartupContext context,
        IDistributedApplicationBuilder appBuilder) =>
        appBuilder.AddParameter("typed-profile-value");
}

public sealed class TypedFactoryPathComponent : IAspireComponent<ParameterResource>
{
    public static string? RepositoryRoot { get; private set; }

    public static string? RealmPath { get; private set; }

    public static string? ThemePath { get; private set; }

    public static void Reset()
    {
        RepositoryRoot = null;
        RealmPath = null;
        ThemePath = null;
    }

    public IResourceBuilder<ParameterResource> Generate(
        AspireStartupContext context,
        IDistributedApplicationBuilder appBuilder)
    {
        RepositoryRoot = context.GetPathFromRoot(string.Empty);
        RealmPath = context.GetPathFromRoot(TestPathUtils.RelativePath("src", "Skoolit.AppHost", "keycloak", "skoolit-realm.json"));
        ThemePath = context.GetPathFromRoot(TestPathUtils.RelativePath("src", "Skoolit.KeycloakTheme", "theme", "skoolit"));
        return appBuilder.AddParameter("typed-factory-skoolit-paths");
    }
}

public sealed class ThrowingComponent : IAspireComponent<ParameterResource>
{
    public IResourceBuilder<ParameterResource> Generate(
        AspireStartupContext context,
        IDistributedApplicationBuilder appBuilder) =>
        throw new CompositionException();
}

public sealed class FatalThrowingComponent : IAspireComponent<ParameterResource>
{
    public IResourceBuilder<ParameterResource> Generate(
        AspireStartupContext context,
        IDistributedApplicationBuilder appBuilder) =>
        throw new OutOfMemoryException("fatal composition failure");
}

public sealed class CompositionException : Exception
{
}

public sealed class CancellationTriggerComponent : IAspireComponent<ParameterResource>
{
    public static CancellationTokenSource? Source { get; set; }

    public IResourceBuilder<ParameterResource> Generate(
        AspireStartupContext context,
        IDistributedApplicationBuilder appBuilder)
    {
        Source?.Cancel();
        return appBuilder.AddParameter("cancelled-profile");
    }
}

public sealed class UnboundCancellationComponent : IAspireComponent<ParameterResource>
{
    public IResourceBuilder<ParameterResource> Generate(
        AspireStartupContext context,
        IDistributedApplicationBuilder appBuilder) =>
        throw new OperationCanceledException();
}

[Command("test")]
public sealed partial class TestProfile : AspireProfile
{
    private readonly TestComponent _component;

    public TestProfile(TestComponent component, DisposalProbe probe, ILogger<TestProfile> logger)
        : base(logger)
    {
        _component = component;
    }

    public override string[] PassThroughArgs => ["--profile-setting", "profile-value"];

    public override IEnumerable<IAspireComponent> GetComponents()
    {
        yield return _component;
    }
}

[Command("typed-factory-paths")]
public sealed partial class TypedFactoryPathProfile : AspireProfile
{
    private readonly TypedFactoryPathComponent _component;

    public TypedFactoryPathProfile(TypedFactoryPathComponent component, ILogger<TypedFactoryPathProfile> logger)
        : base(logger)
    {
        _component = component;
    }

    public override IEnumerable<IAspireComponent> GetComponents()
    {
        yield return _component;
    }
}

[Command("empty")]
public sealed partial class EmptyProfile : AspireProfile
{
    public EmptyProfile(DisposalProbe probe, ILogger<EmptyProfile> logger)
        : base(logger)
    {
    }

    public override IEnumerable<IAspireComponent> GetComponents() => [];
}

[Command("bound")]
public sealed partial class BoundProfile : AspireProfile
{
    public BoundProfile(ILogger<BoundProfile> logger)
        : base(logger)
    {
    }

    [CommandOption("value")]
    public string? Value { get; set; }

    public override IEnumerable<IAspireComponent> GetComponents() => [];
}

[Command("parameter-bound")]
public sealed partial class ParameterBoundProfile : AspireProfile
{
    public ParameterBoundProfile(ILogger<ParameterBoundProfile> logger)
        : base(logger)
    {
    }

    [CommandParameter(0)]
    public string? Value { get; set; }

    public override IEnumerable<IAspireComponent> GetComponents() => [];
}

public sealed class MissingCommandProfile : AspireProfile
{
    public MissingCommandProfile(ILogger<MissingCommandProfile> logger)
        : base(logger)
    {
    }

    public override IEnumerable<IAspireComponent> GetComponents() => [];
}

[Command("throwing")]
public sealed partial class ThrowingProfile : AspireProfile
{
    private readonly ThrowingComponent _component;

    public ThrowingProfile(ThrowingComponent component, DisposalProbe probe, ILogger<ThrowingProfile> logger)
        : base(logger)
    {
        _component = component;
    }

    public override IEnumerable<IAspireComponent> GetComponents()
    {
        yield return _component;
    }
}

[Command("fatal-throwing")]
public sealed partial class FatalThrowingProfile : AspireProfile
{
    private readonly FatalThrowingComponent _component;

    public FatalThrowingProfile(
        FatalThrowingComponent component,
        DisposalProbe probe,
        ILogger<FatalThrowingProfile> logger)
        : base(logger)
    {
        _component = component;
    }

    public override IEnumerable<IAspireComponent> GetComponents()
    {
        yield return _component;
    }
}

[Command("cancel")]
public sealed partial class CancellationProfile : AspireProfile
{
    private readonly CancellationTriggerComponent _component;

    public CancellationProfile(
        CancellationTriggerComponent component,
        DisposalProbe probe,
        ILogger<CancellationProfile> logger)
        : base(logger)
    {
        _component = component;
    }

    public override IEnumerable<IAspireComponent> GetComponents()
    {
        yield return _component;
    }
}

[Command("unbound-cancel")]
public sealed partial class UnboundCancellationProfile : AspireProfile
{
    private readonly UnboundCancellationComponent _component;

    public UnboundCancellationProfile(
        UnboundCancellationComponent component,
        DisposalProbe probe,
        ILogger<UnboundCancellationProfile> logger)
        : base(logger)
    {
        _component = component;
    }

    public override IEnumerable<IAspireComponent> GetComponents()
    {
        yield return _component;
    }
}

[Command("throwing-cleanup")]
public sealed partial class ThrowingCleanupProfile : AspireProfile
{
    private readonly ThrowingComponent _component;

    public ThrowingCleanupProfile(
        ThrowingComponent component,
        ThrowingDisposalProbe probe,
        ILogger<ThrowingCleanupProfile> logger)
        : base(logger)
    {
        _component = component;
    }

    public override IEnumerable<IAspireComponent> GetComponents()
    {
        yield return _component;
    }
}

[Command("throwing-activation")]
public sealed partial class ThrowingActivationProfile : AspireProfile
{
    public ThrowingActivationProfile(ILogger<ThrowingActivationProfile> logger)
        : base(logger)
    {
    }

    public override IEnumerable<IAspireComponent> GetComponents() => [];
}

[Command("fatal-cleanup")]
public sealed partial class FatalCleanupProfile : AspireProfile
{
    private readonly ThrowingComponent _component;

    public FatalCleanupProfile(
        ThrowingComponent component,
        FatalThrowingDisposalProbe probe,
        ILogger<FatalCleanupProfile> logger)
        : base(logger)
    {
        _component = component;
    }

    public override IEnumerable<IAspireComponent> GetComponents()
    {
        yield return _component;
    }
}

[Command("fatal-activation")]
public sealed partial class FatalActivationProfile : AspireProfile
{
    public FatalActivationProfile(ILogger<FatalActivationProfile> logger)
        : base(logger)
    {
    }

    public override IEnumerable<IAspireComponent> GetComponents() => [];
}

[Command("async-activation")]
public sealed partial class AsyncActivationProfile : AspireProfile
{
    public AsyncActivationProfile(
        AsyncActivationDisposalProbe probe,
        ILogger<AsyncActivationProfile> logger)
        : base(logger)
    {
    }

    public override IEnumerable<IAspireComponent> GetComponents() => [];
}

[Command("async-activation-throwing")]
public sealed partial class AsyncActivationThrowingProfile : AspireProfile
{
    private readonly ThrowingComponent _component;

    public AsyncActivationThrowingProfile(
        AsyncActivationDisposalProbe probe,
        ThrowingComponent component,
        ILogger<AsyncActivationThrowingProfile> logger)
        : base(logger)
    {
        _component = component;
    }

    public override IEnumerable<IAspireComponent> GetComponents()
    {
        yield return _component;
    }
}

[Command("missing-dependency")]
public sealed partial class MissingDependencyProfile : AspireProfile
{
    public MissingDependencyProfile(UnregisteredDependency dependency, ILogger<MissingDependencyProfile> logger)
        : base(logger)
    {
    }

    public override IEnumerable<IAspireComponent> GetComponents() => [];
}

public sealed class UnregisteredDependency
{
}

public abstract class AbstractProfile : AspireProfile
{
    protected AbstractProfile(ILogger logger)
        : base(logger)
    {
    }
}

[Command("failing-aspire-arguments")]
public sealed partial class FailingAspireArgumentsProfile : AspireProfile
{
    public FailingAspireArgumentsProfile(DisposalProbe probe, ILogger<FailingAspireArgumentsProfile> logger)
        : base(logger)
    {
        _ = probe;
    }

    public override string[] PassThroughArgs => throw new InvalidOperationException("Aspire arguments getter failure");

    public override IEnumerable<IAspireComponent> GetComponents() => [];
}
