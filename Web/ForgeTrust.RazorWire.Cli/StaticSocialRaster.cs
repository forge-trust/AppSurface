using static System.Buffers.Binary.BinaryPrimitives;

namespace ForgeTrust.RazorWire.Cli;

/// <summary>Checks the dimensions and payload of static raster containers.</summary>
/// <remarks>
/// These checks inspect container structure without decoding pixel streams. PNG uses the PNG validator.
/// Raster dimensions, input size, and cumulative animation or icon work are bounded.
/// </remarks>
internal static partial class StaticSocialRaster
{
    private const int MaxRasterBytes = 65 * 1024 * 1024;
    private const long MaxIconBytes = MaxRasterBytes;
    private const long MaxIconPixels = 32L * 1024 * 1024;
    private const long MaxAnimationPixels = 32L * 1024 * 1024;

    /// <summary>Checks a binary preview against its declared media type.</summary>
    internal static bool IsValid(string mediaType, ReadOnlySpan<byte> data) => data.Length <= MaxRasterBytes && (mediaType switch
    {
        "image/jpeg" => IsJpeg(data),
        "image/gif" => IsGif(data),
        "image/webp" => IsWebP(data),
        "image/avif" => IsAvif(data),
        "image/bmp" => IsBmp(data),
        "image/vnd.microsoft.icon" => IsIcon(data),
        _ => false
    });

