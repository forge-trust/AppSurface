using System.Buffers.Binary;

namespace ForgeTrust.RazorWire.Cli;

/// <summary>Bounds shared by static previews and the images used in browser captures.</summary>
internal static class SocialImageLimits
{
    /// <summary>Maximum bytes per image response or decoded data URL, including images discovered before their metadata.</summary>
    internal const int MaxImageBytes = 32 * 1024 * 1024;

    /// <summary>Enforces the shared static image limits before parsing or allocating a raster.</summary>
    internal static bool HasValidDimensions(long width, long height)
        => width is > 0 and <= 65535 && height is > 0 and <= 65535
            && width * height <= 32L * 1024 * 1024;
}

/// <summary>
/// Checks the format of an unmarked preview without launching a browser. PNGs use the
/// raster validator, SVGs must pass the SVG safety check, and other formats use bounded container checks.
/// The normal text artifact audit still runs for SVG content.
/// </summary>
internal static class StaticSocialImage
{
    private static string NormalizeMediaType(string mediaType) => mediaType.ToLowerInvariant() switch
    {
        "image/jpg" => "image/jpeg",
        "image/x-icon" => "image/vnd.microsoft.icon",
        var type => type
    };

    /// <summary>Checks the static host filename after one URL decode. Extensionless image routes are allowed.</summary>
    internal static bool HasCompatibleFileName(string route, string mediaType)
    {
        var name = Path.GetFileName(Uri.UnescapeDataString(route));
        var extension = Path.GetExtension(name).ToLowerInvariant();
        return !string.IsNullOrEmpty(name) && !name.EndsWith('.')
            && (extension.Length == 0 || (NormalizeMediaType(mediaType) switch
            {
                "image/png" => extension == ".png",
                "image/jpeg" => extension is ".jpg" or ".jpeg",
                "image/svg+xml" => extension == ".svg",
                "image/gif" => extension == ".gif",
                "image/webp" => extension == ".webp",
                "image/avif" => extension == ".avif",
                "image/bmp" => extension == ".bmp",
                "image/vnd.microsoft.icon" => extension == ".ico",
                _ => false
            }));
    }

    /// <summary>Rejects unknown formats and non-image responses carrying an image media type.</summary>
    internal static bool Matches(string mediaType, byte[] bytes)
    {
        var type = NormalizeMediaType(mediaType);
        return type switch
        {
            "image/svg+xml" => StaticSocialSvg.IsSafe(bytes),
            "image/png" => ExportCardPng.IsValidStatic(bytes),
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
