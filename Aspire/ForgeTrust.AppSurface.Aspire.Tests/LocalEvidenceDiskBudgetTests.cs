using System.ComponentModel;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class LocalEvidenceDiskBudgetTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("disk-estimate-");

    public void Dispose() => _root.Delete(recursive: true);

    private const long Gibibyte = 1024L * 1024 * 1024;

    private const long ColdThreshold = 37 * Gibibyte / 2;

    [Theory]
    [InlineData(5, 2, 7)]
    [InlineData(5, 1, 10)]
    [InlineData(4, 2, 12)]
    [InlineData(4, 1, 15)]
    public void Estimate_ChargesOnlyMissingGrowthAndIgnoresNonBinaryBuildFiles(int build, int restore, int expected)
    {
        var cache = Directory.CreateDirectory(TestPathUtils.PathUnder(_root.FullName, "cache")).FullName;
        var output = Directory.CreateDirectory(TestPathUtils.PathUnder(_root.FullName, "bin", "Release", "net10.0")).FullName;
        File.WriteAllText(TestPathUtils.PathUnder(output, "big.log"), "log");
        File.WriteAllText(TestPathUtils.PathUnder(output, "app.dll"), "build");
        File.WriteAllText(TestPathUtils.PathUnder(cache, "app.nupkg"), "restore");
        var ignored = new HashSet<string> { "obj", "missing/bin", "bin" };

        long Length(FileInfo file) => file.Extension switch
        {
            ".dll" => build * Gibibyte,
            ".nupkg" => restore * Gibibyte,
            _ => throw new InvalidOperationException("Unexpected file"),
        };
        Assert.Equal(expected * Gibibyte, LocalEvidenceDiskBudget.Estimate(_root.FullName, ignored, cache, default, Length));
        Assert.Equal((build == 5 ? 10 : 15) * Gibibyte, LocalEvidenceDiskBudget.Estimate(_root.FullName, ignored, null, default, Length));
        Assert.True(LocalEvidenceDiskBudget.IsValidReservation(expected * Gibibyte));
    }

    [Fact]
    public void Estimate_FallsBackToColdOnUnverifiedInputsAndPropagatesCancellation()
    {
        var ignored = new HashSet<string> { "bin" };
        var output = Directory.CreateDirectory(TestPathUtils.PathUnder(_root.FullName, "bin", "Release", "net10.0")).FullName;
        File.WriteAllText(TestPathUtils.PathUnder(output, "app.so"), "bytes");
        File.WriteAllText(TestPathUtils.PathUnder(output, "native.dylib"), "bytes");
        File.WriteAllText(TestPathUtils.PathUnder(output, "test.exe"), "bytes");
        Assert.Equal(15 * Gibibyte, LocalEvidenceDiskBudget.Estimate(_root.FullName, null, null, default));
        Assert.Equal(15 * Gibibyte, LocalEvidenceDiskBudget.Estimate(_root.FullName, ignored, null, default));
        Assert.Equal(15 * Gibibyte, LocalEvidenceDiskBudget.Estimate(_root.FullName, ignored, null, default,
            _ => throw new IOException()));
        Assert.Equal(15 * Gibibyte, LocalEvidenceDiskBudget.Estimate(_root.FullName, ignored, null, default, _ => long.MaxValue));
        using var cancel = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => LocalEvidenceDiskBudget.Estimate(_root.FullName, ignored, null, cancel.Token,
            _ => { cancel.Cancel(); return 1; }));
    }

    [Fact]
    public void Estimate_ExcessiveDepthDiscardsWarmCreditForTheWholeSurvey()
    {
        var output = Directory.CreateDirectory(TestPathUtils.PathUnder(_root.FullName, "bin", "Release", "net10.0")).FullName;
        File.WriteAllText(TestPathUtils.PathUnder(output, "app.dll"), "warm");
        var cache = Directory.CreateDirectory(TestPathUtils.PathUnder(_root.FullName, "cache")).FullName;
        var deep = TestPathUtils.PathUnder(cache, Enumerable.Repeat("d", 64).ToArray());
        Directory.CreateDirectory(deep);
        File.WriteAllText(TestPathUtils.PathUnder(deep, "app.nupkg"), "warm");
        long Estimate() => LocalEvidenceDiskBudget.Estimate(_root.FullName, new HashSet<string> { "bin" }, cache,
            default, _ => 5 * Gibibyte);

        Assert.Equal(7 * Gibibyte, Estimate());
        Directory.CreateDirectory(TestPathUtils.PathUnder(deep, "overflow"));
        Assert.Equal(15 * Gibibyte, Estimate());
    }

    [Fact]
    public void Estimate_DoesNotFollowBuildOrRestoreLinks()
    {
        if (OperatingSystem.IsWindows()) return;
        var other = Directory.CreateDirectory(TestPathUtils.PathUnder(_root.FullName, "other")).FullName;
        var output = Directory.CreateDirectory(TestPathUtils.PathUnder(_root.FullName, "bin", "Release", "net10.0")).FullName;
        File.WriteAllText(TestPathUtils.PathUnder(other, "file.dll"), "linked");
        var cache = TestPathUtils.PathUnder(_root.FullName, "cache");
        Directory.CreateSymbolicLink(cache, other);
        var ignored = new HashSet<string> { "bin" };
        Assert.Equal(15 * Gibibyte, LocalEvidenceDiskBudget.Estimate(_root.FullName, ignored, cache, default, _ => long.MaxValue));
        Directory.CreateSymbolicLink(TestPathUtils.PathUnder(output, "linked"), other);
        Assert.Equal(15 * Gibibyte, LocalEvidenceDiskBudget.Estimate(_root.FullName, ignored, null, default, _ => long.MaxValue));
    }

    [Fact]
    public void RequireCovered_RejectsAColderCheckoutAfterWaiting()
    {
        LocalEvidenceDiskBudget.RequireCovered(15 * Gibibyte, 7 * Gibibyte);
        LocalEvidenceDiskBudget.RequireCovered(7 * Gibibyte, 7 * Gibibyte);
        Assert.Throws<IOException>(() => LocalEvidenceDiskBudget.RequireCovered(7 * Gibibyte, 10 * Gibibyte));
    }

    [Fact]
    public void Shortage_RejectsMissingVolumesAndInvalidReservationBytes()
    {
        Assert.Throws<ArgumentException>(() => LocalEvidenceDiskBudget.Shortage([], 0, _ => long.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => LocalEvidenceDiskBudget.Shortage(["."], 0, null));
        Assert.Throws<OverflowException>(() => LocalEvidenceDiskBudget.Shortage(["."], long.MaxValue, null));
    }

    [Fact]
    public void Shortage_InspectsEveryVolumeAndReturnsTheFirstInsufficientVolume()
    {
        var first = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-first-volume");
        var second = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-second-volume");
        var observed = new List<string>();

        var shortage = LocalEvidenceDiskBudget.Shortage([first, second], LocalEvidenceDiskBudget.ColdBytes, path =>
        {
            observed.Add(path);
            return path == Path.GetFullPath(first)
                ? ColdThreshold - 1
                : ColdThreshold;
        });

        Assert.Equal(new[] { Path.GetFullPath(first), Path.GetFullPath(second) }, observed);
        Assert.NotNull(shortage);
        Assert.Equal(Path.GetFullPath(first), shortage.Location);
        Assert.Contains(Path.GetFullPath(first), shortage.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ColdThreshold)]
    [InlineData(ColdThreshold + 1)]
    [InlineData(long.MaxValue)]
    public void RequireAvailableSpace_AllowsTheBoundaryAndMore(long availableBytes)
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-disk-budget");

        LocalEvidenceDiskBudget.RequireAvailableSpace(path, _ => availableBytes);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(ColdThreshold - 1)]
    public void RequireAvailableSpace_RejectsInsufficientSpaceWithGuidance(long availableBytes)
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-disk-budget");

        var failure = Assert.Throws<IOException>(() =>
            LocalEvidenceDiskBudget.RequireAvailableSpace(path, _ => availableBytes));

        Assert.Contains(path, failure.Message, StringComparison.Ordinal);
        Assert.Contains("18.5 GiB", failure.Message, StringComparison.Ordinal);
        Assert.Contains("free space", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RequireAvailableSpace_PassesTheRequestedPathToTheReader()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-disk-budget", "nested");
        string? observedPath = null;
        var calls = 0;

        LocalEvidenceDiskBudget.RequireAvailableSpace(path, requestedPath =>
        {
            calls++;
            observedPath = requestedPath;
            return ColdThreshold;
        });

        Assert.Equal(1, calls);
        Assert.Equal(path, observedPath);
    }

    [Fact]
    public void RequireAvailableSpace_WrapsEveryKnownReadFailureAndFailsClosed()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-disk-budget");
        Exception[] readFailures =
        [
            new IOException("Volume unavailable."),
            new UnauthorizedAccessException("Volume access denied."),
            new NotSupportedException("Volume lookup is unsupported."),
            new ArgumentException("Volume path is invalid."),
            new OverflowException("Volume reading overflowed.")
        ];

        foreach (var readFailure in readFailures)
        {
            var failure = Assert.Throws<IOException>(() =>
                LocalEvidenceDiskBudget.RequireAvailableSpace(path, _ => throw readFailure));

            Assert.Same(readFailure, failure.InnerException);
            Assert.True(RepositoryEvidenceOutputMessages.IsReportedRefusal(failure));
            Assert.False(RepositoryEvidenceOutputMessages.IsReportedRefusal(readFailure));
        }
    }

    [Fact]
    public void RequireAvailableSpace_LeavesUnexpectedReaderFailuresVisible()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-disk-budget");

        var failure = Assert.Throws<InvalidOperationException>(() =>
            LocalEvidenceDiskBudget.RequireAvailableSpace(path, _ => throw new InvalidOperationException("Unexpected reader failure.")));

        Assert.Equal("Unexpected reader failure.", failure.Message);
    }

    [Fact]
    public void RequireAvailableSpace_RejectsAnUnavailableNegativeReading()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-disk-budget");

        var failure = Assert.Throws<IOException>(() =>
            LocalEvidenceDiskBudget.RequireAvailableSpace(path, _ => -1));

        Assert.Contains(path, failure.Message, StringComparison.Ordinal);
        Assert.Contains("free space", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\0")]
    public void RequireAvailableSpace_RejectsInvalidPaths(string? path)
    {
        Assert.ThrowsAny<ArgumentException>(() => LocalEvidenceDiskBudget.RequireAvailableSpace(path!));
    }

    [Fact]
    public void Shortage_DefaultVolumeReaderReportsTheActualFreeBytesOrSufficientSpace()
    {
        var path = Path.GetFullPath(Path.GetTempPath());
        var reason = LocalEvidenceDiskBudget.Shortage([path], LocalEvidenceDiskBudget.ColdBytes, null);
        if (reason is not null)
            Assert.Contains(path, reason.ToString(), StringComparison.Ordinal);
        else
            Assert.True(LocalEvidenceDiskBudget.ReadAvailableBytes(path) >= 0);
    }

    [Fact]
    public void ReadAvailableBytes_UsesAnExistingAncestorForFutureOutput()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-disk-budget-" + Guid.NewGuid().ToString("N"), "proof");

        Assert.True(LocalEvidenceDiskBudget.ReadAvailableBytes(path) >= 0);
    }

    [Fact]
    public void ReadAvailableBytes_RejectsFiles()
    {
        var path = typeof(LocalEvidenceDiskBudgetTests).Assembly.Location;

        Assert.Throws<IOException>(() => LocalEvidenceDiskBudget.ReadAvailableBytes(path));
    }

    [Fact]
    public void ReadWindowsAvailableBytes_AddsASeparatorAndReadsTheRequestedMountedPath()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-mounted-volume");
        string? observedPath = null;

        var available = LocalEvidenceDiskBudget.ReadWindowsAvailableBytes(path, requestedPath =>
        {
            observedPath = requestedPath;
            return (true, (ulong)(Gibibyte + 17), 0);
        });

        Assert.Equal(path + Path.DirectorySeparatorChar, observedPath);
        Assert.Equal(Gibibyte + 17, available);
    }

    [Fact]
    public void ReadWindowsAvailableBytes_PreservesAnExistingSeparatorAndSaturatesLargeValues()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-mounted-volume") + Path.DirectorySeparatorChar;
        string? observedPath = null;

        var available = LocalEvidenceDiskBudget.ReadWindowsAvailableBytes(path, requestedPath =>
        {
            observedPath = requestedPath;
            return (true, ulong.MaxValue, 0);
        });

        Assert.Equal(path, observedPath);
        Assert.Equal(long.MaxValue, available);
    }

    [Fact]
    public void ReadWindowsAvailableBytes_ReportsNativeFailureWithItsErrorCode()
    {
        var path = TestPathUtils.PathUnder(Path.GetTempPath(), "local-evidence-mounted-volume");

        var failure = Assert.Throws<IOException>(() =>
            LocalEvidenceDiskBudget.ReadWindowsAvailableBytes(path, _ => (false, 0, 5)));

        Assert.IsType<Win32Exception>(failure.InnerException);
        Assert.Equal(5, ((Win32Exception)failure.InnerException!).NativeErrorCode);
    }

    [Fact]
    public void ReadWindowsAvailableBytes_ValidatesItsInputsBeforeCallingTheReader()
    {
        Assert.ThrowsAny<ArgumentException>(() =>
            LocalEvidenceDiskBudget.ReadWindowsAvailableBytes(" ", _ => (true, 1, 0)));
        Assert.Throws<ArgumentNullException>(() =>
            LocalEvidenceDiskBudget.ReadWindowsAvailableBytes("directory", null!));
    }
}
