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

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(0, 2, 1)]
    [InlineData(0, 4, 1)]
    [InlineData(0, 8, 1)]
    [InlineData(0, 16, 1)]
    [InlineData(2, 8, 3)]
    [InlineData(2, 16, 3)]
    [InlineData(3, 1, 1)]
    [InlineData(3, 2, 1)]
    [InlineData(3, 4, 1)]
    [InlineData(3, 8, 1)]
    [InlineData(4, 8, 2)]
    [InlineData(4, 16, 2)]
    [InlineData(6, 8, 4)]
    [InlineData(6, 16, 4)]
    public void IsValidStatic_AcceptsStandardColorTypesAndBitDepths(byte colorType, byte bitDepth, int channels)
    {
        const int width = 9;
        const int height = 2;
        var rowBytes = (width * bitDepth * channels + 7) / 8;
        var raster = new byte[height * (rowBytes + 1)];
        raster[rowBytes + 1] = 4;
        var png = CreateStaticPng(width, height, colorType, bitDepth, raster,
            palette: colorType == 3 ? [0, 0, 0] : null);

        Assert.True(ExportCardPng.IsValidStatic(png));
        Assert.Equal(bitDepth == 8 && colorType != 3, ExportCardPng.IsValid(png, width, height));
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(0, 0)]
    [InlineData(2, 4)]
    [InlineData(3, 16)]
    [InlineData(4, 4)]
    [InlineData(6, 1)]
    [InlineData(1, 8)]
    [InlineData(5, 8)]
    [InlineData(7, 8)]
    public void IsValidStatic_RejectsInvalidColorAndDepthCombinations(byte colorType, byte bitDepth)
    {
        var png = CreateStaticPng(1, 1, colorType, bitDepth, [0, 0]);

        Assert.False(ExportCardPng.IsValidStatic(png));
    }

    [Theory]
    [InlineData(0, 3, 2, 1, 4)]
    [InlineData(1, 3, 255, 255, 2)]
    [InlineData(2, 2, 0, 254, 1)]
    [InlineData(3, 3, 0, 255, 2)]
    [InlineData(4, 2, 255, 254, 1)]
    public void IsValidStatic_ValidatesUnfilteredPaletteIndices(
        byte filter, byte first, byte second, byte last, byte invalidLast)
    {
        var valid = CreateStaticPng(3, 2, 3, 8, [0, 1, 2, 3, filter, first, second, last],
            palette: new byte[12]);
        var invalid = CreateStaticPng(3, 2, 3, 8, [0, 1, 2, 3, filter, first, second, invalidLast],
            palette: new byte[12]);

        Assert.True(ExportCardPng.IsValidStatic(valid));
        Assert.False(ExportCardPng.IsValidStatic(invalid));
    }

    [Fact]
    public void IsValidStatic_UsesUpperLeftForPaethPrediction()
    {
        var valid = CreateStaticPng(2, 2, 3, 8, [0, 2, 4, 4, 254, 0], palette: new byte[15]);
        var invalid = CreateStaticPng(2, 2, 3, 8, [0, 2, 4, 4, 254, 3], palette: new byte[15]);

        Assert.True(ExportCardPng.IsValidStatic(valid));
        Assert.False(ExportCardPng.IsValidStatic(invalid));
    }

    [Theory]
    [InlineData(1, 0x1F, 0x20)]
    [InlineData(2, 0x03, 0x04)]
    [InlineData(4, 0x0F, 0x10)]
    public void IsValidStatic_ValidatesPackedIndicesAndIgnoresPadding(byte bitDepth, int validByte, int invalidByte)
    {
        byte[] validRow = bitDepth == 4 ? [0, 0, (byte)validByte] : [0, (byte)validByte];
        byte[] invalidRow = bitDepth == 4 ? [0, 0, (byte)invalidByte] : [0, (byte)invalidByte];
        var valid = CreateStaticPng(3, 1, 3, bitDepth, validRow, palette: [0, 0, 0]);
        var invalid = CreateStaticPng(3, 1, 3, bitDepth, invalidRow, palette: [0, 0, 0]);

        Assert.True(ExportCardPng.IsValidStatic(valid));
        Assert.False(ExportCardPng.IsValidStatic(invalid));
    }

    [Fact]
    public void IsValidStatic_ValidatesPalettePresenceSizeAndOrder()
    {
        var header = new PngChunk("IHDR", CreateHeader(1, 1, 3, 1));
        var palette = new PngChunk("PLTE", [0, 0, 0]);
        var imageData = new PngChunk("IDAT", Compress([0, 0]));
        var end = new PngChunk("IEND", []);

        Assert.True(ExportCardPng.IsValidStatic(EncodePng(header, palette, imageData, end)));
        Assert.False(ExportCardPng.IsValidStatic(EncodePng(header, imageData, end)));
        Assert.False(ExportCardPng.IsValidStatic(EncodePng(header, imageData, palette, end)));
        Assert.False(ExportCardPng.IsValidStatic(EncodePng(header, palette, palette, imageData, end)));
        Assert.False(ExportCardPng.IsValidStatic(
            EncodePng(header, new PngChunk("PLTE", new byte[9]), imageData, end)));
        Assert.False(ExportCardPng.IsValidStatic(
            EncodePng(header, new PngChunk("PLTE", new byte[4]), imageData, end)));
    }

    [Fact]
    public void IsValidStatic_AcceptsSplitImageDataAndAncillaryChunks()
    {
        var compressed = Compress([0, 0]);
        var png = EncodePng(
            new PngChunk("IHDR", CreateHeader(1, 1, 0)),
            new PngChunk("tEXt", "note\0test"u8.ToArray()),
            new PngChunk("IDAT", compressed[..^2]), new PngChunk("IDAT", compressed[^2..]),
            new PngChunk("tEXt", "after\0image"u8.ToArray()), new PngChunk("IEND", []));

        Assert.True(ExportCardPng.IsValidStatic(png));
    }

    [Theory]
    [InlineData("acTL")]
    [InlineData("fcTL")]
    [InlineData("fdAT")]
    [InlineData("zTXt")]
    public void IsValid_RejectsAnimationAndCompressedTextChunksAnywhere(string chunkType)
    {
        var chunk = new PngChunk(chunkType, []);
        var header = new PngChunk("IHDR", CreateHeader(1, 1, 2));
        var imageData = new PngChunk("IDAT", Compress([0, 0, 0, 0]));
        var end = new PngChunk("IEND", []);

        AssertRejectedByBoth(EncodePng(header, chunk, imageData, end));
        AssertRejectedByBoth(EncodePng(header, imageData, chunk, end));
    }

    [Fact]
    public void IsValid_RejectsAnAnimatedPngWithAValidDefaultRaster()
    {
        var animation = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(animation, 2);
        var firstFrame = new byte[26];
        BinaryPrimitives.WriteUInt32BigEndian(firstFrame.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(firstFrame.AsSpan(8), 1);
        var secondFrame = firstFrame.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(secondFrame, 1);
        byte[] frameData = [0, 0, 0, 2, .. Compress([0, 1, 2, 3])];
        var png = EncodePng(
            new PngChunk("IHDR", CreateHeader(1, 1, 2)),
            new PngChunk("acTL", animation), new PngChunk("fcTL", firstFrame),
            new PngChunk("IDAT", Compress([0, 0, 0, 0])),
            new PngChunk("fcTL", secondFrame), new PngChunk("fdAT", frameData), new PngChunk("IEND", []));

        AssertRejectedByBoth(png);
    }

    [Fact]
    public void IsValid_AcceptsBoundedColorProfilesAndUncompressedInternationalText()
    {
        // A small ICC header with an empty tag table is sufficient for the zlib integrity check.
        var profile = new byte[132];
        BinaryPrimitives.WriteUInt32BigEndian(profile, (uint)profile.Length);
        "RGB "u8.CopyTo(profile.AsSpan(16));
        "XYZ "u8.CopyTo(profile.AsSpan(20));
        "acsp"u8.CopyTo(profile.AsSpan(36));
        var png = CreatePng(beforeImageData:
        [
            new PngChunk("iCCP", ColorProfileData(Compress(profile))),
            new PngChunk("iTXt", "Title\0\0\0en\0Title\0Hello"u8.ToArray()),
            new PngChunk("pHYs", new byte[9]),
            new PngChunk("tEXt", "note\0test"u8.ToArray())
        ]);

        Assert.True(ExportCardPng.IsValid(png, 1, 1));
        Assert.True(ExportCardPng.IsValidStatic(png));
    }

    [Fact]
    public void IsValid_RejectsCompressedAndMalformedInternationalText()
    {
        byte[][] invalid =
        [
            [], [0, 0, 0, 0, 0], [.. Enumerable.Repeat((byte)'a', 80), 0, 0, 0, 0, 0],
            [.. "Title\0"u8, 1, 0, 0, 0, .. Compress([1, 2, 3])],
            [.. "Title\0"u8, 0, 1, 0, 0],
            [.. "Title\0"u8, 0],
            [.. "Title\0"u8, 0, 0, 1, 1],
            [.. "Title\0"u8, 0, 0, 0, 1]
        ];

        foreach (var data in invalid)
        {
            AssertRejectedByBoth(CreatePng(beforeImageData: [new PngChunk("iTXt", data)]));
        }
    }

    [Fact]
    public void IsValid_RejectsInvalidColorProfileHeadersAndStreams()
    {
        var compressed = Compress([1, 2, 3]);
        var badChecksum = compressed.ToArray();
        badChecksum[^1] ^= 1;
        byte[][] invalid =
        [
            [], [0, 0, .. compressed], [.. Enumerable.Repeat((byte)'a', 80), 0, 0, .. compressed],
            [.. "profile\0"u8], [.. "profile\0"u8, 1, .. compressed],
            ColorProfileData([]), ColorProfileData([1, 2, 3, 4, 5, 6]),
            ColorProfileData(compressed[..^2]), ColorProfileData(badChecksum),
            ColorProfileData([.. compressed, 0, .. compressed[^4..]]),
            ColorProfileData([.. compressed, .. new byte[10000], .. compressed[^4..]]),
            ColorProfileData(Compress([]))
        ];

        foreach (var data in invalid)
        {
            AssertRejectedByBoth(CreatePng(beforeImageData: [new PngChunk("iCCP", data)]));
        }
    }

    [Fact]
    public void IsValid_EnforcesColorProfileSizeAndPlacement()
    {
        const int profileLimit = 4 * 1024 * 1024;
        var profile = new PngChunk("iCCP", ColorProfileData(Compress(new byte[profileLimit])));
        var oversizedDecoded = new PngChunk("iCCP", ColorProfileData(Compress(new byte[profileLimit + 1])));
        var oversizedCompressed = new PngChunk("iCCP", ColorProfileData(new byte[profileLimit + 1]));
        var header = new PngChunk("IHDR", CreateHeader(1, 1, 2));
        var palette = new PngChunk("PLTE", [0, 0, 0]);
        var imageData = new PngChunk("IDAT", Compress([0, 0, 0, 0]));
        var end = new PngChunk("IEND", []);
        var valid = EncodePng(header, profile, palette, imageData, end);

        Assert.True(ExportCardPng.IsValid(valid, 1, 1));
        Assert.True(ExportCardPng.IsValidStatic(valid));
        AssertRejectedByBoth(EncodePng(header, oversizedDecoded, imageData, end));
        AssertRejectedByBoth(EncodePng(header, oversizedCompressed, imageData, end));
        AssertRejectedByBoth(EncodePng(header, profile, profile, imageData, end));
        AssertRejectedByBoth(EncodePng(header, palette, profile, imageData, end));
        AssertRejectedByBoth(EncodePng(header, imageData, profile, end));
    }

    [Fact]
    public void IsValidStatic_ValidatesAdam7PassesAndResetsPreviousRows()
    {
        // The seven passes for a 9 x 9 image, expressed as (rows, pixels per row).
        (int Rows, int Width)[] passes = [(2, 2), (2, 1), (1, 3), (3, 2), (2, 5), (5, 4), (4, 9)];
        var raster = new List<byte>();
        foreach (var (rows, width) in passes)
        {
            for (var row = 0; row < rows; row++)
            {
                raster.Add(2);
                raster.AddRange(Enumerable.Repeat((byte)(row == 0 ? 1 : 0), width));
            }
        }

        var valid = CreateStaticPng(9, 9, 3, 8, [.. raster], interlace: 1, palette: new byte[6]);
        raster[^1] = 2;
        var invalid = CreateStaticPng(9, 9, 3, 8, [.. raster], interlace: 1, palette: new byte[6]);

        Assert.True(ExportCardPng.IsValidStatic(valid));
        Assert.False(ExportCardPng.IsValid(valid, 9, 9));
        Assert.False(ExportCardPng.IsValidStatic(invalid));
    }

    [Fact]
    public void IsValidStatic_SkipsEmptyAdam7PassesAndChecksEveryScanline()
    {
        var onePixel = CreateStaticPng(1, 1, 6, 16, [0, 1, 2, 3, 4, 5, 6, 7, 8], interlace: 1);
        var truncated = CreateStaticPng(1, 2, 0, 1, [0, 0], interlace: 1);
        var badFilter = CreateStaticPng(1, 2, 0, 1, [0, 0, 5, 0], interlace: 1);
        var extra = CreateStaticPng(1, 2, 0, 1, [0, 0, 0, 0, 0], interlace: 1);

        Assert.True(ExportCardPng.IsValidStatic(onePixel));
        Assert.False(ExportCardPng.IsValidStatic(truncated));
        Assert.False(ExportCardPng.IsValidStatic(badFilter));
        Assert.False(ExportCardPng.IsValidStatic(extra));
    }

    [Fact]
    public void IsValidStatic_RejectsMalformedContainersAndCompressedData()
    {
        var valid = CreateStaticPng(1, 1, 0, 8, [0, 0]);
        var badCrc = CorruptChunkCrc(valid, "IDAT");
        var badFilter = CreateStaticPng(1, 1, 0, 8, [5, 0]);
        var shortRaster = CreateStaticPng(1, 1, 0, 8, [0]);
        var extraRaster = CreateStaticPng(1, 1, 0, 8, [0, 0, 0]);
        var header = new PngChunk("IHDR", CreateHeader(1, 1, 0));
        var data = new PngChunk("IDAT", Compress([0, 0]));
        var end = new PngChunk("IEND", []);
        var badZlib = data.Data.ToArray();
        badZlib[^1] ^= 1;

        Assert.False(ExportCardPng.IsValidStatic([]));
        Assert.False(ExportCardPng.IsValidStatic(valid[..^1]));
        Assert.False(ExportCardPng.IsValidStatic(badCrc));
        Assert.False(ExportCardPng.IsValidStatic(badFilter));
        Assert.False(ExportCardPng.IsValidStatic(shortRaster));
        Assert.False(ExportCardPng.IsValidStatic(extraRaster));
        Assert.False(ExportCardPng.IsValidStatic(EncodePng(header, new PngChunk("IDAT", badZlib), end)));
        Assert.False(ExportCardPng.IsValidStatic(EncodePng(header, data, new PngChunk("tEXt", []), data, end)));
        Assert.False(ExportCardPng.IsValidStatic(EncodePng(header, new PngChunk("ABCD", []), data, end)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10000)]
    public void StaticAndGeneratedPngsRejectTrailingZlibDataEvenWhenItRepeatsTheChecksum(int trailingLength)
    {
        var compressed = Compress([0, 0]);
        byte[] withTrailingData = [.. compressed, .. new byte[trailingLength], .. compressed[^4..]];
        var png = CreatePng(1, 1, 0, compressedData: withTrailingData);

        Assert.False(ExportCardPng.IsValidStatic(png));
        Assert.False(ExportCardPng.IsValid(png, 1, 1));
    }

    [Theory]
    [InlineData(0, 1, 8, 0)]
    [InlineData(1, 0, 8, 0)]
    [InlineData(-1, 1, 8, 0)]
    [InlineData(65536, 1, 8, 0)]
    [InlineData(65535, 513, 8, 0)]
    [InlineData(4096, 2081, 16, 0)]
    [InlineData(1, 1, 8, 2)]
    public void IsValidStatic_RejectsInvalidOrExcessiveHeaders(int width, int height, byte bitDepth, byte interlace)
    {
        var png = CreateStaticPng(width, height, 6, bitDepth, [0], interlace);

        Assert.False(ExportCardPng.IsValidStatic(png));
    }

    [Fact]
    public void IsValidStatic_BoundsPixelsAndDecodedScanlines()
    {
        // Both grayscale images fit the dimension and scanline limits. Only the second exceeds 32 Mi pixels.
        var withinPixelLimit = EncodePng(
            new PngChunk("IHDR", CreateHeader(65535, 512, 0, 1)),
            new PngChunk("IDAT", CompressRepeatedRows(8192, 512)), new PngChunk("IEND", []));
        var overPixelLimit = EncodePng(
            new PngChunk("IHDR", CreateHeader(65535, 513, 0, 1)),
            new PngChunk("IDAT", CompressRepeatedRows(8192, 513)), new PngChunk("IEND", []));
        // This image fits the pixel limit but its 16-bit RGBA scanlines exceed 65 MiB.
        var overRasterLimit = EncodePng(
            new PngChunk("IHDR", CreateHeader(8192, 1040, 6, 16)),
            new PngChunk("IDAT", CompressRepeatedRows(65536, 1040)), new PngChunk("IEND", []));

        Assert.True(ExportCardPng.IsValidStatic(withinPixelLimit));
        Assert.False(ExportCardPng.IsValidStatic(overPixelLimit));
        Assert.False(ExportCardPng.IsValidStatic(overRasterLimit));
    }

    [Fact]
    public void IsValidStatic_BoundsInputSizeEvenForValidAncillaryChunks()
    {
        var png = CreateStaticPng(1, 1, 0, 8, [0, 0]);
        var ancillary = EncodePng(new PngChunk("vpAg", new byte[1024 * 1024]));
        var chunk = ancillary.AsSpan(PngSignature.Length);
        const int copies = 65;
        var oversized = new byte[png.Length + chunk.Length * copies];
        var headerEnd = PngSignature.Length + 12 + 13;
        png.AsSpan(0, headerEnd).CopyTo(oversized);
        var offset = headerEnd;
        for (var index = 0; index < copies; index++)
        {
            chunk.CopyTo(oversized.AsSpan(offset));
            offset += chunk.Length;
        }

        png.AsSpan(headerEnd).CopyTo(oversized.AsSpan(offset));

        Assert.True(ExportCardPng.IsValidStatic(png));
        Assert.False(ExportCardPng.IsValidStatic(oversized));
    }

    [Fact]
    public void IsValid_GeneratedCardsKeepTheirExistingDimensionAndRasterLimits()
    {
        const int width = 4096;
        const int height = 4096;
        var png = CreatePng(width, height, 6, compressedData: CompressRepeatedRows(width * 4, height));

        // The scanline filter bytes put this raster above 64 MiB.
        Assert.True(ExportCardPng.IsValid(png, width, height));
    }

    [Fact]
    public void IsValid_GeneratedCardsDoNotUseStaticDimensionLimits()
    {
        const int width = 65536;
        var png = CreatePng(width, 1, 0, new byte[width + 1]);

        Assert.True(ExportCardPng.IsValid(png, width, 1));
        Assert.False(ExportCardPng.IsValidStatic(png));
    }

    private static byte[] ColorProfileData(byte[] compressed) => [.. "Display P3\0"u8, 0, .. compressed];

    private static void AssertRejectedByBoth(byte[] png)
    {
        Assert.False(ExportCardPng.IsValid(png, 1, 1));
        Assert.False(ExportCardPng.IsValidStatic(png));
    }

    private static byte[] CompressRepeatedRows(int rowBytes, int height)
    {
        var row = new byte[1 + rowBytes];
        using var compressed = new MemoryStream();
        using (var compressor = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var index = 0; index < height; index++)
            {
                compressor.Write(row);
            }
        }

        return compressed.ToArray();
    }

    private static byte[] CreateStaticPng(
        int width, int height, byte colorType, byte bitDepth, byte[] raster, byte interlace = 0, byte[]? palette = null)
    {
        var chunks = new List<PngChunk> { new("IHDR", CreateHeader(width, height, colorType, bitDepth, interlace: interlace)) };
        if (palette is not null)
        {
            chunks.Add(new PngChunk("PLTE", palette));
        }

        chunks.Add(new PngChunk("IDAT", Compress(raster)));
        chunks.Add(new PngChunk("IEND", []));
        return EncodePng([.. chunks]);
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
