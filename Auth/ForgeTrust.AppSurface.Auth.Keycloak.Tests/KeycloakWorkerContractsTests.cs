using System.Collections.Immutable;
using System.Text.Json;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

public sealed class KeycloakWorkerContractsTests
{
    [Theory]
    [InlineData((int)KeycloakWorkerInputRole.AdministratorUsername, 256)]
    [InlineData((int)KeycloakWorkerInputRole.AdministratorPassword, 4096)]
    [InlineData((int)KeycloakWorkerInputRole.ClientSecret, 4096)]
    [InlineData((int)KeycloakWorkerInputRole.BrokerSecret, 4096)]
    [InlineData((int)KeycloakWorkerInputRole.WorkloadPrivateInput, 4096)]
    public void InputRolesUseTheirDeclaredCharacterLimits(int role, int expected)
    {
        Assert.Equal(expected, KeycloakWorkerProtocol.MaximumCharacters((KeycloakWorkerInputRole)role));
    }

    [Fact]
    public void UnknownInputRoleCannotUseAGeneralCredentialLimit()
    {
        Assert.Throws<ArgumentOutOfRangeException>("role", () =>
            KeycloakWorkerProtocol.MaximumCharacters((KeycloakWorkerInputRole)(-1)));
    }

    [Fact]
    public void ReconcileCommandPreservesTheLiteralArgumentLayout()
    {
        string[] expectedArgs =
            ["--appsurface-keycloak-reconcile", "/proof/public/desired.json", "/proof/private/bindings.json", "/proof/state/worker-result.json"];
        var command = new KeycloakReconcileCommand(
            DesiredPath: "/proof/public/desired.json",
            BindingsPath: "/proof/private/bindings.json",
            ResultPath: "/proof/state/worker-result.json");

        Assert.Equal(expectedArgs, command.ToArguments());
        Assert.Equal(command, KeycloakReconcileCommand.ParseArguments(expectedArgs));
    }

    [Theory]
    [InlineData(null, new[] { "--appsurface-keycloak-owner-fence", "/proof/state/ready", "8301", "0123456789abcdef0123456789abcdef" })]
    [InlineData("/proof/private/input.json", new[] { "--appsurface-keycloak-fenced-memory-anchor", "/proof/private/input.json",
        "/proof/state/ready", "8301", "0123456789abcdef0123456789abcdef" })]
    public void OwnerFenceCommandPreservesBothLiteralArgumentLayouts(string? inputPath, string[] expectedArgs)
    {
        var command = new KeycloakOwnerFenceCommand("/proof/state/ready", 8301, "0123456789abcdef0123456789abcdef", inputPath);

        Assert.Equal(expectedArgs, command.ToArguments());
        Assert.Equal(command, KeycloakOwnerFenceCommand.ParseArguments(expectedArgs));
    }

    [Fact]
    public void MemoryAnchorInputPreservesTheLiteralJsonContractAndRedactsItsStringRepresentation()
    {
        const string json = """
            {"RunId":"0123456789abcdef0123456789abcdef","Authority":"https://localhost:8443/realms/demo","ClientId":"fixture-client","ClientSecret":"fixture-anchor-secret"}
            """;
        var declaration = new KeycloakMemoryAnchorInput(
            "0123456789abcdef0123456789abcdef", "https://localhost:8443/realms/demo", "fixture-client", "fixture-anchor-secret");

        Assert.Equal(declaration, JsonSerializer.Deserialize<KeycloakMemoryAnchorInput>(json));
        using var expected = JsonDocument.Parse(json);
        using var written = JsonDocument.Parse(JsonSerializer.Serialize(declaration));
        Assert.True(JsonElement.DeepEquals(expected.RootElement, written.RootElement));
        Assert.Equal(nameof(KeycloakMemoryAnchorInput), declaration.ToString());
    }

