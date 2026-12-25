using ForgeTrust.AppSurface.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyCompilerPaths;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>
/// Maps explicitly identified package programs and documentation fixtures to projects that supply their
/// compiler references and implicit usings for path-policy analysis.
/// </summary>
/// <remarks>
/// These sources are copied into temporary projects or retained as noncompiled examples. The mappings
/// supply repository compiler contexts for analysis and do not change their package verification builds.
/// Keep this list explicit so a newly excluded source still requires an ownership decision.
/// </remarks>
internal static class PathPolicyStagedPrograms
{
    private const string ConfigConsumer = "tests/config-package-consumer";
    private const string Domain = ConfigConsumer + "/fixtures/domain";
    private const string DomainSource = Domain + "/DomainConfigs.cs";
    private const string DomainAssembly = "ConfigPackageConsumer.DomainFixture";
    private const string CoverageDogfood = "tools/ForgeTrust.AppSurface.Coverage.Dogfood";
    private const string CoverageExample = CoverageDogfood + "/examples/CoverageFanInApiExample.cs";
    private const string Headless = CoverageDogfood + "/fixtures/headless";
    private const string NegativePrograms = "Durable/packed-consumers/Negative";

    /// <summary>Groups the headless program with its API example and separates the two incompatible negative programs.</summary>
    /// <param name="root">Physical snapshot root.</param>
    /// <param name="path">Absolute mapped source path.</param>
    /// <returns>The staging directory and an optional key for mutually exclusive variants.</returns>
    internal static (string Directory, string? Variant) Group(string root, string path)
    {
        var relative = RelativePath(root, path);
        if (relative == CoverageExample)
            return (PathUtils.PathUnder(root, Headless.Split('/')), null);
        return (Path.GetDirectoryName(path)!, relative.StartsWith(NegativePrograms + "/", StringComparison.Ordinal)
            ? Path.GetFileName(path) : null);
    }

    /// <summary>Prepares the owner compilation before adding a staged program's source files.</summary>
    /// <remarks>
    /// The headless proof and Config domain use the owner's Release references and SDK global usings
    /// without its source files. The Config consumer can access only the domain assembly's public types.
    /// Other fixtures share their owner's compilation.
    /// </remarks>
    internal static async Task<CSharpCompilation> PrepareFixtureCompilationAsync(string root, string directory, LoadedProjectContext owner,
        PathPolicyModelBuilder models, CancellationToken cancellationToken)
    {
        var entry = RelativePath(root, directory);
        if (entry is not (ConfigConsumer or Domain or Headless))
            return owner.Compilation;

        var isolated = owner.Compilation.RemoveAllSyntaxTrees()
            .AddSyntaxTrees(owner.Compilation.SyntaxTrees.Where(tree =>
                tree.FilePath.EndsWith(".GlobalUsings.g.cs", StringComparison.OrdinalIgnoreCase)));
        // The dogfood adapter's top-level statements would conflict with the headless Program.
        if (entry == Headless)
            return isolated;

        var domain = isolated.WithAssemblyName(DomainAssembly);
        if (entry == Domain)
            return domain;
        var file = PathUtils.PathUnder(root, DomainSource.Split('/'));
        if (!File.Exists(file))
            return owner.Compilation;
        var trees = await models.ParseSyntaxTreesAsync(string.Empty, [file], owner.Arguments, cancellationToken);
        return owner.Compilation.AddReferences(domain.AddSyntaxTrees(trees).ToMetadataReference());
    }

