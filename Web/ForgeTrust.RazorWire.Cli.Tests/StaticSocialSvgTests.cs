using System.Text;
using ForgeTrust.RazorWire.Cli;

namespace ForgeTrust.RazorWire.Cli.Tests;

public sealed class StaticSocialSvgTests
{
    private const string SvgStart = "<svg xmlns='http://www.w3.org/2000/svg' xmlns:xlink='http://www.w3.org/1999/xlink'>";
    private const string SvgEnd = "</svg>";

    [Fact]
    public void IsSafe_AcceptsStaticShapesTextAndLocalGradientReferences()
    {
        const string svg = """
            <?xml version="1.0" encoding="utf-8"?>
            <!-- A static preview -->
            <svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink"
                 viewBox="0 0 120 60" width="120" height="60" preserveAspectRatio="xMidYMid meet">
              <title>Preview</title>
              <desc><![CDATA[Simple shapes & text]]></desc>
              <defs>
                <linearGradient id="paint" gradientUnits="objectBoundingBox" gradientTransform="rotate(15)">
                  <stop offset="0%" stop-color="#123456" stop-opacity="1"/>
                  <stop offset="100%" stop-color="rgb(12, 34, 56)"/>
                </linearGradient>
                <radialGradient id="other" xlink:href="#paint" cx="50%" cy="50%" r="50%"/>
                <linearGradient id="third" href="#other" spreadMethod="pad"/>
                <clipPath id="clip"><rect width="120" height="60"/></clipPath>
              </defs>
              <g clip-path="url(#clip)" transform="translate(1 2)">
                <rect width="120" height="60" fill="url(#third)"/>
                <circle cx="5" cy="5" r="2" fill="red" stroke="#abc"/>
                <ellipse rx="3" ry="2" fill="none" stroke="hsl(0, 0%, 0%)"/>
                <line x1="0" y1="0" x2="5" y2="5" stroke="black"/>
                <polyline points="0,0 1,1" fill="none"/>
                <polygon points="0,0 1,1 2,0"/>
                <path d="M0 0 L1 1" fill-rule="nonzero"/>
                <text x="4" y="8" font-family="Arial, sans-serif" font-size="12" text-anchor="start">
                  Hello <tspan font-weight="bold">world</tspan>
                </text>
              </g>
            </svg>
            """;

        Assert.True(IsSafe(svg));
        Assert.True(IsSafe(SvgStart + "<rect fill='u&#114;l(#paint)'/>" + SvgEnd));
        Assert.True(IsSafe("<svg xmlns='http://www.w3.org/2000/svg'/>"));
    }

    [Theory]
    [InlineData("<script/>")]
    [InlineData("<style>@import 'theme.css';</style>")]
    [InlineData("<rect style='fill: red'/>")]
    [InlineData("<rect onload='placeholder'/>")]
    [InlineData("<rect onClick='placeholder'/>")]
    [InlineData("<foreignObject/>")]
    [InlineData("<image href='picture.png'/>")]
    [InlineData("<use href='#shape'/>")]
    [InlineData("<animate attributeName='opacity'/>")]
    [InlineData("<set attributeName='fill'/>")]
    [InlineData("<a href='#shape'/>")]
    [InlineData("<g xmlns='http://example.invalid/foreign'/>")]
    [InlineData("<g xmlns:other='http://example.invalid/foreign'/>")]
    [InlineData("<g xml:base='other.svg'/>")]
    [InlineData("<?note example?>")]
    public void IsSafe_RejectsActiveOrForeignMarkup(string content)
        => Assert.False(IsSafe(SvgStart + content + SvgEnd));

