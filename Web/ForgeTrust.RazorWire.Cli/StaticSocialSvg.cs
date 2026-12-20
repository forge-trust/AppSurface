using System.Xml;

namespace ForgeTrust.RazorWire.Cli;

/// <summary>Validates the static SVG subset allowed in unmarked social previews.</summary>
internal static class StaticSocialSvg
{
    private const string SvgNamespace = "http://www.w3.org/2000/svg";
    private const string XlinkNamespace = "http://www.w3.org/1999/xlink";
    private const string XmlnsNamespace = "http://www.w3.org/2000/xmlns/";
    private const int MaxXmlCharacters = 32 * 1024 * 1024;
    private const int MaxDepth = 64;

    /// <summary>Checks a complete SVG document before its original bytes are exported.</summary>
    /// <remarks>
    /// Allows groups, definitions, gradients, basic shapes, paths, clipping, and plain text.
    /// Paint, clipping, and gradient references must be local fragments. Stylesheets, inline
    /// styles, scripts, event handlers, foreign content, processing instructions, and DTDs
    /// are rejected. An XML declaration is permitted. Input is limited to 32 MiB and 64
    /// element levels. Unsupported SVG features require another preview format.
    /// </remarks>
    internal static bool IsSafe(byte[] bytes)
    {
        if (bytes is null || bytes.Length is 0 or > SocialImageLimits.MaxImageBytes)
        {
            return false;
        }

        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var xml = XmlReader.Create(
                stream,
                new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = MaxXmlCharacters
                });
            var hasRoot = false;

            while (xml.Read())
            {
                if (xml.NodeType == XmlNodeType.Element)
                {
                    if (xml.NamespaceURI != SvgNamespace || !IsElement(xml.LocalName) || xml.Depth >= MaxDepth)
                    {
                        return false;
                    }

                    if (xml.Depth == 0)
                    {
                        if (xml.LocalName != "svg")
                        {
                            return false;
                        }

                        hasRoot = true;
                    }

                    if (!HasSafeAttributes(xml))
                    {
                        return false;
                    }
                }
                else if (xml.NodeType is not (XmlNodeType.EndElement or XmlNodeType.Text or XmlNodeType.CDATA
                    or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace or XmlNodeType.Comment
                    or XmlNodeType.XmlDeclaration))
                {
                    return false;
                }
            }

            return hasRoot;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static bool IsElement(string name)
        => name is "svg" or "g" or "defs" or "linearGradient" or "radialGradient" or "stop"
            or "rect" or "circle" or "ellipse" or "line" or "polyline" or "polygon" or "path"
            or "clipPath" or "text" or "tspan" or "title" or "desc";

    private static bool HasSafeAttributes(XmlReader xml)
    {
        var element = xml.LocalName;
        if (!xml.MoveToFirstAttribute())
        {
            return true;
        }

        do
        {
            if (xml.NamespaceURI == XmlnsNamespace)
            {
                if (xml.Value != SvgNamespace && !(xml.Prefix == "xmlns" && xml.Value == XlinkNamespace))
                {
                    return false;
                }
            }
            else if (xml.NamespaceURI == XlinkNamespace)
            {
                if (xml.LocalName != "href" || !IsGradient(element) || !IsFragment(xml.Value))
                {
                    return false;
                }
            }
            else if (xml.NamespaceURI.Length != 0 || !IsAttribute(element, xml.LocalName, xml.Value))
            {
                return false;
            }
        } while (xml.MoveToNextAttribute());

        xml.MoveToElement();
        return true;
    }

    private static bool IsAttribute(string element, string name, string value)
        => name switch
        {
            "href" => IsGradient(element) && IsFragment(value),
            "fill" or "stroke" => IsColor(value) || IsLocalUrl(value),
            "color" or "stop-color" => IsColor(value),
            "clip-path" => value == "none" || IsLocalUrl(value),
            "id" or "class" or "role" or "aria-label" or "aria-labelledby" or "version"
                or "viewBox" or "preserveAspectRatio" or "x" or "y" or "x1" or "y1" or "x2" or "y2"
                or "cx" or "cy" or "r" or "rx" or "ry" or "fx" or "fy" or "fr" or "width" or "height"
                or "d" or "points" or "pathLength" or "transform" or "gradientTransform" or "gradientUnits"
                or "spreadMethod" or "clipPathUnits" or "offset" or "opacity" or "fill-opacity" or "fill-rule"
                or "stroke-opacity" or "stroke-width" or "stroke-linecap" or "stroke-linejoin" or "stroke-miterlimit"
                or "stroke-dasharray" or "stroke-dashoffset" or "clip-rule" or "stop-opacity"
                or "font-family" or "font-size" or "font-style" or "font-weight" or "text-anchor"
                or "dominant-baseline" or "textLength" or "lengthAdjust" or "dx" or "dy" or "rotate" => true,
            _ => false
        };

    private static bool IsGradient(string name) => name is "linearGradient" or "radialGradient";

    private static bool IsFragment(string value)
        => value.Length > 1 && value[0] == '#'
            && value[1..].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    private static bool IsLocalUrl(string value)
        => value.StartsWith("url(", StringComparison.Ordinal) && value.EndsWith(')') && IsFragment(value[4..^1]);

    private static bool IsColor(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        if (value[0] == '#')
        {
            return value.Length is 4 or 5 or 7 or 9 && value[1..].All(char.IsAsciiHexDigit);
        }

        if (value.All(char.IsAsciiLetter))
        {
            return true;
        }

        var open = value.IndexOf('(');
        return open > 0 && value.EndsWith(')') && value[..open] is "rgb" or "rgba" or "hsl" or "hsla"
            && value[(open + 1)..^1].Length > 0
            && value[(open + 1)..^1].All(c => char.IsAsciiDigit(c) || " .,%+-/".Contains(c));
    }
}
