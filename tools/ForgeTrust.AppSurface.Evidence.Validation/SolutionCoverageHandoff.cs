using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>The source and SDK identity shared by collection and final coverage acceptance.</summary>
/// <param name="Commit">Exact 40-digit Git commit checked before and after collection.</param>
/// <param name="Tree">Exact 40-digit Git tree for that commit.</param>
/// <param name="Sdk">Selected SDK version, required to match final gate execution.</param>
internal sealed record SolutionCoverageIdentity(string Commit, string Tree, string Sdk)
{
    /// <summary>Rejects missing or malformed identities before publishing a collection receipt.</summary>
    internal void Validate()
    {
        if (Commit.Length != 40 || Tree.Length != 40 || !Commit.All(Uri.IsHexDigit) || !Tree.All(Uri.IsHexDigit)
            || string.IsNullOrWhiteSpace(Sdk) || Sdk.Length > 64)
            throw new InvalidDataException("Coverage collection identity is invalid.");
    }
}

/// <summary>The selected workflow identity shared by collection and native fan-in.</summary>
/// <param name="Repository">Repository that owns the workflow run.</param>
/// <param name="RunId">Workflow run identifier shared by all attempts.</param>
/// <param name="EvidenceAttempt">Selected attempt text, which may identify an earlier attempt of the same run.</param>
/// <remarks>Preserve the attempt text for exact receipt comparison. Resolve the selection against the live attempt before constructing this value.</remarks>
internal sealed record SolutionCoverageRun(string Repository, string RunId, string EvidenceAttempt)
{
    /// <summary>Rejects an incomplete workflow identity before collection, import or native fan-in.</summary>
    /// <exception cref="InvalidDataException">A repository, run identifier or selected attempt is missing.</exception>
    internal void RequireComplete()
    {
        if (string.IsNullOrWhiteSpace(Repository) || string.IsNullOrWhiteSpace(RunId)
            || string.IsNullOrWhiteSpace(EvidenceAttempt))
            throw new InvalidDataException("Coverage collection requires complete workflow provenance.");
    }
}

/// <summary>
/// Transfers successful collection between trusted jobs in one workflow run. The receiving job must download
/// the artifact named by the selected evidence attempt in that run. Receipt checks establish consistency.
/// Timing history is advisory input and cannot supply this handoff.
/// </summary>
internal static class SolutionCoverageHandoff
{
    private const string ReceiptName = "collection-receipt.json";
    private const string CompilerSymbolsDirectoryName = "compiler-symbols";

    /// <summary>Resolves the fixed compiler-symbol handoff directory beneath a coverage directory.</summary>
    internal static string ResolveCompilerSymbolsDirectory(string coverage) =>
        PathUtils.PathUnder(coverage, CompilerSymbolsDirectoryName);

    // Both receipt versions use these wire keys, even when an earlier attempt supplied the evidence.
    private static Dictionary<string, string?> EncodeRun(SolutionCoverageRun run) => new(StringComparer.Ordinal)
    {
        ["GITHUB_REPOSITORY"] = run.Repository,
        ["GITHUB_RUN_ID"] = run.RunId,
        ["GITHUB_RUN_ATTEMPT"] = run.EvidenceAttempt,
    };