    [Theory]
    [InlineData("<linearGradient href='other.svg#paint'/>")]
    [InlineData("<linearGradient xlink:href='https://example.invalid/paint'/>")]
    [InlineData("<linearGradient href='#'/>")]
    [InlineData("<radialGradient href='#two parts'/>")]
    [InlineData("<rect href='#shape'/>")]
    [InlineData("<rect xlink:href='#shape'/>")]
    [InlineData("<linearGradient xlink:title='paint'/>")]
    [InlineData("<rect fill='url(https://example.invalid/paint)'/>")]
    [InlineData("<rect fill='url(&#104;ttps://example.invalid/paint)'/>")]
    [InlineData("<rect stroke='url(other.svg#paint)'/>")]
    [InlineData("<rect fill='url(#)'/>")]
    [InlineData("<rect fill='url(#paint) red'/>")]
    [InlineData("<rect clip-path='url(other.svg#clip)'/>")]
    [InlineData("<stop stop-color='url(#paint)'/>")]
    [InlineData("<rect color='rgb(0, 0, 0);'/>")]
    public void IsSafe_RejectsUnsafeOrUnsupportedReferences(string content)
        => Assert.False(IsSafe(SvgStart + content + SvgEnd));

    [Theory]
    [InlineData("<rect clip-path='none'/>")]
    [InlineData("<path fill='url(#paint_2.b-c)'/>")]
    [InlineData("<circle stroke='hsla(30, 10%, 50%, 1)'/>")]
    public void IsSafe_AcceptsLocalPresentationValues(string content)
        => Assert.True(IsSafe(SvgStart + content + SvgEnd));

    [Theory]
    [InlineData("#1234", true)]
    [InlineData("#12345678", true)]
    [InlineData("rgba(1, 2, 3, 0.5)", true)]
    [InlineData("", false)]
    [InlineData("#12", false)]
    [InlineData("#12zz34", false)]
    [InlineData("rgb()", false)]
    [InlineData("rgb(1, 2, other)", false)]
    [InlineData("other(1)", false)]
    public void IsSafe_AcceptsOnlySupportedPaintValues(string paint, bool expected)
        => Assert.Equal(expected, IsSafe(SvgStart + "<rect fill='" + paint + "'/>" + SvgEnd));

    [Theory]
    [InlineData("")]
    [InlineData("<svg/>")]
    [InlineData("<g xmlns='http://www.w3.org/2000/svg'/>")]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'>")]
    [InlineData("<!DOCTYPE svg><svg xmlns='http://www.w3.org/2000/svg'/>")]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'/> <svg xmlns='http://www.w3.org/2000/svg'/>")]
    [InlineData("<?xml-stylesheet href='theme.css'?><svg xmlns='http://www.w3.org/2000/svg'/>")]
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'/> <?note example?>")]
    public void IsSafe_RequiresOneCompleteSvgDocumentWithoutInstructions(string xml)
        => Assert.False(IsSafe(xml));

    [Fact]
    public void IsSafe_RejectsNullInvalidEncodingAndOversizedInput()
    {
        Assert.False(StaticSocialSvg.IsSafe(null!));
        Assert.False(StaticSocialSvg.IsSafe([]));
        Assert.False(StaticSocialSvg.IsSafe([0xff, 0xff, 0xff]));
        Assert.False(StaticSocialSvg.IsSafe(new byte[32 * 1024 * 1024 + 1]));
    }

    [Fact]
    public void IsSafe_AcceptsDocumentsLargerThanOneMiB()
    {
        var svg = SvgStart + "<desc>" + new string('a', 1024 * 1024) + "</desc>" + SvgEnd;

        Assert.True(IsSafe(svg));
    }

    [Fact]
    public void IsSafe_BoundsElementDepth()
    {
        var groups = string.Concat(Enumerable.Repeat("<g>", 63));
        var ends = string.Concat(Enumerable.Repeat("</g>", 63));
        Assert.True(IsSafe(SvgStart + groups + ends + SvgEnd));
        Assert.False(IsSafe(SvgStart + groups + "<g></g>" + ends + SvgEnd));
    }

    private static bool IsSafe(string xml) => StaticSocialSvg.IsSafe(Encoding.UTF8.GetBytes(xml));
}
