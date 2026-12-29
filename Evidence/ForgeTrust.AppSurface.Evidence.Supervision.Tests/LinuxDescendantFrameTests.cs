using System.Text;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Checks detached announcements without starting a child or granting process authority.</summary>
public sealed class LinuxDescendantFrameTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(127)]
    [InlineData(int.MaxValue)]
    public async Task OnlyTheReturnedBytesOfEachReadContributeToThePid(int pid)
    {
        var frame = LinuxDescendantFrame.Encode((uint)pid);
        Assert.Equal($"ASEVDOBS-CHILD:{pid}\n", Encoding.ASCII.GetString(frame));
        var matcher = new LinuxDescendantFrame();

        for (var index = 0; index < frame.Length; index++)
        {
            Assert.False(matcher.Completion.IsCompleted);
            Assert.Equal(1, await matcher.ObserveReadAsync(ValueTask.FromResult(1), frame.AsMemory(index)));
        }

        Assert.True(matcher.Completion.IsCompletedSuccessfully);
        Assert.Equal((uint)pid, await matcher.Completion);
        Assert.Equal(0, await matcher.ObserveReadAsync(ValueTask.FromResult(0), frame));
        Assert.Equal((uint)pid, await matcher.Completion);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("ASEVDOBS-CHILD:")]
    [InlineData("ASEVDOBS-CHILD:1")]
    [InlineData("ASEVDOBS-CHILD:\n")]
    [InlineData("ASEVDOBS-CHILD:0\n")]
    [InlineData("ASEVDOBS-CHILD:012\n")]
    [InlineData("ASEVDOBS-CHILD:+1\n")]
    [InlineData("ASEVDOBS-CHILD:12\r\n")]
    [InlineData("ASEVDOBS-CHILD:12\nextra")]
    [InlineData("ASEVDOBS-CHILD:2147483648\n")]
    [InlineData("ASEVDOBS-CHILD:99999999999\n")]
    [InlineData("ASEVDOBS-CHILD:12345678901")]
    [InlineData("ASEVDOBS-OTHER:1\n")]
    public async Task RejectsIncompleteOrNoncanonicalAnnouncement(string text)
    {
        var frame = Encoding.ASCII.GetBytes(text);
        var matcher = new LinuxDescendantFrame();

        Assert.Equal(frame.Length, await matcher.ObserveReadAsync(ValueTask.FromResult(frame.Length), frame));
        Assert.Equal(0, await matcher.ObserveReadAsync(ValueTask.FromResult(0), frame));

        Assert.True(matcher.Completion.IsCompletedSuccessfully);
        Assert.Equal(0u, await matcher.Completion);
    }

    [Fact]
    public async Task FailureOrCancellationStillReachesTheOriginalCollector()
    {
        foreach (var error in new Exception[] { new IOException(), new OperationCanceledException() })
        {
            var matcher = new LinuxDescendantFrame();
            var failed = ValueTask.FromException<int>(error);

            var observed = await Record.ExceptionAsync(() => matcher.ObserveReadAsync(failed, default).AsTask());

            Assert.Same(error, observed);
            Assert.True(matcher.Completion.IsCompletedSuccessfully);
            Assert.Equal(0u, await matcher.Completion);
        }
    }
}
