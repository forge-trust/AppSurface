using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Keycloak;
using static AlpineRecovery.RetentionStore;

namespace AlpineRecovery;

/// <summary>Trusted job configuration. Only a history copy omits the artifact verification inputs.</summary>
internal sealed record RecoveryJob(string Operation, string Source, string Destination, string StateFile,
    string History = "", string CurrentTrust = "", string PinsFile = "", string ExpectedStatus = "",
    string? ManifestSha256 = null)
{
    /// <summary>Validate the job before creating staging. History jobs never read artifact inputs.</summary>
    internal string ValidateAndLocateHistory()
    {
        Separate(Source, Destination);
        Separate(StateFile, Source);
        Separate(StateFile, Destination);
        if (Operation == "history")
        {
            Require(History == "" && CurrentTrust == "" && PinsFile == "" && ExpectedStatus == "" && ManifestSha256 is null);
            return Source;
        }

        Require(Operation is "export" or "verify" or "restore" && ExpectedStatus is "Accepted" or "Pending");
        Require(Operation == "export" ? ManifestSha256 is null : Digest(ManifestSha256));
        Separate(History, Source);
        Separate(History, Destination);
        Separate(History, StateFile);
        foreach (var authority in new[] { PinsFile, CurrentTrust })
        {
            Separate(authority, Source);
            Separate(authority, Destination);
            Separate(authority, History);
        }
        return History;
    }
}

/// <summary>Nonsecret versions collected on the build worker, preserved unchanged on replay.</summary>
internal sealed record Tooling(string PackageVersion, string PackageSha256, string Sdk, string Engine, string Builder);

/// <summary>Independent host record of the exact qualified inputs and image. No storage locations or credentials.</summary>
internal sealed record Pins(string SourceRevision, Tooling Tools, string Resolution, string Context,
    string OriginalTrust, string Acquisition, string Inspection, string Scans, string Export, KeycloakInspectionImage Image);

/// <summary>Redacted scan receipt for one exact image. The owner retains the full private report separately.</summary>
internal sealed record Scan(string Scanner, string Version, string ManifestDigest, string ConfigDigest, string ReportSha256);

/// <summary>Versioned transfer report. All identity fields are derived from verified inputs, never file paths.</summary>
internal sealed record RecoveryReport(string Operation, string Status, int Receipts, string Head,
    string? ManifestSha256 = null, string? Resolution = null, string? Context = null, KeycloakInspectionImage? Image = null)
{
    public int SchemaVersion => 1;
    public string Next => Operation == "history" ? "Verify the artifact under current authority"
        : "Owner review required for scans, live inspection, acceptance and promotion";
}

/// <summary>One finite, offline job. No configuration is inferred from the candidate or ambient caches.</summary>
internal static class Recovery
{
    internal static async Task<RecoveryReport> RunAsync(RecoveryJob job, CancellationToken token = default)
    {
        var history = job.ValidateAndLocateHistory();
        var state = Checkpoint.Load(job.StateFile);
        var historyOnly = job.Operation == "history";
        var acceptance = state.Open(history);
        return await PublishAsync(job.Destination, job.Operation == "verify", async stage =>
        {
            var count = await state.CheckHistoryAsync(history, historyOnly ? stage : null, token);
            var report = historyOnly
                ? new RecoveryReport(job.Operation, "Copied", count, state.Head)
                : await CheckArtifactAsync(job, stage, state, acceptance, count, token);

            // Reject an append racing the copy, even if the owner has not persisted the new head yet.
            await state.CheckHistoryAsync(history, null, token);
            Require(Checkpoint.Load(job.StateFile) == state);
            return report;
        }, token);
    }

