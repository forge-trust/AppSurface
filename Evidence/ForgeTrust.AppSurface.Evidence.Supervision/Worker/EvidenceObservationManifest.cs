using System.Text.Json.Nodes;

namespace ForgeTrust.AppSurface.Evidence.Contracts;

/// <summary>Encodes the private worker manifest with the fixed Observation mode marker.</summary>
/// <remarks>
/// The underlying manifest retains the public contract digest and remains informational.
/// The retained-file verifier checks the private mode marker through exact canonical byte equality.
/// </remarks>
internal static class EvidenceObservationManifest
{
    internal static byte[] Serialize(EvidenceManifest manifest)
    {
        var document = JsonNode.Parse(EvidenceCanonicalJson.Serialize(manifest))!.AsObject();
        document.Add("Mode", nameof(EvidenceExecutionMode.Observation));
        return EvidenceCanonicalJson.Serialize(document);
    }

    internal static EvidenceManifest ReadCanonical(ReadOnlySpan<byte> bytes)
    {
        var manifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(bytes);
        if (!bytes.SequenceEqual(Serialize(manifest)))
            throw new EvidenceAdmissionException("ASEVD410", "The private Observation manifest is not canonical.");
        return manifest;
    }
}
