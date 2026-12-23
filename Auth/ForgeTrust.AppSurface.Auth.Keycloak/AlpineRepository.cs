using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace ForgeTrust.AppSurface.Auth.Keycloak;

/// <summary>
/// Bounded APK v2 reader for the Corretto experiment. Verifies the original compressed member bytes,
/// never a re-encoded archive. No extraction, package scripts, network access or mirror key discovery.
/// </summary>
internal static class AlpineRepository
{
    internal const int IndexLimit = 8 << 20;
    internal const int PackageLimit = 16 << 20;
    private const int ExpandedLimit = 32 << 20;
    private const int ControlLimit = 256 << 10;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>Signed data member observation in image-relative coordinates, including symlink targets.</summary>
    internal sealed record Payload(string Path, string? Sha256, string? Link, int Mode, int Uid, int Gid, string Checksum);

    /// <summary>Verified package payloads and authenticated control scripts, keyed by leading-dot name.</summary>
    internal sealed record VerifiedPackage(string Architecture, IReadOnlyList<Payload> Files, string Checksum,
        IReadOnlyDictionary<string, Script> Scripts, string? Triggers, string InstalledRecord);

    /// <summary>Regular script content and metadata in the APK control or the installed script archive.</summary>
    internal sealed record Script(byte[] Bytes, UnixFileMode Mode, long Uid, long Gid);

    /// <summary>Authenticate the raw snapshot before reading even the candidate versions.</summary>
    internal static IReadOnlyList<AlpinePackage> Index(byte[] bytes, byte[] key, RuntimeUpdatePolicy policy,
        KeycloakResourceLimits limits, CancellationToken token)
    {
        Require(bytes.Length <= IndexLimit, "Oversized Alpine index.");
        var budget = new Budget(limits, token);
        var signature = Signature(bytes, policy, budget, out var offset);
        Authenticate(bytes.AsSpan(offset), signature, key, policy);
        var index = Member(bytes, ref offset, budget, ExpandedLimit, fragment: false);
        Require(offset == bytes.Length && index.Keys.All(x => x is "APKINDEX" or "DESCRIPTION"), "Invalid index layout.");
        return Inventory(Required(index, "APKINDEX"), installed: false, token);
    }

