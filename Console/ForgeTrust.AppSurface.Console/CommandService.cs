using CliFx;
using CliFx.Binding;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ForgeTrust.AppSurface.Console;

internal class CommandService : CriticalService
{
    private readonly IEnumerable<ICommand> _commands;
    private readonly StartupContext _context;
    private readonly string? _displayVersion;
    private readonly string? _executableName;
    private readonly IOptionSuggester _suggester;

    public CommandService(
        IServiceProvider primaryServiceProvider,
        IEnumerable<ICommand> commands,
        ILogger<CommandService> logger,
        IHostApplicationLifetime applicationLifetime,
        StartupContext context,
        IOptionSuggester suggester) : base(logger, applicationLifetime)
    {
        PrimaryServiceProvider = primaryServiceProvider;
        _commands = commands;
        _context = context;
        _suggester = suggester;
    }

    /// <summary>
    /// Creates a command service that can run a supplied command set without the hosted service provider pipeline.
    /// </summary>
    /// <param name="commands">Commands to register with CliFx.</param>
    /// <param name="context">Startup context used when command instances need AppSurface runtime state.</param>
    /// <param name="suggester">Option suggester used to enrich CliFx parse errors.</param>
    /// <param name="executableName">
    /// Optional executable display name used in usage, help, and error output. Leave unset to let CliFx choose its
    /// default executable name.
    /// </param>
    /// <param name="displayVersion">
    /// Optional version string returned by CliFx for <c>--version</c>. Leave unset when the caller does not own an
    /// explicit package identity contract.
    /// </param>
    internal CommandService(
        IEnumerable<ICommand> commands,
        StartupContext context,
        IOptionSuggester suggester,
        string? executableName = null,
        string? displayVersion = null) : base(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CommandService>.Instance,
            new DummyApplicationLifetime())
    {
        _commands = commands;
        _context = context;
        _displayVersion = displayVersion;
        _executableName = executableName;
        _suggester = suggester;
    }

    internal static IServiceProvider? PrimaryServiceProvider { get; set; }

    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    private sealed class DummyApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    internal Task RunInternalAsync(CancellationToken stoppingToken) => RunAsync(stoppingToken);

    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        var serviceProvider = PrimaryServiceProvider;
        ArgumentNullException.ThrowIfNull(serviceProvider);
        var exitCode = await ExecuteCommandAsync(serviceProvider);

