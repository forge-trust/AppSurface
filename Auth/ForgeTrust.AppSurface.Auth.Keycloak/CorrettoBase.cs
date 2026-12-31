using System.Collections.Immutable;
using System.Formats.Tar;
using System.Text;
using System.Text.Json;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>
/// In-memory evidence measured from the authorized runtime archive. A final image must retain
/// its platform, every compressed layer in order, every uncompressed diff ID and the original regular file.
/// No recipe field, image label or local tag supplies this evidence.
/// </summary>
internal sealed record CorrettoBase(string Platform, ImmutableArray<string> Layers, ImmutableArray<string> DiffIds,
    ObservedFile Modules, string? JavaHome)
{
    internal const string Home = "usr/lib/jvm/java-21-amazon-corretto";
    internal const string ModulePath = Home + "/lib/modules";
    internal const long MaxBytes = 160L * 1024 * 1024;
    private static readonly byte[] Name = Encoding.ASCII.GetBytes(ModulePath);

    /// <summary>Match the raw, unprefixed USTAR name and regular type before allowing the reader to consume data.</summary>
    internal static bool IsModuleHeader(ReadOnlySpan<byte> header) =>
        header[156] == (byte)'0' && header[..Name.Length].SequenceEqual(Name)
        && header[Name.Length..100].IndexOfAnyExcept((byte)0) < 0
        && header[157..257].IndexOfAnyExcept((byte)0) < 0
        && header[257..263].SequenceEqual("ustar\0"u8)
        && header[345..500].IndexOfAnyExcept((byte)0) < 0;

    /// <summary>Require the measured platform and ordered layers before granting any member allowance.</summary>
    internal void RequirePrefix(string platform, JsonElement layers, ImmutableArray<string> diffIds)
    {
        if (platform != Platform || !diffIds.AsSpan().StartsWith(DiffIds.AsSpan())
            || !LayerDigests(layers).AsSpan().StartsWith(Layers.AsSpan()))
            throw new InvalidDataException("Image does not retain the verified Corretto base.");
    }

    /// <summary>Read the complete ordered compressed identities. The reader verifies each declared size and blob hash.</summary>
    internal static ImmutableArray<string> LayerDigests(JsonElement layers) =>
        [.. layers.EnumerateArray().Select(x => x.GetProperty("digest").GetString()!)];
}

/// <summary>One archive traversal. Measure a reviewed runtime or enforce an already measured prefix on replay.</summary>
internal sealed class CorrettoModuleCheck(CorrettoBase? expected)
{
    private bool seen;

    /// <summary>Require the authenticated prefix before granting an allowance to any exported layer.</summary>
    internal void CheckPrefix(string platform, JsonElement layers, ImmutableArray<string> diffIds) =>
        expected?.RequirePrefix(platform, layers, diffIds);

    /// <summary>Only one member may qualify, in its original layer on replay.</summary>
    internal bool AllowInLayer(int layer) => !seen && (expected is null || expected.Modules.Layer == layer);

    /// <summary>Complete only after the reader verifies every blob, layer budget and diff ID.</summary>
    internal CorrettoBase? Finish(string platform, JsonElement layers, ImmutableArray<string> diffIds, string? javaHome,
        IReadOnlyDictionary<string, ObservedFile> merged)
    {
        if (unresolved.Count != 0)
            throw new InvalidDataException("Unresolved Corretto module alias.");
        if (!merged.TryGetValue(CorrettoBase.ModulePath, out var modules)
            || OciReader.Ancestors(modules.Path).Any(p => !merged.TryGetValue(p, out var parent) || parent.Type != "directory")
            || (expected is not null && (modules != expected.Modules || javaHome != expected.JavaHome)))
            throw new InvalidDataException("Corretto modules differ from the verified base.");
        return expected is null ? new(platform, CorrettoBase.LayerDigests(layers), diffIds, modules, javaHome) : null;
    }

    /// <summary>
    /// Check every operation, including ones later hidden by the merge. The ordinary base aliases
    /// (default-jvm and jre) may exist but no member can write through a linked parent.
    /// </summary>
    internal void CheckMember(TarEntry entry, string item, int layer, TarBudgetReadStream preflight,
        IReadOnlyDictionary<string, ObservedFile> merged)
    {
        foreach (string ancestor in OciReader.Ancestors(item))
            if (merged.TryGetValue(ancestor, out var parent) && parent.Type != "directory")
                throw new InvalidDataException("Corretto image member has a non-directory ancestor.");

        if (item.Equals(CorrettoBase.ModulePath, StringComparison.OrdinalIgnoreCase))
        {
            if (seen || entry.Name != CorrettoBase.ModulePath || entry.EntryType != TarEntryType.RegularFile
                || entry.Length != preflight.ModuleLength || OciReader.Ancestors(item).Any(path => !merged.ContainsKey(path)))
                throw new InvalidDataException("The Corretto modules member must be unique and canonical.");
            seen = true;
        }
        else if (preflight.ModuleLength is not null || item.StartsWith(CorrettoBase.ModulePath + "/", StringComparison.Ordinal)
            || (entry.EntryType != TarEntryType.Directory && CorrettoBase.ModulePath.StartsWith(item + "/", StringComparison.Ordinal))
            || (IsRuntimeAlias(item) && (merged.ContainsKey(item) || layer >= expected?.Layers.Length
                || entry.EntryType != TarEntryType.SymbolicLink)))
            throw new InvalidDataException("Corretto module alias or substitution.");
    }

