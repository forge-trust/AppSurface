using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using static ForgeTrust.AppSurface.Auth.Keycloak.Tests.AlpineFixture;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

/// <summary>Authenticate synthetic APK v2 members before exercising their structure and installed metadata.</summary>
public sealed class AlpineSignedArchiveTests : IDisposable
{
    private readonly AlpineFixture signer = new();
    private static readonly KeycloakResourceLimits Limits = new(1 << 20, 64, 1 << 20, 1 << 20, 10);

    /// <inheritdoc />
    public void Dispose() => signer.Dispose();

    /// <summary>Each supported algorithm must match the sole signature and the caller's explicit policy.</summary>
    [Fact]
    public void IndexRequiresOneMatchingSignature()
    {
        var index = Archive(writer =>
        {
            WriteFile(writer, "DESCRIPTION", "fixture"u8.ToArray());
            WriteFile(writer, "APKINDEX", Record(123, "Q1" + Convert.ToBase64String(new byte[20])));
        });
        foreach (var algorithm in new[] { "RSA", "RSA256", "RSA512" })
        {
            var signed = signer.Sign(index, algorithm);
            var package = Assert.Single(ReadIndex(signed, algorithm));
            Assert.Equal("busybox", package.Name);
            Assert.Equal(123, package.Size);
            Reject(signed, algorithm == "RSA" ? "RSA256" : "RSA");
        }

        Reject(signer.Sign(index, extraSigner: true), "RSA256");
        Reject(signer.Sign(index, "RSA999"), "RSA999");

        void Reject(byte[] signed, string algorithm)
        {
            var failure = Assert.Throws<KeycloakSecurityException>(() => ReadIndex(signed, algorithm));
            Assert.Equal(KeycloakFailureCode.ProvenanceRejected, failure.Code);
        }
    }

    /// <summary>Authentication does not authorize unrelated members or an index with only a description.</summary>
    [Fact]
    public void SignedIndexRequiresExactlyOneInventory()
    {
        var missing = signer.Sign(Archive(writer => WriteFile(writer, "DESCRIPTION", [])));
        var extra = signer.Sign(Archive(writer =>
        {
            WriteFile(writer, "APKINDEX", []);
            WriteFile(writer, "unexpected", []);
        }));
        Assert.Equal("Missing APK member.", Assert.Throws<InvalidDataException>(() => ReadIndex(missing)).Message);
        Assert.Equal("Invalid index layout.", Assert.Throws<InvalidDataException>(() => ReadIndex(extra)).Message);
    }

    /// <summary>Bound each record before consuming its fields, including ignored descriptions.</summary>
    [Fact]
    public void SignedInventoryEnforcesFieldAndSizeBoundaries()
    {
        var description = "T:" + new string('x', 65534);
        Assert.Equal(1, Assert.Single(Parse(description, "1")).Size);
        foreach (var invalid in new[] { "T", description + "x" })
            Assert.Equal("Invalid APK field.", Assert.Throws<InvalidDataException>(() => Parse(invalid, "1")).Message);
        foreach (var size in new[] { "0", "-1", "9223372036854775808" })
            Assert.Equal("Invalid APK size.", Assert.Throws<InvalidDataException>(() => Parse("T:", size)).Message);
        Assert.Equal("Missing APK field.", Assert.Throws<InvalidDataException>(() => Parse("T:", "")).Message);

        IReadOnlyList<AlpinePackage> Parse(string field, string size)
        {
            var rows = Encoding.UTF8.GetBytes($"P:busybox\nV:1.37.0-r35\nA:x86_64\nC:Q1fixture\n{field}\nS:{size}\n");
            return ReadIndex(signer.Sign(Archive(writer => WriteFile(writer, "APKINDEX", rows))));
        }
    }