        // Only set the exit code if it hasn't been set already
        // This allows other parts of the application to set a failure exit code
        if (Environment.ExitCode == 0)
        {
            Environment.ExitCode = exitCode;
        }
    }

    /// <summary>
    /// Parses the startup arguments, runs the selected command, and returns the CliFx exit code.
    /// </summary>
    /// <param name="serviceProvider">Creates the selected command and supplies an optional <see cref="IConsole"/>. The caller owns it.</param>
    /// <returns>Zero when CliFx completed normally; otherwise the parse, binding, or command failure code.</returns>
    /// <remarks>
    /// Use this from first-party command runtimes that own their process exit contract. Unlike
    /// <see cref="RunInternalAsync"/>, it neither reads nor writes <see cref="Environment.ExitCode"/>, so an earlier
    /// in-process failure cannot leak into this result. It also leaves <see cref="PrimaryServiceProvider"/> alone, so
    /// overlapping runtimes cannot restore each other's disposed providers. <see cref="ChainedCommand"/> still resolves
    /// its children from <see cref="PrimaryServiceProvider"/>; a runtime with chained commands must assign that property.
    /// </remarks>
    internal async Task<int> ExecuteCommandAsync(IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        var builder = new CommandLineApplicationBuilder();

        foreach (var cmd in _commands)
        {
            builder.AddCommand(CommandDescriptorResolver.GetRequiredDescriptor(cmd.GetType()));
        }

        if (!string.IsNullOrWhiteSpace(_executableName))
        {
            builder.SetExecutableName(_executableName);
        }

        if (!string.IsNullOrWhiteSpace(_displayVersion))
        {
            builder.SetVersion(_displayVersion);
        }

        var consoleFromDi = serviceProvider.GetService<IConsole>();
        using var createdConsole = consoleFromDi == null ? new SystemConsole() : null;
        var console = consoleFromDi ?? createdConsole!;

        var app = builder
            .UseTypeInstantiator(serviceProvider)
            .UseConsole(console)
            .Build();

        var exitCode = await app.RunAsync(_context.Args);

        if (exitCode != 0 && _context.Args.Length > 0)
        {
            // If execution failed, check for unknown options and offer suggestions
            CheckForUnknownOptions(console);
        }

        return exitCode;
    }

    /// <summary>
    /// Analyzes the current command-line arguments to detect unknown or mistyped options
    /// after a command has failed and, when possible, displays suggestions for valid
    /// alternatives.
    /// </summary>
    /// <param name="console">
    /// The console used to write diagnostic messages and option suggestions to the user.
    /// </param>
    /// <remarks>
    /// This method performs three main steps:
    /// <list type="number">
    ///   <item>
    ///     <description>
    ///       Resolves the target command type from the parsed arguments and registered commands.
    ///     </description>
    ///   </item>
    ///   <item>
    ///     <description>
    ///       Extracts the set of valid option names for the resolved command.
    ///     </description>
    ///   </item>
    ///   <item>
    ///     <description>
    ///       Compares the provided arguments against the valid options and uses
    ///       <see cref="IOptionSuggester"/> to present suggestions for any unknown options.
    ///     </description>
    ///   </item>
    /// </list>
    /// </remarks>
    internal void CheckForUnknownOptions(IConsole console)
    {
        var args = _context.Args;

        // 1. Identify the command and valid options
        var validOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var optionRequiresValue = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Allow common help flags unconditionally
        validOptions.Add("-h");
        validOptions.Add("--help");
        validOptions.Add("--version");

        var commandDescriptor = ResolveCommandDescriptor(args);

        if (commandDescriptor != null)
        {
            foreach (var option in commandDescriptor.Inputs.OfType<CommandOptionDescriptor>())
            {
                var requiresArg = option.Property.Type != typeof(bool);

                if (!string.IsNullOrEmpty(option.Name))
                {
                    validOptions.Add("--" + option.Name);
                    if (requiresArg) optionRequiresValue.Add("--" + option.Name);
                }

                if (option.ShortName != null)
                {
                    validOptions.Add("-" + option.ShortName);
                    if (requiresArg) optionRequiresValue.Add("-" + option.ShortName);
                }
            }
        }

        // 2. Scan args for unknown options
        var optionExpectedValue = false;
        foreach (var arg in args)
        {
            if (arg == "--")
            {
                break; // Stop scanning options after standard '--' token
            }

            if (optionExpectedValue)
            {
                // This argument is a consumed value for the previous option
                optionExpectedValue = false;
                continue;
            }

            if (arg.StartsWith("-"))
            {
                // Handle --foo=bar syntax
                var token = arg.Split('=', 2)[0];

                if (!validOptions.Contains(token))
                {
                    var suggestions = _suggester.GetSuggestions(token, validOptions);
                    const int maxSuggestionsToShow = 2;
                    var shownCount = 0;

                    foreach (var suggestion in suggestions)
                    {
                        console.ForegroundColor = ConsoleColor.Yellow;
                        console.Error.WriteLine($"Did you mean '{suggestion}'?");
                        console.ResetColor();

                        shownCount++;
                        if (shownCount >= maxSuggestionsToShow)
                        {
                            break;
                        }
                    }
                }
                else
                {
                    // If it's a known option without an inline '=', check if it requires a subsequent value
                    if (!arg.Contains('=') && optionRequiresValue.Contains(token))
                    {
                        optionExpectedValue = true;
                    }
                }
            }
        }
    }

    private CommandDescriptor? ResolveCommandDescriptor(string[] args)
    {
        var descriptors = _commands
            .Select(c => CommandDescriptorResolver.TryGetDescriptor(c.GetType()))
            .OfType<CommandDescriptor>()
            .ToArray();

        var commandTokens = args
            .TakeWhile(arg => arg != "--" && !arg.StartsWith("-"))
            .ToArray();

        for (var tokenCount = commandTokens.Length; tokenCount > 0; tokenCount--)
        {
            var candidateName = string.Join(' ', commandTokens.Take(tokenCount));
            var commandDescriptor = descriptors.FirstOrDefault(
                d => d.Name?.Equals(candidateName, StringComparison.OrdinalIgnoreCase) == true);

            if (commandDescriptor != null)
            {
                return commandDescriptor;
            }
        }

        return descriptors.FirstOrDefault(d => d is { Name: null });
    }
}
