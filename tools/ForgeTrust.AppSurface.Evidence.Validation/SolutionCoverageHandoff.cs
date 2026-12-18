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
    private const int MaximumReceiptBytes = 16 * 1024;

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
    /// <param name="stagedCompilerSymbols">The verified Keycloak symbol staging result, or null for baseline collection.</param>
    /// <exception cref="InvalidDataException">Required collection inputs are missing, empty, linked, or changed since staging.</exception>
    internal static async Task WriteAsync(string coverage, SolutionCoverageIdentity identity,
        SolutionCoverageRun run, CancellationToken cancellationToken,
        SolutionCoverageCompilerSymbols? stagedCompilerSymbols = null)
    {
        identity.Validate();
        run.RequireComplete();
        var compilerSymbols = stagedCompilerSymbols is null ? null
            : new Dictionary<string, string>(stagedCompilerSymbols.Digests, StringComparer.Ordinal);
        if (compilerSymbols is not null)
            await KeycloakCompilerSymbolHandoff.VerifyAsync(coverage, compilerSymbols, cancellationToken).ConfigureAwait(false);
        else
            KeycloakCompilerSymbolHandoff.RequireAbsent(coverage);

        var receipt = new Receipt(compilerSymbols is null ? 1 : 2, identity, "Release", EncodeRun(run),
            await DigestAsync(PathUtils.PathUnder(coverage, "coverage.cobertura.xml"), cancellationToken).ConfigureAwait(false),
            await DigestAsync(PathUtils.PathUnder(coverage, "timings.json"), cancellationToken).ConfigureAwait(false), compilerSymbols);
        await using var output = new FileStream(PathUtils.PathUnder(coverage, ReceiptName), FileMode.CreateNew, FileAccess.Write);
        await JsonSerializer.SerializeAsync(output, receipt, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Copies an unlinked collection into fresh producer output, matching source, SDK, configuration, run, attempt
    /// and the report/timings digests. Writes the exact validated receipt bytes after verifying the staged inputs.
    /// The producer must independently verify inventory and all coverage gates afterward.
    /// </summary>
    /// <param name="collection">Directory containing the collection to import.</param>
    /// <param name="coverage">Fresh destination for the verified inputs.</param>
    /// <param name="identity">Expected source and SDK identity.</param>
    /// <param name="run">The workflow run and selected evidence attempt the receipt must match.</param>
    /// <param name="cancellationToken">Cancels collection verification or copying.</param>
    /// <param name="requireKeycloakNativeCoverage">Requires the Keycloak compiler symbols and their schema v2 receipt.</param>
    /// <exception cref="InvalidDataException">Collection inputs are missing, malformed, linked or inconsistent.</exception>
    /// <returns>The verified compiler symbols in the destination, or null for baseline collection.</returns>
    internal static async Task<SolutionCoverageCompilerSymbols?> ImportAsync(string collection, string coverage, SolutionCoverageIdentity identity,
        SolutionCoverageRun run, CancellationToken cancellationToken,
        bool requireKeycloakNativeCoverage = false)
    {
        identity.Validate();
        run.RequireComplete();
        var input = PathUtils.PathUnder(collection, "coverage");
        ValidationFilePaths.RequireUnlinked(input);
        var receiptPath = PathUtils.PathUnder(input, ReceiptName);
        ValidationFilePaths.RequireUnlinked(receiptPath);
        if (Directory.Exists(receiptPath))
            throw new InvalidDataException("Coverage collection receipt must be a file.");
        var receiptBytes = ValidationProof.ReadBoundedFile(receiptPath, MaximumReceiptBytes, cancellationToken);
        if (receiptBytes.IsEmpty)
            throw new InvalidDataException("Coverage collection receipt is empty.");
        Receipt receipt;
        try
        {
            receipt = JsonSerializer.Deserialize<Receipt>(receiptBytes.Span)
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
        KeycloakCompilerSymbolHandoff.BoundSymbols? symbols = null;
        if (receipt.CompilerSymbols is { } compilerSymbols)
            symbols = await KeycloakCompilerSymbolHandoff.BoundSymbols.ReadAsync(input, compilerSymbols, cancellationToken).ConfigureAwait(false);
        else
            KeycloakCompilerSymbolHandoff.RequireAbsent(input);
        var destination = Path.GetFullPath(coverage);
        // Reject case aliases conservatively even on case-sensitive hosts; artifact output never needs them.
        if (destination.Equals(input, StringComparison.OrdinalIgnoreCase)
            || destination.StartsWith(input + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || input.StartsWith(destination + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any()))
            throw new InvalidDataException("Coverage collection requires disjoint fresh output.");
        CopyDirectory(input, destination, cancellationToken,
            excludedNames: symbols is null ? [ReceiptName] : [ReceiptName, KeycloakCompilerSymbolHandoff.CompilerSymbolsDirectoryName]);
        if (await DigestAsync(PathUtils.PathUnder(destination, "coverage.cobertura.xml"), cancellationToken).ConfigureAwait(false) != receipt.ReportSha256
            || await DigestAsync(PathUtils.PathUnder(destination, "timings.json"), cancellationToken).ConfigureAwait(false) != receipt.TimingsSha256)
            throw new InvalidDataException("Coverage collection report or timings were altered.");
        var importedSymbols = symbols is null ? null
            : await symbols.StageAsync(destination, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        await using var output = new FileStream(PathUtils.PathUnder(destination, ReceiptName), FileMode.CreateNew, FileAccess.Write);
        await output.WriteAsync(receiptBytes, cancellationToken).ConfigureAwait(false);
        return importedSymbols;
    }

    private static void CopyDirectory(string source, string destination, CancellationToken cancellationToken,
        string[]? excludedNames = null)
    {
        ValidationFilePaths.RequireUnlinked(source);
        Directory.CreateDirectory(destination);
        ValidationFilePaths.RequireUnlinked(destination);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidationFilePaths.RequireUnlinked(entry);
            if (excludedNames?.Contains(Path.GetFileName(entry), StringComparer.OrdinalIgnoreCase) == true)
                continue;
            // Preserve native names returned by the directory enumeration.
            var target = Path.Join(destination, Path.GetFileName(entry));
            if (Directory.Exists(entry)) CopyDirectory(entry, target, cancellationToken);
            else File.Copy(entry, target, overwrite: false);
        }
    }

    private static async Task<string> DigestAsync(string path, CancellationToken cancellationToken)
    {
        ValidationFilePaths.RequireUnlinked(path);
        if (Directory.Exists(path))
            throw new InvalidDataException("Coverage collection input must be a file.");
        await using var input = File.OpenRead(path);
        if (input.Length == 0) throw new InvalidDataException("Coverage collection input is empty.");
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false));
    }

    private sealed record Receipt(int SchemaVersion, SolutionCoverageIdentity Identity, string Configuration,
        IReadOnlyDictionary<string, string?> Run, string ReportSha256, string TimingsSha256,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? CompilerSymbols = null);
}
