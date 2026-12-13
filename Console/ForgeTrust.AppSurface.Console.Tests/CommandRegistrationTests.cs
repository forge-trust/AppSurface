using CliFx;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeTrust.AppSurface.Console.Tests;

public sealed class CommandRegistrationTests
{
    [Fact]
    public void AddCommands_RegistersEachConcreteCommandByInterfaceAndType()
    {
        var services = new ServiceCollection();

        var types = services.AddCommands(typeof(CommandRegistrationTests).Assembly);

        Assert.NotEmpty(types);
        Assert.All(types, type =>
        {
            Assert.False(type.IsAbstract);
            Assert.True(typeof(ICommand).IsAssignableFrom(type));
            Assert.Single(services, item => item.ServiceType == typeof(ICommand) && item.ImplementationType == type
                && item.Lifetime == ServiceLifetime.Transient);
            Assert.Single(services, item => item.ServiceType == type && item.Lifetime == ServiceLifetime.Transient);
        });
        Assert.Equal(types.Count * 2, services.Count);
    }

    [Fact]
    public void AddCommands_IgnoresAbstractCommandsAndAssembliesWithoutCommands()
    {
        var services = new ServiceCollection();

        Assert.DoesNotContain(typeof(ChainedCommand), services.AddCommands(typeof(ChainedCommand).Assembly));
        services.Clear();

        Assert.Empty(services.AddCommands(typeof(string).Assembly));
        Assert.Empty(services);
    }

    [Fact]
    public void AddCommands_RejectsNullArguments()
    {
        Assert.Throws<ArgumentNullException>(() => ((IServiceCollection)null!).AddCommands(typeof(string).Assembly));
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddCommands(null!));
    }
}
