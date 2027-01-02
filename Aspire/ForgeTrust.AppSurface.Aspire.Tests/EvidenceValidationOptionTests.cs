using System.Reflection;
using CliFx;
using CliFx.Binding;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>Requires every validator option to reject bad input as a usage error before any work starts.</summary>
/// <remarks>
/// A new option fails <see cref="EveryOption_HasADeclaredInvalidValue"/> until it is added to <see cref="InvalidValues"/>.
/// Put a rule that combines options, or a second invalid value, in <see cref="InvalidCommandLines_AreUsageErrorsWithTheirDiagnostic"/>.
/// </remarks>
[Collection("Native evidence program")]
public sealed class EvidenceValidationOptionTests : IDisposable
{
    /// <summary>Marks an option that accepts any nonblank text, such as a path whose file is checked by the workflow.</summary>
    private const string? AnyNonblank = null;

    private static readonly Dictionary<string, string> Baselines = new()
    {
        ["collect"] = "--repository {root} --event-file {file} --event-name push --output {new}",
        ["collect-coverage"] = "--repository {root} --output {new} --dotnet {file}",
        ["native-coverage-inventory"] = "",
        ["validate-tests"] = "--suite config-contract --output {new}",
        ["capture-native"] = "--repository {root} --report {file} --raw-report {file} --output {new} --dotnet {file}",
        ["plan"] = "--policy {file} --changed-paths {file} --output {new}",
        ["run"] = "--policy {file} --changed-paths {file} --plan {file} --output {new}",
        ["verify"] = "--policy {file} --changed-paths {file} --plan {file} --manifest {file} --artifact-root {root}",
        ["local"] = "--repository {root}",
        ["local-plan"] = "--repository {root}",
        ["local-recover"] = "--slot 1 --owner 53cf196196e24d049d63a0e1c51a7a95",
        ["package-recipe"] = "--package {file} --version 1.0.0 --source-commit {commit} --dotnet {file} --output {new}",
        ["pack-candidate-feed"] = "--mode neutral --repository {root} --output {new} --version 1.0.0 --source-commit {commit} --dotnet {file}",
        ["reuse-package-proof"] = "--feed {root} --version 1.0.0 --source-commit {commit} --dotnet {file} --output {new}",
        ["path-policy"] = "--repository {root} --base main",
        ["scoped-routes"] = "--repository {root}",
        ["schema-generate"] = "--repository {root}",
        ["schema-verify"] = "--repository {root}",
    };

