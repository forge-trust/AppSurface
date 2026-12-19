using System.Buffers.Binary;
using System.IO.Compression;

namespace ForgeTrust.RazorWire.Cli;

internal static class ExportCardPng
{
    private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];

    /// <summary>Checks a noninterlaced, 8-bit PNG and its decoded raster dimensions.</summary>
    public static bool IsValid(ReadOnlySpan<byte> bytes, int width, int height)
    {
        if (width <= 0 || height <= 0 || bytes.Length < Signature.Length
            || !bytes[..Signature.Length].SequenceEqual(Signature))
        {
            return false;
        }

        using var imageData = new MemoryStream();
        var offset = Signature.Length;
        var hasHeader = false;
        var hasImageData = false;
        var imageDataClosed = false;
        var hasPalette = false;
        var bytesPerPixel = 0;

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
                    || !TryReadHeader(chunkData, width, height, out bytesPerPixel))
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
                if (imageDataClosed)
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
                        && HasValidRaster(imageData, width, height, bytesPerPixel);
                }

                if (chunkType.SequenceEqual("PLTE"u8))
                {
                    if (hasImageData || hasPalette || bytesPerPixel is not (3 or 4)
                        || dataLength is < 3 or > 768 || dataLength % 3 != 0)
                    {
                        return false;
                    }

                    hasPalette = true;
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

    private static bool TryReadHeader(ReadOnlySpan<byte> data, int width, int height, out int bytesPerPixel)
    {
        bytesPerPixel = 0;
        if (data.Length != 13
            || BinaryPrimitives.ReadUInt32BigEndian(data[..4]) != (uint)width
            || BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4)) != (uint)height
            || data[8] != 8
            || data[10] != 0
            || data[11] != 0
            || data[12] != 0)
        {
            return false;
        }

        bytesPerPixel = data[9] switch
        {
            0 => 1,
            2 => 3,
            4 => 2,
            6 => 4,
            _ => 0
        };
        return bytesPerPixel != 0;
    }

    private static bool HasValidRaster(Stream imageData, int width, int height, int bytesPerPixel)
    {
        try
        {
            var compressedBytes = ((MemoryStream)imageData).ToArray();
            if (compressedBytes.Length < 6)
            {
                return false;
            }

            var expectedAdler32 = BinaryPrimitives.ReadUInt32BigEndian(
                compressedBytes.AsSpan(compressedBytes.Length - 4));
            imageData.Position = 0;
            using var decompressor = new ZLibStream(imageData, CompressionMode.Decompress, leaveOpen: true);
            Span<byte> buffer = stackalloc byte[8192];
            Span<byte> filterByte = stackalloc byte[1];
            var bytesPerRow = (long)width * bytesPerPixel;
            uint adlerA = 1;
            uint adlerB = 0;

            for (var row = 0; row < height; row++)
            {
                var filter = decompressor.ReadByte();
                if (filter is < 0 or > 4)
                {
                    return false;
                }

                filterByte[0] = (byte)filter;
                UpdateAdler32(filterByte, ref adlerA, ref adlerB);

                var remaining = bytesPerRow;
                while (remaining > 0)
                {
                    var readBuffer = buffer[..(int)Math.Min(buffer.Length, remaining)];
                    var count = decompressor.Read(readBuffer);
                    if (count == 0)
                    {
                        return false;
                    }

                    UpdateAdler32(readBuffer[..count], ref adlerA, ref adlerB);
                    remaining -= count;
                }
            }

            var actualAdler32 = (adlerB << 16) | adlerA;
            return decompressor.ReadByte() == -1 && actualAdler32 == expectedAdler32;
        }
        catch (InvalidDataException)
        {
            return false;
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
