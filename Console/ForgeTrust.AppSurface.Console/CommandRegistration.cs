using System.Reflection;
using CliFx;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeTrust.AppSurface.Console;

/// <summary>Discovers and registers the CliFx commands of one assembly.</summary>
/// <remarks>
/// <see cref="ConsoleStartup{TModule}"/> calls this for hosted console applications. First-party command runtimes that
/// build their own <see cref="CommandService"/> call it directly, so every tool registers commands the same way.
/// </remarks>
internal static class CommandRegistration
{
    /// <summary>Registers every concrete <see cref="ICommand"/> class in an assembly as transient.</summary>
    /// <param name="services">The collection to extend.</param>
    /// <param name="assembly">The assembly to search, usually <c>StartupContext.EntryPointAssembly</c>.</param>
    /// <returns>The registered command types, in discovery order.</returns>
    /// <remarks>
    /// Each type is registered twice: as <see cref="ICommand"/>, so the command service can list the commands, and as
    /// itself, so CliFx can create the selected one. Call this once per assembly; a second call registers duplicates.
    /// Discovery fails when a type in the assembly cannot be loaded.
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ReflectionTypeLoadException">A type in the assembly cannot be loaded.</exception>
    internal static IReadOnlyList<Type> AddCommands(this IServiceCollection services, Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(assembly);
        var commandTypes = assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && typeof(ICommand).IsAssignableFrom(type))
            .ToArray();
        foreach (var commandType in commandTypes)
        {
            services.AddTransient(typeof(ICommand), commandType);
            services.AddTransient(commandType);
        }

        return commandTypes;
    }
}