    /// <summary>Publishes a receipt only after successful complete collection and an unchanged-source check.</summary>
    /// <param name="coverage">Directory containing the successful collection.</param>
    /// <param name="identity">The verified source and SDK identity.</param>
    /// <param name="run">The workflow run and selected evidence attempt.</param>
    /// <param name="cancellationToken">Cancels validation or receipt writing.</param>
    /// <param name="stagedCompilerSymbols">The digests verified during Keycloak symbol staging, or null for baseline collection.</param>
    /// <exception cref="InvalidDataException">Required collection inputs are missing, empty, linked, or changed since staging.</exception>
    internal static async Task WriteAsync(string coverage, SolutionCoverageIdentity identity,
        SolutionCoverageRun run, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? stagedCompilerSymbols = null)
    {
        identity.Validate();
        run.RequireComplete();
        var compilerSymbols = stagedCompilerSymbols is null ? null
            : new Dictionary<string, string>(stagedCompilerSymbols, StringComparer.Ordinal);
        if (compilerSymbols is not null)
            await VerifyCompilerSymbolsAsync(coverage, compilerSymbols, cancellationToken, "verified staging").ConfigureAwait(false);
        else if (Path.Exists(ResolveCompilerSymbolsDirectory(coverage)))
            throw new InvalidDataException("Coverage collection has unbound primary compiler-symbol inputs.");

        var receipt = new Receipt(compilerSymbols is null ? 1 : 2, identity, "Release", EncodeRun(run),
            await DigestAsync(PathUtils.PathUnder(coverage, "coverage.cobertura.xml"), cancellationToken).ConfigureAwait(false),
            await DigestAsync(PathUtils.PathUnder(coverage, "timings.json"), cancellationToken).ConfigureAwait(false), compilerSymbols);
        await using var output = new FileStream(PathUtils.PathUnder(coverage, ReceiptName), FileMode.CreateNew, FileAccess.Write);
        await JsonSerializer.SerializeAsync(output, receipt, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Copies the three fixed PE/PDB pairs from the completed Keycloak adapter test run.</summary>
    /// <returns>The source digests of all staged files after verifying the copied bytes.</returns>
    internal static async Task<IReadOnlyDictionary<string, string>> StageCompilerSymbolsAsync(string root, string coverage, string configuration,
        CancellationToken cancellationToken)
    {
        var sourceDirectory = KeycloakCoverageCompilerInputs.TestOutput(root, configuration);
        // The adapter output also contains assemblies and assets outside the fixed handoff inventory.
        var snapshots = await ReadCompilerSymbolsAsync(sourceDirectory, cancellationToken, requireExactInventory: false)
            .ConfigureAwait(false);
        var hashes = snapshots.ToDictionary(item => item.Key, item => item.Value.Digest, StringComparer.Ordinal);
        await WriteCompilerSymbolsAsync(coverage, snapshots, cancellationToken).ConfigureAwait(false);
        await VerifyCompilerSymbolsAsync(coverage, hashes, cancellationToken, "verified staging").ConfigureAwait(false);
        return new ReadOnlyDictionary<string, string>(hashes);
    }

    /// <summary>
    /// Copies an unlinked collection into fresh producer output, matching source, SDK, configuration, run, attempt
    /// and the report/timings digests. The producer must independently verify inventory and all coverage gates afterward.
    /// </summary>
    /// <param name="collection">Directory containing the collection to import.</param>
    /// <param name="coverage">Fresh destination for the verified inputs.</param>
    /// <param name="identity">Expected source and SDK identity.</param>
    /// <param name="run">The workflow run and selected evidence attempt the receipt must match.</param>
    /// <param name="cancellationToken">Cancels collection verification or copying.</param>
    /// <param name="requireKeycloakNativeCoverage">Requires the Keycloak compiler symbols and their schema v2 receipt.</param>
    /// <exception cref="InvalidDataException">Collection inputs are missing, malformed, linked or inconsistent.</exception>
    internal static async Task ImportAsync(string collection, string coverage, SolutionCoverageIdentity identity,
        SolutionCoverageRun run, CancellationToken cancellationToken,
        bool requireKeycloakNativeCoverage = false)
    {
        identity.Validate();
        run.RequireComplete();
        var input = PathUtils.PathUnder(collection, "coverage");
        RejectLinks(input);
        var receiptPath = PathUtils.PathUnder(input, ReceiptName);
        RejectLinks(receiptPath);
        if (Directory.Exists(receiptPath))
            throw new InvalidDataException("Coverage collection receipt must be a file.");
        if (new FileInfo(receiptPath).Length is <= 0 or > 16384)
            throw new InvalidDataException("Coverage collection receipt is missing or oversized.");
        Receipt receipt;
        try
        {
            receipt = JsonSerializer.Deserialize<Receipt>(await File.ReadAllBytesAsync(receiptPath, cancellationToken).ConfigureAwait(false))
                ?? throw new InvalidDataException("Coverage collection receipt is invalid.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Coverage collection receipt is invalid.", exception);
        }
        var expectedRun = EncodeRun(run);
        if (receipt.SchemaVersion != (requireKeycloakNativeCoverage ? 2 : 1)
            || receipt.Identity != identity || receipt.Configuration != "Release"
            || receipt.Run is null || receipt.Run.Count != expectedRun.Count
            || expectedRun.Any(entry => !receipt.Run.TryGetValue(entry.Key, out var value) || value != entry.Value))
            throw new InvalidDataException("Coverage collection does not match this source, SDK or workflow attempt.");
        if (requireKeycloakNativeCoverage != (receipt.CompilerSymbols is not null))
            throw new InvalidDataException("Coverage receipt compiler symbols do not match the selected profile.");
        Dictionary<string, CompilerSymbolSnapshot>? symbols = null;
        if (receipt.CompilerSymbols is { } compilerSymbols)
        {
            symbols = await ReadCompilerSymbolsAsync(ResolveCompilerSymbolsDirectory(input), cancellationToken).ConfigureAwait(false);
            VerifyCompilerSymbolDigests(symbols, compilerSymbols, "the collection receipt");
        }
        else if (Path.Exists(ResolveCompilerSymbolsDirectory(input)))
            throw new InvalidDataException("Coverage collection has unbound primary compiler-symbol inputs.");
        var destination = Path.GetFullPath(coverage);
        // Reject case aliases conservatively even on case-sensitive hosts; artifact output never needs them.
        if (destination.Equals(input, StringComparison.OrdinalIgnoreCase)
            || destination.StartsWith(input + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || input.StartsWith(destination + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any()))
            throw new InvalidDataException("Coverage collection requires disjoint fresh output.");
        CopyDirectory(input, destination, cancellationToken, skipCompilerSymbols: symbols is not null);
        if (await DigestAsync(PathUtils.PathUnder(destination, "coverage.cobertura.xml"), cancellationToken).ConfigureAwait(false) != receipt.ReportSha256
            || await DigestAsync(PathUtils.PathUnder(destination, "timings.json"), cancellationToken).ConfigureAwait(false) != receipt.TimingsSha256)
            throw new InvalidDataException("Coverage collection report or timings were altered.");
        if (symbols is not null)
        {
            await WriteCompilerSymbolsAsync(destination, symbols, cancellationToken).ConfigureAwait(false);
            await VerifyCompilerSymbolsAsync(destination, receipt.CompilerSymbols!, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void CopyDirectory(string source, string destination, CancellationToken cancellationToken,
        bool skipCompilerSymbols = false)
    {
        RejectLinks(source);
        Directory.CreateDirectory(destination);
        RejectLinks(destination);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            RejectLinks(entry);
            if (skipCompilerSymbols && Path.GetFileName(entry).Equals(CompilerSymbolsDirectoryName, StringComparison.OrdinalIgnoreCase))
                continue;
            // Preserve native names returned by the directory enumeration.
            var target = Path.Join(destination, Path.GetFileName(entry));
            if (Directory.Exists(entry)) CopyDirectory(entry, target, cancellationToken);
            else File.Copy(entry, target, overwrite: false);
        }
    }

    private static void RejectLinks(string path)
    {
        try
        {
            for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("Coverage collection paths cannot contain links.");
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException("Coverage collection input is missing.", exception);
        }
    }

    private static async Task<string> DigestAsync(string path, CancellationToken cancellationToken)
    {
        RejectLinks(path);
        if (Directory.Exists(path))
            throw new InvalidDataException("Coverage collection input must be a file.");
        await using var input = File.OpenRead(path);
        if (input.Length == 0) throw new InvalidDataException("Coverage collection input is empty.");
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<Dictionary<string, CompilerSymbolSnapshot>> ReadCompilerSymbolsAsync(
        string directory, CancellationToken token, bool requireExactInventory = true)
    {
        RejectLinks(directory);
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
            RejectLinks(path);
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

    private static async Task WriteCompilerSymbolsAsync(string coverage,
        IReadOnlyDictionary<string, CompilerSymbolSnapshot> snapshots, CancellationToken token)
    {
        var directory = ResolveCompilerSymbolsDirectory(coverage);
        if (Path.Exists(directory))
            throw new InvalidDataException("Primary compiler-symbol output must be fresh.");
        Directory.CreateDirectory(directory);
        RejectLinks(directory);
        foreach (var (name, snapshot) in snapshots)
        {
            token.ThrowIfCancellationRequested();
            var target = PathUtils.PathUnder(directory, name);
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            await output.WriteAsync(snapshot.Bytes, token).ConfigureAwait(false);
        }
    }

    private static async Task VerifyCompilerSymbolsAsync(string coverage, IReadOnlyDictionary<string, string> expected,
        CancellationToken token, string digestSource = "the collection receipt")
    {
        var actual = await ReadCompilerSymbolsAsync(ResolveCompilerSymbolsDirectory(coverage), token).ConfigureAwait(false);
        VerifyCompilerSymbolDigests(actual, expected, digestSource);
    }

    private static void VerifyCompilerSymbolDigests(IReadOnlyDictionary<string, CompilerSymbolSnapshot> actual,
        IReadOnlyDictionary<string, string> expected, string digestSource)
    {
        if (expected.Count != actual.Count || actual.Any(entry => expected.GetValueOrDefault(entry.Key) != entry.Value.Digest))
            throw new InvalidDataException($"Primary compiler-symbol hashes differ from {digestSource}.");
    }

    private sealed record CompilerSymbolSnapshot(byte[] Bytes, string Digest);

    private sealed record Receipt(int SchemaVersion, SolutionCoverageIdentity Identity, string Configuration,
        IReadOnlyDictionary<string, string?> Run, string ReportSha256, string TimingsSha256,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? CompilerSymbols = null);
}
