using System.ComponentModel;
using CliFx;
using CliFx.Binding;
using CliFx.Infrastructure;
using CliWrap;
using CliCommand = CliWrap.Cli;

namespace ForgeTrust.AppSurface.Cli;

/// <summary>
/// Runs the optional LikeC4 package's shared MSBuild target against the selected consuming project.
/// </summary>
/// <remarks>
/// The consuming project supplies the generator, inputs and build-time dependencies through its package reference.
/// The command uses that project's SDK and configuration without loading the optional runtime module into the CLI.
/// </remarks>
[Command("docs likec4 build", Description = "Generate LikeC4 diagrams using the selected project's build target.")]
internal sealed partial class DocsLikeC4BuildCommand : ICommand
{
    internal const string TargetName = "BuildAppSurfaceDocsLikeC4";

    /// <summary>
    /// Gets or sets the path to the consuming C# project. Relative paths are resolved from the working directory.
    /// </summary>
    [CommandOption("project", 'p', Description = "Required consuming .csproj with the LikeC4 package reference.")]
    public string Project { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the target framework when the consuming project needs a specific framework.
    /// </summary>
    [CommandOption("framework", 'f', Description = "Target framework to select from a multi-target project.")]
    public string? Framework { get; set; }

    /// <inheritdoc />
    public async ValueTask ExecuteAsync(IConsole console)
    {
        var cancellationToken = console.RegisterCancellationHandler();
        var command = CreateCommand()
            .WithStandardOutputPipe(PipeTarget.ToDelegate(line => console.Output.WriteLine(line)))
            .WithStandardErrorPipe(PipeTarget.ToDelegate(line => console.Error.WriteLine(line)));

        CommandResult result;
        try
        {
            result = await command.ExecuteAsync(cancellationToken);
        }
        catch (Win32Exception ex)
        {
            throw new CommandException($"Could not start dotnet. Install the SDK required by '{Project}' and put dotnet on PATH. {ex.Message}");
        }

        if (result.ExitCode != 0)
        {
            throw new CommandException(
                "LikeC4 generation failed. See the MSBuild diagnostics above. If the target is missing, add a "
                + "ForgeTrust.AppSurface.Docs.LikeC4 package reference to the selected project.");
        }
    }

    /// <summary>
    /// Validates the project selection and constructs the argument-safe build command for the package target.
    /// </summary>
    /// <returns>The command to run from the project's directory.</returns>
    internal Command CreateCommand()
    {
        if (string.IsNullOrWhiteSpace(Project)
            || !string.Equals(Path.GetExtension(Project), ".csproj", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(Project))
        {
            throw new CommandException("Use --project with the path to an existing consuming .csproj file.");
        }

        var projectPath = Path.GetFullPath(Project);
        List<string> arguments = ["msbuild", projectPath, "-nologo", "-restore", $"-target:{TargetName}"];

        if (Framework is not null)
        {
            if (Framework.Length == 0
                || !Framework.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-'))
            {
                throw new CommandException("Use --framework with a single target framework moniker, such as net10.0.");
            }

            arguments.Add($"-property:TargetFramework={Framework}");
        }

        return CliCommand.Wrap("dotnet")
            .WithWorkingDirectory(Path.GetDirectoryName(projectPath)!)
            .WithArguments(arguments)
            .WithValidation(CommandResultValidation.None);
    }
}
