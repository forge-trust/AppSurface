using System.Collections.Immutable;
using System.Formats.Tar;
using System.Text;
using System.Text.Json;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>
/// In-memory evidence measured from the authorized runtime archive. A final image must retain
/// every compressed layer in order, every uncompressed diff ID and the original regular file.
/// No recipe field, image label or local tag supplies this evidence.
/// </summary>
internal sealed record CorrettoBase(ImmutableArray<string> Layers, ImmutableArray<string> DiffIds, ObservedFile Modules, string? JavaHome)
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

    /// <summary>Reject substituted, missing, reordered and recompressed layers before granting any member allowance.</summary>
    internal void RequirePrefix(string platform, JsonElement layers, ImmutableArray<string> diffIds)
    {
        if (platform != "linux/arm64" || !diffIds.AsSpan().StartsWith(DiffIds.AsSpan())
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
    internal CorrettoBase? Finish(JsonElement layers, ImmutableArray<string> diffIds, string? javaHome,
        IReadOnlyDictionary<string, ObservedFile> merged)
    {
        if (!merged.TryGetValue(CorrettoBase.ModulePath, out var modules)
            || OciReader.Ancestors(modules.Path).Any(p => !merged.TryGetValue(p, out var parent) || parent.Type != "directory")
            || (expected is not null && (modules != expected.Modules || javaHome != expected.JavaHome)))
            throw new InvalidDataException("Corretto modules differ from the verified base.");
        return expected is null ? new(CorrettoBase.LayerDigests(layers), diffIds, modules, javaHome) : null;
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
                || entry.EntryType != TarEntryType.SymbolicLink))
            || IsModuleLink(entry, item))
            throw new InvalidDataException("Corretto module alias or substitution.");
    }

    private const string DefaultJvm = "usr/lib/jvm/default-jvm";
    private const string Jre = CorrettoBase.Home + "/jre";
    private static bool IsRuntimeAlias(string path) => path is DefaultJvm or Jre;

    // Tar hard links are root-relative. Symlink targets are relative to the containing directory
    // unless absolute. Never resolve image paths against the host filesystem.
    private static bool IsModuleLink(TarEntry entry, string item)
    {
        if (entry.EntryType is not (TarEntryType.SymbolicLink or TarEntryType.HardLink))
            return false;
        var target = entry.LinkName.TrimEnd('/');
        var parent = item.LastIndexOf('/');
        var parts = entry.EntryType == TarEntryType.SymbolicLink && !target.StartsWith('/') && parent > 0
            ? item[..parent].Split('/').ToList() : [];
        var segments = target.Split('/').Where(static part => part is not ("" or "."));
        foreach (var part in segments)
        {
            if (part == "..")
            {
                if (parts.Count > 0)
                    parts.RemoveAt(parts.Count - 1);
            }
            else if (part == "default-jvm" && parts is ["usr", "lib", "jvm"])
                parts.Add("java-21-amazon-corretto");
            else if (part != "jre" || parts is not ["usr", "lib", "jvm", "java-21-amazon-corretto"])
                parts.Add(part);
        }
        // A link to a parent creates another route to the file even when the child was
        // declared first. Only the stock JVM aliases may point at the canonical Java home.
        var resolved = string.Join('/', parts);
        if (IsRuntimeAlias(item))
            return resolved != CorrettoBase.Home;
        return resolved == CorrettoBase.ModulePath || CorrettoBase.ModulePath.StartsWith(resolved + "/", StringComparison.Ordinal);
    }

    /// <summary>Whiteout victims include the enclosing directory for opaque markers, including image root.</summary>
    internal static void CheckWhiteout(string victim)
    {
        if (victim.Length == 0 || IsRuntimeAlias(victim) || victim == CorrettoBase.ModulePath || CorrettoBase.ModulePath.StartsWith(victim + "/", StringComparison.Ordinal))
            throw new InvalidDataException("Corretto modules cannot be hidden by a whiteout.");
    }
}