    [Fact]
    public void BindingsPreserveWorkerJsonMembersAndNullableFields()
    {
        var bindings = new KeycloakWorkerBindings(
            "https://localhost:8443/", "admin", "password", null, null, null, null);

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(bindings));
        var json = document.RootElement;
        Assert.Equal("https://localhost:8443/", json.GetProperty("BaseAddress").GetString());
        Assert.Equal("admin", json.GetProperty("AdminUsername").GetString());
        Assert.Equal("password", json.GetProperty("AdminPassword").GetString());
        Assert.True(json.GetProperty("ClientSecret").ValueKind is JsonValueKind.Null);
        Assert.True(json.GetProperty("CaptureRoot").ValueKind is JsonValueKind.Null);
        Assert.True(json.GetProperty("CaptureRunId").ValueKind is JsonValueKind.Null);
        Assert.True(json.GetProperty("BrokerSecrets").ValueKind is JsonValueKind.Null);
        Assert.False(json.TryGetProperty("ClientCredentialReference", out _));
        Assert.True(json.GetProperty("ClientCredentialReferenceFile").ValueKind is JsonValueKind.Null);
        Assert.True(json.GetProperty("ExpectedCaptureRunId").ValueKind is JsonValueKind.Null);
    }

    [Fact]
    public void BindingsToStringReturnsFixedSafeValueForSentinelValues()
    {
        var bindings = new KeycloakWorkerBindings(
            "sentinel-base-address",
            "sentinel-admin-username",
            "sentinel-admin-password",
            "sentinel-client-secret",
            "sentinel-capture-root",
            "sentinel-capture-run-id",
            ImmutableDictionary<string, string>.Empty.Add("sentinel-broker-name", "sentinel-broker-secret"))
        {
            ClientCredentialReference = new KeycloakClientCredentialReference(
                TestPathUtils.PathUnder(Path.GetTempPath(), "sentinel-run-directory"),
                "11111111111111111111111111111111",
                new Uri("https://sentinel-authority.example/realms/sentinel"),
                "sentinel-reference-client-id"),
            ClientCredentialReferenceFile = "sentinel-client-credential-reference-file",
            ExpectedCaptureRunId = "sentinel-expected-capture-run-id"
        };

        Assert.Equal(nameof(KeycloakWorkerBindings), bindings.ToString());
    }

    [Fact]
    public void BindingsReadLegacyCamelCaseAndKeepOptionalReferenceFieldsAbsent()
    {
        const string json = """
            {"baseAddress":"https://localhost:8443/","adminUsername":"admin","adminPassword":"password","clientSecret":null,"captureRoot":null,"captureRunId":null,"brokerSecrets":{"google":"provider-secret"}}
            """;
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        var bindings = JsonSerializer.Deserialize<KeycloakWorkerBindings>(json, options)!;

        Assert.Equal("https://localhost:8443/", bindings.BaseAddress);
        Assert.Equal("provider-secret", bindings.BrokerSecrets!["google"]);
        Assert.Null(bindings.ClientCredentialReference);
        Assert.Null(bindings.ClientCredentialReferenceFile);
        Assert.Null(bindings.ExpectedCaptureRunId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SupervisedBindingsKeepTheExistingWireContract(bool confidential)
    {
        var bindings = KeycloakWorkerBindings.ForSupervised("https://localhost:8443/", "admin", "password",
            ImmutableDictionary<string, string>.Empty.Add("broker", "broker-secret"),
            confidential ? "/private/reference.json" : null, "run-id");

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(bindings));
        var json = document.RootElement;
        Assert.Equal(JsonValueKind.Null, json.GetProperty("ClientSecret").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("CaptureRoot").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("CaptureRunId").ValueKind);
        Assert.False(json.TryGetProperty("ClientCredentialReference", out _));
        Assert.Equal(confidential ? "/private/reference.json" : null, json.GetProperty("ClientCredentialReferenceFile").GetString());
        Assert.Equal(confidential ? "run-id" : null, json.GetProperty("ExpectedCaptureRunId").GetString());
        Assert.Equal("broker-secret", json.GetProperty("BrokerSecrets").GetProperty("broker").GetString());
        Assert.Equal(nameof(KeycloakWorkerBindings), bindings.ToString());
        var source = bindings.SelectClientSource(confidential);
        if (confidential)
        {
            var file = Assert.IsType<KeycloakClientCredentialSource.ReferenceFile>(source);
            Assert.Equal("/private/reference.json", file.Path);
            Assert.Equal("run-id", file.ExpectedRunId);
        }
        else
            Assert.IsType<KeycloakClientCredentialSource.None>(source);
        Assert.Equal(nameof(KeycloakClientCredentialSource), source.ToString());
    }

    [Fact]
    public void SourceSelectionPreservesLegacyAndReferenceFormsWithoutReadingThem()
    {
        var bindings = new KeycloakWorkerBindings("address", "user", "password", null, null, null, null);
        var reference = KeycloakClientCredentialReference.ForSealedMemory(
            new KeycloakClientCredentialMemoryIdentity(1, 1, 3, 1), "0123456789abcdef0123456789abcdef",
            new Uri("https://localhost:8443/realms/demo"), "client");
        var inline = (bindings with { ClientSecret = "private" }).SelectClientSource(true);
        Assert.Equal("private", Assert.IsType<KeycloakClientCredentialSource.Inline>(inline).Secret);
        var captureBindings = bindings with { CaptureRoot = "/private/capture", CaptureRunId = "run" };
        captureBindings.ValidateCapturePair();
        var capture = Assert.IsType<KeycloakClientCredentialSource.Capture>(captureBindings.SelectClientSource(true));
        Assert.Equal("/private/capture", capture.Root);
        Assert.Equal("run", capture.RunId);
        var metadata = (bindings with { ClientCredentialReference = reference, ExpectedCaptureRunId = "expected-run" })
            .SelectClientSource(true);
        var selectedReference = Assert.IsType<KeycloakClientCredentialSource.Reference>(metadata);
        Assert.Same(reference, selectedReference.Value);
        Assert.Equal("expected-run", selectedReference.ExpectedRunId);
        var unpairedFile = (bindings with { ClientCredentialReferenceFile = "/private/reference.json" }).SelectClientSource(true);
        Assert.Null(Assert.IsType<KeycloakClientCredentialSource.ReferenceFile>(unpairedFile).ExpectedRunId);
        foreach (var source in new KeycloakClientCredentialSource[] { inline, capture, metadata })
            Assert.Equal(nameof(KeycloakClientCredentialSource), source.ToString());

        Assert.Throws<InvalidDataException>(() => (bindings with { CaptureRoot = "/private/capture" }).ValidateCapturePair());
        Assert.Throws<InvalidDataException>(() => (bindings with { CaptureRunId = "run" }).ValidateCapturePair());
        Assert.Throws<InvalidDataException>(() => bindings.SelectClientSource(true));
        Assert.Throws<InvalidDataException>(() => (bindings with { ClientSecret = "private" }).SelectClientSource(false));
        Assert.Throws<InvalidDataException>(() => (captureBindings with { ClientSecret = "private" }).SelectClientSource(true));
        Assert.Throws<InvalidDataException>(() => (bindings with
        {
            ClientCredentialReference = reference,
            ClientCredentialReferenceFile = "/private/reference.json"
        }).SelectClientSource(true));
    }

    [Fact]
    public void VolumeOwnershipRoundTripsAbsentAndPresentDatabaseOwners()
    {
        var incarnation = new KeycloakVolumeIncarnation(8, 1, 42, 1_700_000_000, 5);
        var absent = new KeycloakWorkerVolumeOwnership(incarnation, 1000, 0, null);
        var absentJson = JsonSerializer.Serialize(absent);
        using (var document = JsonDocument.Parse(absentJson))
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("Database").ValueKind);
        Assert.Equal(absent, JsonSerializer.Deserialize<KeycloakWorkerVolumeOwnership>(absentJson));

        var present = new KeycloakWorkerVolumeOwnership(incarnation, 1000, 0,
            new KeycloakWorkerDatabaseOwnership(501, 20));
        var presentJson = JsonSerializer.Serialize(present);
        var roundTrip = JsonSerializer.Deserialize<KeycloakWorkerVolumeOwnership>(presentJson)!;
        Assert.Equal(incarnation, roundTrip.Incarnation);
        Assert.Equal((uint)1000, roundTrip.Uid);
        Assert.Equal((uint)0, roundTrip.Gid);
        Assert.Equal(new KeycloakWorkerDatabaseOwnership(501, 20), roundTrip.Database);
    }

    [Theory]
    [InlineData("{\"Uid\":1000,\"Gid\":0}")]
    [InlineData("{\"Database\":{\"Uid\":501}}")]
    [InlineData("{\"Database\":{\"Gid\":20}}")]
    public void VolumeOwnershipRequiresDatabaseShapeAndBothDatabaseIds(string json)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<KeycloakWorkerVolumeOwnership>(json));
    }
}
