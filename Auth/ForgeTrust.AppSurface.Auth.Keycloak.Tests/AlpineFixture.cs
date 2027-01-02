using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

/// <summary>
/// Creates small, signed APK v2 snapshots entirely in memory. Each fixture owns an ephemeral key.
/// The payloads are marker files, not executable Alpine binaries or a production repository.
/// Repeated snapshots with the same arguments are stable for the lifetime of the fixture.
/// </summary>
public sealed class AlpineFixture : IDisposable
{
    /// <summary>The APK signature key name used by this fixture.</summary>
    internal const string KeyName = "test.rsa.pub";

    /// <summary>Inert markers for the signed BusyBox upgrade and trigger. No script is executed.</summary>
    internal const string UpgradeMarker = "# fixture: addgroup -S klogd\n";
    internal const string TriggerMarker = "# fixture trigger\n";

    /// <summary>A valid, empty installed scripts tar with its two terminating blocks.</summary>
    internal static byte[] EmptyScripts() => Gzip(new byte[1024]);

    private readonly RSA signingKey = RSA.Create(2048);

    private readonly Dictionary<string, SignedSnapshot> baselines = new(StringComparer.Ordinal);
    private readonly byte[] publicKey;

    /// <summary>Returns a private copy of the SPKI PEM bytes so image mutations stay local to the case.</summary>
    internal byte[] Key => [.. publicKey];

    /// <summary>Creates a class-scoped ephemeral signer. Use a separate instance for wrong-signer checks.</summary>
    public AlpineFixture()
    {
        publicKey = Encoding.ASCII.GetBytes(signingKey.ExportSubjectPublicKeyInfoPem() + "\n");
    }

    /// <summary>The raw records let a fixture seed an installed database with the exact signed package identities.</summary>
    internal sealed record SignedSnapshot(byte[] Index, Dictionary<string, byte[]> Packages, byte[] Records);

