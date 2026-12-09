using System.Text.Json;
using System.Text.Json.Serialization;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Evidence.Coverage;

internal static class CoverageDogfoodPolicyWriter
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, false) }
    };

    /// <summary>Build the validated, ordered v2/v3 policy using its version-aware JSON converter.</summary>
    internal static JsonElement ToVersionedPolicyElement(CoverageFanInPolicy policy, int contractVersion)
    {
        if (policy.ContractVersion != contractVersion || contractVersion is not (2 or 3)
            || contractVersion == 2 && (policy.ReportProfileId is not null || policy.DiffPolicyId is not null)
            || contractVersion == 3 && !CoverageFanInReportProfileContract.IsSupported(policy.ReportProfileId))
            throw new InvalidDataException("The explicit fan-in policy version/profile selection is inconsistent.");

        var supplements = policy.Supplements.OrderBy(x => x.Id, StringComparer.Ordinal)
            .Select(x => x with { TestProjects = x.TestProjects?.Order(StringComparer.Ordinal).ToArray() }).ToArray();
        var sortedPolicy = policy with
        {
            Gate = policy.Gate with { },
            Instrumentation = policy.Instrumentation is null ? new() : policy.Instrumentation with { },
            Limits = policy.Limits is null ? new() : policy.Limits with { },
            Run = policy.Run with { },
            Source = policy.Source with { },
            Supplements = supplements,
            TestProjects = policy.TestProjects.Order(StringComparer.Ordinal).ToArray()
        };
        return JsonSerializer.SerializeToElement(sortedPolicy, Json);
    }
}