    private static readonly Dictionary<string, string?> InvalidValues = new()
    {
        ["collect --repository"] = AnyNonblank,
        ["collect --event-file"] = AnyNonblank,
        ["collect --event-name"] = "pussh",
        ["collect --workflow-sha"] = "abc",
        ["collect --output"] = "{root}",
        ["collect-coverage --repository"] = AnyNonblank,
        ["collect-coverage --output"] = "{root}",
        ["collect-coverage --dotnet"] = "{missing}",
        ["collect-coverage --built-release-commit"] = "invalid",
        ["collect-coverage --coverage-cli"] = "{missing}",
        ["collect-coverage --observation-coverage-directory"] = "{missing}",
        ["collect-coverage --evidence-attempt"] = "0",
        ["collect-coverage --coverage-schedule-timings"] = AnyNonblank,
        ["collect-coverage --include-keycloak-native"] = "false",
        ["validate-tests --suite"] = "unknown",
        ["validate-tests --output"] = "{root}",
        ["native-coverage-inventory --include-keycloak-native"] = "false",
        ["capture-native --repository"] = AnyNonblank,
        ["capture-native --report"] = AnyNonblank,
        ["capture-native --raw-report"] = AnyNonblank,
        ["capture-native --output"] = "{root}",
        ["capture-native --dotnet"] = "{missing}",
        ["plan --policy"] = AnyNonblank,
        ["plan --changed-paths"] = AnyNonblank,
        ["plan --scope"] = "typo",
        ["plan --lifecycle"] = "skip",
        ["plan --full-coverage"] = "yes",
        ["plan --output"] = "{root}",
        ["run --policy"] = AnyNonblank,
        ["run --changed-paths"] = AnyNonblank,
        ["run --scope"] = "typo",
        ["run --lifecycle"] = "skip",
        ["run --full-coverage"] = "yes",
        ["run --plan"] = AnyNonblank,
        ["run --output"] = "{root}",
        ["run --repository"] = AnyNonblank,
        ["run --dotnet"] = "{missing}",
        ["run --package"] = AnyNonblank,
        ["run --version"] = "bad/version",
        ["run --source-commit"] = "abc",
        ["run --scratch-parent"] = AnyNonblank,
        ["run --coverage-cli"] = "{missing}",
        ["run --diff-base"] = "main\nHEAD",
        ["run --native-coverage-directory"] = AnyNonblank,
        ["run --native-coverage-contract-version"] = "4",
        ["run --coverage-collection"] = AnyNonblank,
        ["run --evidence-attempt"] = "latest",
        ["run --coverage-schedule-timings"] = AnyNonblank,
        ["verify --policy"] = AnyNonblank,
        ["verify --changed-paths"] = AnyNonblank,
        ["verify --scope"] = "typo",
        ["verify --lifecycle"] = "skip",
        ["verify --full-coverage"] = "yes",
        ["verify --plan"] = AnyNonblank,
        ["verify --manifest"] = AnyNonblank,
        ["verify --artifact-root"] = AnyNonblank,
        ["local --repository"] = "{root}",
        ["local --base"] = "main\nHEAD",
        ["local --policy"] = AnyNonblank,
        ["local --output"] = "{root}",
        ["local --dotnet"] = "{missing}",
        ["local --scope"] = "typo",
        ["local --full-coverage"] = "yes",
        ["local --fresh"] = "yes",
        ["local-plan --repository"] = "{root}",
        ["local-plan --base"] = "main\nHEAD",
        ["local-plan --policy"] = AnyNonblank,
        ["local-plan --output"] = "{root}",
        ["local-plan --dotnet"] = "{missing}",
        ["local-plan --scope"] = "typo",
        ["local-plan --full-coverage"] = "yes",
        ["local-recover --slot"] = "5",
        ["local-recover --owner"] = "00000000000000000000000000000000",
        ["package-recipe --package"] = AnyNonblank,
        ["package-recipe --version"] = "bad/version",
        ["package-recipe --source-commit"] = "abc",
        ["package-recipe --dotnet"] = "{missing}",
        ["package-recipe --output"] = "{root}",
        ["package-recipe --repository"] = AnyNonblank,
        ["package-recipe --scratch-parent"] = AnyNonblank,
        ["package-recipe --mode"] = "typo",
        ["package-recipe --consumer-profile"] = AnyNonblank,
        ["package-recipe --fan-in-request"] = AnyNonblank,
        ["package-recipe --maximum-scratch-bytes"] = "0",
        ["package-recipe --minimum-free-bytes"] = "1GB",
        ["pack-candidate-feed --mode"] = "typo",
        ["pack-candidate-feed --repository"] = AnyNonblank,
        ["pack-candidate-feed --output"] = "{root}",
        ["pack-candidate-feed --version"] = "bad/version",
        ["pack-candidate-feed --source-commit"] = "abc",
        ["pack-candidate-feed --dotnet"] = "{missing}",
        ["pack-candidate-feed --package"] = AnyNonblank,
        ["pack-candidate-feed --no-restore"] = "yes",
        ["pack-candidate-feed --built-release-commit"] = "invalid",
        ["reuse-package-proof --feed"] = AnyNonblank,
        ["reuse-package-proof --version"] = "bad/version",
        ["reuse-package-proof --source-commit"] = "abc",
        ["reuse-package-proof --dotnet"] = "{missing}",
        ["reuse-package-proof --output"] = "{root}",
        ["path-policy --repository"] = AnyNonblank,
        ["path-policy --base"] = "main\nHEAD",
        ["path-policy --event-file"] = AnyNonblank,
        ["path-policy --event-name"] = "push",
        ["path-policy --build-solution"] = "yes",
        ["path-policy --dotnet"] = "{missing}",
        ["scoped-routes --repository"] = AnyNonblank,
        ["scoped-routes --mode"] = "fix",
        ["schema-generate --repository"] = AnyNonblank,
        ["schema-generate --contract-version"] = "1.5",
        ["schema-verify --repository"] = AnyNonblank,
        ["schema-verify --contract-version"] = "1.5",
    };

    private readonly string _root = Directory.CreateTempSubdirectory("appsurface-validation-options-").FullName;

    public static IEnumerable<object[]> Options => DeclaredOptions().Select(item => new object[] { item.Item1, item.Item2 });

    public static IEnumerable<object[]> SpecificValues => InvalidValues.Where(pair => pair.Value is not null)
        .Select(pair => new object[] { pair.Key.Split(' ')[0], pair.Key.Split(' ')[1], pair.Value! });

