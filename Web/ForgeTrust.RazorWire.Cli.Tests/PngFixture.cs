using System.Buffers.Binary;
using System.Text;

namespace ForgeTrust.RazorWire.Cli.Tests;

/// <summary>Builds PNG test data independently of the production validator, including deliberately invalid chunks.</summary>
internal static class PngFixture
{
    /// <summary>Signature prepended to the encoded chunks.</summary>
    internal static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];

    /// <summary>Builds a header with explicit field values for the supplied raster.</summary>
    internal static byte[] CreateHeader(
        int width,
        int height,
        byte colorType,
        byte bitDepth = 8,
        byte compression = 0,
        byte filter = 0,
        byte interlace = 0)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)height);
        header[8] = bitDepth;
        header[9] = colorType;
        header[10] = compression;
        header[11] = filter;
        header[12] = interlace;
        return header;
    }

    /// <summary>Writes the supplied chunks in order with their lengths and checksums.</summary>
    internal static byte[] EncodePng(params PngChunk[] chunks)
    {
        using var output = new MemoryStream();
        output.Write(PngSignature);
        Span<byte> number = stackalloc byte[4];
        foreach (var chunk in chunks)
        {
            var type = Encoding.ASCII.GetBytes(chunk.Type);
            var crcInput = new byte[type.Length + chunk.Data.Length];
            type.CopyTo(crcInput, 0);
            chunk.Data.CopyTo(crcInput, type.Length);

            BinaryPrimitives.WriteUInt32BigEndian(number, (uint)chunk.Data.Length);
            output.Write(number);
            output.Write(type);
            output.Write(chunk.Data);
            BinaryPrimitives.WriteUInt32BigEndian(number, CalculateCrc32(crcInput));
            output.Write(number);
        }

        return output.ToArray();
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

    /// <summary>A chunk's four-character type and raw payload.</summary>
    internal sealed record PngChunk(string Type, byte[] Data);
}
