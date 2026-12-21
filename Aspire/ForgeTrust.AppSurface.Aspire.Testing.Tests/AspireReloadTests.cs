using CliFx.Binding;
using ForgeTrust.AppSurface.Aspire;
using ForgeTrust.AppSurface.Aspire.Testing;
using ForgeTrust.AppSurface.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Exercises both typed factories without starting an Aspire application or any resources.</summary>
[Collection(AspireEnvironmentCollection.Name)]
public sealed class AspireReloadTests : IDisposable
{
    private const string Key = "hostBuilder:reloadConfigOnChange";
    private readonly ReloadProbe _probe = new();

    public AspireReloadTests()
    {
        ReloadModule.Current = _probe;
    }

    public void Dispose() => ReloadModule.Current = null;

    [Theory]
    [InlineData(false, null, null)]
    [InlineData(true, null, null)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, null, true)]
    [InlineData(true, null, false)]
    public async Task Factories_ChooseReloadSeparatelyBeforeCreatingDefaultJson(
        bool configured, bool? activation, bool? graph)
    {
        var environment = new EnvironmentVariablesConfigurationProvider("DOTNET_");
        environment.Load();
        var hasInvocation = environment.TryGet(Key, out var value);
        var invocation = hasInvocation && bool.Parse(value!);
        _probe.ActivationOverride = activation;
        _probe.Arguments = graph is null
            ? ["--profile-setting", "two words", "--tail"]
            : ["--profile-setting=two words", "--HostBuilder:ReloadConfigOnChange", graph.Value.ToString()];
        var original = _probe.Arguments.ToArray();
        var observedBeforeComposition = false;
        var options = new AppSurfaceAspireTestingOptions
        {
            ConfigureActivationConfiguration = configuration =>
            {
                AssertJson(configuration, activation ?? invocation);
                configuration.AddInMemoryCollection([new("test-marker", "hook")]);
            },
            ConfigureAspireBuilder = builder =>
            {
                AssertJson(builder.Configuration, graph ?? invocation);
                observedBeforeComposition = true;
            }
        };

        var builder = await CreateAsync(configured, options);
        await using (builder)
        {
            Assert.Equal(configured, observedBeforeComposition);
            Assert.Equal(activation ?? invocation, _probe.ActivationReload);
            Assert.Equal(configured ? "hook" : "module", _probe.ConstructorMarker);
            Assert.Equal(1, _probe.ArgumentReads);
            Assert.Equal(original, _probe.Arguments);
            Assert.Equal("two words", builder.Configuration["profile-setting"]);
            Assert.Null(builder.Configuration["test-marker"]);
            AssertJson(builder.Configuration, graph ?? invocation);
            var commands = builder.Configuration.Sources.OfType<CommandLineConfigurationSource>().ToArray();
            Assert.NotEmpty(commands);
            string[] expected = graph is null && !hasInvocation ? [$"--{Key}=false", .. original] : original;
            Assert.All(commands, command =>
            {
                Assert.NotSame(_probe.Arguments, command.Args);
                Assert.Equal(expected, command.Args);
            });
            Assert.Equal(0, _probe.Disposals);
        }

        await builder.DisposeAsync();
        Assert.Equal(1, _probe.Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidGraphValue_PreservesFrameworkFailureAndReleasesActivation(bool configured)
    {
        _probe.Arguments = [$"--{Key}=invalid"];
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateAsync(configured, new()));
        if (configured)
        {
            Assert.Contains("Aspire builder", error.Message);
            error = Assert.IsType<InvalidOperationException>(error.InnerException);
        }

        Assert.Contains(Key, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, _probe.ArgumentReads);
        Assert.Equal(1, _probe.Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GraphHookFailureOrCancellation_DisposesExistingActivation(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var failure = new InvalidOperationException("graph callback");
        _probe.Arguments = [$"--{Key}=false"];
        var options = new AppSurfaceAspireTestingOptions
        {
            ConfigureAspireBuilder = builder =>
            {
                AssertJson(builder.Configuration, false);
                if (!cancel) throw failure;
                cancellation.Cancel();
            }
        };

        if (cancel)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                CreateAsync(true, options, cancellation.Token));
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateAsync(true, options));
            Assert.Same(failure, error.InnerException);
        }

        Assert.Equal(1, _probe.Disposals);
    }

    private static Task<AppSurfaceAspireProfileTestingBuilder> CreateAsync(
        bool configured, AppSurfaceAspireTestingOptions options, CancellationToken token = default) =>
        configured
            ? AppSurfaceAspireTestingBuilder.CreateConfiguredAsync<TestAppHost, ReloadModule, ReloadProfile>(options, token)
            : AppSurfaceAspireTestingBuilder.CreateAsync<TestAppHost, ReloadModule, ReloadProfile>(token);

    private static void AssertJson(IConfigurationBuilder configuration, bool expected) =>
        Assert.Equal(expected, ReadDefaultReload(configuration));

    /// <summary>Requires real default sources and a consistent flag across the environment-specific files.</summary>
    internal static bool ReadDefaultReload(IConfigurationBuilder configuration)
    {
        var sources = configuration.Sources.OfType<JsonConfigurationSource>().ToArray();
        Assert.Contains(sources, source => source.Path == "appsettings.json");
        return Assert.Single(sources.Select(source => source.ReloadOnChange).Distinct());
    }
}

/// <summary>Records the phases of a single creation in the serialized Aspire fixture collection.</summary>
internal sealed class ReloadProbe
{
    internal bool? ActivationOverride { get; set; }
    internal bool? ActivationReload { get; set; }
    internal string? ConstructorMarker { get; set; }
    internal string[] Arguments { get; set; } = [];
    internal int ArgumentReads { get; set; }
    internal int Disposals { get; set; }
}

/// <summary>Inspects the activation sources before the configured builder decorates them for disposal.</summary>
public sealed class ReloadModule : IAppSurfaceHostModule
{
    internal static ReloadProbe? Current { get; set; }

    public void ConfigureHostBeforeServices(StartupContext context, IHostBuilder builder)
    {
        var probe = Assert.IsType<ReloadProbe>(Current);
        Assert.Empty(context.Args);
        if (probe.ActivationOverride is { } choice)
        {
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(
                [new("hostBuilder:reloadConfigOnChange", choice.ToString())]));
        }

        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            probe.ActivationReload = AspireReloadTests.ReadDefaultReload(configuration);
            configuration.AddInMemoryCollection([new("test-marker", "module")]);
        });
    }

    public void ConfigureHostAfterServices(StartupContext context, IHostBuilder builder) { }
    public void ConfigureServices(StartupContext context, IServiceCollection services) { }
    public void RegisterDependentModules(ModuleDependencyBuilder builder) { }
}

/// <summary>Exposes a stable argument array so the test can detect edits and repeated getter calls.</summary>
[Command("reload-test")]
public sealed partial class ReloadProfile : AspireProfile, IDisposable
{
    private readonly ReloadProbe _probe;

    public ReloadProfile(IConfiguration configuration, ILogger<ReloadProfile> logger) : base(logger)
    {
        _probe = Assert.IsType<ReloadProbe>(ReloadModule.Current);
        Assert.NotNull(_probe.ActivationReload);
        Assert.Null(configuration["profile-setting"]);
        _probe.ConstructorMarker = configuration["test-marker"];
    }

    public override string[] PassThroughArgs
    {
        get
        {
            _probe.ArgumentReads++;
            return _probe.Arguments;
        }
    }

    public override IEnumerable<IAspireComponent> GetComponents() => [];
    public void Dispose() => _probe.Disposals++;
}
