using System.Buffers.Binary;

namespace ForgeTrust.RazorWire.Cli;

/// <summary>
/// Checks the format of an unmarked preview without launching a browser. PNGs use the
/// raster validator, SVGs must pass the SVG safety check, and other formats use bounded container checks.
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
            "image/svg+xml" => StaticSocialSvg.IsSafe(bytes),
            "image/png" => ExportCardPng.IsValidStatic(bytes),
            "image/jpg" => StaticSocialRaster.IsValid("image/jpeg", bytes),
            "image/x-icon" => StaticSocialRaster.IsValid("image/vnd.microsoft.icon", bytes),
            _ => StaticSocialRaster.IsValid(type, bytes)
        };
    }

    /// <summary>Identifies binary image containers. Unknown content requires a separate text audit.</summary>
    internal static string? RasterMediaType(ReadOnlySpan<byte> data)
    {
        return data switch
        {
            [137, 80, 78, 71, 13, 10, 26, 10, ..] => "image/png",
            [0xff, 0xd8, 0xff, ..] => "image/jpeg",
            _ when data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8) => "image/gif",
            _ when data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8) => "image/webp",
            _ when data.Length >= 14 && data.StartsWith("BM"u8) => "image/bmp",
            [0, 0, 1, 0, ..] when data.Length >= 22
                && BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) > 0 => "image/vnd.microsoft.icon",
            _ when data.Length >= 16 && (data[4..].StartsWith("ftypavif"u8) || data[4..].StartsWith("ftypavis"u8))
                && BinaryPrimitives.ReadUInt32BigEndian(data) <= data.Length => "image/avif",
            _ when StaticSocialRaster.HasAvifBrand(data) => "image/avif",
            _ => null
        };
    }
}
