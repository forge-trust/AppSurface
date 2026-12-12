using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Supplies the existing indexed native capture with timings and staged original report paths.</summary>
/// <param name="TimingsPath">The original successful collection timings.</param>
/// <param name="RawCoveragePaths">Original collector report paths keyed by repository-relative project identity.</param>
internal sealed record NativeCoverageCaptureInputs(string TimingsPath, IReadOnlyDictionary<string, string> RawCoveragePaths)
{
    /// <summary>Filter declared for a capture selected from a collection that ran every test in its projects.</summary>
    internal const string UnfilteredScope = "solution";

    /// <summary>Resolves the exact project inventory from the completed coverage run.</summary>
    /// <param name="collectionRoot">Output directory from the installed coverage run command.</param>
    /// <param name="expectedProjects">The project inventory in the native capture policy, matched ordinally.</param>
    /// <param name="maximumTimingsBytes">The capture policy's inclusive JSON document size limit.</param>
    /// <returns>The timings and contained staged report paths, without rewriting any reports.</returns>
    /// <remarks>The native capture independently validates the timings and retains the original report bytes.</remarks>
    internal static NativeCoverageCaptureInputs FromCollection(string collectionRoot, IReadOnlyList<string> expectedProjects,
        int maximumTimingsBytes)
    {
        var root = Path.GetFullPath(collectionRoot);
        var timingsPath = EvidenceArtifactValidation.GetContainedPath(root, "timings.json");
        return new(timingsPath, SelectReports(root, ReadTimings(root, maximumTimingsBytes), expectedProjects));
    }

    /// <summary>Selects the native projects' original reports from a completed, unfiltered solution collection.</summary>
    /// <param name="collectionRoot">Output directory of the full-solution coverage run.</param>
    /// <param name="solutionProjects">Every test project the collection must have completed successfully.</param>
    /// <param name="nativeProjects">The native capture inventory, which must be part of the solution inventory.</param>
    /// <param name="configuration">The build configuration recorded by the collection.</param>
    /// <param name="maximumTimingsBytes">The capture policy's inclusive JSON document size limit.</param>
    /// <param name="adapterOutput">The adapter output root. The caller writes the returned timings to the resulting
    /// <see cref="TimingsPath"/>, which is beside <c>capture/</c> because capture rejects overlapping inputs and outputs.</param>
    /// <returns>The capture inputs and the timings document narrowed to the native projects.</returns>
    /// <exception cref="InvalidDataException">The solution run is incomplete, failed, oversized or lacks a native report.</exception>
    /// <remarks>
    /// The whole solution inventory is verified before any project is omitted. Selected project entries and reports
    /// are unchanged; only the project list and report count are narrowed, and <c>selectedFrom</c> records the
    /// original timings digest and project count. The collection must not use a test filter, so the policy
    /// declares <see cref="UnfilteredScope"/> for this capture.
    /// </remarks>
    internal static (NativeCoverageCaptureInputs Inputs, byte[] Timings) FromSolutionCollection(string collectionRoot,
        IReadOnlyList<string> solutionProjects, IReadOnlyList<string> nativeProjects, string configuration,
        int maximumTimingsBytes, string adapterOutput)
    {
        var root = Path.GetFullPath(collectionRoot);
        var bytes = ReadTimings(root, maximumTimingsBytes);
        using (var complete = JsonDocument.Parse(bytes))
            CoverageFanInIndependentVerifier.VerifyPrimaryInventory(complete.RootElement, solutionProjects, configuration, "collector");

        var selection = nativeProjects.ToHashSet(StringComparer.Ordinal);
        var timings = JsonNode.Parse(bytes)!.AsObject();
        var selected = timings["projects"]!.AsArray()
            .Where(entry => selection.Contains(entry!["project"]!.GetValue<string>()))
            .Select(entry => entry!.DeepClone()).ToArray();
        timings["projects"] = new JsonArray(selected);
        timings["artifacts"]!["coverageFiles"] = selected.Length;
        timings["selectedFrom"] = new JsonObject
        {
            ["timingsSha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            ["projectCount"] = solutionProjects.Count
        };
        var narrowed = JsonSerializer.SerializeToUtf8Bytes(timings);
        var selectedTimingsPath = EvidenceArtifactValidation.GetContainedPath(Path.GetFullPath(adapterOutput), "selection/timings.json");
        return (new(selectedTimingsPath, SelectReports(root, narrowed, nativeProjects)), narrowed);
    }

    private static byte[] ReadTimings(string root, int maximumBytes)
    {
        using var directory = CoverageRunOutputLease.AcquireArtifactDirectory(root, createMissing: false, requirePrivate: false)
            ?? throw new DirectoryNotFoundException("Native coverage collection is unavailable.");
        using var stream = directory.OpenArtifactFile("timings.json", createNew: false, requirePrivate: false);
        return BoundedEvidenceDocument.Read(stream, maximumBytes)
            ?? throw new InvalidDataException("Native coverage timings exceed the capture JSON limit.");
    }

    private static Dictionary<string, string> SelectReports(string root, byte[] bytes, IReadOnlyList<string> expectedProjects)
    {
        using var timings = JsonDocument.Parse(bytes);
        var document = timings.RootElement;
        if (document.ValueKind != JsonValueKind.Object || !document.TryGetProperty("projects", out var projects)
            || projects.ValueKind != JsonValueKind.Array || expectedProjects.Count == 0
            || projects.GetArrayLength() != expectedProjects.Count)
            throw new InvalidDataException("Native coverage timings must contain exactly the declared projects.");

        var expected = expectedProjects.ToHashSet(StringComparer.Ordinal);
        var reports = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in projects.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("project", out var projectValue) || projectValue.ValueKind != JsonValueKind.String
                || projectValue.GetString() is not { } project || !expected.Contains(project)
                || !entry.TryGetProperty("coverageFile", out var reportValue) || reportValue.ValueKind != JsonValueKind.String
                || reportValue.GetString() is not { } report || string.IsNullOrWhiteSpace(report))
                throw new InvalidDataException("Native coverage timings contain an invalid project-to-report binding.");
            if (!reports.TryAdd(project, EvidenceArtifactValidation.GetContainedPath(root, report)))
                throw new InvalidDataException("Native coverage timings contain a duplicate project.");
        }

        return reports;
    }

    /// <summary>Loads the explicit report index used by existing native capture replays.</summary>
    /// <param name="rawIndexPath">Bounded JSON object mapping project identities to original report paths.</param>
    /// <param name="timingsPath">The caller's matching collection timings path.</param>
    /// <returns>The supplied timings path and an ordinal copy of the supplied report index.</returns>
    internal static NativeCoverageCaptureInputs FromReplay(string rawIndexPath, string timingsPath)
    {
        using var index = File.OpenRead(rawIndexPath);
        if (index.Length > 1048576) throw new InvalidDataException();
        var bytes = new byte[checked((int)index.Length)];
        index.ReadExactly(bytes);
        if (index.ReadByte() != -1) throw new InvalidDataException();
        using var indexJson = JsonDocument.Parse(bytes);
        var reports = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var report in indexJson.RootElement.EnumerateObject())
            if (!reports.TryAdd(report.Name, report.Value.GetString() ?? throw new InvalidDataException()))
                throw new InvalidDataException();
        return new(timingsPath, reports);
    }
}
