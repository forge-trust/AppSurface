using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Console;
using ForgeTrust.AppSurface.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Collects solution coverage for the <c>collect-coverage</c> command.</summary>
/// <param name="settings">Validated collection inputs.</param>
/// <param name="cancellationToken">Cancels collection.</param>
internal delegate Task CoverageCollector(RepositoryCheckSettings settings, CancellationToken cancellationToken);

/// <summary>Runs validator commands through the shared AppSurface console runtime and owns their exit contract.</summary>
/// <remarks>
/// <para>Exit codes are 0 for success or help, 1 for a validation failure or path-policy violation, 2 for a usage error
/// (and any path-policy check error), and 130 for cancellation. Running without arguments prints help and returns 2.</para>
/// <para>CliFx reports parsing and binding failures as 1, which would look like a path-policy violation to CI. Commands
/// therefore record their own outcome in <see cref="EvidenceValidationInvocation"/>. A nonzero CliFx result is a usage
/// error only when no command started. The process-wide <see cref="Environment.ExitCode"/> is never read or written.</para>
/// </remarks>
internal static class EvidenceValidationCliApp
{
    internal const string ExecutableName = "evidence-validation";
    internal const int UsageExitCode = 2;
    internal const int CancelledExitCode = 130;

    /// <summary>Parses and runs one invocation with a fresh service provider.</summary>
    /// <param name="args">Command name and options.</param>
    /// <param name="cancellationToken">Caller cancellation, linked with the console interrupt handler.</param>
    /// <param name="collectCoverage">Optional replacement for the coverage collection boundary.</param>
    /// <param name="console">Optional caller-owned console; null streams to the process console without buffering.</param>
    /// <returns>The process exit code.</returns>
    internal static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken,
        CoverageCollector? collectCoverage = null, IConsole? console = null)
    {
        var module = new EvidenceValidationModule();
        var context = new StartupContext(args, module) { ConsoleOutputMode = ConsoleOutputMode.CommandFirst };
        var invocation = new EvidenceValidationInvocation(cancellationToken);
        var commandTypes = typeof(EvidenceValidationCliApp).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && typeof(ICommand).IsAssignableFrom(type)).ToArray();

        var services = new ServiceCollection();
        services.AddSingleton<IOptionSuggester, LevenshteinOptionSuggester>();
        services.AddSingleton(invocation);
        module.ConfigureServices(context, services);
        if (collectCoverage is not null) services.AddSingleton(collectCoverage);
        if (console is not null) services.AddSingleton(console);
        foreach (var commandType in commandTypes)
        {
            services.AddTransient(typeof(ICommand), commandType);
            services.AddTransient(commandType);
        }

        await using var provider = services.BuildServiceProvider();
        var runtime = new CommandService(provider.GetServices<ICommand>(), context,
            provider.GetRequiredService<IOptionSuggester>(), ExecutableName);
        var previousProvider = CommandService.PrimaryServiceProvider;
        try
        {
            CommandService.PrimaryServiceProvider = provider;
            var parserExitCode = await runtime.ExecuteCommandAsync();
            return invocation.ExitCode ?? (parserExitCode != 0 || args.Length == 0 ? UsageExitCode : 0);
        }
        finally
        {
            CommandService.PrimaryServiceProvider = previousProvider;
        }
    }
}

/// <summary>Carries caller cancellation into a command and its domain outcome back to the process boundary.</summary>
/// <param name="cancellationToken">Cancellation supplied by the embedding caller.</param>
internal sealed class EvidenceValidationInvocation(CancellationToken cancellationToken)
{
    /// <summary>Gets caller cancellation. Commands also honor the console interrupt handler.</summary>
    internal CancellationToken CancellationToken { get; } = cancellationToken;

    /// <summary>Gets or sets the command outcome; null means no command started, as for help and usage errors.</summary>
    internal int? ExitCode { get; set; }
}

/// <summary>Registers the validator's replaceable production boundaries.</summary>
internal sealed class EvidenceValidationModule : IAppSurfaceHostModule
{
    /// <inheritdoc />
    public void ConfigureServices(StartupContext context, IServiceCollection services) =>
        services.AddSingleton<CoverageCollector>((settings, token) => new SolutionCoverageProducer(settings).CollectAsync(token));

    /// <inheritdoc />
    public void ConfigureHostBeforeServices(StartupContext context, IHostBuilder builder) { }

    /// <inheritdoc />
    public void ConfigureHostAfterServices(StartupContext context, IHostBuilder builder) { }

    /// <inheritdoc />
    public void RegisterDependentModules(ModuleDependencyBuilder builder) { }
}
