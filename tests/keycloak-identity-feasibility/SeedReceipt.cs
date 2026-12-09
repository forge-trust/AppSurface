using System.Text.Json.Serialization;

/// <summary>The receipt written by the supervised seed and checked by the isolated web fixture.</summary>
internal sealed record SeedReceipt(
    [property: JsonPropertyName("createdOrPreserved")] bool CreatedOrPreserved,
    [property: JsonPropertyName("expectedSubject")] string? ExpectedSubject,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("expectedRunId")] string ExpectedRunId,
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("clientId")] string ClientId,
    [property: JsonPropertyName("realm")] string Realm,
    [property: JsonPropertyName("issuer")] string Issuer,
    [property: JsonPropertyName("expectedAppSubject")] string? ExpectedAppSubject)
{
    // The web fixture derives roles from validated OIDC claims.
    [JsonPropertyName("roles")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenReading)]
    public string[] Roles { get; init; } = [];
}