    private const string DefaultJvm = "usr/lib/jvm/default-jvm";
    private const string Jre = CorrettoBase.Home + "/jre";
    private static bool IsRuntimeAlias(string path) => path is DefaultJvm or Jre;

    private readonly Dictionary<string, HashSet<string>> dependents = new(StringComparer.Ordinal);
    private readonly HashSet<string> pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> unresolved = new(StringComparer.Ordinal);

    /// <summary>Invalidate links that traversed a removed link, including descendants removed by a whiteout.</summary>
    internal void Removing(ObservedFile file)
    {
        if (unresolved.Contains(file.Path))
            throw new InvalidDataException("Unresolved Corretto module alias.");
        if (file.LinkTarget is not null && dependents.TryGetValue(file.Path, out var affected))
            pending.UnionWith(affected);
    }

    /// <summary>
    /// Check each completed operation before the next one can hide it. Track even missing components
    /// so a later link definition rechecks forward references without scanning the whole archive.
    /// </summary>
    internal void CheckLinks(IReadOnlyDictionary<string, ObservedFile> merged, OciReader.Deadline deadline, ObservedFile? added = null)
    {
        if (added?.LinkTarget is not null)
            pending.Add(added.Path);
        if (added is not null && (added.LinkTarget is not null || unresolved.Count != 0)
            && dependents.TryGetValue(added.Path, out var affected))
            pending.UnionWith(affected);
        foreach (var path in pending)
        {
            deadline.Check();
            if (!merged.TryGetValue(path, out var link) || link.LinkTarget is null)
                continue;
            var (resolved, missingParent) = ResolveLink(link, merged, deadline);
            if (IsRuntimeAlias(path) ? resolved == CorrettoBase.Home : !ProtectsModules(resolved))
                unresolved.Remove(path);
            // A forward reference such as tool-bin/.. may denote an unrelated directory.
            // Never defer a previously resolved link exposed by removing its intermediary.
            else if (missingParent && (path == added?.Path || unresolved.Contains(path)))
                unresolved.Add(path);
            else
                throw new InvalidDataException("Corretto module alias or substitution.");
        }
        pending.Clear();
    }

    // Resolve solely within the image. Consume a linked component before the following "..".
    // Count total expansions, including repeated visits, to bound cycles and nested targets.
    private (string Path, bool MissingParent) ResolveLink(ObservedFile origin,
        IReadOnlyDictionary<string, ObservedFile> merged, OciReader.Deadline deadline)
    {
        int remaining = 40;
        bool missingParent = false;
        var result = Follow(origin);
        return (result, missingParent);

        string Follow(ObservedFile link)
        {
            var target = link.LinkTarget!;
            if (--remaining < 0 || target.Length == 0 || target.Length > OciReader.DefaultLimits.MaxPathLength)
                throw new InvalidDataException("Corretto link resolution exceeds the bounded profile.");
            var current = link.Type == "hardlink" || target.StartsWith('/') ? "" : OciReader.Parent(link.Path);
            var parts = target.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                if (part == ".")
                    continue;
                if (part == "..")
                {
                    if (current.Length > 0 && !merged.ContainsKey(current))
                        missingParent = true;
                    current = OciReader.Parent(current);
                    continue;
                }
                current = OciReader.Join(current, part);
                if (current.Length > OciReader.DefaultLimits.MaxPathLength)
                    throw new InvalidDataException("Corretto link path exceeds the bounded profile.");
                deadline.AccountMetadata(current, origin.Path);
                if (!dependents.TryGetValue(current, out var users))
                    dependents.Add(current, users = new(StringComparer.Ordinal));
                users.Add(origin.Path);
                if (merged.TryGetValue(current, out var next) && next.LinkTarget is not null)
                {
                    // A hard link to a symlink can re-anchor its relative text at another parent.
                    if (link.Type == "hardlink" && i == parts.Length - 1 && next.Type == "symlink")
                        throw new InvalidDataException("Ambiguous Corretto hard link to a symbolic link.");
                    current = Follow(next);
                }
                else if (IsRuntimeAlias(current))
                    current = CorrettoBase.Home;
            }
            return current;
        }
    }

    private static bool ProtectsModules(string path) => path.Length == 0 || path == CorrettoBase.ModulePath
        || CorrettoBase.ModulePath.StartsWith(path + "/", StringComparison.Ordinal);

    /// <summary>Whiteout victims include the enclosing directory for opaque markers, including image root.</summary>
    internal static void CheckWhiteout(string victim)
    {
        if (IsRuntimeAlias(victim) || ProtectsModules(victim))
            throw new InvalidDataException("Corretto modules cannot be hidden by a whiteout.");
    }
}