    private static bool IsJpeg(ReadOnlySpan<byte> data)
    {
        if (!data.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8]))
        {
            return false;
        }

        var offset = 2;
        var hasFrame = false;
        var hasScan = false;
        while (ReadJpegMarker(data, ref offset, out var marker))
        {
            if (marker == 0xd9)
            {
                // Some encoders append zero padding after the end marker.
                return hasScan && data[offset..].IndexOfAnyExcept((byte)0) < 0;
            }
            if (marker is < 0xc0 or 0xd8 or >= 0xd0 and <= 0xd7)
            {
                if (marker == 0x01)
                {
                    continue;
                }
                return false;
            }
            if (data.Length - offset < 2)
            {
                return false;
            }
            var length = ReadUInt16BigEndian(data[offset..]);
            if (length < 2 || length > data.Length - offset)
            {
                return false;
            }

            var segment = data.Slice(offset + 2, length - 2);
            offset += length;
            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
            {
                hasFrame = segment.Length >= 6 && segment[5] != 0 && segment.Length == 6 + 3 * segment[5]
                    && SocialImageLimits.HasValidDimensions(ReadUInt16BigEndian(segment[3..]), ReadUInt16BigEndian(segment[1..]));
                if (!hasFrame)
                {
                    return false;
                }
                hasScan = false;
            }
            else if (marker == 0xda)
            {
                if (!hasFrame || segment.Length < 4 || segment[0] is 0 or > 4
                    || segment.Length != 4 + 2 * segment[0] || !SkipJpegScan(data, ref offset))
                {
                    return false;
                }
                hasScan = true;
            }
        }

        return false;
    }

    private static bool ReadJpegMarker(ReadOnlySpan<byte> data, ref int offset, out byte marker)
    {
        marker = 0;
        if (offset >= data.Length || data[offset++] != 0xff)
        {
            return false;
        }
        while (offset < data.Length && data[offset] == 0xff)
        {
            offset++;
        }
        if (offset == data.Length)
        {
            return false;
        }
        marker = data[offset++];
        return true;
    }

    private static bool SkipJpegScan(ReadOnlySpan<byte> data, ref int offset)
    {
        var hasData = false;
        while (offset < data.Length)
        {
            if (data[offset] != 0xff)
            {
                hasData = true;
                offset++;
                continue;
            }

            var markerOffset = offset;
            if (!ReadJpegMarker(data, ref offset, out var marker))
            {
                return false;
            }
            if (marker == 0)
            {
                hasData = true; // A stuffed 0xff byte belongs to the entropy data.
            }
            else if (marker is not (0x01 or >= 0xd0 and <= 0xd7))
            {
                offset = markerOffset;
                return hasData;
            }
        }
        return false;
    }

    private static bool IsGif(ReadOnlySpan<byte> data)
    {
        if (data.Length < 13 || !(data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8))
            || !SocialImageLimits.HasValidDimensions(ReadUInt16LittleEndian(data[6..]), ReadUInt16LittleEndian(data[8..])))
        {
            return false;
        }

        var width = ReadUInt16LittleEndian(data[6..]);
        var height = ReadUInt16LittleEndian(data[8..]);
        var offset = 13 + ColorTableLength(data[10]);
        var hasFrame = false;
        long totalPixels = 0;
        while (offset < data.Length)
        {
            var block = data[offset++];
            if (block == 0x3b)
            {
                return hasFrame && data[offset..].IndexOfAnyExcept((byte)0) < 0;
            }
            if (block == 0x21 && offset < data.Length)
            {
                var label = data[offset++];
                var fixedSize = label switch { 0xf9 => 4, 0xff => 11, 0x01 => 12, _ => 0 };
                if (fixedSize != 0 && (offset >= data.Length || data[offset] != fixedSize))
                {
                    return false;
                }
                if (label == 0xf9 && (data.Length - offset < 6 || data[offset + 5] != 0))
                {
                    return false;
                }
                if (!SkipBlocks(data, ref offset, false))
                {
                    return false;
                }
            }
            else if (block == 0x2c && data.Length - offset >= 9)
            {
                var left = ReadUInt16LittleEndian(data[offset..]);
                var top = ReadUInt16LittleEndian(data[(offset + 2)..]);
                var frameWidth = ReadUInt16LittleEndian(data[(offset + 4)..]);
                var frameHeight = ReadUInt16LittleEndian(data[(offset + 6)..]);
                if (!SocialImageLimits.HasValidDimensions(frameWidth, frameHeight) || left + frameWidth > width || top + frameHeight > height)
                {
                    return false;
                }
                // Animation can require compositing the whole logical screen for each frame.
                totalPixels += (long)width * height;
                if (totalPixels > MaxAnimationPixels)
                {
                    return false;
                }
                offset += 9 + ColorTableLength(data[offset + 8]);
                if (offset >= data.Length || data[offset++] is < 2 or > 8 || !SkipBlocks(data, ref offset, true))
                {
                    return false;
                }
                hasFrame = true;
            }
            else
            {
                return false;
            }
        }

        return false;
    }

    private static int ColorTableLength(byte flags) => (flags & 0x80) == 0 ? 0 : 3 * (2 << (flags & 7));

    private static bool SkipBlocks(ReadOnlySpan<byte> data, ref int offset, bool requireData)
    {
        var hasData = false;
        while (offset < data.Length)
        {
            var size = data[offset++];
            if (size == 0)
            {
                return hasData || !requireData;
            }
            if (size > data.Length - offset)
            {
                return false;
            }
            hasData = true;
            offset += size;
        }

        return false;
    }

    private static bool IsWebP(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12 || !data.StartsWith("RIFF"u8) || !data[8..].StartsWith("WEBP"u8))
        {
            return false;
        }
        var size = ReadUInt32LittleEndian(data[4..]);
        if (size != data.Length - 8)
        {
            return false;
        }

        data = data[12..];
        uint width = 0, height = 0;
        var extended = false;
        var animated = false;
        var hasAnimation = false;
        var hasFrame = false;
        var first = true;
        // Zero means absent, -1 means compressed, and positive values count raw alpha bytes.
        var alphaBytes = 0;
        long totalPixels = 0;
        while (!data.IsEmpty)
        {
            if (!ReadWebPChunk(ref data, out var type, out var chunk))
            {
                return false;
            }
            if (type.SequenceEqual("VP8X"u8))
            {
                if (!first || chunk.Length != 10 || (chunk[0] & 0xc1) != 0
                    || chunk[1] != 0 || chunk[2] != 0 || chunk[3] != 0)
                {
                    return false;
                }
                width = 1 + UInt24(chunk[4..]);
                height = 1 + UInt24(chunk[7..]);
                if (!SocialImageLimits.HasValidDimensions(width, height))
                {
                    return false;
                }
                extended = true;
                animated = (chunk[0] & 2) != 0;
            }
            else if (type.SequenceEqual("ANIM"u8))
            {
                if (!animated || hasAnimation || chunk.Length != 6)
                {
                    return false;
                }
                hasAnimation = true;
            }
            else if (type.SequenceEqual("ANMF"u8))
            {
                if (!hasAnimation || chunk.Length < 16 || (chunk[15] & 0xfc) != 0)
                {
                    return false;
                }
                var left = 2 * UInt24(chunk);
                var top = 2 * UInt24(chunk[3..]);
                var frameWidth = 1 + UInt24(chunk[6..]);
                var frameHeight = 1 + UInt24(chunk[9..]);
                totalPixels += (long)width * height;
                if (left + frameWidth > width || top + frameHeight > height || totalPixels > MaxAnimationPixels
                    || !IsWebPFrame(chunk[16..], frameWidth, frameHeight))
                {
                    return false;
                }
                hasFrame = true;
            }
            else if (type.SequenceEqual("ALPH"u8))
            {
                if (!extended || animated || hasFrame || alphaBytes != 0 || !IsWebPAlpha(chunk))
                {
                    return false;
                }
                alphaBytes = (chunk[0] & 3) == 0 ? chunk.Length - 1 : -1;
            }
            else if (type.SequenceEqual("VP8 "u8) || type.SequenceEqual("VP8L"u8))
            {
                var lossless = type.SequenceEqual("VP8L"u8);
                if (animated || hasFrame || !ReadWebPImage(chunk, lossless, out var imageWidth, out var imageHeight)
                    || (extended && (imageWidth != width || imageHeight != height))
                    || (alphaBytes != 0 && (lossless || !MatchesWebPAlpha(alphaBytes, imageWidth, imageHeight))))
                {
                    return false;
                }
                hasFrame = true;
            }
            first = false;
        }

        return hasFrame;
    }

    private static bool IsWebPFrame(ReadOnlySpan<byte> data, uint width, uint height)
    {
        var hasFrame = false;
        var alphaBytes = 0;
        while (!data.IsEmpty)
        {
            if (!ReadWebPChunk(ref data, out var type, out var chunk))
            {
                return false;
            }
            if (type.SequenceEqual("ALPH"u8))
            {
                if (hasFrame || alphaBytes != 0 || !IsWebPAlpha(chunk))
                {
                    return false;
                }
                alphaBytes = (chunk[0] & 3) == 0 ? chunk.Length - 1 : -1;
            }
            else if (type.SequenceEqual("VP8 "u8) || type.SequenceEqual("VP8L"u8))
            {
                var lossless = type.SequenceEqual("VP8L"u8);
                if (hasFrame || !ReadWebPImage(chunk, lossless, out var imageWidth, out var imageHeight)
                    || imageWidth != width || imageHeight != height
                    || (alphaBytes != 0 && (lossless || !MatchesWebPAlpha(alphaBytes, width, height))))
                {
                    return false;
                }
                hasFrame = true;
            }
            else if (type.SequenceEqual("VP8X"u8) || type.SequenceEqual("ANIM"u8) || type.SequenceEqual("ANMF"u8))
            {
                return false;
            }
        }
        return hasFrame;
    }

    private static bool ReadWebPChunk(ref ReadOnlySpan<byte> data, out ReadOnlySpan<byte> type, out ReadOnlySpan<byte> chunk)
    {
        type = chunk = default;
        if (data.Length < 8)
        {
            return false;
        }
        var size = ReadUInt32LittleEndian(data[4..]);
        if (size > data.Length - 8 || size + (size & 1) > data.Length - 8
            || ((size & 1) != 0 && data[8 + (int)size] != 0))
        {
            return false;
        }
        type = data[..4];
        chunk = data.Slice(8, (int)size);
        data = data[(8 + (int)size + (int)(size & 1))..];
        return true;
    }

    private static bool ReadWebPImage(ReadOnlySpan<byte> chunk, bool lossless, out uint width, out uint height)
    {
        width = height = 0;
        if (lossless)
        {
            if (chunk.Length <= 5 || chunk[0] != 0x2f)
            {
                return false;
            }
            var bits = ReadUInt32LittleEndian(chunk[1..]);
            width = 1 + (bits & 0x3fff);
            height = 1 + ((bits >> 14) & 0x3fff);
            return bits >> 29 == 0 && SocialImageLimits.HasValidDimensions(width, height);
        }
        if (chunk.Length <= 10 || (chunk[0] & 1) != 0
            || !chunk[3..].StartsWith((ReadOnlySpan<byte>)[0x9d, 1, 0x2a]))
        {
            return false;
        }
        var partition = UInt24(chunk) >> 5;
        width = (uint)(ReadUInt16LittleEndian(chunk[6..]) & 0x3fff);
        height = (uint)(ReadUInt16LittleEndian(chunk[8..]) & 0x3fff);
        return partition > 0 && partition <= chunk.Length - 10 && SocialImageLimits.HasValidDimensions(width, height);
    }

    private static bool IsWebPAlpha(ReadOnlySpan<byte> alpha)
        => alpha.Length > 1 && (alpha[0] & 0xc0) == 0 && (alpha[0] & 3) <= 1 && ((alpha[0] >> 4) & 3) <= 1;

    private static bool MatchesWebPAlpha(int alphaBytes, uint width, uint height)
        => alphaBytes < 0 || alphaBytes == (long)width * height;

    private static uint UInt24(ReadOnlySpan<byte> data) => (uint)(data[0] | data[1] << 8 | data[2] << 16);

    private static bool IsBmp(ReadOnlySpan<byte> data)
    {
        if (data.Length < 14 || !data.StartsWith("BM"u8))
        {
            return false;
        }
        var size = ReadUInt32LittleEndian(data[2..]);
        var pixels = ReadUInt32LittleEndian(data[10..]);
        return size <= data.Length && size >= 14 && pixels >= 14 && pixels <= size
            && IsDib(data.Slice(14, (int)size - 14), (int)pixels - 14, 0, 0);
    }

    private static bool IsIcon(ReadOnlySpan<byte> data)
    {
        const int headerSize = 6;
        const int entrySize = 16;
        if (data.Length < headerSize || !data.StartsWith((ReadOnlySpan<byte>)[0, 0, 1, 0]))
        {
            return false;
        }
        var count = ReadUInt16LittleEndian(data[4..]);
        var end = headerSize + entrySize * count;
        if (count == 0 || end > data.Length)
        {
            return false;
        }

        // Count every entry, including overlapping payloads, before decoding any PNGs.
        long totalBytes = 0, totalPixels = 0;
        for (var i = headerSize; i < end; i += entrySize)
        {
            var (width, height, size, offset) = ReadIconEntry(data[i..]);
            totalBytes += size;
            totalPixels += width * height;
            if (offset < end || offset > data.Length || size > data.Length - offset
                || totalBytes > MaxIconBytes || totalPixels > MaxIconPixels)
            {
                return false;
            }
        }

        for (var i = headerSize; i < end; i += entrySize)
        {
            var (width, height, size, offset) = ReadIconEntry(data[i..]);
            var image = data.Slice((int)offset, (int)size);
            var png = image.StartsWith((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]);
            if (png ? image.Length < 24 || ReadUInt32BigEndian(image[16..]) != width
                    || ReadUInt32BigEndian(image[20..]) != height || !ExportCardPng.IsValidStatic(image)
                : !IsDib(image, -1, width, height))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Reads a complete ICO directory entry. A zero dimension represents 256 pixels.</summary>
    private static (int Width, int Height, uint Size, uint Offset) ReadIconEntry(ReadOnlySpan<byte> entry)
        => (entry[0] == 0 ? 256 : entry[0], entry[1] == 0 ? 256 : entry[1],
            ReadUInt32LittleEndian(entry[8..]), ReadUInt32LittleEndian(entry[12..]));

    private static bool IsDib(ReadOnlySpan<byte> data, int pixelOffset, int iconWidth, int iconHeight)
    {
        if (data.Length < 12)
        {
            return false;
        }
        var header = ReadUInt32LittleEndian(data);
        if (header != 12 && (header < 40 || header > data.Length))
        {
            return false;
        }

        long width, height;
        var topDown = false;
        uint compression = 0, colors = 0;
        int planes, bits;
        if (header == 12)
        {
            width = ReadUInt16LittleEndian(data[4..]);
            height = ReadUInt16LittleEndian(data[6..]);
            planes = ReadUInt16LittleEndian(data[8..]);
            bits = ReadUInt16LittleEndian(data[10..]);
        }
        else
        {
            width = ReadInt32LittleEndian(data[4..]);
            var signedHeight = ReadInt32LittleEndian(data[8..]);
            topDown = signedHeight < 0;
            height = Math.Abs((long)signedHeight);
            planes = ReadUInt16LittleEndian(data[12..]);
            bits = ReadUInt16LittleEndian(data[14..]);
            compression = ReadUInt32LittleEndian(data[16..]);
            colors = ReadUInt32LittleEndian(data[32..]);
        }

        if (iconWidth != 0)
        {
            if (width != iconWidth || height != 2L * iconHeight)
            {
                return false;
            }
            height /= 2;
        }

        if (!SocialImageLimits.HasValidDimensions(width, height)
            || planes != 1 || bits is not (1 or 4 or 8 or 16 or 24 or 32) || compression is not (0 or 1 or 2 or 3 or 6)
            || (compression is 1 or 2 && topDown)
            || (compression == 1 && bits != 8) || (compression == 2 && bits != 4)
            || (compression is 3 or 6 && bits is not (16 or 32)))
        {
            return false;
        }

        var palette = colors != 0 ? colors : bits <= 8 ? 1u << bits : 0;
        var masks = header == 40 ? compression == 3 ? 12 : compression == 6 ? 16 : 0 : 0;
        var minimum = header + masks + (long)palette * (header == 12 ? 3 : 4);
        var start = pixelOffset < 0 ? minimum : pixelOffset;
        if (start < minimum || start > data.Length)
        {
            return false;
        }

        // A DIB icon ends with a 1-bit AND mask, with each row padded to four bytes.
        // Reserve it before decoding so an RLE stream cannot consume the mask as pixel data.
        var maskBytes = ((iconWidth + 31) / 32) * 4 * iconHeight;
        if (maskBytes > data.Length - start)
        {
            return false;
        }
        var pixels = data[(int)start..^maskBytes];
        if (compression is 1 or 2)
        {
            var imageSize = ReadUInt32LittleEndian(data[20..]);
            if (imageSize > pixels.Length)
            {
                return false;
            }
            if (imageSize != 0)
            {
                pixels = pixels[..(int)imageSize];
            }
            return IsBitmapRle(pixels, (int)width, (int)height, compression == 2);
        }
        return ((width * bits + 31) / 32) * 4 * height <= pixels.Length;
    }

    private static bool IsBitmapRle(ReadOnlySpan<byte> data, int width, int height, bool fourBit)
    {
        var x = 0;
        var y = 0;
        while (data.Length >= 2)
        {
            var count = data[0];
            var value = data[1];
            data = data[2..];
            if (count == 0 && value == 1)
            {
                return true; // End of bitmap, including a partially filled final row.
            }
            if (y >= height)
            {
                return false;
            }
            if (count != 0)
            {
                if (count > width - x)
                {
                    return false;
                }
                x += count;
            }
            else if (value == 0)
            {
                x = 0;
                y++;
            }
            else if (value == 2)
            {
                if (data.Length < 2 || data[0] >= width - x || data[1] >= height - y)
                {
                    return false;
                }
                x += data[0];
                y += data[1];
                data = data[2..];
            }
            else
            {
                var bytes = fourBit ? (value + 1) / 2 : value;
                var padded = (bytes + 1) & ~1;
                if (value > width - x || padded > data.Length)
                {
                    return false;
                }
                x += value;
                data = data[padded..];
            }
        }
        return false;
    }
}
