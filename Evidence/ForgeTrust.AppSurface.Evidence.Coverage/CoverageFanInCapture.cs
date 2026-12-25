using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml.Linq;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

internal static partial class CoverageFanInEngine
{
    private const string CaptureTimingsName = "timings.json";
    private const string LegacyCollectorName = "collector.cobertura.xml";
    private const string CollectorInventoryName = "collector-inventory.json";

    /// <summary>Locates a capture member from a fixed name or a validated relative artifact path.</summary>
    /// <remarks>The capture's custody checks still qualify the file before reading it.</remarks>
    private static string CaptureMemberPath(string directory, string name) => Path.Join(directory, name);

    /// <summary>Enforces the shared timing contract with the fresh primary capture diagnostic.</summary>
    /// <param name="timings">Parsed primary coverage timings.</param>
    /// <param name="expectedProjects">Exact project paths in the capture plan.</param>
    /// <param name="configuration">Expected build configuration.</param>
    /// <param name="driver">Expected coverage driver.</param>
    /// <exception cref="InvalidDataException">The timings do not attest a complete successful run.</exception>
    internal static void ValidatePrimaryTimings(
        JsonElement timings, IReadOnlyList<string> expectedProjects, string configuration, string driver)
    {
        if (CoverageTimingInventory.GetFailure(timings, expectedProjects, configuration, driver) is not null)
            throw new InvalidDataException("Primary coverage timings are invalid.");
    }

    private static Dictionary<string, byte[]> Capture(
        CoverageFanInEngineRequest r, CapturePlan plan, CoverageFanInIO io, InvocationState state)
    {
        if (plan.Form == CoverageFanInCaptureForm.Import)
        {
            var imported = LoadBundle(r, io, r.ImportDirectory!, r.ProducerId, localCustody: false);
            if (imported.Manifest.SourceRoot != r.OriginalSourceRoot)
                throw new InvalidDataException("Original source-root mapping differs.");
            state.Imported = true;
            state.Observation = imported.Manifest.Observation;
            var importedFiles = new Dictionary<string, byte[]>(imported.AuxiliaryFiles, StringComparer.Ordinal)
            {
                [CoverageName] = imported.CoverageBytes,
                [ManifestName] = imported.Manifest.Bytes
            };
            return importedFiles;
        }
        XDocument document;
        Dictionary<string, byte[]> auxiliaryFiles;
        switch (plan.Form)
        {
            case CoverageFanInCaptureForm.IndexedNative:
                (document, auxiliaryFiles) = CaptureNativeSet(r, plan.Projects, io);
                break;
            case CoverageFanInCaptureForm.Primary:
                document = io.Xml(io.Read(r.CoveragePath!, xml: true), allowInertGeneratorDoctype: true);
                var timings = io.Read(r.TimingsPath!);
                ValidatePrimaryTimings(Parse(timings), plan.Projects, r.Expected.Configuration,
                    r.Expected.Instrumentation.GetProperty("driver").GetString()!);
                auxiliaryFiles = new(StringComparer.Ordinal) { [CaptureTimingsName] = timings };
                break;
            case CoverageFanInCaptureForm.LegacyNative:
                if (plan.Projects.Length != 1)
                    throw new InvalidDataException("Multiple native projects require indexed originals and timings.");
                // The former normalized selector remains a bounded XML compatibility input.
                // It cannot change the original collector's ownership or measured facts.
                if (r.CoveragePath is not null)
                    _ = io.Xml(io.Read(r.CoveragePath, xml: true), allowInertGeneratorDoctype: true);
                var original = io.Read(r.RawCoveragePath!, xml: true);
                var raw = io.Xml(original, allowInertGeneratorDoctype: true);
                var originals = new[] { (raw, Full(r.RepositoryRoot)) };
                document = CoverageFanInComposer.Compose(originals);
                CoverageFanInIndependentVerifier.VerifyNativeCollection(originals, document);
                auxiliaryFiles = new(StringComparer.Ordinal) { [LegacyCollectorName] = original };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(plan), "Unexpected capture form.");
        }
        if (r.CompilerSymbolAssemblies is { Count: > 0 } assemblies)
        {
            foreach (var (name, bytes) in CoverageFanInCompilerSymbols.ReadPayload(assemblies, io, Full(r.RepositoryRoot)))
                auxiliaryFiles.Add(name, bytes);
        }

