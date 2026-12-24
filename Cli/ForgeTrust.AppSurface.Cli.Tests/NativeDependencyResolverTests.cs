using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class NativeDependencyResolverTests
{
    private const string ContainerRoot = "/src/tests/Fixture/bin/Release/net10.0";
    private const string Image = "mcr.microsoft.com/dotnet/sdk@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e";
    private const string Loader = "/usr/lib/aarch64-linux-gnu/ld-linux-aarch64.so.1";
    private const string Libc = "/usr/lib/aarch64-linux-gnu/libc.so.6";

    [Fact]
    public async Task AllowsPureManagedOutputButChecksEveryNativeLibrary()
    {
        using var fixture = new Fixture();
        fixture.Write("managed.dll", [0x4d, 0x5a, 0, 0]);
        var emptyClosure = await fixture.ValidateAsync();
        Assert.Matches("^[0-9a-f]{64}$", emptyClosure);
        Assert.Equal(emptyClosure, await fixture.ValidateAsync());

        fixture.Write("runtimes/libcontrol.so", [1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
        fixture.Write("runtimes/libcontrol.so", Elf([]));
        Assert.NotEqual(emptyClosure, await fixture.ValidateAsync());
    }

    [Fact]
    public async Task RejectsMissingTransitiveLibraryAndScratchRunpath()
    {
        using var fixture = new Fixture();
        fixture.Write("app", Elf(["libcontrol.so"], "$ORIGIN", executable: true));
        fixture.Write("libcontrol.so", Elf(["libchild.so"], "/tmp/scratch", runpath: true));
        fixture.Write("libchild.so", Elf([]));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
        Assert.DoesNotContain(fixture.Probed, path => path.StartsWith("/tmp/", StringComparison.Ordinal));

        fixture.Write("libcontrol.so", Elf(["libmissing.so"], "$ORIGIN", runpath: true));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Fact]
    public async Task ValidatesRecursiveClosureAndBindsBytesDeterministically()
    {
        using var fixture = new Fixture();
        fixture.Write("app", Elf(["libcontrol.so"], "$ORIGIN/private", executable: true));
        fixture.Write("private/libcontrol.so", Elf(["libchild.so", "libc.so.6"]));
        fixture.Write("private/libchild.so", Elf([]));

        var first = await fixture.ValidateAsync();
        Assert.Matches("^[0-9a-f]{64}$", first);
        Assert.Equal(first, await fixture.ValidateAsync());

        fixture.Write("private/libchild.so", Elf([], extraTag: (30, 8)));
        var afterChildChange = await fixture.ValidateAsync();
        Assert.NotEqual(first, afterChildChange);
        fixture.ImageFiles[Libc] = Elf([], extraTag: (30, 8));
        Assert.NotEqual(afterChildChange, await fixture.ValidateAsync());
    }

    [Fact]
    public async Task RunpathIsDirectOnlyAndRpathIsInherited()
    {
        using var fixture = new Fixture();
        fixture.Write("app", Elf(["libcontrol.so"], "${ORIGIN}/private", runpath: true, executable: true));
        fixture.Write("private/libcontrol.so", Elf(["libchild.so"]));
        fixture.Write("private/libchild.so", Elf([]));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());

        fixture.Write("app", Elf(["libcontrol.so"], "${ORIGIN}/private", executable: true));
        Assert.Matches("^[0-9a-f]{64}$", await fixture.ValidateAsync());
    }

    [Theory]
    [InlineData("/tmp/scratch")]
    [InlineData("$ORIGIN/../../outside")]
    [InlineData("$ORIGIN/../net10.0")]
    [InlineData("$ORIGIN/missing/../private")]
    [InlineData("$ORIGIN/missing")]
    [InlineData("$ORIGIN/$LIB")]
    [InlineData(".")]
    [InlineData("$ORIGIN:")]
    [InlineData("/tmp/../src/tests/Fixture/bin/Release/net10.0")]
    public async Task RejectsTransitiveSearchPathsOutsideSealedRoots(string path)
    {
        using var fixture = new Fixture();
        fixture.Write("app", Elf(["libcontrol.so"], "$ORIGIN", executable: true));
        fixture.Write("libcontrol.so", Elf(["libchild.so"], path, runpath: true));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
        Assert.DoesNotContain(fixture.Probed, value => value.Contains("scratch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RejectsAmbiguousAndMissingDependencies()
    {
        using var fixture = new Fixture();
        fixture.Write("app", Elf(["libc.so.6"], "$ORIGIN", executable: true));
        fixture.Write("libc.so.6", Elf([]));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
        File.Delete(TestPathUtils.PathUnder(fixture.Root, "libc.so.6"));
        Assert.Matches("^[0-9a-f]{64}$", await fixture.ValidateAsync());

        fixture.Write("app", Elf(["missing.so"], "$ORIGIN", executable: true));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Theory]
    [InlineData("machine")]
    [InlineData("truncated")]
    [InlineData("filter")]
    [InlineData("nodeflib")]
    [InlineData("needed-path")]
    [InlineData("not-elf")]
    public async Task RejectsUnsupportedOrMalformedElf(string mutation)
    {
        using var fixture = new Fixture();
        var bytes = Elf(mutation == "needed-path" ? ["/tmp/libbad.so"] : [],
            extraTag: mutation switch
            {
                "filter" => (0x7fffffff, 1),
                "nodeflib" => (0x6ffffffb, 0x800),
                _ => null
            });
        if (mutation == "machine")
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(18), 62);
        }

        if (mutation == "truncated")
        {
            bytes = bytes[..40];
        }

        fixture.Write("control.so", mutation == "not-elf" ? [1, 2, 3] : bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Theory]
    [InlineData("hwcaps")]
    [InlineData("cache")]
    [InlineData("directory")]
    [InlineData("probe")]
    [InlineData("read")]
    public async Task RejectsIncompleteOrUnsupportedImageFacts(string failure)
    {
        using var fixture = new Fixture { Failure = failure };
        fixture.Write("app", Elf(["libc.so.6"], executable: true));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Fact]
    public async Task RejectsOutputHardwareDirectoriesAndLinks()
    {
        using var fixture = new Fixture();
        fixture.Write("app", Elf(["libcontrol.so"], "$ORIGIN", executable: true));
        fixture.Write("libcontrol.so", Elf([]));
        Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.Root, "glibc-hwcaps"));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
        Directory.Delete(TestPathUtils.PathUnder(fixture.Root, "glibc-hwcaps"));
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(TestPathUtils.PathUnder(fixture.Root, "alias.so"),
                TestPathUtils.PathUnder(fixture.Root, "libcontrol.so"));
            await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
        }
    }

    [Fact]
    public async Task RejectsInvalidRootsAndHonorsCancellation()
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeDependencyResolver.ValidateAsync(
            fixture.Root, "/tmp/bin/Release/net10.0", fixture.RunShellAsync, default));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NativeDependencyResolver.ValidateAsync(
            fixture.Root, ContainerRoot, fixture.RunShellAsync, cancellation.Token));
    }

    [Theory]
    [InlineData("/src/tests/Fixture/bin/Release/net8.0")]
    [InlineData("/src/tests/Fixture/bin/Release/net10.0")]
    [InlineData("/src/tests/Fixture-linux-arm64/bin/Release/net8.0")]
    public async Task AcceptsStockReleaseTargetFrameworkDirectories(string containerRoot)
    {
        using var fixture = new Fixture();
        fixture.Write("app", Elf(["libc.so.6"], interpreter: true));
        var digest = await NativeDependencyResolver.ValidateAsync(
            fixture.Root, containerRoot, fixture.RunShellAsync, default);
        Assert.Matches("^[0-9a-f]{64}$", digest);
    }

    [Theory]
    [InlineData("/src/tests/Fixture/bin/Debug/net8.0")]
    [InlineData("/src/tests/Fixture/bin/Release/net08.0")]
    [InlineData("/src/tests/Fixture/bin/Release/net8.0/extra")]
    [InlineData("/src/tests/../Fixture/bin/Release/net8.0")]
    [InlineData("/src//Fixture/bin/Release/net8.0")]
    [InlineData("/src/tests/Fixture/bin/Release/net100.0")]
    [InlineData("/src/tests/Fixture/bin/Release/net8.0-linux-arm64")]
    [InlineData("/src/tests/Fixture/bin/Release/net8.0\n")]
    public async Task RejectsNonStockContainerDirectories(string containerRoot)
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeDependencyResolver.ValidateAsync(
            fixture.Root, containerRoot, fixture.RunShellAsync, default));
    }

    [Theory]
    [InlineData("facts-marker")]
    [InlineData("missing-fact")]
    [InlineData("duplicate-fact")]
    [InlineData("cache-hash")]
    [InlineData("cache-header")]
    [InlineData("cache-count")]
    [InlineData("cache-overflow")]
    [InlineData("cache-trailer")]
    [InlineData("cache-entry")]
    [InlineData("cache-location")]
    [InlineData("cache-name")]
    public async Task RejectsMalformedLoaderFacts(string mutation)
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<InvalidDataException>(() => ValidateWithShellAsync(fixture, (arguments, output) =>
        {
            if (!arguments[1].Contains("--list-diagnostics", StringComparison.Ordinal))
            {
                return output;
            }

            return mutation switch
            {
                "facts-marker" => output.Replace("FACTS", "OTHER", StringComparison.Ordinal),
                "missing-fact" => output.Replace("version.version=\"2.39\"", "", StringComparison.Ordinal),
                "duplicate-fact" => output.Replace("dl_platform=\"aarch64\"", "dl_hwcaps_subdirs=\"\"", StringComparison.Ordinal),
                "cache-hash" => output.Replace(new string('a', 64), "invalid", StringComparison.Ordinal),
                "cache-header" => output.Replace("libs found in cache", "libraries", StringComparison.Ordinal),
                "cache-count" => output.Replace("1 libs found", "2 libs found", StringComparison.Ordinal),
                "cache-overflow" => output.Replace("1 libs found", "99999999999999999999 libs found", StringComparison.Ordinal),
                "cache-trailer" => output.Replace("Cache generated by: ldconfig", "unknown", StringComparison.Ordinal),
                "cache-entry" => output.Replace("(libc6,AArch64)", "(libc6,x86-64)", StringComparison.Ordinal),
                "cache-location" => output.Replace("/lib/aarch64-linux-gnu/libc.so.6", "/tmp/libc.so.6", StringComparison.Ordinal),
                "cache-name" => output.Replace("libc.so.6 (", ".. (", StringComparison.Ordinal),
                _ => throw new ArgumentOutOfRangeException(nameof(mutation))
            };
        }));
    }

    [Theory]
    [InlineData("missing-newline")]
    [InlineData("missing-line")]
    [InlineData("invalid-record")]
    [InlineData("outside-link")]
    [InlineData("noncanonical-link")]
    [InlineData("zero-size")]
    [InlineData("large-size")]
    [InlineData("invalid-size")]
    public async Task RejectsMalformedImageProbes(string mutation)
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<InvalidDataException>(() => ValidateWithShellAsync(fixture, (arguments, output) =>
        {
            if (!arguments[1].Contains("readlink -f", StringComparison.Ordinal))
            {
                return output;
            }

            return mutation switch
            {
                "missing-newline" => output.TrimEnd('\n'),
                "missing-line" => "",
                "invalid-record" => "X\n",
                "outside-link" => "F\t/tmp/loader\t4096\n",
                "noncanonical-link" => "F\t/lib/ld-linux-aarch64.so.1\t4096\n",
                "zero-size" => $"F\t{Loader}\t0\n",
                "large-size" => $"F\t{Loader}\t33554433\n",
                "invalid-size" => $"F\t{Loader}\tunknown\n",
                _ => throw new ArgumentOutOfRangeException(nameof(mutation))
            };
        }));
    }

    [Theory]
    [InlineData("invalid-base64")]
    [InlineData("short-read")]
    [InlineData("oversized-output")]
    public async Task RejectsInvalidImageReadResults(string mutation)
    {
        using var fixture = new Fixture();
        await Assert.ThrowsAsync<InvalidDataException>(() => ValidateWithShellAsync(fixture, (arguments, output) =>
        {
            if (!arguments[1].Contains("dd if=", StringComparison.Ordinal))
            {
                return output;
            }

            return mutation switch
            {
                "invalid-base64" => "!",
                "short-read" => Convert.ToBase64String([1, 2, 3]),
                "oversized-output" => new string('A', 8 * 1024 * 1024 + 1),
                _ => throw new ArgumentOutOfRangeException(nameof(mutation))
            };
        }));
    }

    private static Task<string> ValidateWithShellAsync(
        Fixture fixture, Func<IReadOnlyList<string>, string, string> transform) =>
        NativeDependencyResolver.ValidateAsync(fixture.Root, ContainerRoot, async (arguments, token) =>
            transform(arguments, await fixture.RunShellAsync(arguments, token)), default);

    [Fact]
    public async Task ResolvesSharedDependenciesAndDisconnectedCycles()
    {
        using var fixture = new Fixture();
        fixture.Write("app", Elf(["a.so", "b.so"], "$ORIGIN/./private", interpreter: true));
        fixture.Write("private/a.so", Elf(["shared.so"], soname: "a.so"));
        fixture.Write("private/b.so", Elf(["shared.so"], soname: "b.so"));
        fixture.Write("private/shared.so", Elf([]));
        fixture.Write("cycle/one.so", Elf(["two.so"], "$ORIGIN"));
        fixture.Write("cycle/two.so", Elf(["one.so"], "${ORIGIN}"));

        var digest = await fixture.ValidateAsync();
        Assert.Matches("^[0-9a-f]{64}$", digest);
        Assert.Equal(digest, await fixture.ValidateAsync());
    }

    [Fact]
    public async Task ResolvesParentWithinOutputAndIgnoresRpathWhenRunpathIsPresent()
    {
        using var fixture = new Fixture();
        fixture.Write("apps/app", Elf(["control.so"], "$ORIGIN/../private", runpath: true,
            executable: true, legacyPath: "$ORIGIN/../unused"));
        fixture.Write("private/control.so", Elf([]));
        Assert.Matches("^[0-9a-f]{64}$", await fixture.ValidateAsync());
    }

    [Fact]
    public async Task RejectsDifferentFilesWithTheSameSoname()
    {
        using var fixture = new Fixture();
        fixture.Write("first.so", Elf([], soname: "shared.so"));
        fixture.Write("second.so", Elf([], soname: "shared.so"));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Fact]
    public async Task RejectsDifferentResolutionsOfTheSameDependency()
    {
        using var fixture = new Fixture();
        fixture.Write("first", Elf(["shared.so"], "$ORIGIN/first-libs", executable: true));
        fixture.Write("second", Elf(["shared.so"], "$ORIGIN/second-libs", executable: true));
        fixture.Write("first-libs/shared.so", Elf([]));
        fixture.Write("second-libs/shared.so", Elf([]));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsNonElfDependencyCandidates(bool directory)
    {
        using var fixture = new Fixture();
        fixture.Write("app", Elf(["plain"], "$ORIGIN", executable: true));
        if (directory)
        {
            Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.Root, "plain"));
        }
        else
        {
            fixture.Write("plain", [1, 2, 3, 4]);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Theory]
    [InlineData("$ORIGIN/./private/../other")]
    [InlineData("$ORIGIN/../../../src/tests/Fixture/bin/Release/net10.0")]
    [InlineData("/../../lib")]
    [InlineData("/lib/../usr/lib")]
    [InlineData("$ORIGIN//private")]
    [InlineData("$ORIGIN/invalid space")]
    [InlineData("${ORIGIN}/../outside")]
    [InlineData("$ORIGINsuffix")]
    public async Task RejectsUnsafeOriginAndAbsolutePathComponents(string search)
    {
        using var fixture = new Fixture();
        fixture.Write("app", Elf(["control.so"], search, executable: true));
        fixture.Write("control.so", Elf([]));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Fact]
    public async Task RejectsUnsupportedOutputNamesAndHardwareDirectories()
    {
        using var fixture = new Fixture();
        fixture.Write("bad name", [1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
        File.Delete(TestPathUtils.PathUnder(fixture.Root, "bad name"));

        fixture.Write("app", Elf(["control.so"], "$ORIGIN/private", executable: true));
        fixture.Write("private/control.so", Elf([]));
        Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.Root, "private", "tls"));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Theory]
    [InlineData("class")]
    [InlineData("endianness")]
    [InlineData("ident-version")]
    [InlineData("abi")]
    [InlineData("type")]
    [InlineData("version")]
    [InlineData("header-size")]
    [InlineData("program-size")]
    [InlineData("no-headers")]
    [InlineData("too-many-headers")]
    [InlineData("header-offset")]
    [InlineData("load-offset")]
    [InlineData("load-memory")]
    [InlineData("no-load")]
    [InlineData("no-dynamic")]
    [InlineData("dynamic-size")]
    [InlineData("dynamic-mapping")]
    [InlineData("duplicate-dynamic")]
    [InlineData("duplicate-load")]
    [InlineData("interpreter-size")]
    [InlineData("interpreter-value")]
    public async Task RejectsMalformedElfHeaders(string mutation)
    {
        using var fixture = new Fixture();
        var bytes = Elf([], interpreter: true);
        void U16(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), value);
        void U32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
        void U64(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset), value);
        switch (mutation)
        {
            case "class": bytes[4] = 1; break;
            case "endianness": bytes[5] = 2; break;
            case "ident-version": bytes[6] = 0; break;
            case "abi": bytes[7] = 9; break;
            case "type": U16(16, 1); break;
            case "version": U32(20, 0); break;
            case "header-size": U16(52, 63); break;
            case "program-size": U16(54, 55); break;
            case "no-headers": U16(56, 0); break;
            case "too-many-headers": U16(56, 129); break;
            case "header-offset": U64(32, ulong.MaxValue); break;
            case "load-offset": U64(64 + 8, (ulong)bytes.Length); break;
            case "load-memory": U64(64 + 40, 1); break;
            case "no-load": U32(64, 0); break;
            case "no-dynamic": U32(120, 0); break;
            case "dynamic-size": U64(120 + 32, 17); break;
            case "dynamic-mapping": U64(120 + 16, 0x10200); break;
            case "duplicate-dynamic": U32(176, 2); break;
            case "duplicate-load":
                bytes.AsSpan(64, 56).CopyTo(bytes.AsSpan(176, 56));
                break;
            case "interpreter-size": U64(176 + 32, 1); break;
            case "interpreter-value": bytes[768] = (byte)'X'; break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }

        fixture.Write("control.so", bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Theory]
    [InlineData("missing-table")]
    [InlineData("missing-size")]
    [InlineData("missing-terminator")]
    [InlineData("duplicate-table")]
    [InlineData("empty-table")]
    [InlineData("large-table")]
    [InlineData("unmapped-table")]
    [InlineData("bad-index")]
    [InlineData("non-ascii")]
    [InlineData("unterminated-string")]
    [InlineData("duplicate-needed")]
    [InlineData("invalid-needed")]
    [InlineData("invalid-soname")]
    [InlineData("soname-index")]
    public async Task RejectsMalformedDynamicTables(string mutation)
    {
        using var fixture = new Fixture();
        var bytes = Elf(["valid.so"]);
        void U64(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset), value);
        // The control contains DT_STRTAB, DT_NEEDED, DT_STRSZ and DT_NULL in that order.
        switch (mutation)
        {
            case "missing-table": U64(256, 0x1234); break;
            case "missing-size": U64(288, 0x1234); break;
            case "missing-terminator": U64(304, 0x1234); break;
            case "duplicate-table": U64(304, 5); break;
            case "empty-table": U64(296, 0); break;
            case "large-table": U64(296, 16 * 1024 * 1024 + 1); break;
            case "unmapped-table": U64(264, ulong.MaxValue); break;
            case "bad-index": U64(280, ulong.MaxValue); break;
            case "non-ascii": bytes[1025] = 0xff; break;
            case "unterminated-string": bytes[1033] = (byte)'x'; break;
            case "duplicate-needed": bytes = Elf(["valid.so", "valid.so"]); break;
            case "invalid-needed": bytes = Elf(["../bad"]); break;
            case "invalid-soname": bytes = Elf([], soname: "../bad"); break;
            case "soname-index": bytes = Elf([], extraTag: (14, ulong.MaxValue)); break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }

        fixture.Write("control.so", bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Theory]
    [InlineData(0x7ffffffdUL)]
    [InlineData(0x7fffffffUL)]
    [InlineData(0x6ffffefaUL)]
    [InlineData(0x6ffffefbUL)]
    [InlineData(0x6ffffefcUL)]
    [InlineData(0x6ffffdfcUL)]
    [InlineData(0x6ffffdfdUL)]
    public async Task RejectsLoaderExtensionsThatChangeDependencyResolution(ulong tag)
    {
        using var fixture = new Fixture();
        fixture.Write("control.so", Elf([], extraTag: (tag, 1)));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Theory]
    [InlineData(16UL, 0UL)] // DT_SYMBOLIC
    [InlineData(22UL, 0UL)] // DT_TEXTREL
    [InlineData(30UL, 0x02UL)]
    [InlineData(30UL, 0x04UL)]
    [InlineData(30UL, 0x0aUL)]
    [InlineData(30UL, 0x20UL)]
    [InlineData(0x6ffffffbUL, 0x800UL)]
    public async Task RejectsUnsupportedDynamicFlags(ulong tag, ulong flags)
    {
        using var fixture = new Fixture();
        fixture.Write("control.so", Elf([], extraTag: (tag, flags)));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Theory]
    [InlineData(30UL, 0x19UL)]
    [InlineData(0x6ffffffbUL, 0x08000089UL)]
    public async Task AcceptsSupportedDynamicFlags(ulong tag, ulong flags)
    {
        using var fixture = new Fixture();
        fixture.Write("control.so", Elf([], extraTag: (tag, flags)));
        Assert.Matches("^[0-9a-f]{64}$", await fixture.ValidateAsync());
    }

    [Theory]
    [InlineData(0x0aUL, null)]
    [InlineData(0x08UL, 16UL)]
    [InlineData(0x0aUL, 16UL)]
    public async Task SymbolicPieRequiresTheExactSdkTemplateAndItsEntireDependencyClosure(ulong flags, ulong? legacyTag)
    {
        using var fixture = new Fixture();
        var template = Elf(["libc.so.6"], interpreter: true, extraTag: (30, flags), flags1: 0x08000001,
            legacyTag: legacyTag);
        fixture.Write("app", template);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());

        fixture.AppHostDigest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(template));
        Assert.Matches("^[0-9a-f]{64}$", await fixture.ValidateAsync());
        Assert.Contains("/lib/aarch64-linux-gnu/libc.so.6", fixture.Probed);

        var altered = template.ToArray();
        altered[^1] ^= 1; // Change padding without changing any ELF metadata.
        fixture.Write("app", altered);
        var mismatch = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
        Assert.Contains("apphost template", mismatch.Message, StringComparison.Ordinal);

        fixture.Write("app", template);
        fixture.ImageFiles[Libc] = Elf(["missing.so"]);
        var missing = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
        Assert.Contains("missing or ambiguous", missing.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("no-interpreter")]
    [InlineData("not-pie")]
    [InlineData("extra-flag")]
    [InlineData("textrel")]
    [InlineData("nodeflib")]
    [InlineData("soname")]
    [InlineData("rpath")]
    [InlineData("runpath")]
    [InlineData("library")]
    [InlineData("image")]
    [InlineData("dependency")]
    public async Task MatchingSdkDigestCannotAuthorizeOtherElfRolesOrFlags(string change)
    {
        using var fixture = new Fixture();
        var bytes = Elf(["libc.so.6"],
            search: change is "rpath" or "runpath" ? "$ORIGIN" : null, runpath: change == "runpath",
            executable: change == "not-pie", interpreter: change != "no-interpreter",
            soname: change == "soname" ? "control.so" : null,
            extraTag: (30, change == "extra-flag" ? 0x2aUL : 0x0aUL),
            flags1: change == "nodeflib" ? 0x08000801UL : 0x08000001UL,
            legacyTag: change == "textrel" ? 22UL : null);
        fixture.AppHostDigest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        if (change == "image")
        {
            fixture.ImageFiles[Loader] = bytes;
        }
        else
        {
            fixture.Write(change == "library" ? "libcontrol.so.1" : "app", bytes);
            if (change == "dependency")
            {
                fixture.Write("other", Elf(["app"], "$ORIGIN", executable: true));
            }
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Fact]
    public async Task RejectsMissingLoaderAndMalformedImageElf()
    {
        using var fixture = new Fixture();
        var loader = fixture.ImageFiles[Loader];
        fixture.ImageFiles.Remove(Loader);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
        fixture.ImageFiles[Loader] = loader;
        fixture.ImageFiles[Libc] = [1, 2, 3];
        fixture.Write("app", Elf(["libc.so.6"], executable: true));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Fact]
    public async Task ReadsImageElfAcrossChunkBoundaries()
    {
        using var fixture = new Fixture();
        fixture.Write("app", Elf(["libc.so.6"], executable: true));
        var original = await fixture.ValidateAsync();
        var larger = fixture.ImageFiles[Libc];
        Array.Resize(ref larger, 1024 * 1024 + 17);
        fixture.ImageFiles[Libc] = larger;
        var digest = await fixture.ValidateAsync();
        Assert.NotEqual(original, digest);
        Assert.Equal(digest, await fixture.ValidateAsync());

        await Assert.ThrowsAsync<InvalidDataException>(() => ValidateWithShellAsync(fixture, (arguments, output) =>
            arguments[1].Contains("dd if=", StringComparison.Ordinal) && arguments[4] == "1" ? "" : output));
    }

    [Theory]
    [InlineData("$ORIGIN")]
    [InlineData("${ORIGIN}")]
    [InlineData("/usr/lib/aarch64-linux-gnu")]
    public async Task ResolvesImageDependenciesWithSystemSearchPaths(string search)
    {
        using var fixture = new Fixture();
        fixture.ImageFiles[Libc] = Elf(["libother.so"], search, soname: "libc.so.6");
        fixture.ImageFiles["/usr/lib/aarch64-linux-gnu/libother.so"] = Elf([]);
        fixture.Write("app", Elf(["libc.so.6"], executable: true));
        Assert.Matches("^[0-9a-f]{64}$", await fixture.ValidateAsync());
    }

    [Theory]
    [InlineData("$ORIGIN/../lib")]
    [InlineData("/usr/lib/../lib")]
    [InlineData("/tmp")]
    public async Task RejectsUnsafeImageSearchPaths(string search)
    {
        using var fixture = new Fixture();
        fixture.ImageFiles[Libc] = Elf([], search);
        fixture.Write("app", Elf(["libc.so.6"], executable: true));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [Fact]
    public async Task ResolvesCacheAliasesToTheSameImageFile()
    {
        using var fixture = new Fixture();
        fixture.Write("app", Elf(["libalias.so", "libc.so.6"], executable: true));
        var digest = await ValidateWithShellAsync(fixture, (arguments, output) =>
            arguments[1].Contains("--list-diagnostics", StringComparison.Ordinal)
                ? output.Replace("1 libs found", "2 libs found", StringComparison.Ordinal)
                    .Replace("Cache generated by:", "\tlibalias.so (libc6,AArch64) => /lib/aarch64-linux-gnu/libc.so.6\nCache generated by:",
                        StringComparison.Ordinal)
                : output);
        Assert.Matches("^[0-9a-f]{64}$", digest);
    }

    [Fact]
    public async Task RejectsCacheAliasesThatResolveToDifferentImageFiles()
    {
        using var fixture = new Fixture();
        fixture.ImageFiles["/usr/lib/other.so"] = Elf([]);
        fixture.Write("app", Elf(["libalias.so"], executable: true));
        await Assert.ThrowsAsync<InvalidDataException>(() => ValidateWithShellAsync(fixture, (arguments, output) =>
            arguments[1].Contains("--list-diagnostics", StringComparison.Ordinal)
                ? output.Replace("1 libs found", "2 libs found", StringComparison.Ordinal)
                    .Replace("libc.so.6 (libc6,AArch64) => /lib/aarch64-linux-gnu/libc.so.6",
                        "libalias.so (libc6,AArch64) => /lib/aarch64-linux-gnu/libc.so.6\n" +
                        "\tlibalias.so (libc6,AArch64) => /usr/lib/other.so", StringComparison.Ordinal)
                : output));
    }

    [Fact]
    public async Task ResolvesSystemDirectoriesWhenTheLoaderCacheIsEmpty()
    {
        using var fixture = new Fixture();
        fixture.Write("app", Elf(["libc.so.6"], executable: true));
        var digest = await ValidateWithShellAsync(fixture, (arguments, output) =>
            arguments[1].Contains("--list-diagnostics", StringComparison.Ordinal)
                ? output.Replace("1 libs found", "0 libs found", StringComparison.Ordinal)
                    .Replace("\tlibc.so.6 (libc6,AArch64) => /lib/aarch64-linux-gnu/libc.so.6\n", "", StringComparison.Ordinal)
                : output);
        Assert.Matches("^[0-9a-f]{64}$", digest);
    }

    [Fact]
    public async Task RejectsOversizedOutputElfBeforeReadingItsContents()
    {
        using var fixture = new Fixture();
        var path = TestPathUtils.PathUnder(fixture.Root, "large.so");
        using (var stream = File.Create(path))
        {
            stream.Write([0x7f, (byte)'E', (byte)'L', (byte)'F']);
            stream.SetLength(32L * 1024 * 1024 + 1);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.ValidateAsync());
    }

    [NonWindowsFact]
    public async Task RejectsLinkedOutputRoot()
    {
        using var fixture = new Fixture();
        var target = TestPathUtils.PathUnder(fixture.Root, "target");
        var link = TestPathUtils.PathUnder(fixture.Root, "link");
        Directory.CreateDirectory(target);
        Directory.CreateSymbolicLink(link, target);
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => NativeDependencyResolver.ValidateAsync(
                link, ContainerRoot, fixture.RunShellAsync, default));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportsImageInspectionAccessFailures(bool denied)
    {
        using var fixture = new Fixture();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => NativeDependencyResolver.ValidateAsync(
            fixture.Root, ContainerRoot, (_, _) => Task.FromException<string>(
                denied ? new UnauthorizedAccessException() : new IOException()), default));
        Assert.IsType(denied ? typeof(UnauthorizedAccessException) : typeof(IOException), error.InnerException);
    }

    [Fact]
    public async Task HonorsCancellationDuringImageInspection()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NativeDependencyResolver.ValidateAsync(
            fixture.Root, ContainerRoot, async (arguments, token) =>
            {
                var output = await fixture.RunShellAsync(arguments, token);
                cancellation.Cancel();
                return output;
            }, cancellation.Token));
    }

    // Opt in to check the actual pinned image. No host mounts or network access are used.
    [LiveDockerFact("APPSURFACE_TEST_PINNED_ARM64_IMAGE")]
    public async Task PinnedArm64ImageResolvesApphostAndLibcClosureWhenEnabled()
    {
        using var fixture = new Fixture();
        // The SDK template is read as data. Neither it nor the synthetic control is executed.
        var template = await RunDockerAsync(
            ["-c", "base64 -w 0 -- \"$1\"", "sh",
                "/usr/share/dotnet/packs/Microsoft.NETCore.App.Host.linux-arm64/10.0.16/runtimes/linux-arm64/native/apphost"],
            default);
        var appHost = Convert.FromBase64String(template);
        fixture.Write("app", appHost);
        fixture.Write("libcontrol.so", Elf(["libc.so.6"]));
        var digest = await NativeDependencyResolver.ValidateAsync(fixture.Root, ContainerRoot, RunDockerAsync, default);
        Assert.Matches("^[0-9a-f]{64}$", digest);

        appHost[12] ^= 1; // ELF identification padding, outside the dynamic tags and program headers.
        fixture.Write("app", appHost);
        var mismatch = await Assert.ThrowsAsync<InvalidDataException>(() =>
            NativeDependencyResolver.ValidateAsync(fixture.Root, ContainerRoot, RunDockerAsync, default));
        Assert.Contains("apphost template", mismatch.Message, StringComparison.Ordinal);
    }

    private static async Task<string> RunDockerAsync(IReadOnlyList<string> arguments, CancellationToken token)
    {
        var start = new ProcessStartInfo("docker")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "run", "--rm", "--pull", "never", "--read-only", "--network", "none",
                     "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--user", "65534:65534",
                     "--entrypoint", "/bin/sh", Image }.Concat(arguments))
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Docker did not start.");
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        var result = await output;
        var diagnostic = await error;
        Assert.True(process.ExitCode == 0, diagnostic);
        return result;
    }

    private static byte[] Elf(string[] needed, string? search = null, bool runpath = false,
        bool executable = false, (ulong Tag, ulong Value)? extraTag = null, string? soname = null,
        bool interpreter = false, string? legacyPath = null, ulong? flags1 = null, ulong? legacyTag = null)
    {
        var bytes = new byte[4096];
        void U16(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), value);
        void U32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
        void U64(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset), value);
        bytes[0] = 0x7f;
        bytes[1] = (byte)'E';
        bytes[2] = (byte)'L';
        bytes[3] = (byte)'F';
        bytes[4] = 2;
        bytes[5] = 1;
        bytes[6] = 1;
        U16(16, executable ? (ushort)2 : (ushort)3);
        U16(18, 183);
        U32(20, 1);
        U64(32, 64);
        U16(52, 64);
        U16(54, 56);
        U16(56, interpreter ? (ushort)3 : (ushort)2);
        U32(64, 1);
        U64(64 + 16, 0x10000);
        U64(64 + 32, (ulong)bytes.Length);
        U64(64 + 40, (ulong)bytes.Length);
        U32(120, 2);
        U64(120 + 8, 256);
        U64(120 + 16, 0x10100);
        if (interpreter)
        {
            U32(176, 3);
            U64(176 + 8, 768);
            U64(176 + 32, (ulong)Encoding.ASCII.GetByteCount("/lib/ld-linux-aarch64.so.1") + 1);
            Encoding.ASCII.GetBytes("/lib/ld-linux-aarch64.so.1\0").CopyTo(bytes, 768);
        }

        var strings = new List<byte> { 0 };
        ulong AddString(string value)
        {
            var index = (ulong)strings.Count;
            strings.AddRange(Encoding.ASCII.GetBytes(value));
            strings.Add(0);
            return index;
        }

        var tags = new List<(ulong Tag, ulong Value)> { (5, 0x10400) };
        foreach (var name in needed)
        {
            tags.Add((1, AddString(name)));
        }

        if (search is not null)
        {
            tags.Add((runpath ? 29UL : 15UL, AddString(search)));
        }

        if (legacyPath is not null)
        {
            tags.Add((15, AddString(legacyPath)));
        }

        if (soname is not null)
        {
            tags.Add((14, AddString(soname)));
        }

        tags.Add((10, (ulong)strings.Count));
        if (extraTag is { } extra)
        {
            tags.Add(extra);
        }

        if (legacyTag is { } tag)
        {
            tags.Add((tag, 0));
        }

        if (flags1 is { } flags)
        {
            tags.Add((0x6ffffffb, flags));
        }

        tags.Add((0, 0));
        U64(120 + 32, (ulong)tags.Count * 16);
        for (var i = 0; i < tags.Count; i++)
        {
            U64(256 + i * 16, tags[i].Tag);
            U64(264 + i * 16, tags[i].Value);
        }

        strings.CopyTo(bytes, 1024);
        return bytes;
    }

    internal sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("native-resolver-").FullName;
        internal Dictionary<string, byte[]> ImageFiles { get; } = new(StringComparer.Ordinal)
        {
            [Loader] = Elf([]),
            [Libc] = Elf([])
        };
        internal List<string> Probed { get; } = [];
        internal string? Failure { get; init; }

        /// <summary>Independent SDK template digest returned by the pinned image, empty when unavailable.</summary>
        internal string AppHostDigest { get; set; } = "";

        internal void Write(string relative, byte[] bytes)
        {
            var path = TestPathUtils.PathUnder(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }

        internal Task<string> ValidateAsync() =>
            NativeDependencyResolver.ValidateAsync(Root, ContainerRoot, RunShellAsync, default);

        internal Task<string> RunShellAsync(IReadOnlyList<string> arguments, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal("-c", arguments[0]);
            Assert.Equal("sh", arguments[2]);
            var script = arguments[1];
            var args = arguments.Skip(3).ToArray();
            if (script.Contains("--list-diagnostics", StringComparison.Ordinal))
            {
                var hwcaps = Failure == "hwcaps" ? "0x1" : "0x0";
                var cache = Failure == "cache" ? "invalid" : "1 libs found in cache `/etc/ld.so.cache'\n\tlibc.so.6 (libc6,AArch64) => /lib/aarch64-linux-gnu/libc.so.6\nCache generated by: ldconfig test";
                return Task.FromResult($"""
                    FACTS
                    dl_hwcaps_subdirs=""
                    dl_hwcaps_subdirs_active={hwcaps}
                    dl_platform="aarch64"
                    dl_dst_lib="lib/aarch64-linux-gnu"
                    path.rtld="/lib/ld-linux-aarch64.so.1"
                    path.system_dirs[0x0]="/lib/aarch64-linux-gnu/"
                    path.system_dirs[0x1]="/usr/lib/aarch64-linux-gnu/"
                    path.system_dirs[0x2]="/lib/"
                    path.system_dirs[0x3]="/usr/lib/"
                    version.version="2.39"
                    {new string('a', 64)}  /etc/ld.so.cache
                    CACHE
                    {cache}
                    """);
            }

            if (script.Contains("glibc-hwcaps", StringComparison.Ordinal))
            {
                return Task.FromResult(Failure == "directory" ? "bad" : "ok\n");
            }

            if (script.Contains("AppHostTemplate/apphost", StringComparison.Ordinal))
            {
                Assert.Empty(args);
                return Task.FromResult(AppHostDigest);
            }

            if (script.Contains("readlink -f", StringComparison.Ordinal))
            {
                var output = new StringBuilder();
                foreach (var path in args)
                {
                    Probed.Add(path);
                    var canonical = path == "/lib/ld-linux-aarch64.so.1" ? Loader
                        : path.StartsWith("/lib/", StringComparison.Ordinal) ? "/usr" + path : path;
                    if (Failure != "probe" && ImageFiles.TryGetValue(canonical, out var bytes))
                    {
                        output.Append($"F\t{canonical}\t{bytes.Length}\n");
                    }
                    else
                    {
                        output.Append("M\n");
                    }
                }

                return Task.FromResult(output.ToString());
            }

            Assert.Contains("dd if=", script, StringComparison.Ordinal);
            Assert.Equal(2, args.Length);
            var contents = ImageFiles[args[0]];
            var offset = checked(int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) * 1024 * 1024);
            var count = Math.Min(1024 * 1024, contents.Length - offset);
            return Task.FromResult(Failure == "read" ? "" : Convert.ToBase64String(contents, offset, count));
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
