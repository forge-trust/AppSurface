using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ForgeTrust.RazorWire.Cli;

namespace ForgeTrust.RazorWire.Cli.Tests;

public sealed class ExportCardPngTests
{
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 3)]
    [InlineData(4, 2)]
    [InlineData(6, 4)]
    public void IsValid_AcceptsSupportedEightBitColorTypesAndAllFilters(byte colorType, int bytesPerPixel)
    {
        const int width = 2;
        const int height = 5;
        var raster = new byte[height * (1 + width * bytesPerPixel)];
        for (var row = 0; row < height; row++)
        {
            raster[row * (1 + width * bytesPerPixel)] = (byte)row;
        }

        var png = CreatePng(width, height, colorType, raster);

        Assert.True(ExportCardPng.IsValid(png, width, height));
    }

    [Fact]
    public void IsValid_AcceptsSplitImageDataAncillaryChunksAndOptionalPalette()
    {
        var compressed = Compress([0, 0, 0, 0]);
        var firstLength = compressed.Length / 2;
        var png = EncodePng(
            new PngChunk("IHDR", CreateHeader(1, 1, 2)),
            new PngChunk("tEXt", "note\0test"u8.ToArray()),
            new PngChunk("PLTE", [0, 0, 0]),
            new PngChunk("IDAT", compressed[..firstLength]),
            new PngChunk("IDAT", compressed[firstLength..]),
            new PngChunk("tEXt", "after\0image"u8.ToArray()),
            new PngChunk("IEND", []));

        Assert.True(ExportCardPng.IsValid(png, 1, 1));
    }

    [Theory]
    [InlineData(0, 1, 1, 1)]
    [InlineData(1, 0, 1, 1)]
    [InlineData(-1, 1, 1, 1)]
    [InlineData(1, -1, 1, 1)]
    [InlineData(2, 1, 1, 1)]
    [InlineData(1, 2, 1, 1)]
    public void IsValid_RejectsInvalidOrMismatchedDimensions(int width, int height, int pngWidth, int pngHeight)
    {
        var png = CreatePng(pngWidth, pngHeight, 2, [0, 0, 0, 0]);

        Assert.False(ExportCardPng.IsValid(png, width, height));
    }

    [Fact]
    public void IsValid_RejectsShortOrIncorrectSignaturesAndMissingChunks()
    {
        Assert.False(ExportCardPng.IsValid([], 1, 1));
        Assert.False(ExportCardPng.IsValid(PngSignature[..7], 1, 1));

        var incorrectSignature = CreatePng();
        incorrectSignature[0] ^= 1;
        Assert.False(ExportCardPng.IsValid(incorrectSignature, 1, 1));
        Assert.False(ExportCardPng.IsValid(PngSignature, 1, 1));
    }

    [Fact]
    public void IsValid_RejectsTruncatedChunkHeadersAndPayloads()
    {
        byte[] truncatedChunkHeader = [.. PngSignature, 0, 0, 0, 0, (byte)'I', (byte)'H', (byte)'D'];
        byte[] truncatedChunkPayload = [.. PngSignature, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        byte[] oversizedChunkLength =
        [
            .. PngSignature,
            0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 0
        ];

        Assert.False(ExportCardPng.IsValid(truncatedChunkHeader, 1, 1));
        Assert.False(ExportCardPng.IsValid(truncatedChunkPayload, 1, 1));
        Assert.False(ExportCardPng.IsValid(oversizedChunkLength, 1, 1));
    }

    [Theory]
    [InlineData("IHDR")]
    [InlineData("IDAT")]
    [InlineData("IEND")]
    [InlineData("tEXt")]
    public void IsValid_RejectsCorruptChunkChecksums(string chunkType)
    {
        var png = CreatePng(1, 1, 2, [0, 0, 0, 0], beforeImageData: [new PngChunk("tEXt", "a\0b"u8.ToArray())]);
        png = CorruptChunkCrc(png, chunkType);

        Assert.False(ExportCardPng.IsValid(png, 1, 1));
    }

    [Theory]
    [InlineData(16, 2, 0, 0, 0)]
    [InlineData(8, 1, 0, 0, 0)]
    [InlineData(8, 3, 0, 0, 0)]
    [InlineData(8, 5, 0, 0, 0)]
    [InlineData(8, 7, 0, 0, 0)]
    [InlineData(8, 2, 1, 0, 0)]
    [InlineData(8, 2, 0, 1, 0)]
    [InlineData(8, 2, 0, 0, 1)]
    public void IsValid_RejectsUnsupportedHeaderFields(
        byte bitDepth,
        byte colorType,
        byte compression,
        byte filter,
        byte interlace)
    {
        var header = CreateHeader(1, 1, colorType, bitDepth, compression, filter, interlace);
        var png = EncodePng(
            new PngChunk("IHDR", header),
            new PngChunk("IDAT", Compress([0, 0, 0, 0])),
            new PngChunk("IEND", []));

        Assert.False(ExportCardPng.IsValid(png, 1, 1));
    }

    [Fact]
    public void IsValid_RejectsWrongHeaderLengthAndDimensions()
    {
        var validCompressed = Compress([0, 0, 0, 0]);
        var shortHeader = EncodePng(
            new PngChunk("IHDR", new byte[12]),
            new PngChunk("IDAT", validCompressed),
            new PngChunk("IEND", []));
        var wrongWidth = EncodePng(
            new PngChunk("IHDR", CreateHeader(2, 1, 2)),
            new PngChunk("IDAT", validCompressed),
            new PngChunk("IEND", []));
        var wrongHeight = EncodePng(
            new PngChunk("IHDR", CreateHeader(1, 2, 2)),
            new PngChunk("IDAT", validCompressed),
            new PngChunk("IEND", []));

        Assert.False(ExportCardPng.IsValid(shortHeader, 1, 1));
        Assert.False(ExportCardPng.IsValid(wrongWidth, 1, 1));
        Assert.False(ExportCardPng.IsValid(wrongHeight, 1, 1));
    }

    [Fact]
    public void IsValid_RejectsInvalidChunkOrderingAndCriticalChunks()
    {
        var header = new PngChunk("IHDR", CreateHeader(1, 1, 2));
        var idat = new PngChunk("IDAT", Compress([0, 0, 0, 0]));
        var end = new PngChunk("IEND", []);

        Assert.False(ExportCardPng.IsValid(EncodePng(idat, header, end), 1, 1));
        Assert.False(ExportCardPng.IsValid(EncodePng(header, header, idat, end), 1, 1));
        Assert.False(ExportCardPng.IsValid(EncodePng(header, idat, new PngChunk("tEXt", [0]), idat, end), 1, 1));
        Assert.False(ExportCardPng.IsValid(EncodePng(header, new PngChunk("ABCD", []), idat, end), 1, 1));
        Assert.False(ExportCardPng.IsValid(EncodePng(header, new PngChunk("1EXt", []), idat, end), 1, 1));
        Assert.False(ExportCardPng.IsValid(EncodePng(header, new PngChunk("abca", []), idat, end), 1, 1));
    }

    [Fact]
    public void IsValid_RejectsInvalidPaletteChunks()
    {
        var trueColorHeader = new PngChunk("IHDR", CreateHeader(1, 1, 2));
        var grayscaleHeader = new PngChunk("IHDR", CreateHeader(1, 1, 0));
        var palette = new PngChunk("PLTE", [0, 0, 0]);
        var imageData = new PngChunk("IDAT", Compress([0, 0, 0, 0]));
        var end = new PngChunk("IEND", []);

        Assert.False(ExportCardPng.IsValid(
            EncodePng(trueColorHeader, new PngChunk("PLTE", [0, 0]), imageData, end), 1, 1));
        Assert.False(ExportCardPng.IsValid(
            EncodePng(trueColorHeader, new PngChunk("PLTE", new byte[769]), imageData, end), 1, 1));
        Assert.False(ExportCardPng.IsValid(
            EncodePng(trueColorHeader, new PngChunk("PLTE", [0, 0, 0, 0]), imageData, end), 1, 1));
        Assert.False(ExportCardPng.IsValid(EncodePng(trueColorHeader, palette, palette, imageData, end), 1, 1));
        Assert.False(ExportCardPng.IsValid(EncodePng(grayscaleHeader, palette, imageData, end), 1, 1));
        Assert.False(ExportCardPng.IsValid(EncodePng(trueColorHeader, imageData, palette, end), 1, 1));
    }

    [Fact]
    public void IsValid_RejectsMissingOrMalformedImageEndAndImageData()
    {
        var header = new PngChunk("IHDR", CreateHeader(1, 1, 2));
        var imageData = new PngChunk("IDAT", Compress([0, 0, 0, 0]));

        Assert.False(ExportCardPng.IsValid(EncodePng(header, imageData), 1, 1));
        Assert.False(ExportCardPng.IsValid(EncodePng(header, new PngChunk("IEND", [])), 1, 1));
        Assert.False(ExportCardPng.IsValid(EncodePng(header, imageData, new PngChunk("IEND", [0])), 1, 1));
        Assert.False(ExportCardPng.IsValid(
            EncodePng(header, imageData, new PngChunk("IEND", []), new PngChunk("tEXt", [])), 1, 1));
        Assert.False(ExportCardPng.IsValid(
            EncodePng(header, new PngChunk("IDAT", []), new PngChunk("IEND", [])), 1, 1));
    }

    [Fact]
    public void IsValid_RejectsCorruptTruncatedAndUnexpectedRasterData()
    {
        var truncatedRaster = CreatePng(1, 1, 2, [0, 0, 0]);
        var invalidFilter = CreatePng(1, 1, 2, [5, 0, 0, 0]);
        var extraRasterByte = CreatePng(1, 1, 2, [0, 0, 0, 0, 99]);
        var invalidZlib = CreatePng(1, 1, 2, compressedData: [1, 2, 3, 4]);
        var truncatedZlibData = Compress([0, 0, 0, 0]);
        var truncatedZlib = CreatePng(1, 1, 2, compressedData: truncatedZlibData[..^2]);
        var corruptZlibChecksum = Compress([0, 0, 0, 0]);
        corruptZlibChecksum[^1] ^= 1;
        var badChecksum = CreatePng(1, 1, 2, compressedData: corruptZlibChecksum);

        Assert.False(ExportCardPng.IsValid(truncatedRaster, 1, 1));
        Assert.False(ExportCardPng.IsValid(invalidFilter, 1, 1));
        Assert.False(ExportCardPng.IsValid(extraRasterByte, 1, 1));
        Assert.False(ExportCardPng.IsValid(invalidZlib, 1, 1));
        Assert.False(ExportCardPng.IsValid(truncatedZlib, 1, 1));
        Assert.False(ExportCardPng.IsValid(badChecksum, 1, 1));
    }

    private static byte[] CreatePng(
        int width = 1,
        int height = 1,
        byte colorType = 2,
        byte[]? raster = null,
        byte[]? compressedData = null,
        PngChunk[]? beforeImageData = null)
    {
        var chunks = new List<PngChunk>
        {
            new("IHDR", CreateHeader(width, height, colorType))
        };
        if (beforeImageData is not null)
        {
            chunks.AddRange(beforeImageData);
        }

        chunks.Add(new PngChunk("IDAT", compressedData ?? Compress(raster ?? [0, 0, 0, 0])));
        chunks.Add(new PngChunk("IEND", []));
        return EncodePng([.. chunks]);
    }

    private static byte[] CreateHeader(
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

    private static byte[] Compress(byte[] raster)
    {
        using var output = new MemoryStream();
        using (var compressor = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            compressor.Write(raster);
        }

        return output.ToArray();
    }

    private static byte[] EncodePng(params PngChunk[] chunks)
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

    private static byte[] CorruptChunkCrc(byte[] png, string targetType)
    {
        var corrupted = png.ToArray();
        var offset = PngSignature.Length;
        while (offset < corrupted.Length)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(corrupted.AsSpan(offset, 4));
            var type = Encoding.ASCII.GetString(corrupted, offset + 4, 4);
            if (type == targetType)
            {
                corrupted[offset + 8 + length] ^= 1;
                return corrupted;
            }

            offset += 12 + length;
        }

        throw new InvalidOperationException($"Chunk '{targetType}' was not found.");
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

    private sealed record PngChunk(string Type, byte[] Data);
}
