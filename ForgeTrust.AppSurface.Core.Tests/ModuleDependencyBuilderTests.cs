using ForgeTrust.AppSurface.Core;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeTrust.AppSurface.Core.Tests;

public class ModuleDependencyBuilderTests
{
    [Fact]
    public void AddModule_AddsModuleAndInvokesRegister()
    {
        RecordingModule.CallCount = 0;
        var builder = new ModuleDependencyBuilder();

        builder.AddModule<RecordingModule>();

        Assert.Single(builder.Modules);
        Assert.Equal(1, RecordingModule.CallCount);
    }

    [Fact]
    public void AddModule_DoesNotAddDuplicates()
    {
        RecordingModule.CallCount = 0;
        var builder = new ModuleDependencyBuilder();

        builder.AddModule<RecordingModule>();
        builder.AddModule<RecordingModule>();

        Assert.Single(builder.Modules);
        Assert.Equal(1, RecordingModule.CallCount);
    }

    [Fact]
    public void AddModule_RegistersDependenciesFromModule()
    {
        var builder = new ModuleDependencyBuilder();

        builder.AddModule<ModuleA>();

        Assert.Equal(2, builder.Modules.Count());
        Assert.Contains(builder.Modules, m => m.GetType() == typeof(ModuleA));
        Assert.Contains(builder.Modules, m => m.GetType() == typeof(ModuleB));
    }

    [Fact]
    public void AddModule_PreRegistersModuleBeforeResolvingDependencies()
    {
        var builder = new ModuleDependencyBuilder();

        builder.AddModule<CyclicModuleA>();

        Assert.Equal(2, builder.Modules.Count());
        Assert.Contains(builder.Modules, m => m.GetType() == typeof(CyclicModuleA));
        Assert.Contains(builder.Modules, m => m.GetType() == typeof(CyclicModuleB));
    }

    private class RecordingModule : IAppSurfaceModule
    {
        public static int CallCount;

        public void ConfigureServices(StartupContext context, IServiceCollection services)
        {
        }

        public void RegisterDependentModules(ModuleDependencyBuilder builder) => CallCount++;
    }

    private class ModuleA : IAppSurfaceModule
    {
        public void ConfigureServices(StartupContext context, IServiceCollection services)
        {
        }

        public void RegisterDependentModules(ModuleDependencyBuilder builder)
        {
            builder.AddModule<ModuleB>();
        }
    }

    private class ModuleB : IAppSurfaceModule
    {
        public void ConfigureServices(StartupContext context, IServiceCollection services)
        {
        }

        public void RegisterDependentModules(ModuleDependencyBuilder builder)
        {
        }
    }

    private class CyclicModuleA : IAppSurfaceModule
    {
        public void ConfigureServices(StartupContext context, IServiceCollection services)
        {
        }

        public void RegisterDependentModules(ModuleDependencyBuilder builder)
        {
            builder.AddModule<CyclicModuleB>();
        }
    }

    private class CyclicModuleB : IAppSurfaceModule
    {
        public void ConfigureServices(StartupContext context, IServiceCollection services)
        {
        }

        public void RegisterDependentModules(ModuleDependencyBuilder builder)
        {
            builder.AddModule<CyclicModuleA>();
        }
    }
}
