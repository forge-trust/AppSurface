using System.Security.Cryptography;
using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;

if (Environment.GetEnvironmentVariable("ALPINE_NATIVE_STAGE") is { } stage)
{
    await Native.RunAsync(stage);
    return;
}

// Test-only signed markers. No Docker, network, host approvals or friend assembly access.
// Run in a disposable copy of a single exported fixture, with the pinned package installed.
var seed = KeycloakCanonicalJson.ReadRecipe(File.ReadAllBytes("seed.json"));
var trust = KeycloakCanonicalJson.ReadPolicy(File.ReadAllBytes("trust.json"));
var policy = RuntimeUpdatePolicy.Read(File.ReadAllBytes("update.json"));
var first = RuntimeAcceptance.FirstUse("test-journal", "controlled", "runtime", seed.SourceImage.Platform);
var pins = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes("test-pins.json"))!;
var original = await Capture("r34", "1.37.0-r34", policy, trust);
var newer = await Capture("r35", "1.37.0-r35", policy, trust);
Require(newer.Receipt != original.Receipt && newer.Context != original.Context);
try
{
    using var forbidden = await Resolve("upstream", policy, trust);
    throw new InvalidDataException("LatestRevision crossed upstream versions.");
}
catch (KeycloakSecurityException failure) when (failure.Code == KeycloakFailureCode.Conflict) { }

var minimum = RuntimeUpdatePolicy.Read(File.ReadAllBytes("minimum-update.json"));
var approved = KeycloakCanonicalJson.ReadPolicy(File.ReadAllBytes("minimum-trust.json"));
await Capture("upstream", "1.37.1-r0", minimum, approved);

// Simulate loss of the original mirror. Only the retained archive can supply these objects.
Directory.Move("r34", "unavailable");
using var reopened = await KeycloakSecurity.ReopenRuntimeAsync(original.Archive, original.Receipt, trust, first);
var rebuilt = await KeycloakSecurity.MaterializeAsync(reopened, "rebuild");
Require(rebuilt.Digest == original.Context && reopened.Digest == original.Plan);
Require(rebuilt.CreateDockerBuildArguments("local:controlled").Contains("--network=none"));
Require(!Directory.Exists("test-journal"));
Console.WriteLine(JsonSerializer.Serialize(new
{
    target = seed.SourceImage.Platform,
    host = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier,
    package = Environment.GetEnvironmentVariable("VERSION"),
    originalPlan = original.Plan,
    originalReceipt = original.Receipt,
    replacementReceipt = newer.Receipt,
    rebuiltContext = rebuilt.Digest,
    controlledOnly = true
}));

Task<RuntimePackageCandidate> Resolve(string name, RuntimeUpdatePolicy update, KeycloakMaterialTrustPolicy authority)
{
    var files = Directory.GetFiles(name).ToDictionary(x => Path.GetFileName(x)!, StringComparer.Ordinal);
    var bindings = KeycloakCaptureInputs.Create(policy.SeedRecipeSha256, seed.MaterialReferences.Select(m =>
        new KeycloakLocalInputBinding(m.Id, files[m.Id], m.Sha256, m.MaxBytes)));
    var receipt = RuntimeAcquisitionReceipt.Read(File.ReadAllBytes(files["receipt.json"]), pins[name]);
    return KeycloakSecurity.ResolveRuntimePackagesAsync(seed, authority, bindings, update, first, receipt);
}

async Task<(string Archive, string Receipt, string Plan, string Context)> Capture(string scenario, string busybox,
    RuntimeUpdatePolicy update, KeycloakMaterialTrustPolicy authority)
{
    using var candidate = await Resolve(scenario, update, authority);
    using var preview = JsonDocument.Parse(candidate.WritePreview());
    var packages = preview.RootElement.GetProperty("packages").EnumerateArray().ToArray();
    Require(packages.Length == 6 && packages.Count(p => p.GetProperty("resolvedVersion").GetString() == busybox) == 3);
    var archive = scenario + "-capture";
    using var plan = await KeycloakSecurity.CaptureAsync(candidate, authority, archive);
    var context = await KeycloakSecurity.MaterializeAsync(plan, scenario + "-context");
    var apks = Directory.GetFiles(context.DirectoryPath, "*.apk", SearchOption.AllDirectories)
        .ToDictionary(x => Path.GetFileNameWithoutExtension(x)!, StringComparer.Ordinal);
    foreach (var package in packages)
    {
        var file = apks[package.GetProperty("name").GetString()!];
        Require(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))) == package.GetProperty("sha256").GetString());
    }
    return (archive, plan.ResolutionDigest!, plan.Digest, context.Digest);
}

static void Require(bool condition)
{
    if (!condition)
        throw new InvalidDataException("Controlled package or offline replay mismatch.");
}
