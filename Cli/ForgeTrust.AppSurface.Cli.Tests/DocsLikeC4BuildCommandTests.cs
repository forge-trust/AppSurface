using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class DocsLikeC4BuildCommandTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunsTheTargetFromTheConsumingProjectAndReportsBuildFailures(bool hasTarget)
    {
        var directory = Directory.CreateTempSubdirectory("appsurface-likec4-cli-");
        try
        {
            var project = TestPathUtils.PathUnder(directory.FullName, "Docs Host.csproj");
            const string target = """
                <Target Name="BuildAppSurfaceDocsLikeC4">
                  <Message Importance="high" Text="LikeC4 consumer target ran" />
                </Target>
                """;
            File.WriteAllText(project, $"""
                <Project>
                  <Target Name="Restore" />
                  {(hasTarget ? target : string.Empty)}
                </Project>
                """);

            using var console = new FakeInMemoryConsole();
            var command = new DocsLikeC4BuildCommand { Project = project };

            if (hasTarget)
            {
                await command.ExecuteAsync(console);
                Assert.Contains("LikeC4 consumer target ran", console.ReadOutputString(), StringComparison.Ordinal);
            }
            else
            {
                var exception = await Assert.ThrowsAsync<CommandException>(() => command.ExecuteAsync(console).AsTask());
                Assert.Contains("ForgeTrust.AppSurface.Docs.LikeC4", exception.Message, StringComparison.Ordinal);
                Assert.Contains("MSB4057", console.ReadOutputString() + console.ReadErrorString(), StringComparison.Ordinal);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("net10.0-windows10.0.19041.0")]
    public void CreatesOneProjectOwnedBuildInvocation(string? framework)
    {
        var directory = Directory.CreateTempSubdirectory("appsurface-likec4-cli-");
        try
        {
            var project = TestPathUtils.PathUnder(directory.FullName, "Docs Host.csproj");
            File.WriteAllText(project, "<Project />");
            var command = new DocsLikeC4BuildCommand { Project = project, Framework = framework }.CreateCommand();

            Assert.Equal("dotnet", command.TargetFilePath);
            Assert.Equal(directory.FullName, command.WorkingDirPath);
            Assert.Contains(project, command.Arguments, StringComparison.Ordinal);
            Assert.Contains("-restore", command.Arguments, StringComparison.Ordinal);
            Assert.Contains("-target:BuildAppSurfaceDocsLikeC4", command.Arguments, StringComparison.Ordinal);
            if (framework is null)
            {
                Assert.DoesNotContain("TargetFramework=", command.Arguments, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains($"-property:TargetFramework={framework}", command.Arguments, StringComparison.Ordinal);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("missing.csproj")]
    [InlineData("docs.slnx")]
    public void RejectsInvalidProjectSelection(string project)
    {
        var command = new DocsLikeC4BuildCommand { Project = project };

        var exception = Assert.Throws<CommandException>(command.CreateCommand);

        Assert.Contains("--project", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("net10.0;ExtraProperty=true")]
    [InlineData("net10.0 net9.0")]
    public void RejectsMoreThanOneFrameworkOrAnMsBuildPropertyExpression(string framework)
    {
        var directory = Directory.CreateTempSubdirectory("appsurface-likec4-cli-");
        try
        {
            var project = TestPathUtils.PathUnder(directory.FullName, "Docs.csproj");
            File.WriteAllText(project, "<Project />");
            var command = new DocsLikeC4BuildCommand { Project = project, Framework = framework };

            var exception = Assert.Throws<CommandException>(command.CreateCommand);

            Assert.Contains("--framework", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