    /// <summary>
    /// Registers all explicit source-to-project mappings for one snapshot. Fixtures declared by
    /// MSBuild are handled separately by <see cref="PathPolicyFixturePlan"/>.
    /// </summary>
    /// <param name="snapshotRoot">The absolute root of the head or merge-base snapshot.</param>
    /// <param name="fixtures">The source-to-project map. Existing entries must have distinct source paths.</param>
    /// <exception cref="ArgumentNullException">The fixture map is null.</exception>
    /// <exception cref="ArgumentException">A path is invalid or a source is already mapped.</exception>
    internal static void AddMappings(string snapshotRoot, Dictionary<string, string> fixtures)
    {
        ArgumentNullException.ThrowIfNull(fixtures);

        // The packed host uses the validator's references. Its child tests need the Aspire test project.
        Add(["tools", "ForgeTrust.AppSurface.Evidence.Validation", "ForgeTrust.AppSurface.Evidence.Validation.csproj"],
            "tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/packed-host/Program.cs");
        Add(["Aspire", "ForgeTrust.AppSurface.Aspire.Tests", "ForgeTrust.AppSurface.Aspire.Tests.csproj"],
            "tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/packed-cli/AlphaDecisionTests.cs",
            "tools/ForgeTrust.AppSurface.Evidence.Validation/fixtures/packed-cli/OwnedChildTests.cs");

        Add(["Web", "ForgeTrust.AppSurface.Docs.Tests", "ForgeTrust.AppSurface.Docs.Tests.csproj"],
            "Web/ForgeTrust.AppSurface.Docs.Tests/TestData/Issue164CSharpApi/ApiFixtures.cs",
            "Web/ForgeTrust.AppSurface.Docs.Tests/TestData/Issue164CSharpApi/ChildFixtures.cs");
        Add(["Web", "ForgeTrust.RazorWire.IntegrationTests", "ForgeTrust.RazorWire.IntegrationTests.csproj"],
            "Web/ForgeTrust.RazorWire.IntegrationTests/TestData/Issue164CSharpApi/ApiFixtures.cs",
            "Web/ForgeTrust.RazorWire.IntegrationTests/TestData/Issue164CSharpApi/ChildFixtures.cs");

        // The adopter uses the linked TypedWorkDefinitionProof in the Durable test project.
        Add(["Durable", "ForgeTrust.AppSurface.Durable.Tests", "ForgeTrust.AppSurface.Durable.Tests.csproj"],
            "Durable/packed-consumers/Adopter/Program.cs",
            "Durable/packed-consumers/Adopter/GmailBackfillExitExample.cs");

        // The ABI host loads the historical probe by reflection. Bind both against current Provider
        // references for path analysis; the historical package build remains the ABI authority.
        Add(["Durable", "ForgeTrust.AppSurface.Durable.Provider", "ForgeTrust.AppSurface.Durable.Provider.csproj"],
            "Durable/packed-consumers/Provider/Program.cs",
            "Durable/packed-consumers/CoreProviderAbiHost/Program.cs");

        // The provider's readme proof belongs to the same program as its entry point.
        Add(["Durable", "ForgeTrust.AppSurface.Durable.PostgreSql", "ForgeTrust.AppSurface.Durable.PostgreSql.csproj"],
            "Durable/packed-consumers/PostgreSqlProvider/Program.cs",
            "Durable/packed-consumers/PostgreSqlProvider/PostgreSqlReadmeProof.cs");

        // The Cloud Tasks test project supplies the SDK and hosting references. The neutral program
        // has its own entry point and only needs the base Durable contract.
        Add(["Durable", "ForgeTrust.AppSurface.Durable.GoogleCloudTasks.Tests", "ForgeTrust.AppSurface.Durable.GoogleCloudTasks.Tests.csproj"],
            "Durable/packed-consumers/CloudTasks/Program.cs");
        string[] durable = ["Durable", "ForgeTrust.AppSurface.Durable", "ForgeTrust.AppSurface.Durable.csproj"];
        Add(durable, "Durable/packed-consumers/CloudTasks/NeutralConsumer/Program.cs");

        // Only these cases have independent positive and intentionally invalid programs.
        string[] cases =
        [
            "non-class-executor",
            "reconciler-on-exit-binding",
            "wrong-exit-executor-result",
            "wrong-exit-executor-work",
            "wrong-ordinary-executor-result",
            "wrong-ordinary-executor-work",
            "wrong-reconciler-result",
            "wrong-reconciler-work",
        ];
        var negativeRoot = PathUtils.PathUnder(snapshotRoot, NegativePrograms.Split('/'));
        var durableProject = PathUtils.PathUnder(snapshotRoot, durable);
        foreach (var name in cases)
        {
            fixtures.Add(PathUtils.PathUnder(negativeRoot, name, "Positive.cs"), durableProject);
            fixtures.Add(PathUtils.PathUnder(negativeRoot, name, "Invalid.cs"), durableProject);
        }

        // The PostgreSQL test project supplies Npgsql, Testcontainers and the native fixture helpers.
        // The packed files form one test assembly, including the partial test class and executor.
        Add(["Durable", "ForgeTrust.AppSurface.Durable.PostgreSql.Tests", "ForgeTrust.AppSurface.Durable.PostgreSql.Tests.csproj"],
            "Durable/packed-consumers/PostgreSqlPolicyConsumer/HandoffApplicationExecutor.cs",
            "Durable/packed-consumers/PostgreSqlPolicyConsumer/HandoffPostgreSqlConsumerSupplementTests.cs",
            "Durable/packed-consumers/PostgreSqlPolicyConsumer/HandoffPostgreSqlConsumerTests.cs",
            "Durable/packed-consumers/PostgreSqlPolicyConsumer/PlannedRetryPostgreSqlConsumerTests.cs");
        Add(["Durable", "ForgeTrust.AppSurface.Durable.Testing.Tests", "ForgeTrust.AppSurface.Durable.Testing.Tests.csproj"],
            "Durable/consumers/TestingConsumer/TestingPackageConsumerTests.cs");

        // This design sketch refers to proposed and application-owned types. Its path analysis can
        // use current Provider references even though the sketch is intentionally incomplete.
        Add(["Durable", "ForgeTrust.AppSurface.Durable.Provider", "ForgeTrust.AppSurface.Durable.Provider.csproj"],
            "Durable/evidence/executable-contract-adoption.sketch.cs");

        // The Config testing library supplies the consumer's public Config and hosting references.
        // DomainConfigs is packed separately as ConfigPackageConsumer.DomainFixture.
        Add(["Config", "ForgeTrust.AppSurface.Config.Testing", "ForgeTrust.AppSurface.Config.Testing.csproj"],
            ConfigConsumer + "/Program.cs",
            ConfigConsumer + "/EnvironmentCandidateInspectionProof.cs",
            ConfigConsumer + "/ExplicitRegistrationExample.cs",
            ConfigConsumer + "/WorkerRootConfigs.cs",
            ConfigConsumer + "/WorkerStageProof.cs",
            DomainSource);

        // InstalledPackageProof stages these two sources together outside the repository.
        Add(["tools", "ForgeTrust.AppSurface.Coverage.Dogfood", "ForgeTrust.AppSurface.Coverage.Dogfood.csproj"],
            CoverageExample,
            Headless + "/Program.cs");

        void Add(string[] projectSegments, params string[] sources)
        {
            var project = PathUtils.PathUnder(snapshotRoot, projectSegments);
            foreach (var source in sources)
                fixtures.Add(PathUtils.PathUnder(snapshotRoot, source.Split('/')), project);
        }
    }
}
