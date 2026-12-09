using System.Globalization;
using System.Text.Json;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Bounded transport rules for compiler assemblies and their adjacent portable PDBs.</summary>
internal static class CoverageFanInCompilerSymbols
{
    private const int MaximumAssemblies = 8;
    private const string FilePrefix = "compiler-";

    internal static bool IsEnabled(CoverageFanInExpected expected) => SupportsProfile(V3ProfileId(expected));

    private static string? V3ProfileId(CoverageFanInExpected expected) =>
        expected.ContractVersion == 3
        && expected.Policy.TryGetProperty("reportProfileId", out var profile)
            ? profile.GetString()
            : null;

    private static bool SupportsProfile(string? profileId) =>
        StringComparer.Ordinal.Equals(profileId, CoverageFanInReportProfileContract.CoverletCoberturaAsync);

    /// <summary>The shared reasons for rejecting an explicit or required compiler-symbol inventory.</summary>
    internal enum RequestRejection
    {
        None,
        EmptyInventory,
        TooManyAssemblies,
        UnsupportedObservation,
        ImportedInventory,
        InvalidAssemblyPath,
        MissingPrimaryInventory,
    }

    private static bool IsAbsoluteDllPath(string? path, StringComparison extensionComparison) =>
        !string.IsNullOrWhiteSpace(path)
        && Path.IsPathFullyQualified(path)
        && string.Equals(Path.GetExtension(path), ".dll", extensionComparison);

    internal static string PdbPath(string assemblyPath) => Path.ChangeExtension(assemblyPath, ".pdb");

    /// <summary>Checks whether a request may supply or must declare compiler-symbol assemblies.</summary>
    /// <param name="operation">The fan-in operation being requested.</param>
    /// <param name="profileId">The selected v3 report profile, or null for a legacy policy.</param>
    /// <param name="producerId">The primary or declared supplementary producer.</param>
    /// <param name="assemblies">Explicit DLL paths, or null when no inventory was supplied.</param>
    /// <param name="importing">Whether the request declares a retained payload.</param>
    /// <param name="extensionComparison">The caller's comparison for the <c>.dll</c> extension.</param>
    /// <returns>The rejection to map to the caller's diagnostics, or <see cref="RequestRejection.None"/>.</returns>
    internal static RequestRejection CheckRequest(string operation, string? profileId, string producerId,
        IReadOnlyList<string>? assemblies, bool importing, StringComparison extensionComparison)
    {
        var allowsSymbols = (operation is "capture" or "collect") && SupportsProfile(profileId);
        if (assemblies is null)
            return allowsSymbols && producerId == "primary" && !importing
                ? RequestRejection.MissingPrimaryInventory : RequestRejection.None;
        if (assemblies.Count == 0) return RequestRejection.EmptyInventory;
        if (assemblies.Count > MaximumAssemblies) return RequestRejection.TooManyAssemblies;
        if (!allowsSymbols) return RequestRejection.UnsupportedObservation;
        if (operation == "capture" && importing) return RequestRejection.ImportedInventory;
        if (assemblies.Any(path => !IsAbsoluteDllPath(path, extensionComparison)))
            return RequestRejection.InvalidAssemblyPath;
        return RequestRejection.None;
    }

