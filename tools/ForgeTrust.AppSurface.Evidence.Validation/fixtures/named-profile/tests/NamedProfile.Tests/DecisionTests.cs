using NamedProfile.Library;
using Xunit;

namespace NamedProfile.Tests;

public sealed class DecisionTests
{
    [Fact]
    public void SelectsPrimaryPath()
    {
        Assert.NotEqual("1", Environment.GetEnvironmentVariable("APPSURFACE_NAMED_PROFILE_FAIL"));
        Assert.Equal("primary", Decision.Select(primary: true));
    }
}