    /// <summary>Copies the initial signed repository for one APK architecture into a private set of buffers.</summary>
    /// <remarks>Only the default snapshot is shared within the sequential xUnit class. Build replacements
    /// and control overrides with <see cref="Snapshot"/> so they cannot change the baseline.</remarks>
    internal SignedSnapshot CopyBaseline(string architecture)
    {
        if (!baselines.TryGetValue(architecture, out var baseline))
            baselines.Add(architecture, baseline = Snapshot(architecture));

        return new([.. baseline.Index],
            baseline.Packages.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), baseline.Packages.Comparer),
            [.. baseline.Records]);
    }

    /// <summary>
    /// Builds a signed index and packages keyed by their APK filenames. An alternate BusyBox version
    /// adds its three origin-related packages to the index for candidate-selection tests. The
    /// index and control architecture overrides for binsh are independent.
    /// </summary>
    internal SignedSnapshot Snapshot(
        string architecture = "x86_64",
        string busyboxVersion = "1.37.0-r34",
        string? alternateBusybox = null,
        bool busyboxUpgrade = false,
        bool noarchBinshIndex = false,
        string binshControlArchitecture = "noarch")
    {
        var definitions = new List<PackageDefinition>
        {
            new("libcrypto3", "3.5.10-r0", "openssl", ["so:libz.so.1"], ["so:libcrypto.so.3=3"]),
            new("libssl3", "3.5.10-r0", "openssl", ["so:libcrypto.so.3"], ["so:libssl.so.3=3"]),
            new("zlib", "1.4-r0", "zlib", [], ["so:libz.so.1=1"]),
        };
        AddBusybox(definitions, busyboxVersion);
        if (alternateBusybox is not null)
        {
            if (alternateBusybox == busyboxVersion)
                throw new ArgumentException("The alternate BusyBox version must differ.", nameof(alternateBusybox));

            AddBusybox(definitions, alternateBusybox);
        }

        var packages = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var index = new StringBuilder();
        foreach (var definition in definitions.OrderBy(x => x.Name, StringComparer.Ordinal)
                     .ThenBy(x => x.Version, StringComparer.Ordinal))
        {
            var data = Archive(writer => WriteFile(writer, $"usr/share/fixture/{definition.Name}", Encoding.UTF8.GetBytes(definition.Version)));
            var control = Control(definition, definition.Name == "busybox-binsh" ? binshControlArchitecture : architecture, data,
                busyboxUpgrade && definition.Name == "busybox");
            var package = Sign(control).Concat(data).ToArray();
            packages.Add($"{definition.Name}-{definition.Version}.apk", package);
            var indexArch = noarchBinshIndex && definition.Name == "busybox-binsh" ? "noarch" : architecture;
            AppendIndex(index, definition, indexArch, control, package.Length);
        }

        var records = Encoding.UTF8.GetBytes(index.ToString());
        var indexMember = Archive(writer => WriteFile(writer, "APKINDEX", records));
        return new(Sign(indexMember), packages, records);
    }

    /// <inheritdoc />
    public void Dispose() => signingKey.Dispose();

    private static void AddBusybox(List<PackageDefinition> packages, string version)
    {
        packages.Add(new("busybox", version, "busybox", [], [$"cmd:busybox={version}"]));
        packages.Add(new("busybox-binsh", version, "busybox", [$"busybox={version}"], [$"cmd:sh={version}"]));
        packages.Add(new("ssl_client", version, "busybox",
            [$"busybox={version}", "so:libcrypto.so.3", "so:libssl.so.3"], [$"cmd:ssl_client={version}"]));
    }

    private static byte[] Control(PackageDefinition package, string architecture, byte[] data, bool upgrade)
    {
        var info = new StringBuilder()
            .AppendLine($"pkgname = {package.Name}")
            .AppendLine($"pkgver = {package.Version}")
            .AppendLine($"pkgdesc = Synthetic {package.Name}")
            .AppendLine($"arch = {architecture}")
            .AppendLine($"origin = {package.Origin}")
            .AppendLine("license = MIT")
            .AppendLine($"size = {Encoding.UTF8.GetByteCount(package.Version).ToString(CultureInfo.InvariantCulture)}")
            .AppendLine("builddate = 0");
        foreach (var dependency in package.Dependencies)
            info.AppendLine($"depend = {dependency}");
        foreach (var provided in package.Provides)
            info.AppendLine($"provides = {provided}");

        if (upgrade)
            info.AppendLine("triggers = /bin /sbin");
        info.AppendLine($"datahash = {Convert.ToHexStringLower(SHA256.HashData(data))}");
        // APK metadata uses LF even when tests run on Windows.
        var bytes = Encoding.UTF8.GetBytes(info.ToString().Replace("\r\n", "\n", StringComparison.Ordinal));
        return Archive(writer =>
        {
            WriteFile(writer, ".PKGINFO", bytes);
            if (upgrade)
            {
                WriteFile(writer, ".post-upgrade", Encoding.UTF8.GetBytes(UpgradeMarker), mode: 493);
                WriteFile(writer, ".trigger", Encoding.UTF8.GetBytes(TriggerMarker), mode: 493);
            }
        }, fragment: true);
    }

    private static void AppendIndex(
        StringBuilder index,
        PackageDefinition package,
        string architecture,
        byte[] control,
        int size)
    {
        // APK v2 uses SHA-1 of the compressed control member for its Q1 membership identifier.
        // The RSA/SHA-256 signature and SHA-256 data hash provide separate integrity checks.
        var checksum = Convert.ToBase64String(SHA1.HashData(control));
        var installedSize = Encoding.UTF8.GetByteCount(package.Version).ToString(CultureInfo.InvariantCulture);
        index.Append("C:Q1").Append(checksum).Append('\n')
            .Append("P:").Append(package.Name).Append('\n')
            .Append("V:").Append(package.Version).Append('\n')
            .Append("A:").Append(architecture).Append('\n')
            .Append("S:").Append(size.ToString(CultureInfo.InvariantCulture)).Append('\n')
            .Append("I:").Append(installedSize).Append('\n')
            .Append("T:Synthetic ").Append(package.Name).Append('\n')
            .Append("L:MIT\n")
            .Append("o:").Append(package.Origin).Append('\n');
        if (package.Dependencies.Length != 0)
            index.Append("D:").AppendJoin(' ', package.Dependencies).Append('\n');
        if (package.Provides.Length != 0)
            index.Append("p:").AppendJoin(' ', package.Provides).Append('\n');
        index.Append('\n');
    }

    /// <summary>Sign a raw gzip member. Tests may supply an unsupported label or an extra signer to check rejection.</summary>
    internal byte[] Sign(byte[] compressed, string algorithm = "RSA256", bool extraSigner = false)
    {
        var hash = algorithm switch
        {
            "RSA" => HashAlgorithmName.SHA1,
            "RSA512" => HashAlgorithmName.SHA512,
            _ => HashAlgorithmName.SHA256
        };
        var signature = signingKey.SignData(compressed, hash, RSASignaturePadding.Pkcs1);
        var signatureMember = Archive(writer =>
        {
            WriteFile(writer, $".SIGN.{algorithm}.{KeyName}", signature);
            if (extraSigner)
                WriteFile(writer, $".SIGN.{algorithm}.other.rsa.pub", signature);
        }, fragment: true);
        return signatureMember.Concat(compressed).ToArray();
    }

    /// <summary>Write a regular member with fixed timestamp and explicit Unix metadata.</summary>
    internal static void WriteFile(TarWriter writer, string name, byte[] bytes, int mode = 420, int uid = 0, int gid = 0)
    {
        using var data = new MemoryStream(bytes, writable: false);
        writer.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = data,
            ModificationTime = DateTimeOffset.UnixEpoch,
            Mode = (UnixFileMode)mode,
            Uid = uid,
            Gid = gid
        });
    }

    /// <summary>Create a gzip member, omitting the tar trailer only for APK v2 signature and control fragments.</summary>
    internal static byte[] Archive(Action<TarWriter> write, bool fragment = false)
    {
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, TarEntryFormat.Ustar, leaveOpen: true))
            write(writer);
        var tar = output.ToArray();
        return Gzip(fragment ? tar[..^1024] : tar);
    }

    private static byte[] Gzip(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(bytes);
        return output.ToArray();
    }

    private sealed record PackageDefinition(
        string Name,
        string Version,
        string Origin,
        string[] Dependencies,
        string[] Provides);
}
