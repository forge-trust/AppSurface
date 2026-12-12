using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

internal static partial class CoverageFanInEngine
{
    /// <summary>Resolves the selected producer's projects, using the primary inventory when no override is declared.</summary>
    private static string[] ProducerProjects(CoverageFanInEngineRequest request)
    {
        return Producer(request) is { } producer
            && producer.TryGetProperty("testProjects", out var projects) && projects.ValueKind == JsonValueKind.Array
            ? projects.EnumerateArray().Select(item => item.GetString()!).ToArray() : request.Expected.TestProjects;
    }

    private static string CollectorName(int index) => "collector-" + index.ToString("D4", CultureInfo.InvariantCulture) + ".cobertura.xml";

    /// <summary>Retains every original native report and successful project inventory, then independently checks its conservative projection.</summary>
    private static (XDocument Document, Dictionary<string, byte[]> Files) CaptureNativeSet(
        CoverageFanInEngineRequest request, string[] projects, CoverageFanInIO io)
    {
        var paths = request.RawCoveragePaths!;
        if (projects.Length < 1 || paths.Count != projects.Length || !paths.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(projects)
            || paths.Values.Select(Full).Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Count)
            throw new InvalidDataException("Native original report inventory differs.");
        var timings = io.Read(request.TimingsPath!);
        CoverageFanInIndependentVerifier.VerifyPrimaryInventory(Parse(timings), projects, request.Expected.Configuration,
            request.Expected.Instrumentation.GetProperty("driver").GetString()!);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [CaptureTimingsName] = timings };
        var documents = new List<(XDocument Document, string SourceRoot)>();
        var root = Full(request.RepositoryRoot);
        for (var index = 0; index < projects.Length; index++)
        {
            var bytes = io.Read(paths[projects[index]], xml: true);
            files.Add(CollectorName(index), bytes);
            documents.Add((io.Xml(bytes, allowInertGeneratorDoctype: true), root));
        }
        // Every indexed native representation is composed from original collector records.
        // ReportGenerator's combined method reconstruction is not the oracle for this projection.
        var document = CoverageFanInComposer.Compose(documents);
        CoverageFanInIndependentVerifier.VerifyNativeCollection(documents, document);
        files.Add(CollectorInventoryName, Serialize(new
        {
            schemaVersion = 1,
            reports = projects.Select((project, index) => new { project, file = CollectorName(index) }).ToArray()
        }));
        return (document, files);
    }

    /// <summary>Loads exact project-indexed original bytes. Transport hashes cannot replace independent coverage semantics.</summary>
    private static Dictionary<string, byte[]> LoadNativeSet(CoverageFanInEngineRequest request, CoverageFanInIO io,
        string directory, XDocument document, string sourceRoot, JsonElement files,
        IReadOnlyList<string> compilerSymbolFiles)
    {
        var projects = ProducerProjects(request);
        if (projects.Length < 1) throw new InvalidDataException("Indexed native capture requires a nonempty project inventory.");
        var expected = CaptureManifestFileNames(false, projects.Length, compilerSymbolFiles).ToArray();
        ExactProperties(files, expected);
        var auxiliary = expected.Where(name => name != CoverageName).ToDictionary(name => name,
            name => io.Read(Path.Join(directory, name), xml: name.EndsWith(".xml", StringComparison.Ordinal)), StringComparer.Ordinal);
        var inventory = Parse(auxiliary[CollectorInventoryName]);
        ExactProperties(inventory, ["schemaVersion", "reports"]);
        if (inventory.GetProperty("schemaVersion").GetInt32() != 1
            || inventory.GetProperty("reports").ValueKind != JsonValueKind.Array
            || inventory.GetProperty("reports").GetArrayLength() != projects.Length)
            throw new InvalidDataException("Native collector inventory differs.");
        CoverageFanInIndependentVerifier.VerifyPrimaryInventory(Parse(auxiliary[CaptureTimingsName]), projects,
            request.Expected.Configuration, request.Expected.Instrumentation.GetProperty("driver").GetString()!);
        var documents = new List<(XDocument Document, string SourceRoot)>();
        var index = 0;
        foreach (var entry in inventory.GetProperty("reports").EnumerateArray())
        {
            ExactProperties(entry, ["project", "file"]);
            var name = CollectorName(index);
            if (entry.GetProperty("project").GetString() != projects[index++] || entry.GetProperty("file").GetString() != name)
                throw new InvalidDataException("Native project-to-report binding differs.");
            documents.Add((io.Xml(auxiliary[name], allowInertGeneratorDoctype: true), sourceRoot));
        }
        CoverageFanInIndependentVerifier.VerifyNativeCollection(documents, document);
        return auxiliary;
    }

    /// <summary>Finds one original attachment per successful invocation and binds it to the timings and report bytes.</summary>
    /// <remarks>Discovery rejects linked traversal. Verify the result using the retained capture IO before capture.</remarks>
    internal static NativeReportSelection FindNativeReports(string collection, string[] projects,
        CoverageFanInExpected expected, CancellationToken token, CoverageFanInBudget? budget = null)
    {
        using var io = new CoverageFanInIO(expected.Bounds, token, budget);
        io.Acquire([(collection, false)], requireCoordination: false);
        var timingsPath = CaptureMemberPath(collection, CaptureTimingsName);
        var bytes = io.Read(timingsPath);
        var timings = Parse(bytes);
        CoverageFanInIndependentVerifier.VerifyPrimaryInventory(timings, projects, expected.Configuration,
            expected.Instrumentation.GetProperty("driver").GetString()!);
        var entries = timings.GetProperty("projects").EnumerateArray().ToDictionary(
            entry => entry.GetProperty("project").GetString()!, StringComparer.Ordinal);
        var result = new Dictionary<string, NativeReportSelectionEntry>(StringComparer.Ordinal);
        var selectedPaths = new HashSet<string>(StringComparer.Ordinal);
        long totalBytes = bytes.LongLength;
        var count = 0;
        foreach (var project in projects)
        {
            var invocation = entries[project].GetProperty("invocationDirectory").GetString()
                ?? throw new InvalidDataException("Collector invocation identity is missing.");
            var components = invocation.Split('/');
            if (components.Length != 4 || components[0] != "projects" || components[2] != "collector-results")
                throw new InvalidDataException("Collector invocation identity differs.");
            foreach (var component in components) CoverageRunOutputLease.ValidateArtifactComponent(component);
            var pending = new Stack<(string Path, int Depth)>();
            pending.Push((CaptureMemberPath(collection, string.Join(Path.DirectorySeparatorChar, components)), 0));
            var matches = new List<string>();
            while (pending.TryPop(out var current))
            {
                token.ThrowIfCancellationRequested();
                if (current.Depth > expected.Bounds.Depth)
                    throw new InvalidDataException("Collector attachment discovery exceeds depth budget.");
                using var directory = CoverageRunOutputLease.AcquireArtifactDirectory(current.Path, false, false)
                    ?? throw new IOException("Collector invocation directory unavailable.");
                foreach (var entry in directory.EnumerateArtifactEntries(10000))
                {
                    if (++count > 10000)
                        throw new InvalidDataException("Collector attachment discovery exceeds budget.");
                    if (entry.IsDirectory) pending.Push((CaptureMemberPath(current.Path, entry.Name), current.Depth + 1));
                    else if (entry.Name == CoverageName) matches.Add(CaptureMemberPath(current.Path, entry.Name));
                    if (matches.Count > 1) throw new InvalidDataException("Ambiguous collector attachment inventory.");
                }
                directory.VerifyArtifactBinding();
            }
            if (matches.Count != 1) throw new InvalidDataException("Missing original collector attachment.");
            var selected = matches[0];
            if (!selectedPaths.Add(selected))
                throw new InvalidDataException("Duplicate original collector attachment path.");
            using var reportDirectory = CoverageRunOutputLease.AcquireArtifactDirectory(Path.GetDirectoryName(selected)!, false, false)
                ?? throw new IOException("Collector attachment directory unavailable.");
            using var report = reportDirectory.OpenArtifactFile(Path.GetFileName(selected), false, false);
            var maximum = Math.Min(expected.Bounds.XmlBytes, expected.Bounds.TotalBytes - totalBytes);
            if (report.Length > maximum)
                throw new InvalidDataException("Collector attachment selection exceeds byte budget.");
            var hash = CoverageFanInIO.HashStream(report, maximum, token);
            totalBytes = checked(totalBytes + report.Position);
            reportDirectory.VerifyArtifactBinding();
            result.Add(project, new(selected, hash));
        }
        io.VerifyBindings();
        return new(result, timingsPath, CoverageFanInIO.Hash(bytes));
    }

    /// <summary>The selected original attachment path and its SHA-256.</summary>
    internal sealed record NativeReportSelectionEntry(string Path, string Sha256);

    /// <summary>Binds each declared project to the path and SHA-256 of its selected original attachment.</summary>
    internal sealed class NativeReportSelection
    {
        internal NativeReportSelection(IReadOnlyDictionary<string, NativeReportSelectionEntry> nativeReports,
            string timingsPath, string timingsHash)
        {
            NativeReports = new ReadOnlyDictionary<string, NativeReportSelectionEntry>(nativeReports.ToDictionary(
                pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
            ReportPaths = new ReadOnlyDictionary<string, string>(NativeReports.ToDictionary(
                pair => pair.Key, pair => pair.Value.Path, StringComparer.Ordinal));
            TimingsPath = timingsPath;
            TimingsHash = timingsHash;
        }

        /// <summary>The path and SHA-256 selected for each project.</summary>
        internal IReadOnlyDictionary<string, NativeReportSelectionEntry> NativeReports { get; }

        /// <summary>The project-to-path projection used by native capture.</summary>
        internal IReadOnlyDictionary<string, string> ReportPaths { get; }

        /// <summary>The source timings file that bound each project to its invocation.</summary>
        internal string TimingsPath { get; }

        /// <summary>The SHA-256 of the selected timings bytes.</summary>
        internal string TimingsHash { get; }

        /// <summary>Checks the timings and report hashes using the same retained reads as capture.</summary>
        /// <param name="io">The capture IO holding the selected inputs through publication.</param>
        internal void Verify(CoverageFanInIO io)
        {
            if (CoverageFanInIO.Hash(io.Read(TimingsPath)) != TimingsHash)
                throw new InvalidDataException("Collected project-to-attachment timing binding changed before capture.");

            foreach (var report in NativeReports.Values)
                if (CoverageFanInIO.Hash(io.Read(report.Path, xml: true)) != report.Sha256)
                    throw new InvalidDataException("Selected collector attachment changed before capture.");
        }
    }
}