    private static async Task<RecoveryReport> CheckArtifactAsync(RecoveryJob job, string stage, Checkpoint state,
        RuntimeAcceptance acceptance, int count, CancellationToken token)
    {
        var pins = Read<Pins>(job.PinsFile);
        var status = pins.Resolution == state.Head ? "Accepted" : "Pending";
        Require(status == job.ExpectedStatus && pins.Image.Platform == state.Platform);
        var exporting = job.Operation == "export";
        var bundle = exporting ? stage : PathUtils.PathUnder(stage, "bundle");
        var files = await TransferAsync(job, bundle, pins, token);
        var current = KeycloakCanonicalJson.ReadPolicy(Bytes(job.CurrentTrust));
        var capture = PathUtils.PathUnder(bundle, "capture");
        using var plan = await KeycloakSecurity.ReopenRuntimeAsync(capture, pins.Resolution, current, acceptance, token);
        var contextPath = PathUtils.PathUnder(stage, "context");
        var context = await KeycloakSecurity.MaterializeAsync(plan, contextPath, token);
        context.Verify(token);
        Require(context.Digest == pins.Context);
        var receipt = Parse(Bytes(PathUtils.PathUnder(capture, "resolution.json")));
        CheckRecords(bundle, pins, plan, receipt);
        var layers = await ImageExport.CheckAsync(PathUtils.PathUnder(bundle, "image.tar"), pins.Image, token);

        // Derive a deterministic manifest from the restored bytes. Never follow paths from a manifest.
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            SchemaVersion = 1,
            state.Application,
            state.Profile,
            state.Platform,
            Inputs = pins,
            AcquiredUtc = receipt.GetProperty("acquiredUtc").GetDateTimeOffset(),
            SeedSha256 = receipt.GetProperty("policy").GetProperty("seedRecipeSha256").GetString(),
            UpdateSha256 = receipt.GetProperty("policyDigest").GetString(),
            plan.PolicyDigest,
            plan.RecipeDigest,
            PlanDigest = plan.Digest,
            Layers = layers,
            Files = files.OrderBy(x => x.Name, StringComparer.Ordinal)
        });
        var digest = Hash(manifest);
        Require(manifest.Length <= MetadataLimit && (exporting || digest == job.ManifestSha256));
        var target = PathUtils.PathUnder(bundle, "manifest.json");
        await File.WriteAllBytesAsync(target, manifest, token);
        Require(Bytes(target).SequenceEqual(manifest));
        if (exporting)
            Directory.Delete(contextPath, recursive: true);
        return new(job.Operation, status, count, state.Head, digest, pins.Resolution, context.Digest, pins.Image);
    }

    /// <summary>Copy a closed set. Determine the required objects only from the independently pinned resolution.</summary>
    private static async Task<List<StoredFile>> TransferAsync(RecoveryJob job, string bundle, Pins pins, CancellationToken token)
    {
        var files = new List<StoredFile>();
        string[] names = ["capture", "trust.json", "update.json", "seed.json", "acquisition.json",
            "inspection.json", "scans.json", "image.tar"];
        if (job.Operation != "export")
        {
            names = [.. names, "manifest.json"];
            Require(Hash(Bytes(PathUtils.PathUnder(job.Source, "manifest.json"))) == job.ManifestSha256);
        }
        ExactNames(job.Source, names);
        ExactNames(PathUtils.PathUnder(job.Source, "capture"), ["objects", "resolution.json"]);
        await Copy("capture/resolution.json", pins.Resolution);
        var receipt = Parse(Bytes(PathUtils.PathUnder(bundle, "capture", "resolution.json")));
        var recipe = KeycloakCanonicalJson.ReadRecipe(JsonSerializer.SerializeToUtf8Bytes(receipt.GetProperty("recipe")));
        var objects = recipe.MaterialReferences.Select(item => item.Sha256).Distinct().ToArray();
        Require(objects.Length <= 65536 && objects.All(Digest));
        ExactNames(PathUtils.PathUnder(job.Source, "capture", "objects"), objects.Append("snapshot.json"));
        await Copy("capture/objects/snapshot.json", receipt.GetProperty("planDigest").GetString());
        long remaining = 2L << 30;
        foreach (var id in objects)
        {
            var item = await Copy("capture/objects/" + id, id, Math.Min(remaining, ObjectLimit));
            remaining -= item.Length;
        }

        await Copy("trust.json", pins.OriginalTrust);
        await Copy("seed.json");
        await Copy("update.json");
        await Copy("acquisition.json", pins.Acquisition);
        await Copy("inspection.json", pins.Inspection);
        await Copy("scans.json", pins.Scans);
        await Copy("image.tar", pins.Export, ObjectLimit);
        return files;

        async Task<StoredFile> Copy(string name, string? expected = null, long limit = MetadataLimit)
        {
            var file = await CopyAsync(job.Source, bundle, name, limit, token);
            Require(expected is null || file.Sha256 == expected);
            files.Add(file);
            return file;
        }
    }

    private static void CheckRecords(string bundle, Pins pins, CapturedKeycloakPlan plan, JsonElement receipt)
    {
        byte[] FileBytes(string name) => Bytes(PathUtils.PathUnder(bundle, name));
        var seed = KeycloakCanonicalJson.ReadRecipe(FileBytes("seed.json"));
        var original = KeycloakCanonicalJson.ReadPolicy(FileBytes("trust.json"));
        var update = RuntimeUpdatePolicy.Read(FileBytes("update.json"));
        var policyDigest = Hash(update.Write());
        Require(update.SeedRecipeSha256 == Hash(KeycloakCanonicalJson.Write(seed))
            && receipt.GetProperty("policyDigest").GetString() == policyDigest
            && original.MaterialSha256ByIdentity[RuntimeUpdatePolicy.MaterialId] == policyDigest);

        var bytes = FileBytes("acquisition.json");
        _ = RuntimeAcquisitionReceipt.Read(bytes, pins.Acquisition);
        var acquisition = Parse(bytes);
        var acquired = acquisition.GetProperty("acquiredUtc").GetDateTimeOffset();
        Require(acquired.Offset == TimeSpan.Zero && acquired == receipt.GetProperty("acquiredUtc").GetDateTimeOffset()
            && acquisition.GetProperty("indexUri").GetString() == receipt.GetProperty("indexUri").GetString()
            && acquisition.GetProperty("snapshotDigest").GetString() == receipt.GetProperty("snapshotDigest").GetString());

        var inspected = Parse(FileBytes("inspection.json"));
        var image = inspected.GetProperty("image").Deserialize<KeycloakInspectionImage>()!;
        Require(inspected.GetProperty("schema").GetString() == "appsurface-keycloak-observed-image-v1"
            && inspected.GetProperty("mode").GetString() == "Security"
            && inspected.GetProperty("checks").GetArrayLength() > 0
            && inspected.GetProperty("checks").EnumerateArray().All(check => check.GetProperty("Outcome").GetString() == "passed")
            && inspected.GetProperty("recipeDigest").GetString() == plan.RecipeDigest
            && inspected.GetProperty("policyDigest").GetString() == plan.PolicyDigest
            && inspected.GetProperty("planDigest").GetString() == plan.Digest
            && image.ManifestDigest == pins.Image.ManifestDigest && image.ConfigDigest == pins.Image.ConfigDigest
            && image.Platform == pins.Image.Platform && image.DiffIds.SequenceEqual(pins.Image.DiffIds));

        var tools = pins.Tools;
        Require(pins.SourceRevision.Length == 40 && pins.SourceRevision.All(char.IsAsciiHexDigitLower)
            && Digest(tools.PackageSha256) && ValidId(tools.PackageVersion) && ValidId(tools.Sdk)
            && ValidId(tools.Engine) && ValidId(tools.Builder));
        var scans = Read<Scan[]>(PathUtils.PathUnder(bundle, "scans.json"));
        Require(scans.Length > 0 && scans.All(scan => ValidId(scan.Scanner) && ValidId(scan.Version)
            && scan.ManifestDigest == image.ManifestDigest && scan.ConfigDigest == image.ConfigDigest
            && Digest(scan.ReportSha256)));

        static bool ValidId(string text) => text.Length is > 0 and <= 128
            && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+');
    }
}