        // Validate measurable points even for a capture that will not be composed in this invocation.
        _ = CoverageFanInComposer.Compose([(document, Full(r.RepositoryRoot))]);
        // Keep the exact primary counters and records. A portable v3 primary can also serve as
        // the composition's path report without retaining a second copy of every measurement.
        if (r.Expected.ContractVersion == 3 && plan.Form == CoverageFanInCaptureForm.Primary)
            CoverageFanInComposer.NormalizePaths(document, Full(r.RepositoryRoot), verifyOriginal: true);
        var coverage = io.EncodeXml(document);
        state.Observation ??= "TrustedProducer";
        var producer = Producer(r);
        if (producer is not null && producer.Value.GetProperty("platform").GetString() != Platform())
            throw new InvalidDataException("Declared native platform differs from this producer host.");
        var manifest = Serialize(new
        {
            schemaVersion = r.Expected.ContractVersion,
            producerId = r.ProducerId,
            scope = r.ProducerId == "primary" ? "solution" : "native",
            sourceRoot = Full(r.RepositoryRoot),
            source = r.Expected.Source,
            run = r.Expected.Run,
            policy = r.Expected.Policy,
            policyDigest = r.Expected.Digest,
            policyEncoding = "coverage-policy-c14n-1",
            platform = producer is null ? Platform() : producer.Value.GetProperty("platform").GetString(),
            filter = producer?.GetProperty("filter").GetString(),
            observation = state.Observation,
            files = auxiliaryFiles.ToDictionary(item => item.Key, item => CoverageFanInIO.Hash(item.Value), StringComparer.Ordinal)
                .Append(new KeyValuePair<string, string>(CoverageName, CoverageFanInIO.Hash(coverage)))
                .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal)
        });
        auxiliaryFiles.Add(CoverageName, coverage);
        auxiliaryFiles.Add(ManifestName, manifest);
        return auxiliaryFiles;
    }

    private static IEnumerable<string> CaptureManifestFileNames(
        CoverageFanInCaptureForm form, int projectCount, IReadOnlyList<string> symbols)
    {
        IEnumerable<string> coverageFiles = form switch
        {
            CoverageFanInCaptureForm.Primary => [CoverageName, CaptureTimingsName],
            CoverageFanInCaptureForm.IndexedNative => new[] { CoverageName, CollectorInventoryName, CaptureTimingsName }
                .Concat(Enumerable.Range(0, projectCount).Select(CollectorName)),
            CoverageFanInCaptureForm.LegacyNative => [CoverageName, LegacyCollectorName],
            _ => throw new ArgumentOutOfRangeException(nameof(form))
        };
        return coverageFiles.Concat(symbols);
    }

    private static void ValidateCapturePayloadFileCount(
        CoverageFanInEngineRequest request, CoverageFanInCaptureForm form, int projectCount)
    {
        var symbols = CoverageFanInCompilerSymbols.FileNames(request.CompilerSymbolAssemblies?.Count ?? 0);
        // The manifest is a payload file but cannot list itself. Publication reserves the completion marker separately.
        var payloadFiles = CaptureManifestFileNames(form, projectCount, symbols).Append(ManifestName).Count();
        if (payloadFiles > CoverageFanInPublication.MaximumPayloadFiles)
        {
            throw new CoverageFanInEvidenceException("limit-exceeded", "payload",
                "Keep the existing artifact inventory limit; reduce the declared project or compiler-symbol inventory before retrying.");
        }
    }

    private static List<CoverageFanInBundle> LoadSet(CoverageFanInEngineRequest r, CoverageFanInIO io)
    {
        var bundles = new List<CoverageFanInBundle> { LoadBundle(r, io, r.PrimaryCaptureDirectory!, "primary") };
        var remaining = r.Expected.Supplements.Select(x => x.GetProperty("id").GetString()!).ToHashSet(StringComparer.Ordinal);
        foreach (var path in r.SupplementaryCaptureDirectories!)
        {
            var manifest = Parse(io.Read(Path.Join(path, ManifestName)));
            var id = manifest.GetProperty("producerId").GetString()!;
            if (!remaining.Remove(id)) throw new InvalidDataException("Supplementary inventory differs.");
            bundles.Add(LoadBundle(r, io, path, id));
        }
        if (remaining.Count != 0) throw new InvalidDataException("Supplementary inventory incomplete.");
        return bundles.Take(1).Concat(bundles.Skip(1).OrderBy(x => x.Manifest.ProducerId, StringComparer.Ordinal)).ToList();
    }

    private static CoverageFanInBundle LoadBundle(CoverageFanInEngineRequest r, CoverageFanInIO io, string directory,
        string producerId, bool localCustody = true)
    {
        var manifestBytes = io.Read(Path.Join(directory, ManifestName));
        var manifest = Parse(manifestBytes);
        ExactProperties(manifest, ["schemaVersion", "producerId", "scope", "sourceRoot", "source", "run", "policy",
            "policyDigest", "policyEncoding", "platform", "filter", "observation", "files"]);
        if (manifest.GetProperty("schemaVersion").GetInt32() != r.Expected.ContractVersion
            || manifest.GetProperty("producerId").GetString() != producerId
            || manifest.GetProperty("scope").GetString() != (producerId == "primary" ? "solution" : "native")
            || manifest.GetProperty("policyEncoding").GetString() != "coverage-policy-c14n-1"
            || manifest.GetProperty("policyDigest").GetString() != r.Expected.Digest
            || !Same(manifest.GetProperty("policy"), r.Expected.Policy)
            || !Same(manifest.GetProperty("source"), r.Expected.Source) || !Same(manifest.GetProperty("run"), r.Expected.Run)
            || manifest.GetProperty("observation").GetString() is not { } observation
            || observation is not ("CollectedExecution" or "TrustedProducer"))
            throw new InvalidDataException("Capture identity, policy or observation differs.");
        var sourceRoot = manifest.GetProperty("sourceRoot").GetString();
        if (string.IsNullOrWhiteSpace(sourceRoot) || !(sourceRoot.StartsWith('/') || sourceRoot.StartsWith(@"\\", StringComparison.Ordinal)
            || sourceRoot.Length > 2 && char.IsAsciiLetter(sourceRoot[0]) && sourceRoot[1] == ':' && sourceRoot[2] is '\\' or '/'))
            throw new InvalidDataException("Capture source-root is not absolute.");
        var supplement = producerId == "primary" ? (JsonElement?)null : r.Expected.Supplements.Single(x => x.GetProperty("id").GetString() == producerId);
        if (supplement is not null && (manifest.GetProperty("platform").GetString() != supplement.Value.GetProperty("platform").GetString()
            || manifest.GetProperty("filter").GetString() != supplement.Value.GetProperty("filter").GetString())
            || supplement is null && manifest.GetProperty("filter").ValueKind != JsonValueKind.Null)
            throw new InvalidDataException("Capture platform or instrumentation differs.");
        var coverage = io.Read(Path.Join(directory, CoverageName), xml: true);
        var files = manifest.GetProperty("files");
        var compilerSymbolFiles = CoverageFanInCompilerSymbols.RetainedFileNames(files);
        CoverageFanInCompilerSymbols.ValidateRetainedInventory(r.Expected, producerId, compilerSymbolFiles);
        var document = io.Xml(coverage);
        Dictionary<string, byte[]> auxiliaryFiles;
        var projects = ProducerProjects(r.Expected, supplement);
        if (producerId != "primary" && files.TryGetProperty(CollectorInventoryName, out _))
            auxiliaryFiles = LoadNativeSet(r.Expected, projects, io, directory, document, sourceRoot, files, compilerSymbolFiles);
        else
        {
            var auxiliaryName = producerId == "primary" ? CaptureTimingsName : LegacyCollectorName;
            var form = producerId == "primary" ? CoverageFanInCaptureForm.Primary : CoverageFanInCaptureForm.LegacyNative;
            ExactProperties(files, CaptureManifestFileNames(form, 0, compilerSymbolFiles).ToArray());
            if (producerId != "primary" && projects.Length != 1)
                throw new InvalidDataException("Single-report capture cannot satisfy multiple native projects.");
            auxiliaryFiles = new(StringComparer.Ordinal)
            { [auxiliaryName] = io.Read(CaptureMemberPath(directory, auxiliaryName), xml: producerId != "primary") };
            foreach (var name in compilerSymbolFiles)
                auxiliaryFiles.Add(name, io.Read(CaptureMemberPath(directory, name)));
        }
        if (files.GetProperty(CoverageName).GetString() != CoverageFanInIO.Hash(coverage)
            || auxiliaryFiles.Any(item => files.GetProperty(item.Key).GetString() != CoverageFanInIO.Hash(item.Value)))
            throw new InvalidDataException("Capture integrity differs.");
        if (producerId == "primary")
        {
            CoverageFanInIndependentVerifier.VerifyPrimaryInventory(Parse(auxiliaryFiles[CaptureTimingsName]),
                projects, r.Expected.Configuration, r.Expected.Instrumentation.GetProperty("driver").GetString()!);
            // Portable capture has the same measurable-point admission as a fresh producer.
            // Matching transport hashes cannot make malformed coverage a successful capture.
            _ = CoverageFanInComposer.Compose([(document, sourceRoot)]);
        }
        else if (!auxiliaryFiles.ContainsKey(CollectorInventoryName))
        {
            var raw = io.Xml(auxiliaryFiles[LegacyCollectorName], allowInertGeneratorDoctype: true);
            // Legacy single-report wire inventory remains readable only when its stored
            // projection is exactly derivable from original collector ownership and facts.
            CoverageFanInIndependentVerifier.VerifyNativeCollection([(raw, sourceRoot)], document);
        }
        var payloadNames = auxiliaryFiles.Keys.Append(CoverageName).Append(ManifestName).ToArray();
        if (localCustody) VerifyGeneration(r, io, directory, "capture", payloadNames);
        else
        {
            // Explicit import grants no deletion or adoption rights over the transport tree.
            // Uploads may retain local completion metadata, which never grants receiving-host custody.
            var names = payloadNames.ToList();
            if (File.Exists(Path.Join(directory, CoverageFanInIO.CompletionName))) names.Add(CoverageFanInIO.CompletionName);
            io.ExactInventory(directory, names);
        }
        var captureManifest = new CoverageFanInCaptureManifest(producerId, sourceRoot, observation, manifestBytes);
        return new(Full(directory), captureManifest, CoverageFanInIO.Hash(manifestBytes), document, coverage, auxiliaryFiles)
        {
            CompilerMethods = CoverageFanInCompilerSymbols.ReadMethods(compilerSymbolFiles.Length / 2, auxiliaryFiles, sourceRoot)
        };
    }
    private static void ExactProperties(JsonElement value, IReadOnlyList<string> expected)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.EnumerateObject().Select(x => x.Name).ToHashSet(StringComparer.Ordinal).SetEquals(expected))
            throw new InvalidDataException("Evidence schema fields differ.");
    }
    private static string Platform() => OperatingSystem.IsMacOS() ? "Darwin" : OperatingSystem.IsWindows() ? "Windows" :
        OperatingSystem.IsLinux() ? "Linux" : throw new PlatformNotSupportedException("Coverage native platform unsupported.");
}
