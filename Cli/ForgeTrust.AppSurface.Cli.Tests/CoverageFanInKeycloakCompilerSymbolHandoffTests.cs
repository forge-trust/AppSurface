using System.Text.Json;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

[Collection("CoverageGate process state")]
[Trait("TestHost", "coverage-state")]
[Trait("TestGroup", "lifecycle-cli")]
public sealed class CoverageFanInKeycloakCompilerSymbolHandoffTests
{
    [Theory]
    [InlineData(".dll", 1024 * 1024, true)]
    [InlineData(".dll", 1024 * 1024 + 1, false)]
    [InlineData(".pdb", 1024 * 1024, true)]
    [InlineData(".pdb", 1024 * 1024 + 1, false)]
    public async Task CompilerSymbolHandoffAndCaptureAgreeAtTheFileLimit(string extension, int size, bool admitted)
    {
        using var directory = new TemporaryDirectory();
        await KeycloakCompilerSymbolTestInputs.CreateAsync(directory.Path);
        var source = global::KeycloakCoverageCompilerInputs.TestOutput(directory.Path, "Release");
        var assembly = global::KeycloakCoverageCompilerInputs.AssemblyPaths(source)[0];
        var symbol = Path.ChangeExtension(assembly, extension);
        using (var stream = File.Create(symbol))
            stream.SetLength(size);

        var coverage = TestPathUtils.PathUnder(directory.Path, "coverage");
        var limits = global::KeycloakCoverageCompilerInputs.ApplyFileByteLimit(new(JsonBytes: 2 * 1024 * 1024));
        var expected = new CoverageFanInExpected(JsonSerializer.SerializeToElement(new { limits }, JsonSerializerOptions.Web), "fixture");
        using var captureIo = new CoverageFanInIO(expected.Bounds, CancellationToken.None);

        if (admitted)
        {
            await KeycloakCompilerSymbolHandoff.StageCompilerSymbolsAsync(directory.Path, coverage, "Release", CancellationToken.None);
            var stagedDirectory = KeycloakCompilerSymbolHandoff.ResolveCompilerSymbolsDirectory(coverage);
            captureIo.Acquire([(stagedDirectory, false)], requireCoordination: false);
            Assert.Equal(size, captureIo.Read(TestPathUtils.PathUnder(stagedDirectory, Path.GetFileName(symbol))).Length);
            captureIo.VerifyBindings();
        }
        else
        {
            var handoffError = await Assert.ThrowsAsync<InvalidDataException>(() =>
                KeycloakCompilerSymbolHandoff.StageCompilerSymbolsAsync(directory.Path, coverage, "Release", CancellationToken.None));
            Assert.Contains("exceeds the per-file byte budget", handoffError.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(KeycloakCompilerSymbolHandoff.ResolveCompilerSymbolsDirectory(coverage)));

            captureIo.Acquire([(source, false)], requireCoordination: false);
            var captureError = Assert.Throws<InvalidDataException>(() => captureIo.Read(symbol));
            Assert.Contains("exceeds byte budget", captureError.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(-1, -1)]
    public async Task ReadBoundedCompilerSymbolAsync_RejectsLengthChanges(int actualLengthDelta, int readLengthDelta)
    {
        var admittedLength = global::KeycloakCoverageCompilerInputs.MaximumFileBytes;
        using var symbol = new CompilerSymbolLengthStream(new byte[admittedLength + actualLengthDelta], admittedLength);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            KeycloakCompilerSymbolHandoff.ReadBoundedCompilerSymbolAsync(symbol, CancellationToken.None));

        Assert.Contains("changed length while reading", error.Message, StringComparison.Ordinal);
        Assert.Equal(admittedLength + readLengthDelta, symbol.Position);
    }

    [Fact]
    public async Task StageCompilerSymbolsAsync_LeavesAnExistingSymbolDirectoryUntouched()
    {
        using var directory = new TemporaryDirectory();
        await KeycloakCompilerSymbolTestInputs.CreateAsync(directory.Path);
        var coverage = TestPathUtils.PathUnder(directory.Path, "coverage");
        var symbols = TestPathUtils.PathUnder(coverage, "compiler-symbols");
        Directory.CreateDirectory(symbols);
        var sentinel = TestPathUtils.PathUnder(symbols, "retained.txt");
        await File.WriteAllTextAsync(sentinel, "caller owned");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            KeycloakCompilerSymbolHandoff.StageCompilerSymbolsAsync(directory.Path, coverage, "Release", CancellationToken.None));

        Assert.Equal(sentinel, Assert.Single(Directory.EnumerateFileSystemEntries(symbols)));
        Assert.Equal("caller owned", await File.ReadAllTextAsync(sentinel));
    }

    private sealed class CompilerSymbolLengthStream(byte[] contents, int admittedLength) : MemoryStream(contents)
    {
        public override long Length => admittedLength;
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            var path = Directory.CreateTempSubdirectory("keycloak-symbol-handoff-").FullName;
            Path = OperatingSystem.IsMacOS() && (path.StartsWith("/var/", StringComparison.Ordinal) || path.StartsWith("/tmp/", StringComparison.Ordinal))
                ? "/private" + path : path;
        }

        public string Path { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}

internal static class KeycloakCompilerSymbolTestInputs
{
    internal static async Task CreateAsync(string root)
    {
        var testOutput = global::KeycloakCoverageCompilerInputs.TestOutput(root, "Release");
        Directory.CreateDirectory(testOutput);
        foreach (var assembly in global::KeycloakCoverageCompilerInputs.AssemblyPaths(testOutput))
        {
            await File.WriteAllBytesAsync(assembly, [1, 2, 3, 4]);
            await File.WriteAllBytesAsync(Path.ChangeExtension(assembly, ".pdb"), [5, 6, 7, 8]);
        }
    }
}
