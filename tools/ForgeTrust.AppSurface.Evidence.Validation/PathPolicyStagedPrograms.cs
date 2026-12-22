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
    private const string DomainAssembly = "ConfigPackageConsumer.DomainFixture";
    private const string CoverageExample = "tools/ForgeTrust.AppSurface.Coverage.Dogfood/examples/CoverageFanInApiExample.cs";

    /// <summary>Groups the headless program with its API example and separates the two incompatible negative programs.</summary>
    /// <param name="root">Physical snapshot root.</param>
    /// <param name="path">Absolute mapped source path.</param>
    /// <returns>The staging directory and an optional key for mutually exclusive variants.</returns>
    internal static (string Directory, string? Variant) Group(string root, string path)
    {
        var relative = RelativePath(root, path);
        if (relative == CoverageExample)
            return (PathUtils.PathUnder(root, "tools", "ForgeTrust.AppSurface.Coverage.Dogfood", "fixtures", "headless"), null);
        return (Path.GetDirectoryName(path)!, relative.StartsWith("Durable/packed-consumers/Negative/", StringComparison.Ordinal)
            ? Path.GetFileName(path) : null);
    }

    /// <summary>Preserves the Config domain fixture's separate assembly and exposes its public types to the consumer.</summary>
    /// <remarks>Use the owner's Release references and SDK global usings. The consumer cannot see domain internals.</remarks>
    internal static async Task<CSharpCompilation> BindConfigAsync(string root, string directory, LoadedProjectContext owner,
        PathPolicyModelBuilder models, CancellationToken cancellationToken)
    {
        var entry = RelativePath(root, directory);
        if (entry is not (ConfigConsumer or Domain))
            return owner.Compilation;

        var domain = owner.Compilation.RemoveAllSyntaxTrees().WithAssemblyName(DomainAssembly)
            .AddSyntaxTrees(owner.Compilation.SyntaxTrees.Where(tree =>
                tree.FilePath.EndsWith(".GlobalUsings.g.cs", StringComparison.OrdinalIgnoreCase)));
        if (entry == Domain)
            return domain;
        var file = PathUtils.PathUnder(root, "tests", "config-package-consumer", "fixtures", "domain", "DomainConfigs.cs");
        if (!File.Exists(file))
            return owner.Compilation;
        var trees = await models.ParseSyntaxTreesAsync(string.Empty, [file], owner.Arguments, cancellationToken);
        return owner.Compilation.AddReferences(domain.AddSyntaxTrees(trees).ToMetadataReference());
    }

    /// <summary>
    /// Adds the known staged program sources for one snapshot to the explicit fixture mappings.
    /// </summary>
    /// <param name="snapshotRoot">The absolute root of the head or merge-base snapshot.</param>
    /// <param name="fixtures">The source-to-project map. Existing entries must have distinct source paths.</param>
    /// <exception cref="ArgumentNullException">The fixture map is null.</exception>
    /// <exception cref="ArgumentException">A path is invalid or a source is already mapped.</exception>
    internal static void AddMappings(string snapshotRoot, Dictionary<string, string> fixtures)
    {
        ArgumentNullException.ThrowIfNull(fixtures);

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
        Add(["Durable", "ForgeTrust.AppSurface.Durable", "ForgeTrust.AppSurface.Durable.csproj"],
            "Durable/packed-consumers/CloudTasks/NeutralConsumer/Program.cs",
            // Each positive control and intentionally invalid program must be bound independently.
            "Durable/packed-consumers/Negative/non-class-executor/Positive.cs",
            "Durable/packed-consumers/Negative/non-class-executor/Invalid.cs",
            "Durable/packed-consumers/Negative/reconciler-on-exit-binding/Positive.cs",
            "Durable/packed-consumers/Negative/reconciler-on-exit-binding/Invalid.cs",
            "Durable/packed-consumers/Negative/wrong-exit-executor-result/Positive.cs",
            "Durable/packed-consumers/Negative/wrong-exit-executor-result/Invalid.cs",
            "Durable/packed-consumers/Negative/wrong-exit-executor-work/Positive.cs",
            "Durable/packed-consumers/Negative/wrong-exit-executor-work/Invalid.cs",
            "Durable/packed-consumers/Negative/wrong-ordinary-executor-result/Positive.cs",
            "Durable/packed-consumers/Negative/wrong-ordinary-executor-result/Invalid.cs",
            "Durable/packed-consumers/Negative/wrong-ordinary-executor-work/Positive.cs",
            "Durable/packed-consumers/Negative/wrong-ordinary-executor-work/Invalid.cs",
            "Durable/packed-consumers/Negative/wrong-reconciler-result/Positive.cs",
            "Durable/packed-consumers/Negative/wrong-reconciler-result/Invalid.cs",
            "Durable/packed-consumers/Negative/wrong-reconciler-work/Positive.cs",
            "Durable/packed-consumers/Negative/wrong-reconciler-work/Invalid.cs");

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
            "tests/config-package-consumer/Program.cs",
            "tests/config-package-consumer/EnvironmentCandidateInspectionProof.cs",
            "tests/config-package-consumer/ExplicitRegistrationExample.cs",
            "tests/config-package-consumer/WorkerRootConfigs.cs",
            "tests/config-package-consumer/WorkerStageProof.cs",
            "tests/config-package-consumer/fixtures/domain/DomainConfigs.cs");

        // The headless executable calls the copyable API example. Both need the Coverage facade
        // and must be included in the same staged compilation despite their different directories.
        Add(["Coverage", "ForgeTrust.AppSurface.Coverage", "ForgeTrust.AppSurface.Coverage.csproj"],
            CoverageExample,
            "tools/ForgeTrust.AppSurface.Coverage.Dogfood/fixtures/headless/Program.cs");

        void Add(string[] projectSegments, params string[] sources)
        {
            var project = PathUtils.PathUnder(snapshotRoot, projectSegments);
            foreach (var source in sources)
                fixtures.Add(PathUtils.PathUnder(snapshotRoot, source.Split('/')), project);
        }
    }
}
