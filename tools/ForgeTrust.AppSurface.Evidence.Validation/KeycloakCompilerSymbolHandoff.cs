using System.Collections.ObjectModel;
using System.Security.Cryptography;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Compiler symbols verified after copying into the current producer output.</summary>
/// <param name="Directory">The fresh directory supplied to native fan-in.</param>
/// <param name="Digests">The verified SHA-256 digests keyed by compiler-symbol filename.</param>
internal sealed record SolutionCoverageCompilerSymbols(string Directory, IReadOnlyDictionary<string, string> Digests);

/// <summary>Stages and verifies the fixed Keycloak compiler outputs used by native coverage fan-in.</summary>
/// <remarks>Snapshots bind the bounded source bytes to their hashes before any destination is created.</remarks>
internal static class KeycloakCompilerSymbolHandoff
{
    internal const string CompilerSymbolsDirectoryName = "compiler-symbols";

    /// <summary>Resolves the fixed compiler-symbol handoff directory beneath a coverage directory.</summary>
    internal static string ResolveCompilerSymbolsDirectory(string coverage) =>
        PathUtils.PathUnder(coverage, CompilerSymbolsDirectoryName);

    /// <summary>Copies the three fixed PE/PDB pairs from the completed Keycloak adapter test run.</summary>
    /// <returns>The staging directory and source digests after verifying the copied bytes.</returns>
    internal static async Task<SolutionCoverageCompilerSymbols> StageCompilerSymbolsAsync(string root, string coverage, string configuration,
        CancellationToken cancellationToken)
    {
        var sourceDirectory = KeycloakCoverageCompilerInputs.TestOutput(root, configuration);
        // The adapter output also contains assemblies and assets outside the fixed handoff inventory.
        var snapshots = await ReadCompilerSymbolsAsync(sourceDirectory, cancellationToken, requireExactInventory: false)
            .ConfigureAwait(false);
        var hashes = snapshots.ToDictionary(item => item.Key, item => item.Value.Digest, StringComparer.Ordinal);
        return await WriteAndVerifyCompilerSymbolsAsync(coverage, snapshots, hashes, cancellationToken, "verified staging")
            .ConfigureAwait(false);
    }

    /// <summary>Verifies the staged files against the expected digests before receipt publication.</summary>
    internal static async Task VerifyAsync(string coverage, IReadOnlyDictionary<string, string> expected, CancellationToken token)
    {
        await VerifyCompilerSymbolsAsync(ResolveCompilerSymbolsDirectory(coverage), expected, token, "verified staging")
            .ConfigureAwait(false);
    }

    /// <summary>Rejects symbols that have no binding in the selected receipt profile.</summary>
    internal static void RequireAbsent(string coverage)
    {
        if (Path.Exists(ResolveCompilerSymbolsDirectory(coverage)))
            throw new InvalidDataException("Coverage collection has unbound primary compiler-symbol inputs.");
    }

    private static async Task<Dictionary<string, CompilerSymbolSnapshot>> ReadCompilerSymbolsAsync(
        string directory, CancellationToken token, bool requireExactInventory = true)
    {
        CoveragePaths.RejectCollectionLinks(directory);
        if (requireExactInventory)
        {
            var entries = Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).ToArray();
            if (entries.Length != KeycloakCoverageCompilerInputs.CompilerSymbolFileNames.Count
                || !entries.ToHashSet(StringComparer.Ordinal).SetEquals(KeycloakCoverageCompilerInputs.CompilerSymbolFileNames))
                throw new InvalidDataException("Primary compiler-symbol directory does not contain the exact required file set.");
        }

