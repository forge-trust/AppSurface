using System.Buffers.Binary;
using System.Xml;

namespace ForgeTrust.RazorWire.Cli;

/// <summary>
/// Checks the format of an unmarked preview without launching a browser. PNGs use the
/// raster validator, SVGs must parse as SVG, and other formats use container signatures.
/// The normal text artifact audit still runs for SVG content.
/// </summary>
internal static class StaticSocialImage
{
    /// <summary>Rejects unknown formats and non-image responses carrying an image media type.</summary>
    internal static bool Matches(string mediaType, byte[] bytes)
    {
        var type = mediaType.ToLowerInvariant();
        return type switch
        {
            "image/svg+xml" => IsSvg(bytes),
            "image/png" => ExportCardPng.IsValidStatic(bytes),
            "image/jpg" => RasterMediaType(bytes) == "image/jpeg",
            "image/x-icon" => RasterMediaType(bytes) == "image/vnd.microsoft.icon",
            _ => RasterMediaType(bytes) == type
        };
    }

    /// <summary>Identifies binary image containers. Unknown content requires a separate text audit.</summary>
    internal static string? RasterMediaType(ReadOnlySpan<byte> data)
    {
        return data switch
        {
            [137, 80, 78, 71, 13, 10, 26, 10, ..] => "image/png",
            [0xff, 0xd8, 0xff, .., 0xff, 0xd9] when data.Length >= 12 => "image/jpeg",
            [.., 0x3b] when data.Length >= 14 && (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) => "image/gif",
            _ when data.Length >= 20 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBPVP8"u8)
                && BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) == data.Length - 8 => "image/webp",
            _ when data.Length >= 16 && (data[4..].StartsWith("ftypavif"u8) || data[4..].StartsWith("ftypavis"u8))
                && BinaryPrimitives.ReadUInt32BigEndian(data) <= data.Length => "image/avif",
            _ when data.Length >= 26 && data.StartsWith("BM"u8)
                && BinaryPrimitives.ReadUInt32LittleEndian(data[2..]) == data.Length => "image/bmp",
            [0, 0, 1, 0, ..] when data.Length >= 22
                && BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) > 0 => "image/vnd.microsoft.icon",
            _ => null
        };
    }

    private static bool IsSvg(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var xml = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            if (xml.MoveToContent() != XmlNodeType.Element || xml.LocalName != "svg"
                || xml.NamespaceURI != "http://www.w3.org/2000/svg")
            {
                return false;
            }

            xml.Skip();
            return xml.MoveToContent() == XmlNodeType.None;
        }
        catch (XmlException)
        {
            return false;
        }
    }
}