    internal static void ValidateRequest(string operation, CoverageFanInEngineRequest request)
    {
        var assemblies = request.CompilerSymbolAssemblies;
        var rejection = CheckRequest(operation, V3ProfileId(request.Expected), request.ProducerId, assemblies,
            importing: request.ImportDirectory is not null, extensionComparison: StringComparison.OrdinalIgnoreCase);
        var message = rejection switch
        {
            RequestRejection.None => null,
            RequestRejection.EmptyInventory => "Compiler symbol inventory cannot be empty when supplied.",
            RequestRejection.TooManyAssemblies => "Compiler symbol inventory exceeds its bound.",
            RequestRejection.UnsupportedObservation => "Compiler symbols require the async report profile on capture or collection.",
            RequestRejection.ImportedInventory => "Imported compiler symbols must come from the verified payload.",
            RequestRejection.InvalidAssemblyPath => "Compiler symbol assemblies must be absolute DLL paths.",
            RequestRejection.MissingPrimaryInventory => "Async-profile primary capture and collection require compiler symbols.",
            _ => throw new ArgumentOutOfRangeException(nameof(rejection)),
        };
        if (message is not null) throw new ArgumentException(message);

        if (assemblies is null) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var assembly in assemblies)
        {
            var full = CoverageRunOutputLease.NormalizePlatformPath(Path.GetFullPath(assembly));
            if (!seen.Add(full)) throw new ArgumentException("Compiler symbol assembly paths must be unique.");
        }
    }

    internal static Dictionary<string, byte[]> ReadPayload(IReadOnlyList<string> assemblies, CoverageFanInIO io,
        string sourceRoot)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var index = 0; index < assemblies.Count; index++)
        {
            var path = assemblies[index];
            files.Add(AssemblyFileName(index), io.Read(path));
            files.Add(PdbFileName(index), io.Read(PdbPath(path)));
        }
        _ = ReadMethods(assemblies.Count, files, sourceRoot);
        return files;
    }

    internal static string[] RetainedFileNames(JsonElement files)
    {
        if (files.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Capture file inventory is invalid.");
        var candidates = files.EnumerateObject().Select(item => item.Name)
            .Where(name => name.StartsWith(FilePrefix, StringComparison.Ordinal)).ToArray();
        if (candidates.Length == 0) return [];
        if (candidates.Length > MaximumAssemblies * 2 || candidates.Length % 2 != 0)
            throw new InvalidDataException("Compiler symbol file inventory is incomplete or exceeds its bound.");

        var expected = FileNames(candidates.Length / 2);
        if (!candidates.ToHashSet(StringComparer.Ordinal).SetEquals(expected))
            throw new InvalidDataException("Compiler symbol files must form exact contiguous DLL/PDB pairs.");
        return expected;
    }

    internal static void ValidateRetainedInventory(CoverageFanInExpected expected, string producerId,
        IReadOnlyList<string> names)
    {
        if (names.Count > 0 && !IsEnabled(expected))
            throw new InvalidDataException("Compiler symbols are unsupported by this report profile.");
        if (producerId == "primary" && IsEnabled(expected) && names.Count == 0)
            throw new InvalidDataException("Async-profile primary capture is missing compiler symbols.");
    }

    /// <summary>Decodes method metadata from the declared number of ordinal DLL and PDB pairs.</summary>
    /// <param name="assemblyCount">The count from the validated assembly request or retained inventory.</param>
    /// <param name="files">The compiler inputs keyed by their transport filenames.</param>
    /// <param name="sourceRoot">The producer's source root used to resolve compiler document paths.</param>
    internal static IReadOnlyList<CoverageAsyncMethod> ReadMethods(int assemblyCount,
        IReadOnlyDictionary<string, byte[]> files, string sourceRoot)
    {
        if (assemblyCount == 0) return Array.Empty<CoverageAsyncMethod>();
        var methods = new List<CoverageAsyncMethod>();
        for (var index = 0; index < assemblyCount; index++)
        {
            methods.AddRange(CoverageAsyncMethodMetadata.Read(files[AssemblyFileName(index)],
                files[PdbFileName(index)], sourceRoot));
        }
        return Array.AsReadOnly(methods.ToArray());
    }

    /// <summary>Lists the exact transport names of all DLL/PDB pairs without opening their inputs.</summary>
    internal static string[] FileNames(int assemblyCount) =>
        Enumerable.Range(0, assemblyCount).SelectMany(index => new[] { AssemblyFileName(index), PdbFileName(index) }).ToArray();

    private static string AssemblyFileName(int index) => FilePrefix + index.ToString("D4", CultureInfo.InvariantCulture) + ".dll";
    private static string PdbFileName(int index) => FilePrefix + index.ToString("D4", CultureInfo.InvariantCulture) + ".pdb";
}