        var snapshots = new Dictionary<string, CompilerSymbolSnapshot>(StringComparer.Ordinal);
        foreach (var name in KeycloakCoverageCompilerInputs.CompilerSymbolFileNames)
        {
            token.ThrowIfCancellationRequested();
            var path = PathUtils.PathUnder(directory, name);
            CoveragePaths.RejectCollectionLinks(path);
            if (Directory.Exists(path))
                throw new InvalidDataException("Coverage collection input must be a file.");
            await using var input = File.OpenRead(path);
            var bytes = await ReadBoundedCompilerSymbolAsync(input, token).ConfigureAwait(false);
            snapshots.Add(name, new CompilerSymbolSnapshot(bytes, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        }
        return snapshots;
    }

    /// <summary>Reads exactly the admitted symbol length and checks for growth with one byte of lookahead.</summary>
    /// <param name="input">The open compiler-symbol stream, positioned at its start.</param>
    /// <param name="token">Cancels the snapshot read.</param>
    /// <returns>The bounded bytes used for both hashing and writing.</returns>
    /// <exception cref="InvalidDataException">The symbol is empty, oversized, or changes length during the read.</exception>
    internal static async Task<byte[]> ReadBoundedCompilerSymbolAsync(Stream input, CancellationToken token)
    {
        var length = input.Length;
        if (length <= 0) throw new InvalidDataException("Coverage collection input is empty.");
        if (length > KeycloakCoverageCompilerInputs.MaximumFileBytes)
            throw new InvalidDataException("Primary compiler-symbol file exceeds the per-file byte budget.");

        var bytes = new byte[(int)length];
        try
        {
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        }
        catch (EndOfStreamException exception)
        {
            throw new InvalidDataException("Primary compiler-symbol file changed length while reading.", exception);
        }
        if (await input.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0)
            throw new InvalidDataException("Primary compiler-symbol file changed length while reading.");
        return bytes;
    }

    /// <summary>Writes the captured bytes to fresh output and verifies the resulting inventory and hashes.</summary>
    private static async Task<SolutionCoverageCompilerSymbols> WriteAndVerifyCompilerSymbolsAsync(string coverage,
        IReadOnlyDictionary<string, CompilerSymbolSnapshot> snapshots, Dictionary<string, string> digests,
        CancellationToken token, string digestSource)
    {
        var directory = ResolveCompilerSymbolsDirectory(coverage);
        if (Path.Exists(directory))
            throw new InvalidDataException("Primary compiler-symbol output must be fresh.");
        Directory.CreateDirectory(directory);
        CoveragePaths.RejectCollectionLinks(directory);
        foreach (var (name, snapshot) in snapshots)
        {
            token.ThrowIfCancellationRequested();
            var target = PathUtils.PathUnder(directory, name);
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            await output.WriteAsync(snapshot.Bytes, token).ConfigureAwait(false);
        }

        await VerifyCompilerSymbolsAsync(directory, digests, token, digestSource).ConfigureAwait(false);
        return new(directory, new ReadOnlyDictionary<string, string>(digests));
    }

    private static async Task VerifyCompilerSymbolsAsync(string directory, IReadOnlyDictionary<string, string> expected,
        CancellationToken token, string digestSource)
    {
        var actual = await ReadCompilerSymbolsAsync(directory, token).ConfigureAwait(false);
        VerifyCompilerSymbolDigests(actual, expected, digestSource);
    }

    private static void VerifyCompilerSymbolDigests(IReadOnlyDictionary<string, CompilerSymbolSnapshot> actual,
        IReadOnlyDictionary<string, string> expected, string digestSource)
    {
        if (expected.Count != actual.Count || actual.Any(entry => expected.GetValueOrDefault(entry.Key) != entry.Value.Digest))
            throw new InvalidDataException($"Primary compiler-symbol hashes differ from {digestSource}.");
    }

    /// <summary>Verified source bytes and their receipt digests, retained together until staging completes.</summary>
    internal sealed class BoundSymbols
    {
        private readonly IReadOnlyDictionary<string, CompilerSymbolSnapshot> _snapshots;
        private readonly Dictionary<string, string> _digests;

        private BoundSymbols(IReadOnlyDictionary<string, CompilerSymbolSnapshot> snapshots, Dictionary<string, string> digests)
        {
            _snapshots = snapshots;
            _digests = digests;
        }

        /// <summary>Reads the exact inventory and binds its bytes to the collection receipt digests.</summary>
        /// <param name="coverage">The imported collection's coverage directory.</param>
        /// <param name="expected">The receipt's expected SHA-256 digests by filename.</param>
        /// <param name="token">Cancels the bounded reads.</param>
        /// <returns>The verified snapshots and their associated digests.</returns>
        internal static async Task<BoundSymbols> ReadAsync(string coverage, Dictionary<string, string> expected, CancellationToken token)
        {
            var symbols = await ReadCompilerSymbolsAsync(ResolveCompilerSymbolsDirectory(coverage), token).ConfigureAwait(false);
            VerifyCompilerSymbolDigests(symbols, expected, "the collection receipt");
            return new BoundSymbols(symbols, expected);
        }

        /// <summary>Writes the bound bytes to fresh output and verifies them against the receipt digests.</summary>
        /// <param name="coverage">The fresh destination coverage directory.</param>
        /// <param name="token">Cancels staging or verification.</param>
        /// <returns>The verified destination and digests.</returns>
        internal Task<SolutionCoverageCompilerSymbols> StageAsync(string coverage, CancellationToken token) =>
            WriteAndVerifyCompilerSymbolsAsync(coverage, _snapshots, _digests, token, "the collection receipt");
    }

    private sealed record CompilerSymbolSnapshot(byte[] Bytes, string Digest);
}
