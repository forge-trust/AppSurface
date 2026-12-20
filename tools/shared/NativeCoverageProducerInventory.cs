using System.Collections.Immutable;
using System.Text.Json;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Coverage.NativeInventory;

/// <summary>A closed repository-native coverage producer declaration shared by CI and both adapters.</summary>
/// <param name="Id">Stable capture producer ID.</param>
/// <param name="Runner">Hosted runner label.</param>
/// <param name="NativePlatform">Platform recorded in the capture.</param>
/// <param name="OsArchitecture">Required OS architecture, or empty for a baseline producer.</param>
/// <param name="ProcessArchitecture">Required process architecture, or empty for a baseline producer.</param>
/// <param name="TestProjects">Exact project subset attested by the producer.</param>
/// <param name="Filter">Effective filter declared in the capture policy and manifest.</param>
/// <param name="Keycloak">Whether this producer runs a dedicated Keycloak ARM64 lane.</param>
/// <param name="ReusesSolutionCollection">Whether solution collection supplies this producer instead of the hosted matrix.</param>
internal sealed record NativeCoverageProducer(
    string Id,
    string Runner,
    string NativePlatform,
    string OsArchitecture,
    string ProcessArchitecture,
    IReadOnlyList<string> TestProjects,
    string Filter,
    bool Keycloak,
    bool ReusesSolutionCollection = false)
{
    /// <summary>Projects the same project and filter declarations into Dogfood's fan-in policy.</summary>
    internal CoverageSupplement ToSupplement() => new(Id, NativePlatform, Filter, TestProjects);
}

/// <summary>Single source for the baseline three producers and optional two Keycloak ARM64 producers.</summary>
internal static class NativeCoverageProducerInventory
{
    /// <summary>The diff policy selected for hosted v3 native capture and fan-in.</summary>
    internal const string V3DiffPolicyId = CoverageFanInPolicy.VisualBaselinePngDiffPolicyId;

    /// <summary>The collector package qualified for hosted v3 coverage proofs.</summary>
    internal const string V3CollectorPackageId = QualifiedCoverageCollectorPolicy.PackageId;

    /// <summary>The exact evaluated collector package version required for the hosted v3 profile.</summary>
    internal const string V3CollectorPackageVersion = QualifiedCoverageCollectorPolicy.Version;

    /// <summary>Identifies the logical operation budget recorded in native and fan-in v3 proofs.</summary>
    internal const string V3AccountingScopeId = "logical-operation-budget-v1";

    /// <summary>Maximum admitted line and branch records per hosted v3 operation.</summary>
    internal const int V3MaximumAdmittedRecords = 4_000_000;

    /// <summary>Maximum staged files per hosted v3 operation, including the publication completion marker.</summary>
    internal const int V3MaximumStagedFiles = CoverageFanInPublication.MaximumStagedFiles;

    /// <summary>The repository-relative directory for the Aspire Keycloak adapter tests.</summary>
    internal const string KeycloakAdapterTestDirectory = "Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests";

    /// <summary>The repository-relative directory for the Aspire-free Keycloak tests.</summary>
    internal const string KeycloakCoreTestDirectory = "Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests";

    internal const string KeycloakAdapterTestProject = KeycloakAdapterTestDirectory + "/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests.csproj";
    internal const string KeycloakCoreTestProject = KeycloakCoreTestDirectory + "/ForgeTrust.AppSurface.Auth.Keycloak.Tests.csproj";

    private const string KeycloakAdapterTestNamespace = "ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests";
    private const string KeycloakCoreTestNamespace = "ForgeTrust.AppSurface.Auth.Keycloak.Tests";

    // The failure summary matches exact namespaces before releasing bounded method names.
    private static readonly Dictionary<string, string[]> KeycloakFailureSummaryNamespaces = new(StringComparer.Ordinal)
    {
        [KeycloakAdapterTestProject] = [KeycloakAdapterTestNamespace],
        [KeycloakCoreTestProject] = [KeycloakCoreTestNamespace, KeycloakCoreTestNamespace + ".Tests"]
    };

