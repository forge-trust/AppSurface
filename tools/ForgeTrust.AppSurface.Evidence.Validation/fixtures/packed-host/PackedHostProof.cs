using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Describes the five flat named-host fields shared by the fixture, validator, and validator tests.</summary>
/// <param name="FirstPlan">The canonical named plan emitted by the fresh prepared run.</param>
/// <param name="FirstManifest">The canonical manifest emitted by the fresh prepared run.</param>
/// <param name="FirstArtifactDirectory">
/// The relative directory that contains the fresh run's retained producer artifacts. A JSON null remains null so the
/// verifier can reject it through the existing retained-artifact check.
/// </param>
/// <param name="SecondVersion">The contract version reported by the warm path-selected run.</param>
/// <param name="SecondOriginManifestDigest">The receipt origin digest reported by the warm run, when present.</param>
/// <remarks>
/// The plan and manifest use contract model types so <see cref="EvidenceCanonicalJson.Serialize{TValue}(TValue)"/>
/// preserves their canonical bodies. Property attributes retain the existing lower-camel JSON names. Keep this source
/// compilable against the candidate Evidence packages because the isolated packed host compiles a copy of the file.
/// </remarks>
internal sealed record PackedHostProof(
    [property: JsonPropertyName(PackedHostProof.FirstPlanName)] EvidencePlan FirstPlan,
    [property: JsonPropertyName(PackedHostProof.FirstManifestName)] EvidenceManifest FirstManifest,
    [property: JsonPropertyName(PackedHostProof.FirstArtifactDirectoryName)] string? FirstArtifactDirectory,
    [property: JsonPropertyName(PackedHostProof.SecondVersionName)] string? SecondVersion,
    [property: JsonPropertyName(PackedHostProof.SecondOriginManifestDigestName)] string? SecondOriginManifestDigest)
{
    private const string FirstPlanName = "firstPlan";
    private const string FirstManifestName = "firstManifest";
    private const string FirstArtifactDirectoryName = "firstArtifactDirectory";
    private const string SecondVersionName = "secondVersion";
    private const string SecondOriginManifestDigestName = "secondOriginManifestDigest";

    /// <summary>Reads the five required fields using their exact wire names and canonical contract readers.</summary>
    /// <param name="data">The already bounded packed-host proof document.</param>
    /// <returns>The typed named-host proof fields.</returns>
    /// <exception cref="KeyNotFoundException">A required named-host field is absent.</exception>
    /// <exception cref="InvalidOperationException">A named-host field has the wrong JSON kind.</exception>
    /// <exception cref="JsonException">The plan or manifest body is invalid or unsupported.</exception>
    internal static PackedHostProof Read(JsonElement data)
    {
        var firstPlan = data.GetProperty(FirstPlanName);
        var firstManifest = data.GetProperty(FirstManifestName);
        var firstArtifactDirectory = data.GetProperty(FirstArtifactDirectoryName).GetString();
        var secondVersion = data.GetProperty(SecondVersionName).GetString();
        var secondOriginManifestDigest = data.GetProperty(SecondOriginManifestDigestName).GetString();

        return new(
            EvidenceCanonicalJson.Deserialize<EvidencePlan>(Encoding.UTF8.GetBytes(firstPlan.GetRawText())),
            EvidenceCanonicalJson.Deserialize<EvidenceManifest>(Encoding.UTF8.GetBytes(firstManifest.GetRawText())),
            firstArtifactDirectory,
            secondVersion,
            secondOriginManifestDigest);
    }
}
