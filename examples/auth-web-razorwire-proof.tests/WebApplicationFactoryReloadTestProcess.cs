namespace AuthWebRazorWireProofExample.Tests;

/// <summary>Exercises the sample factory in a child with an isolated web-host setting.</summary>
internal static class WebApplicationFactoryReloadTestProcess
{
    /// <summary>The higher-priority generic host key that must be absent from this child.</summary>
    internal const string DotNetKey = "DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE";
    /// <summary>The web-only opt-in supplied to this child.</summary>
    internal const string WebKey = "ASPNETCORE_HOSTBUILDER__RELOADCONFIGONCHANGE";
    /// <summary>Confirms both provider checks ran before a successful process exit.</summary>
    internal const string SuccessMarker = "Web-only factory reload choices verified.";

    /// <summary>Checks the web setting and an explicit factory override without invoking the test runner.</summary>
    public static async Task Main()
    {
        Assert.Null(Environment.GetEnvironmentVariable(DotNetKey));
        Assert.Equal("true", Environment.GetEnvironmentVariable(WebKey));

        await WebApplicationFactoryReloadTests.AssertReloadChoiceAsync(null, true);
        await WebApplicationFactoryReloadTests.AssertReloadChoiceAsync(false, false);
        Console.WriteLine(SuccessMarker);
    }
}