    private static readonly ImmutableArray<NativeCoverageProducer> Baseline = CreateBaseline();

    private static ImmutableArray<NativeCoverageProducer> CreateBaseline()
    {
        var projects = NativeCoverageTestInventory.ReadNativeProjects().ToImmutableArray();
        var filter = NativeCoverageTestInventory.ReadFilter();
        return
        [
            new("linux", "ubuntu-latest", "Linux", "", "", projects, "solution", Keycloak: false, ReusesSolutionCollection: true),
            new("windows", "windows-latest", "Windows", "", "", projects, filter, false),
            new("darwin", "macos-latest", "Darwin", "", "", projects, filter, false)
        ];
    }

    private static readonly ImmutableArray<NativeCoverageProducer> WithKeycloak =
    [
        .. Baseline,
        new("darwin-arm64-keycloak", "macos-15", "Darwin", "Arm64", "Arm64",
            ImmutableArray.Create(KeycloakAdapterTestProject, KeycloakCoreTestProject),
            $"FullyQualifiedName~{KeycloakAdapterTestNamespace}|FullyQualifiedName~{KeycloakCoreTestNamespace}", true),
        new("linux-arm64-keycloak", "ubuntu-24.04-arm", "Linux", "Arm64", "Arm64",
            ImmutableArray.Create(KeycloakAdapterTestProject), "FullyQualifiedName~AppSurfaceKeycloakLinuxArm64WorkerTests", true)
    ];

    /// <summary>Returns the immutable producer and test project inventory for the selected coverage profile.</summary>
    internal static IReadOnlyList<NativeCoverageProducer> Create(bool includeKeycloak)
        => includeKeycloak ? WithKeycloak : Baseline;

    internal static string SelectV3ReportProfile(bool includeKeycloak)
        => includeKeycloak ? CoverageFanInReportProfiles.CoverletCoberturaAsync : CoverageFanInReportProfiles.CoverletCobertura;

    /// <summary>Serializes producer, matrix, qualification, and Keycloak failure-summary settings for CI.</summary>
    internal static byte[] SerializeWorkflowInventory(bool includeKeycloak)
    {
        var producers = Create(includeKeycloak);
        var matrix = producers.Where(producer => !producer.ReusesSolutionCollection)
            .Select(producer => ToWorkflowProducer(producer, "producerId"))
            .ToArray();
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            cardinality = producers.Count,
            reportProfileId = SelectV3ReportProfile(includeKeycloak),
            v3DiffPolicyId = V3DiffPolicyId,
            collector = new { packageId = V3CollectorPackageId, version = V3CollectorPackageVersion },
            accountingScopeId = V3AccountingScopeId,
            accountingLimits = new { maximumAdmittedRecords = V3MaximumAdmittedRecords, maximumStagedFiles = V3MaximumStagedFiles },
            projectExecutionStatuses = CoverageTimingExecutionStatusNames.All,
            terminatedProjectExecutionStatus = CoverageTimingExecutionStatusNames.Terminated,
            keycloakFailureSummaryNamespaces = includeKeycloak ? KeycloakFailureSummaryNamespaces : null,
            producers = producers.Select(producer => ToWorkflowProducer(producer, "id")).ToArray(),
            matrix = new { include = matrix }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    /// <summary>Projects the published producer fields using the ID key required by the workflow consumer.</summary>
    private static Dictionary<string, object> ToWorkflowProducer(NativeCoverageProducer producer, string idKey) => new()
    {
        [idKey] = producer.Id,
        ["runner"] = producer.Runner,
        ["nativePlatform"] = producer.NativePlatform,
        ["osArchitecture"] = producer.OsArchitecture,
        ["processArchitecture"] = producer.ProcessArchitecture,
        ["testProjects"] = producer.TestProjects,
        ["filter"] = producer.Filter,
        ["keycloak"] = producer.Keycloak
    };
}