    /// <summary>Reconstruct installed ownership, permissions and link checksums from the signed data member.</summary>
    [Fact]
    public void PackagePreservesDirectoryAndNonDefaultFileMetadata()
    {
        var package = ReadPackage(writer =>
        {
            writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "usr/bin/"));
            WriteFile(writer, "usr/bin/busybox", [1], mode: 493);
            WriteFile(writer, "usr/bin/owner", [2], uid: 1000);
            WriteFile(writer, "usr/bin/group", [3], gid: 42);
            writer.WriteEntry(new UstarTarEntry(TarEntryType.SymbolicLink, "usr/bin/sh")
            {
                LinkName = "busybox",
                Mode = (UnixFileMode)511
            });
        }, "triggers = /bin /sbin\n");
        Assert.Equal("/bin /sbin", package.Triggers);
        Assert.Equal(4, package.Files.Count);
        var link = Assert.Single(package.Files, x => x.Path == "usr/bin/sh");
        Assert.Null(link.Sha256);
        Assert.Equal("busybox", link.Link);
        Assert.Contains("F:usr/bin\nR:busybox\na:0:0:755\n", package.InstalledRecord);
        Assert.Contains("R:owner\na:1000:0:644\n", package.InstalledRecord);
        Assert.Contains("R:group\na:0:42:644\n", package.InstalledRecord);
        var expected = Convert.ToBase64String(SHA1.HashData("busybox"u8));
        Assert.EndsWith($"R:sh\na:0:0:777\nZ:Q1{expected}", package.InstalledRecord);
    }

    /// <summary>Reject ambiguous signed controls even with a matching index and data hash.</summary>
    [Fact]
    public void PackageRejectsDuplicateOrEmptyControlFields()
    {
        foreach (var fields in new[] { "triggers = \n", "triggers = /bin\ntriggers = /sbin\n" })
            Assert.Equal("Invalid APK triggers control value.", Reject(fields));
        Assert.Equal("Missing or duplicate APK control value.", Reject("arch = x86_64\n"));
        Assert.Equal("Malformed APK control.", Reject("unstructured\n"));

        string Reject(string fields) => Assert.Throws<InvalidDataException>(() =>
            ReadPackage(writer => WriteFile(writer, "usr/bin/busybox", [1]), fields)).Message;
    }

    /// <summary>Reject a signed payload with an unsafe link, alias, duplicate path or no file.</summary>
    [Fact]
    public void PackageRejectsAmbiguousPayloads()
    {
        foreach (var path in new[] { "usr/../bin/sh", @"usr\bin\sh", "usr//bin/sh", "./bin/sh" })
            Reject(writer => WriteFile(writer, path, [1]), "Unsafe APK path.");
        Reject(writer =>
        {
            WriteFile(writer, "bin/sh", [1]);
            WriteFile(writer, "bin/sh", [2]);
        }, "Unsafe APK path.");
        Reject(writer => writer.WriteEntry(new UstarTarEntry(TarEntryType.SymbolicLink, "bin/sh")
        { LinkName = "../usr/bin/busybox" }), "Unsafe APK link.");
        Reject(writer => writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "usr/bin/")),
            "Missing APK payload or unexpected trailing data.");

        void Reject(Action<TarWriter> payload, string expected) =>
            Assert.Equal(expected, Assert.Throws<InvalidDataException>(() => ReadPackage(payload)).Message);
    }

    private AlpineRepository.VerifiedPackage ReadPackage(Action<TarWriter> payload, string fields = "")
    {
        var data = Archive(payload);
        var info = "pkgname = busybox\npkgver = 1.37.0-r35\narch = x86_64\n" + fields
            + $"datahash = {KeycloakSecurity.Hash(data)}\n";
        var control = Archive(writer => WriteFile(writer, ".PKGINFO", Encoding.UTF8.GetBytes(info)), fragment: true);
        byte[] bytes = [.. signer.Sign(control), .. data];
        var checksum = "Q1" + Convert.ToBase64String(SHA1.HashData(control));
        var index = signer.Sign(Archive(writer => WriteFile(writer, "APKINDEX", Record(bytes.Length, checksum))));
        var expected = Assert.Single(ReadIndex(index));
        return AlpineRepository.Package(bytes, expected, signer.Key, Policy("RSA256"), Limits, default);
    }

    private static byte[] Record(int size, string checksum) => Encoding.UTF8.GetBytes(
        FormattableString.Invariant($"P:busybox\nV:1.37.0-r35\nA:x86_64\nS:{size}\nC:{checksum}\n"));

    private IReadOnlyList<AlpinePackage> ReadIndex(byte[] bytes, string algorithm = "RSA256") =>
        AlpineRepository.Index(bytes, signer.Key, Policy(algorithm), Limits, default);

    private RuntimeUpdatePolicy Policy(string algorithm) => new(1, "fixture-owner", new string('a', 64),
        "linux/amd64", "https://fixtures.example/alpine/v3.24/main/x86_64/", KeyName,
        KeycloakSecurity.Hash(signer.Key), algorithm, 86400, []);
}
