using static System.Buffers.Binary.BinaryPrimitives;

namespace ForgeTrust.RazorWire.Cli;

/// <summary>Checks the dimensions and payload of static raster containers.</summary>
/// <remarks>These checks inspect container structure without decoding pixel streams. PNG uses the PNG validator.</remarks>
internal static class StaticSocialRaster
{
    private const long MaxIconBytes = 65L * 1024 * 1024;
    private const long MaxIconPixels = 32L * 1024 * 1024;

    /// <summary>Checks a binary preview against its declared media type.</summary>
    internal static bool IsValid(string mediaType, ReadOnlySpan<byte> data) => mediaType switch
    {
        "image/jpeg" => IsJpeg(data),
        "image/gif" => IsGif(data),
        "image/webp" => IsWebP(data),
        "image/avif" => IsAvif(data),
        "image/bmp" => IsBmp(data),
        "image/vnd.microsoft.icon" => IsIcon(data),
        _ => false
    };

    private static bool IsSize(uint width, uint height)
        => width is > 0 and <= 65535 && height is > 0 and <= 65535
            && (long)width * height <= 32L * 1024 * 1024;

    private static bool IsJpeg(ReadOnlySpan<byte> data)
    {
        if (!data.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8]))
        {
            return false;
        }

        var offset = 2;
        var hasFrame = false;
        while (offset < data.Length && data[offset++] == 0xff)
        {
            while (offset < data.Length && data[offset] == 0xff)
            {
                offset++;
            }
            if (data.Length - offset < 3)
            {
                return false;
            }

            var marker = data[offset++];
            if (marker == 0x01)
            {
                continue;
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
                    && IsSize(ReadUInt16BigEndian(segment[3..]), ReadUInt16BigEndian(segment[1..]));
                if (!hasFrame)
                {
                    return false;
                }
            }
            else if (marker == 0xda)
            {
                return hasFrame && segment.Length >= 4 && segment[0] is > 0 and <= 4
                    && segment.Length == 4 + 2 * segment[0]
                    && data[offset..].IndexOf((ReadOnlySpan<byte>)[0xff, 0xd9]) > 0;
            }
            else if (marker is 0 or 0xd8 or 0xd9 or >= 0xd0 and <= 0xd7)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsGif(ReadOnlySpan<byte> data)
    {
        if (data.Length < 13 || !(data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8))
            || !IsSize(ReadUInt16LittleEndian(data[6..]), ReadUInt16LittleEndian(data[8..])))
        {
            return false;
        }

        var offset = 13 + ColorTableLength(data[10]);
        while (offset < data.Length)
        {
            var block = data[offset++];
            if (block == 0x21 && offset < data.Length)
            {
                offset++; // Extension label.
            }
            else if (block == 0x2c && data.Length - offset >= 9
                && IsSize(ReadUInt16LittleEndian(data[(offset + 4)..]), ReadUInt16LittleEndian(data[(offset + 6)..])))
            {
                offset += 9 + ColorTableLength(data[offset + 8]);
                return offset < data.Length && data[offset++] is >= 2 and <= 8
                    && SkipBlocks(data, ref offset, true) && data[offset..].Contains((byte)0x3b);
            }
            else
            {
                return false;
            }

            if (!SkipBlocks(data, ref offset, false))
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
        return size >= 4 && size <= data.Length - 8 && HasWebPFrame(data.Slice(12, (int)size - 4), true);
    }

    private static bool HasWebPFrame(ReadOnlySpan<byte> data, bool allowAnimation)
    {
        while (data.Length >= 8)
        {
            var size = ReadUInt32LittleEndian(data[4..]);
            if (size > data.Length - 8 || size + (size & 1) > data.Length - 8)
            {
                return false;
            }
            var chunk = data.Slice(8, (int)size);
            if (data.StartsWith("VP8 "u8))
            {
                return chunk.Length > 10 && (chunk[0] & 1) == 0
                    && chunk[3..].StartsWith((ReadOnlySpan<byte>)[0x9d, 1, 0x2a])
                    && (UInt24(chunk) >> 5) is var partition && partition > 0 && partition <= chunk.Length - 10
                    && IsSize((uint)(ReadUInt16LittleEndian(chunk[6..]) & 0x3fff),
                        (uint)(ReadUInt16LittleEndian(chunk[8..]) & 0x3fff));
            }

            if (data.StartsWith("VP8L"u8))
            {
                if (chunk.Length <= 5 || chunk[0] != 0x2f)
                {
                    return false;
                }
                var bits = ReadUInt32LittleEndian(chunk[1..]);
                return bits >> 29 == 0 && IsSize(1 + (bits & 0x3fff), 1 + ((bits >> 14) & 0x3fff));
            }

            if (data.StartsWith("VP8X"u8) && (chunk.Length < 10
                || !IsSize(1 + UInt24(chunk[4..]), 1 + UInt24(chunk[7..]))))
            {
                return false;
            }

            if (data.StartsWith("ANMF"u8))
            {
                return allowAnimation && chunk.Length > 16 && IsSize(1 + UInt24(chunk[6..]), 1 + UInt24(chunk[9..]))
                    && HasWebPFrame(chunk[16..], false);
            }

            data = data[(8 + (int)size + (int)(size & 1))..];
        }

        return false;
    }

    private static uint UInt24(ReadOnlySpan<byte> data) => (uint)(data[0] | data[1] << 8 | data[2] << 16);

    /// <summary>Recognizes an AVIF brand in the file type box, including compatible brands.</summary>
    internal static bool HasAvifBrand(ReadOnlySpan<byte> data)
    {
        while (ReadBox(ref data, out var type, out var box))
        {
            if (!type.SequenceEqual("ftyp"u8))
            {
                continue;
            }
            if (box.Length < 8 || box.Length % 4 != 0)
            {
                return false;
            }
            for (var i = 0; i < box.Length; i += 4)
            {
                if (i != 4 && (box[i..].StartsWith("avif"u8) || box[i..].StartsWith("avis"u8)))
                {
                    return true;
                }
            }
            return false;
        }

        return false;
    }

    private static bool IsAvif(ReadOnlySpan<byte> data)
    {
        var hasSize = false;
        var hasData = false;
        return HasAvifBrand(data) && ReadAvifBoxes(data, 0, ref hasSize, ref hasData) && hasSize && hasData;
    }

    private static bool ReadAvifBoxes(ReadOnlySpan<byte> data, int depth, ref bool hasSize, ref bool hasData)
    {
        while (!data.IsEmpty)
        {
            if (!ReadBox(ref data, out var type, out var box))
            {
                return false;
            }
            if (type.SequenceEqual("ispe"u8))
            {
                hasSize |= box.Length >= 12 && IsSize(ReadUInt32BigEndian(box[4..]), ReadUInt32BigEndian(box[8..]));
            }
            else if (type.SequenceEqual("av01"u8))
            {
                hasSize |= box.Length >= 78 && IsSize(ReadUInt16BigEndian(box[24..]), ReadUInt16BigEndian(box[26..]));
            }
            else if (type.SequenceEqual("mdat"u8) || type.SequenceEqual("idat"u8))
            {
                hasData |= !box.IsEmpty;
            }
            else
            {
                // Containers have fixed prefixes before their child boxes.
                var prefix = type.SequenceEqual("meta"u8) ? 4 : type.SequenceEqual("stsd"u8) ? 8
                    : type.SequenceEqual("iprp"u8) || type.SequenceEqual("ipco"u8) || type.SequenceEqual("moov"u8)
                    || type.SequenceEqual("trak"u8) || type.SequenceEqual("mdia"u8)
                    || type.SequenceEqual("minf"u8) || type.SequenceEqual("stbl"u8) ? 0 : -1;
                if (prefix >= 0 && (depth >= 10 || box.Length < prefix
                    || !ReadAvifBoxes(box[prefix..], depth + 1, ref hasSize, ref hasData)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool ReadBox(ref ReadOnlySpan<byte> data, out ReadOnlySpan<byte> type, out ReadOnlySpan<byte> box)
    {
        type = box = default;
        if (data.Length < 8)
        {
            return false;
        }
        ulong size = ReadUInt32BigEndian(data);
        var header = 8;
        if (size == 1)
        {
            if (data.Length < 16)
            {
                return false;
            }
            size = ReadUInt64BigEndian(data[8..]);
            header = 16;
        }
        else if (size == 0)
        {
            size = (ulong)data.Length;
        }
        if (size < (ulong)header || size > (ulong)data.Length)
        {
            return false;
        }
        type = data.Slice(4, 4);
        box = data.Slice(header, (int)size - header);
        data = data[(int)size..];
        return true;
    }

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
        if (data.Length < 6 || !data.StartsWith((ReadOnlySpan<byte>)[0, 0, 1, 0]))
        {
            return false;
        }
        var count = ReadUInt16LittleEndian(data[4..]);
        var end = 6 + 16 * count;
        if (count == 0 || end > data.Length)
        {
            return false;
        }

        // Count every entry, including overlapping payloads, before decoding any PNGs.
        long totalBytes = 0, totalPixels = 0;
        for (var i = 6; i < end; i += 16)
        {
            var width = data[i] == 0 ? 256 : data[i];
            var height = data[i + 1] == 0 ? 256 : data[i + 1];
            var size = ReadUInt32LittleEndian(data[(i + 8)..]);
            var offset = ReadUInt32LittleEndian(data[(i + 12)..]);
            totalBytes += size;
            totalPixels += width * height;
            if (offset < end || offset > data.Length || size > data.Length - offset
                || totalBytes > MaxIconBytes || totalPixels > MaxIconPixels)
            {
                return false;
            }
        }

        for (var i = 6; i < end; i += 16)
        {
            var width = data[i] == 0 ? 256 : data[i];
            var height = data[i + 1] == 0 ? 256 : data[i + 1];
            var size = ReadUInt32LittleEndian(data[(i + 8)..]);
            var offset = ReadUInt32LittleEndian(data[(i + 12)..]);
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
            height = Math.Abs((long)ReadInt32LittleEndian(data[8..]));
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

        if (width is <= 0 or > 65535 || height is <= 0 or > 65535 || !IsSize((uint)width, (uint)height)
            || planes != 1 || bits is not (1 or 4 or 8 or 16 or 24 or 32) || compression is not (0 or 1 or 2 or 3 or 6)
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

        var pixels = data[(int)start..];
        if (compression is 1 or 2)
        {
            return pixels.IndexOf((ReadOnlySpan<byte>)[0, 1]) > 0;
        }
        return ((width * bits + 31) / 32) * 4 * height <= pixels.Length;
    }
}
