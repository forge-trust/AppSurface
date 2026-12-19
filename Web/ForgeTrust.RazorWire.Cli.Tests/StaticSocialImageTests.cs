namespace ForgeTrust.RazorWire.Cli.Tests;

public sealed class StaticSocialImageTests
{
    [Theory]
    [InlineData("image/jpeg", "FFD8FFE000104A4649460001FFD9")]
    [InlineData("image/jpg", "FFD8FFE000104A4649460001FFD9")]
    [InlineData("image/gif", "47494638396101000100800000000000FFFFFF2C000000000100010000020144003B")]
    [InlineData("image/gif", "47494638376101000100800000000000FFFFFF2C000000000100010000020144003B")]
    [InlineData("image/webp", "524946460C000000574542505650382000000000")]
    [InlineData("image/avif", "00000010667479706176696600000000")]
    [InlineData("image/avif", "00000010667479706176697300000000")]
    [InlineData("image/bmp", "424D1A000000000000001A0000000C0000000100010001001800")]
    [InlineData("image/x-icon", "00000100010010100000010020001000000016000000")]
    [InlineData("image/vnd.microsoft.icon", "00000100010010100000010020001000000016000000")]
    public void RecognizesContainerHeadersAndRejectsMislabeledDocuments(string mediaType, string header)
    {
        Assert.True(StaticSocialImage.Matches(mediaType, Convert.FromHexString(header)));
        Assert.False(StaticSocialImage.Matches(mediaType, "<html><body>not a preview</body></html>"u8.ToArray()));
        Assert.False(StaticSocialImage.Matches(mediaType, []));
    }

    [Theory]
    [InlineData("image/gif", "42414438396101000100800000000000FFFFFF2C000000000100010000020144003B")]
    [InlineData("image/gif", "47494638396101000100800000000000FFFFFF2C0000000001000100000201440000")]
    [InlineData("image/webp", "524946460C00000057454250565038200000000000")]
    [InlineData("image/webp", "524946460C000000424144505650382000000000")]
    [InlineData("image/avif", "00000040667479706176696600000000")]
    [InlineData("image/bmp", "424D27000000000000001A0000000C0000000100010001001800")]
    [InlineData("image/x-icon", "00000100000010100000010020001000000016000000")]
    public void RejectsMismatchedContainerMarkersAndLengths(string type, string bytes)
        => Assert.False(StaticSocialImage.Matches(type, Convert.FromHexString(bytes)));

    [Fact]
    public void RequiresASingleCompleteSvgRootWithoutAnExternalDtd()
    {
        const string svg = "<svg xmlns='http://www.w3.org/2000/svg'><circle r='1'/></svg>";
        Assert.True(StaticSocialImage.Matches("IMAGE/SVG+XML", System.Text.Encoding.UTF8.GetBytes(svg)));
        foreach (var xml in new[] { "<html/>", "<svg/>", svg + svg, "<!DOCTYPE svg>" + svg, svg[..^6] })
        {
            Assert.False(StaticSocialImage.Matches("image/svg+xml", System.Text.Encoding.UTF8.GetBytes(xml)));
        }

        Assert.False(StaticSocialImage.Matches("image/unknown", "not a supported image"u8.ToArray()));
    }
}