    /// <summary>Read the package records shared by APKINDEX and the installed database, ignoring per-file records.</summary>
    internal static IReadOnlyList<AlpinePackage> Inventory(byte[] bytes, bool installed, CancellationToken token)
    {
        var packages = new List<AlpinePackage>();
        var fields = new Dictionary<char, string>();
        foreach (var line in Utf8.GetString(bytes).Split('\n').Append(""))
        {
            token.ThrowIfCancellationRequested();
            if (line.Length != 0)
            {
                Require(line.Length is >= 2 and <= 65536 && line[1] == ':', "Invalid APK field.");
                if ("PVoACSDp".Contains(line[0]))
                    Require(fields.TryAdd(line[0], line[2..]), "Duplicate APK field.");
                continue;
            }

            if (fields.Count == 0)
                continue;
            Require(packages.Count < 65536, "Too many APK records.");
            var name = Field('P');
            if (installed || RuntimeUpdatePolicy.Names.Contains(name, StringComparer.Ordinal))
            {
                Require(long.TryParse(Field('S'), NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                    && size > 0, "Invalid APK size.");
                packages.Add(new(name, Field('V'), fields.GetValueOrDefault('o', name), Field('A'), Field('C'), size,
                    Parts('D'), Parts('p')));
            }
            fields.Clear();
        }

        Require(packages.Count > 0 || !installed, "Missing APK database.");
        return packages;

        string Field(char id) => fields.TryGetValue(id, out var value) && value.Length > 0
            ? value : throw new InvalidDataException("Missing APK field.");
        string[] Parts(char id) => fields.GetValueOrDefault(id, "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Verify signed control, index membership, declared dependencies and compressed data hash before payload inspection.</summary>
    internal static VerifiedPackage Package(byte[] bytes, AlpinePackage expected, byte[] key,
        RuntimeUpdatePolicy policy, KeycloakResourceLimits limits, CancellationToken token)
    {
        Require(bytes.Length == expected.Size && bytes.Length <= PackageLimit, "APK length differs.");
        var budget = new Budget(limits, token);
        var signature = Signature(bytes, policy, budget, out var offset);
        var start = offset;
        var scripts = new Dictionary<string, Script>(StringComparer.Ordinal);
        var control = Member(bytes, ref offset, budget, ControlLimit, fragment: true, scripts: scripts);
        var signed = bytes.AsSpan(start, offset - start);
        Authenticate(signed, signature, key, policy);
        // Q1 is the v2 repository's control-member identifier. It never replaces signature or SHA-256 checks.
        Require(expected.Checksum == "Q1" + Convert.ToBase64String(SHA1.HashData(signed)), "APK absent from signed index.");
        var fields = Utf8.GetString(Required(control, ".PKGINFO")).Split('\n')
            .Where(x => x.Length > 0 && !x.StartsWith('#')).Select(x => x.Split(" = ", 2)).ToArray();
        Require(fields.All(x => x.Length == 2), "Malformed APK control.");
        var values = fields.ToLookup(x => x[0], x => x[1], StringComparer.Ordinal);
        // The v3.24 per-target index expands busybox-binsh to A:<target>. Local apk add
        // records the control file's noarch. Keep both identities and require the same signed Q1.
        var arch = One("arch");
        Require(One("pkgname") == expected.Name && One("pkgver") == expected.Version && (arch == expected.Architecture || (expected.Name == "busybox-binsh" && arch == "noarch"))
            && (values.Contains("origin") ? One("origin") : expected.Name) == expected.Origin
            && Match("depend", expected.Dependencies) && Match("provides", expected.Provides), "APK metadata differs.");
        var triggerValues = values["triggers"].ToArray();
        Require(triggerValues.Length <= 1 && (triggerValues.Length == 0 || triggerValues[0].Length > 0), "Invalid APK triggers control value.");
        scripts.Remove(".PKGINFO");
        Require(scripts.Keys.All(AlpineScripts.IsControlScript), "Unsupported APK control entry.");
        Require(One("datahash") == Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan(offset))), "APK data differs.");
        var files = new List<Payload>();
        var members = Member(bytes, ref offset, budget, ExpandedLimit, fragment: false, files);
        Require(offset == bytes.Length && files.Count > 0, "Missing APK payload or unexpected trailing data.");
        var record = InstalledRecord(expected, values, members.Keys, files);
        return new(arch, files, expected.Checksum, scripts, triggerValues.SingleOrDefault(), record);

        string One(string field) => values[field].Count() == 1 ? values[field].First()
            : throw new InvalidDataException("Missing or duplicate APK control value.");
        bool Match(string field, string[] expectedValues) =>
            values[field].Order(StringComparer.Ordinal).SequenceEqual(expectedValues.Order(StringComparer.Ordinal));
    }

    // Alpine 3.24 writes the control fields in a fixed order, then groups files by directory.
    // Construct the expected record exclusively from authenticated control and data members.
    private static string InstalledRecord(AlpinePackage package, ILookup<string, string> control,
        IEnumerable<string> members, List<Payload> files)
    {
        var rows = new List<string>
        {
            "C:" + package.Checksum, "P:" + package.Name, "V:" + package.Version, "A:" + control["arch"].Single(),
            "S:" + package.Size.ToString(CultureInfo.InvariantCulture)
        };
        foreach (var (field, key) in new (char, string)[]
        {
            ('I', "size"), ('T', "pkgdesc"), ('U', "url"), ('L', "license"), ('o', "origin"),
            ('m', "maintainer"), ('t', "builddate"), ('c', "commit"), ('k', "provider_priority"),
            ('D', "depend"), ('p', "provides"), ('i', "install_if"), ('r', "replaces")
        })
            if (control.Contains(key))
                rows.Add(field + ":" + string.Join(' ', control[key]));

        var paths = files.Select(x => x.Path).ToHashSet(StringComparer.Ordinal);
        var groups = files.ToLookup(x => x.Path[..x.Path.LastIndexOf('/')], StringComparer.Ordinal);
        var directories = members.Where(path => !paths.Contains(path)).Union(groups.Select(group => group.Key), StringComparer.Ordinal);
        foreach (var directory in directories)
        {
            rows.Add("F:" + directory);
            foreach (var file in groups[directory])
            {
                rows.Add("R:" + file.Path[(directory.Length + 1)..]);
                if (file.Mode != 420 || file.Uid != 0 || file.Gid != 0)
                    rows.Add(FormattableString.Invariant($"a:{file.Uid}:{file.Gid}:{Convert.ToString(file.Mode, 8)}"));
                rows.Add("Z:" + file.Checksum);
            }
        }
        return string.Join('\n', rows);
    }

    // apk-tools serializes this legacy Q1 file identifier alongside each R row. The signed data
    // member and independent final file comparison continue to use SHA-256.
    private static string FileChecksum(byte[] bytes) => "Q1" + Convert.ToBase64String(SHA1.HashData(bytes));

    private static byte[] Signature(byte[] bytes, RuntimeUpdatePolicy policy, Budget budget, out int offset)
    {
        offset = 0;
        var signature = Member(bytes, ref offset, budget, 16384, fragment: true);
        if (signature.Count != 1 || !signature.TryGetValue($".SIGN.{policy.Algorithm}.{policy.SigningKeyName}", out var value))
            throw Untrusted();
        return value;
    }

    private static void Authenticate(ReadOnlySpan<byte> signed, byte[] signature, byte[] key, RuntimeUpdatePolicy policy)
    {
        if (KeycloakSecurity.Hash(key) != policy.SigningFingerprint)
            throw Untrusted();
        var algorithm = policy.Algorithm switch
        {
            "RSA" => HashAlgorithmName.SHA1, // Legacy APK v2, explicit host approval required.
            "RSA256" => HashAlgorithmName.SHA256,
            "RSA512" => HashAlgorithmName.SHA512,
            _ => throw Untrusted()
        };
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(Utf8.GetString(key));
            if (rsa.KeySize < 2048 || !rsa.VerifyData(signed, signature, algorithm, RSASignaturePadding.Pkcs1))
                throw Untrusted();
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw Untrusted();
        }
    }

