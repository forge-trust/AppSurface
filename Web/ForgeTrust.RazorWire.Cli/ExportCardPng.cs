using System.Buffers.Binary;
using System.IO.Compression;

namespace ForgeTrust.RazorWire.Cli;

/// <summary>Validates still PNGs used by generated cards and static social images.</summary>
/// <remarks>Checks raster data and bounds compressed color profiles without decoding their contents.</remarks>
internal static class ExportCardPng
{
    // Static images have no expected dimensions, so bound the work spent reading and decoding them.
    // Allow room for scanline filters and PNG/zlib overhead on a 4096 x 4096 RGBA image.
    private const int MaxStaticPngBytes = 65 * 1024 * 1024;
    private const int MaxStaticDimension = 65535;
    private const long MaxStaticPixels = 32L * 1024 * 1024;
    private const long MaxStaticRasterBytes = 65L * 1024 * 1024;
    private const int MaxColorProfileBytes = 4 * 1024 * 1024;

    private static readonly (int X, int Y, int StepX, int StepY)[] Adam7Passes =
    [
        (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4),
        (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)
    ];

    private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];

    /// <summary>Checks a noninterlaced, 8-bit PNG against the expected card dimensions.</summary>
    /// <param name="bytes">The complete PNG file.</param>
    /// <param name="width">The expected positive width in pixels.</param>
    /// <param name="height">The expected positive height in pixels.</param>
    /// <returns>Whether the PNG has a valid still raster and supported ancillary data.</returns>
    /// <remarks>Use <see cref="IsValidStatic"/> when the dimensions are supplied by an untrusted image.</remarks>
    public static bool IsValid(ReadOnlySpan<byte> bytes, int width, int height)
        => width > 0 && height > 0 && IsValidCore(bytes, width, height);

    /// <summary>Checks a static PNG using the dimensions and pixel format in its header.</summary>
    /// <param name="bytes">The complete PNG file.</param>
    /// <returns>Whether the PNG satisfies the still-image, format, and size checks.</returns>
    /// <remarks>
    /// Supports the PNG grayscale, truecolor, indexed and alpha formats, including Adam7 interlacing.
    /// Limits are 65 MiB of input and decoded scanlines, 65,535 pixels per dimension, and 32 Mi pixels.
    /// Animation, compressed text, and color profiles exceeding 4 MiB compressed or decoded are rejected.
    /// Color profile contents are bounded and checked for zlib integrity without interpreting the profile.
    /// </remarks>
    internal static bool IsValidStatic(ReadOnlySpan<byte> bytes) => IsValidCore(bytes, null, null);

    private static bool IsValidCore(ReadOnlySpan<byte> bytes, int? expectedWidth, int? expectedHeight)
    {
        if (bytes.Length < Signature.Length || (expectedWidth is null && bytes.Length > MaxStaticPngBytes)
            || !bytes[..Signature.Length].SequenceEqual(Signature))
        {
            return false;
        }

        using var imageData = new PngDataStream();
        var offset = Signature.Length;
        var hasHeader = false;
        var hasImageData = false;
        var imageDataClosed = false;
        var hasColorProfile = false;
        var paletteEntries = 0;
        PngHeader header = default;

        while (offset < bytes.Length)
        {
            if (bytes.Length - offset < 12)
            {
                return false;
            }

            var chunkLength = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset, 4));
            if (chunkLength > (uint)(bytes.Length - offset - 12))
            {
                return false;
            }

            var dataLength = (int)chunkLength;
            var chunkType = bytes.Slice(offset + 4, 4);
            var chunkData = bytes.Slice(offset + 8, dataLength);
            var storedCrc = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset + 8 + dataLength, 4));
            if (!IsValidChunkType(chunkType)
                || CalculateCrc32(bytes.Slice(offset + 4, 4 + dataLength)) != storedCrc)
            {
                return false;
            }

            var nextOffset = offset + 12 + dataLength;
            if (!hasHeader)
            {
                if (offset != Signature.Length || !chunkType.SequenceEqual("IHDR"u8)
                    || !TryReadHeader(chunkData, expectedWidth is null, out header)
                    || (expectedWidth is int width && (header.Width != width || header.Height != expectedHeight)))
                {
                    return false;
                }

                hasHeader = true;
                offset = nextOffset;
                continue;
            }

            if (chunkType.SequenceEqual("IHDR"u8))
            {
                return false;
            }

            if (chunkType.SequenceEqual("IDAT"u8))
            {
                if (imageDataClosed || (header.ColorType == 3 && paletteEntries == 0))
                {
                    return false;
                }

                hasImageData = true;
                imageData.Write(chunkData);
            }
            else
            {
                if (hasImageData)
                {
                    imageDataClosed = true;
                }

                if (chunkType.SequenceEqual("IEND"u8))
                {
                    return dataLength == 0 && hasImageData && nextOffset == bytes.Length
                        && HasValidRaster(imageData, header, paletteEntries);
                }

                if (chunkType.SequenceEqual("PLTE"u8))
                {
                    if (hasImageData || paletteEntries != 0 || header.ColorType is not (2 or 3 or 6)
                        || dataLength is < 3 or > 768 || dataLength % 3 != 0
                        || (header.ColorType == 3 && dataLength / 3 > 1 << header.BitDepth))
                    {
                        return false;
                    }

                    paletteEntries = dataLength / 3;
                }
                else if (chunkType.SequenceEqual("acTL"u8) || chunkType.SequenceEqual("fcTL"u8)
                    || chunkType.SequenceEqual("fdAT"u8) || chunkType.SequenceEqual("zTXt"u8))
                {
                    // Animation frames and compressed text have independent, unbounded zlib streams.
                    return false;
                }
                else if (chunkType.SequenceEqual("iCCP"u8))
                {
                    if (hasColorProfile || hasImageData || paletteEntries != 0 || !HasValidColorProfile(chunkData))
                    {
                        return false;
                    }

                    hasColorProfile = true;
                }
                else if (chunkType.SequenceEqual("iTXt"u8) && !IsUncompressedInternationalText(chunkData))
                {
                    return false;
                }
                else if ((chunkType[0] & 0x20) == 0)
                {
                    return false;
                }
            }

            offset = nextOffset;
        }

        return false;
    }

    private static bool IsUncompressedInternationalText(ReadOnlySpan<byte> data)
    {
        var keywordEnd = data.IndexOf((byte)0);
        if (keywordEnd is < 1 or > 79 || data.Length < keywordEnd + 5
            || data[keywordEnd + 1] != 0 || data[keywordEnd + 2] != 0)
        {
            return false;
        }

        var languageAndKeyword = data[(keywordEnd + 3)..];
        var languageEnd = languageAndKeyword.IndexOf((byte)0);
        return languageEnd >= 0 && languageAndKeyword[(languageEnd + 1)..].Contains((byte)0);
    }

    private static bool HasValidColorProfile(ReadOnlySpan<byte> data)
    {
        var keywordEnd = data.IndexOf((byte)0);
        if (keywordEnd is < 1 or > 79 || data.Length < keywordEnd + 3 || data[keywordEnd + 1] != 0)
        {
            return false;
        }

        var compressed = data[(keywordEnd + 2)..];
        if (compressed.Length is < 6 or > MaxColorProfileBytes)
        {
            return false;
        }

        using var profileData = new PngDataStream();
        profileData.Write(compressed);
        profileData.Position = 0;
        var expectedAdler32 = BinaryPrimitives.ReadUInt32BigEndian(compressed[^4..]);
        try
        {
            using var decompressor = new ZLibStream(profileData, CompressionMode.Decompress, leaveOpen: true);
            Span<byte> buffer = stackalloc byte[8192];
            uint adlerA = 1;
            uint adlerB = 0;
            var total = 0;
            int count;
            while ((count = decompressor.Read(buffer)) != 0)
            {
                total += count;
                if (total > MaxColorProfileBytes)
                {
                    return false;
                }

                UpdateAdler32(buffer[..count], ref adlerA, ref adlerB);
            }

            return total > 0 && ((adlerB << 16) | adlerA) == expectedAdler32
                && profileData.Position == profileData.Length;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static bool TryReadHeader(ReadOnlySpan<byte> data, bool allowStaticFormats, out PngHeader header)
    {
        header = default;
        if (data.Length != 13 || data[10] != 0
            || data[11] != 0
            || data[12] > 1)
        {
            return false;
        }

        var width = BinaryPrimitives.ReadUInt32BigEndian(data[..4]);
        var height = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
        if (width is 0 or > int.MaxValue || height is 0 or > int.MaxValue
            || (allowStaticFormats && (width > MaxStaticDimension || height > MaxStaticDimension
                || (long)width * height > MaxStaticPixels)))
        {
            return false;
        }

        var bitDepth = data[8];
        var colorType = data[9];
        var validDepth = colorType switch
        {
            0 => bitDepth is 1 or 2 or 4 or 8 or 16,
            2 or 4 or 6 => bitDepth is 8 or 16,
            3 => bitDepth is 1 or 2 or 4 or 8,
            _ => false
        };
        if (!validDepth || (!allowStaticFormats && (bitDepth != 8 || colorType == 3 || data[12] != 0)))
        {
            return false;
        }

        var channels = colorType switch
        {
            0 or 3 => 1,
            2 => 3,
            4 => 2,
            6 => 4,
            _ => 0
        };
        header = new PngHeader((int)width, (int)height, bitDepth, colorType, bitDepth * channels, data[12] != 0);
        if (!allowStaticFormats)
        {
            return true;
        }

        long rasterBytes = 0;
        for (var passIndex = 0; passIndex < header.PassCount; passIndex++)
        {
            var pass = GetPass(header, passIndex);
            if (pass.Width != 0 && pass.Height != 0)
            {
                rasterBytes += (pass.RowBytes + 1) * pass.Height;
            }
        }

        return rasterBytes <= MaxStaticRasterBytes;
    }

    private static (int Width, int Height, long RowBytes) GetPass(PngHeader header, int passIndex)
    {
        var (x, y, stepX, stepY) = header.Interlaced ? Adam7Passes[passIndex] : (0, 0, 1, 1);
        var width = header.Width <= x ? 0 : 1 + (header.Width - x - 1) / stepX;
        var height = header.Height <= y ? 0 : 1 + (header.Height - y - 1) / stepY;
        return (width, height, ((long)width * header.BitsPerPixel + 7) / 8);
    }

    private static bool HasValidRaster(PngDataStream imageData, PngHeader header, int paletteEntries)
    {
        try
        {
            if (imageData.Length < 6)
            {
                return false;
            }

            var expectedAdler32 = BinaryPrimitives.ReadUInt32BigEndian(
                imageData.GetBuffer().AsSpan((int)imageData.Length - 4, 4));
            imageData.Position = 0;
            using var decompressor = new ZLibStream(imageData, CompressionMode.Decompress, leaveOpen: true);
            Span<byte> buffer = stackalloc byte[8192];
            Span<byte> filterByte = stackalloc byte[1];
            uint adlerA = 1;
            uint adlerB = 0;

            for (var passIndex = 0; passIndex < header.PassCount; passIndex++)
            {
                var pass = GetPass(header, passIndex);
                if (pass.Width == 0 || pass.Height == 0)
                {
                    continue;
                }

                // Indexed pixels must reference the palette. Filters operate on packed bytes,
                // and each Adam7 pass starts with an empty previous row.
                var currentRow = header.ColorType == 3 ? new byte[(int)pass.RowBytes] : null;
                var previousRow = header.ColorType == 3 ? new byte[(int)pass.RowBytes] : null;
                for (var row = 0; row < pass.Height; row++)
                {
                    var filter = decompressor.ReadByte();
                    if (filter is < 0 or > 4)
                    {
                        return false;
                    }

                    filterByte[0] = (byte)filter;
                    UpdateAdler32(filterByte, ref adlerA, ref adlerB);
                    var remaining = pass.RowBytes;
                    while (remaining > 0)
                    {
                        var readBuffer = currentRow is null
                            ? buffer[..(int)Math.Min(buffer.Length, remaining)]
                            : currentRow.AsSpan((int)(pass.RowBytes - remaining));
                        var count = decompressor.Read(readBuffer);
                        if (count == 0)
                        {
                            return false;
                        }

                        UpdateAdler32(readBuffer[..count], ref adlerA, ref adlerB);
                        remaining -= count;
                    }

                    if (currentRow is not null && previousRow is not null)
                    {
                        if (!HasValidPaletteIndices(currentRow, previousRow, filter, header.BitDepth, pass.Width, paletteEntries))
                        {
                            return false;
                        }

                        (currentRow, previousRow) = (previousRow, currentRow);
                    }
                }
            }

            var actualAdler32 = (adlerB << 16) | adlerA;
            return decompressor.ReadByte() == -1 && actualAdler32 == expectedAdler32
                && imageData.Position == imageData.Length;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static bool HasValidPaletteIndices(
        byte[] row, byte[] previousRow, int filter, int bitDepth, int width, int paletteEntries)
    {
        if (filter != 0)
        {
            for (var index = 0; index < row.Length; index++)
            {
                var left = index == 0 ? 0 : row[index - 1];
                var up = previousRow[index];
                var upperLeft = index == 0 ? 0 : previousRow[index - 1];
                var predictor = filter switch
                {
                    1 => left,
                    2 => up,
                    3 => (left + up) / 2,
                    _ => PaethPredictor(left, up, upperLeft)
                };
                row[index] = unchecked((byte)(row[index] + predictor));
            }
        }

        var mask = (1 << bitDepth) - 1;
        for (var pixel = 0; pixel < width; pixel++)
        {
            var bitOffset = pixel * bitDepth;
            var paletteIndex = (row[bitOffset / 8] >> (8 - bitDepth - bitOffset % 8)) & mask;
            if (paletteIndex >= paletteEntries)
            {
                return false;
            }
        }

        return true;
    }

    private static int PaethPredictor(int left, int up, int upperLeft)
    {
        var prediction = left + up - upperLeft;
        var leftDistance = Math.Abs(prediction - left);
        var upDistance = Math.Abs(prediction - up);
        var upperLeftDistance = Math.Abs(prediction - upperLeft);
        if (leftDistance <= upDistance && leftDistance <= upperLeftDistance)
        {
            return left;
        }

        return upDistance <= upperLeftDistance ? up : upperLeft;
    }

    private readonly record struct PngHeader(
        int Width, int Height, int BitDepth, int ColorType, int BitsPerPixel, bool Interlaced)
    {
        public int PassCount => Interlaced ? Adam7Passes.Length : 1;
    }

    // ZLibStream can read past the end of a zlib stream. Read the final bytes individually
    // so its underlying position reveals trailing IDAT data, even when it repeats the checksum.
    private sealed class PngDataStream : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remaining = Length - Position;
            var limit = remaining > 64 ? remaining - 64 : Math.Min(remaining, 1);
            var count = (int)Math.Min(buffer.Length, limit);
            GetBuffer().AsSpan((int)Position, count).CopyTo(buffer);
            Position += count;
            return count;
        }
    }

    private static void UpdateAdler32(ReadOnlySpan<byte> bytes, ref uint sumA, ref uint sumB)
    {
        foreach (var value in bytes)
        {
            sumA = (sumA + value) % 65521;
            sumB = (sumB + sumA) % 65521;
        }
    }

    private static bool IsValidChunkType(ReadOnlySpan<byte> chunkType)
    {
        for (var index = 0; index < chunkType.Length; index++)
        {
            var value = chunkType[index];
            if (value is not (>= (byte)'A' and <= (byte)'Z') and not (>= (byte)'a' and <= (byte)'z'))
            {
                return false;
            }
        }

        return (chunkType[2] & 0x20) == 0;
    }

    private static uint CalculateCrc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xEDB88320u;
            }
        }

        return ~crc;
    }
}
