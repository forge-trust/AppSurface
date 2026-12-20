using System.Text.Json;
using System.Text.Json.Serialization;
using ForgeTrust.AppSurface.Coverage;

internal static class CoverageDogfoodPolicyWriter
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, false) }
    };

    /// <summary>Validates and freezes the coverage policy before writing requests or deriving a patch binding.</summary>
    /// <param name="policy">The repository coverage policy to validate and snapshot.</param>
    /// <param name="contractVersion">The request envelope version, which must match the policy.</param>
    /// <returns>The validated policy snapshot for the specified envelope version.</returns>
    /// <exception cref="InvalidDataException">The versions disagree or the policy fails coverage admission.</exception>
    internal static CoverageFanInPolicy FreezeVersionedPolicy(CoverageFanInPolicy policy, int contractVersion)
    {
        if (policy.ContractVersion != contractVersion)
            throw new InvalidDataException("The explicit fan-in policy version does not match the request version.");

        try
        {
            return CoveragePolicyEncoding.Freeze(policy);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException("The explicit fan-in policy is invalid.", exception);
        }
    }
}