    private static KeycloakSecurityException Untrusted() => KeycloakDiagnostics.Failure(KeycloakFailureCode.ProvenanceRejected,
        KeycloakSafePhase.Acquisition, RuntimeUpdatePolicy.Template, KeycloakEffectState.None,
        "Check the approved Alpine runtime key, signature and algorithm.");

    private static byte[] Required(Dictionary<string, byte[]> members, string name) =>
        members.GetValueOrDefault(name) ?? throw new InvalidDataException("Missing APK member.");

    /// <summary>Read one complete, bounded installed scripts archive without executing any script.</summary>
    internal static Dictionary<string, Script> ScriptArchive(byte[] bytes, KeycloakResourceLimits limits, CancellationToken token)
    {
        var budget = new Budget(limits, token);
        Require(bytes.Length <= limits.MaxMaterialBytes && bytes.Length <= ExpandedLimit
            && GzipLength(bytes, 0, ExpandedLimit, token) == bytes.Length, "Invalid Alpine scripts archive.");
        var scripts = new Dictionary<string, Script>(StringComparer.Ordinal);
        int offset = 0;
        Member(bytes, ref offset, budget, ExpandedLimit, fragment: false, scripts: scripts);
        return scripts;
    }

    private static Dictionary<string, byte[]> Member(byte[] source, ref int offset, Budget budget, int ceiling,
        bool fragment, List<Payload>? files = null, Dictionary<string, Script>? scripts = null)
    {
        budget.Token.ThrowIfCancellationRequested();
        var length = fragment ? GzipLength(source, offset, ceiling, budget.Token) : source.Length - offset;
        Require(!fragment || length < source.Length - offset, "Truncated APK fragment.");
        using var input = new MemoryStream(source, offset, length, writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var tar = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = gzip.Read(buffer)) > 0)
        {
            budget.Token.ThrowIfCancellationRequested();
            Require(tar.Length + read <= ceiling && (budget.Bytes -= read) >= 0, "APK expansion exceeds profile.");
            tar.Write(buffer, 0, read);
        }

