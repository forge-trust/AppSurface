namespace ForgeTrust.AppSurface.Testing.Tests;

public sealed class TestSdkSelectionTests
{
    [Theory]
    [InlineData("10.0.402 [/sdk]", true)]
    [InlineData("9.0.300 [/sdk]\r\n10.0.402 [/sdk]\r\n", true)]
    [InlineData("10.0.405 [/sdk]\n11.0.100 [/sdk]\n", false)]
    [InlineData("10.0.4021 [/sdk]\n10.0.402-preview.1 [/sdk]\n", false)]
    [InlineData("", false)]
    public void ContainsSdk_MatchesOnlyTheExactVersion(string installed, bool expected) =>
        Assert.Equal(expected, TestSdkSelection.ContainsSdk(installed, "10.0.402"));

    [Fact]
    public void ReadSdkList_DoesNotTreatAFailedCommandAsAMissingVersion()
    {
        Assert.True(TestSdkSelection.ReadSdkList(0, "10.0.402 [/sdk]", "10.0.402"));

        var failure = Assert.Throws<InvalidOperationException>(() => TestSdkSelection.ReadSdkList(7, "", "10.0.402"));

        Assert.Contains("exit code 7", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CopyTo_PreservesTheRepositorySelectionAndRejectsAnExistingFile()
    {
        var directory = Directory.CreateTempSubdirectory("sdk-selection-").FullName;
        try
        {
            TestSdkSelection.CopyTo(directory);

            Assert.Equal(TestSdkSelection.ReadRepositoryConfiguration(),
                File.ReadAllText(TestPathUtils.PathUnder(directory, "global.json")));
            Assert.Throws<IOException>(() => TestSdkSelection.CopyTo(directory));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void HasPinnedSdk_InspectsTheHostRunningTheTests() =>
        // Either answer is valid on a contributor host; the parser cases above cover both.
        Assert.Null(Record.Exception(() => TestSdkSelection.HasPinnedSdk(TestDotnetHost.ResolveExisting())));
}