    [Fact]
    public void EveryOption_HasADeclaredInvalidValue()
    {
        var declared = DeclaredOptions().Select(item => item.Item1 + " " + item.Item2).Order(StringComparer.Ordinal);

        Assert.Equal(declared, InvalidValues.Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Options))]
    public async Task BlankOrAbsentValue_IsAUsageErrorThatNamesTheOption(string command, string option)
    {
        await AssertUsageErrorAsync(command, option, "");
        await AssertUsageErrorAsync(command, option, " ");
        // A bare switch is the documented spelling of true.
        if (option is not ("--no-restore" or "--full-coverage" or "--build-solution")) await AssertUsageErrorAsync(command, option);
    }

    [Theory]
    [MemberData(nameof(SpecificValues))]
    public async Task InvalidValue_IsAUsageErrorThatNamesTheOption(string command, string option, string value) =>
        await AssertUsageErrorAsync(command, option, value);

    [Theory]
    [InlineData("collect-coverage --repository {root} --output {new} --dotnet dotnet", "--dotnet must name")]
    [InlineData("pack-candidate-feed --repository {root} --output {new} --version 1.0.0 --source-commit {commit} --dotnet {file} --mode extend-neutral --package {file}", "--package cannot")]
    [InlineData("run --policy {file} --changed-paths {file} --plan {file} --output {new} --native-coverage-directory {root}", "--native-coverage-directory requires --diff-base")]
    [InlineData("run --policy {file} --changed-paths {file} --plan {file} --output {new} --native-coverage-contract-version 2", "--native-coverage-contract-version requires")]
    [InlineData("run --policy {file} --changed-paths {file} --plan {file} --output {new} --native-coverage-directory {root} --native-coverage-contract-version 3 --diff-base main", "--diff-base must be a full lowercase")]
    [InlineData("run --policy {file} --changed-paths {file} --plan {file} --output {new} --dotnet dotnet", "--dotnet must name")]
    [InlineData("package-recipe --package {file} --version 1.0.0 --source-commit {commit} --output {new} --dotnet dotnet", "--dotnet must name")]
    [InlineData("pack-candidate-feed --repository {root} --output {new} --version 1.0.0 --source-commit {commit} --dotnet dotnet --mode neutral", "--dotnet must name")]
    [InlineData("reuse-package-proof --feed {root} --version 1.0.0 --source-commit {commit} --output {new} --dotnet dotnet", "--dotnet must name")]
    [InlineData("local-plan --repository {root} --dotnet dotnet", "--dotnet must name")]
    [InlineData("plan --policy {file} --changed-paths {file} --output {new} --full-coverage true", "--full-coverage requires --scope coverage")]
    [InlineData("local --repository {root} --scope packages --full-coverage", "--full-coverage requires --scope coverage")]
    public async Task InvalidCommandLines_AreUsageErrorsWithTheirDiagnostic(string commandLine, string diagnostic)
    {
        using var console = new FakeInMemoryConsole();

        Assert.Equal(2, await Program.RunAsync(await ExpandAsync(commandLine.Split(' ')), console: console));

        Assert.Contains("Invalid option: " + diagnostic, console.ReadErrorString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(NewOutput));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Gets the path that <c>{new}</c> names; a usage error must never create it.</summary>
    private string NewOutput => TestPathUtils.PathUnder(_root, "new-output");

    private static IEnumerable<(string, string)> DeclaredOptions() =>
        from type in typeof(Program).Assembly.GetTypes()
        where !type.IsAbstract && typeof(ICommand).IsAssignableFrom(type)
        let command = type.GetCustomAttribute<CommandAttribute>()!.Name!
        from property in type.GetProperties()
        let option = property.GetCustomAttribute<CommandOptionAttribute>()
        where option is not null
        select (command, "--" + option.Name);

    private async Task AssertUsageErrorAsync(string command, string option, params string[] value)
    {
        Assert.True(Baselines.TryGetValue(command, out var baseline), $"Add a baseline command line for {command}.");
        var args = baseline.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var index = args.IndexOf(option);
        if (index >= 0) args.RemoveRange(index, 2);
        // The option under test goes last so that an absent value cannot consume the next option.
        var commandLine = await ExpandAsync(args.Prepend(command).Append(option).Concat(value));
        using var console = new FakeInMemoryConsole();

        var exitCode = await Program.RunAsync(commandLine, console: console);

        var diagnostic = console.ReadErrorString();
        Assert.True(exitCode == 2, $"{string.Join(' ', commandLine)} returned {exitCode}: {diagnostic}");
        // Parser errors print help afterwards, which lists every option, so only the first line identifies the fault.
        Assert.Contains(option, diagnostic.TrimStart().Split('\n')[0], StringComparison.Ordinal);
        Assert.False(Directory.Exists(NewOutput));
    }

    /// <summary>Replaces the placeholders used by the tables in this class and creates the file that <c>{file}</c> names.</summary>
    private async Task<string[]> ExpandAsync(IEnumerable<string> arguments)
    {
        var file = TestPathUtils.PathUnder(_root, "file.json");
        await File.WriteAllTextAsync(file, "{}");
        return arguments.Select(argument => argument switch
        {
            "{root}" => _root,
            "{file}" => file,
            "{new}" => NewOutput,
            "{missing}" => TestPathUtils.PathUnder(_root, "missing-executable"),
            "{commit}" => new string('a', 40),
            _ => argument,
        }).ToArray();
    }
}