        offset += length;
        // APK v2 signature and control are tar fragments without end markers.
        if (fragment)
            tar.Write(new byte[1024]);
        tar.Position = 0;
        using var bounded = new TarBudgetReadStream(tar, ceiling + 1024, scripts is null ? ceiling : ControlLimit, budget.Entries);
        using var reader = new TarReader(bounded, leaveOpen: true);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        while (reader.GetNextEntry() is { } entry)
        {
            budget.Token.ThrowIfCancellationRequested();
            var directory = entry.EntryType == TarEntryType.Directory;
            var name = directory ? entry.Name.TrimEnd('/') : entry.Name;
            Require(--budget.Entries >= 0 && name.Length <= 4096 && !name.Contains('\\')
                && !name.Split('/').Any(x => x is "" or "." or "..") && result.TryAdd(name, []), "Unsafe APK path.");
            if (files is not null && directory)
                continue;
            Require(files is null || name.Contains('/'), "Alpine payload must be in a directory.");
            if (files is not null && entry.EntryType == TarEntryType.SymbolicLink)
            {
                Require(entry.LinkName.Length > 0 && !entry.LinkName.Split('/').Contains(".."), "Unsafe APK link.");
                files.Add(new(name, null, entry.LinkName, (int)entry.Mode, entry.Uid, entry.Gid, FileChecksum(Utf8.GetBytes(entry.LinkName))));
                continue;
            }
            Require(entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile, "Unsupported APK member.");
            var data = new byte[checked((int)entry.Length)];
            if (data.Length > 0)
                entry.DataStream!.ReadExactly(data);
            if (files is null)
            {
                result[name] = data;
                scripts?.Add(name, new(data, entry.Mode, entry.Uid, entry.Gid));
            }
            else
                files.Add(new(name, KeycloakSecurity.Hash(data), null, (int)entry.Mode, entry.Uid, entry.Gid, FileChecksum(data)));
        }
        bounded.Finish();
        return result;
    }

    // GZipStream joins consecutive members. Find the boundary of one flag-free frame
    // without reading into the following stream, then validate the full gzip frame in Member.
    private static int GzipLength(byte[] bytes, int start, int ceiling, CancellationToken token)
    {
        Require(bytes.Length - start >= 18 && bytes.AsSpan(start, 4).SequenceEqual(new byte[] { 31, 139, 8, 0 }),
            "Unsupported APK gzip header.");
        using var input = new SingleByteStream(bytes, start + 10, Math.Min(bytes.Length - start - 10, ceiling));
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        Span<byte> buffer = stackalloc byte[2048];
        int read, expanded = 0;
        while ((read = deflate.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            Require((expanded += read) <= ceiling, "Oversized APK fragment.");
        }
        return checked((int)input.Position + 18);
    }

    private sealed class SingleByteStream(byte[] bytes, int start, int count) : MemoryStream(bytes, start, count, false)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(1, count));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(1, buffer.Length)]);
    }

    private sealed class Budget(KeycloakResourceLimits limits, CancellationToken token)
    {
        internal readonly CancellationToken Token = token;
        internal int Entries = checked((int)limits.MaxArchiveEntries);
        internal long Bytes = Math.Min(limits.MaxArchiveExpandedBytes, ExpandedLimit);
    }

    private static void Require(bool valid, string message) => KeycloakSecurity.Require(valid, message);
}
