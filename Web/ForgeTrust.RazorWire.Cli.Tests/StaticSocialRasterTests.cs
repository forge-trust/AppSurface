using System.Buffers.Binary;
using System.Text;
using ForgeTrust.RazorWire.Cli;

namespace ForgeTrust.RazorWire.Cli.Tests;

public sealed class StaticSocialRasterTests
{
    // These fixtures exercise container structure. Pixel decoding is outside the validator's scope.
    private static readonly byte[] JpegFrame = Convert.FromHexString("FFC0000B080001000101011100");
    private static readonly byte[] JpegScan = Convert.FromHexString("FFDA0008010100003F00");
    private static readonly byte[] WebPLossy = Convert.FromBase64String("UklGRiQAAABXRUJQVlA4IBgAAAAwAQCdASoBAAEAAUAmJaQAA3AA/vz0AAA=")[12..];
    private static readonly byte[] WebPLossless = Convert.FromBase64String("UklGRhoAAABXRUJQVlA4TA0AAAAvAAAAEAcQERGIiP4HAA==")[12..];

    [Fact]
    public void JpegReadsEntropyMarkersAndMultipleScans()
    {
        var progressiveFrame = JpegFrame.ToArray();
        progressiveFrame[1] = 0xc2;
        var table = Convert.FromHexString("FFC40006FFD90000");
        var dcScan = Convert.FromHexString("FFDA0008010100000000");
        var acScan = Convert.FromHexString("FFDA0008010100013F00");
        var image = Join([0xff, 0xd8], progressiveFrame, dcScan,
            [0x12, 0xff, 0x00, 0xd9, 0xff, 0xd0, 0x34], table, acScan,
            [0xff, 0xd7, 0xff, 0x00, 0xff, 0xff, 0xd9, 0, 0]);

        Assert.True(Valid("image/jpeg", image));
        Assert.True(Valid("image/jpeg", Jpeg([0xff, 0x00])));
    }

    [Fact]
    public void JpegRejectsMisplacedEndMarkersAndMalformedScans()
    {
        var prefix = Join([0xff, 0xd8], JpegFrame, JpegScan);
        var invalid = new[]
        {
            Join([0xff, 0xd8, 0xff, 0xd9]),
            Join([0xff, 0xd8], JpegScan, [1, 0xff, 0xd9]),
            Join(prefix, [0xff, 0xd9]),
            Join(prefix, [0xff, 0xd0, 0xff, 0xd9]),
            Join(prefix, [0x11, 0xff, 0x00, 0xd9]),
            Join(prefix, [0x11, 0xff]),
            Join(prefix, [0x11, 0xff, 0xd9, 0x42]),
            Join(prefix, [0x11, 0xff, 0xd8, 0xff, 0xd9]),
            Join(prefix, [0x11], JpegFrame, [0xff, 0xd9]),
            Join(prefix, [0x11, 0xff, 0xc4, 0, 8, 0xff, 0xd9]),
            Join(prefix, [0x11, 0xff, 0x00, 0xff, 0xd9, 0xff, 0xd9]),
            Join([0xff, 0xd8, 0xff, 0x02, 0, 2], JpegFrame, JpegScan, [1, 0xff, 0xd9]),
            Join([0xff, 0xd8], JpegFrame, [0xff, 0xda, 0, 3, 0], [1, 0xff, 0xd9])
        };

        foreach (var image in invalid)
        {
            Assert.False(Valid("image/jpeg", image));
        }
    }

    [Fact]
    public void JpegChecksScanComponentCountsAndStandaloneMarkers()
    {
        Assert.True(Valid("image/jpeg", Join([0xff, 0xd8, 0xff, 0x01], JpegFrame, JpegScan,
            [0xff, 0x01, 0xff, 0xd1, 0x12, 0xff, 0xd9])));
        var prefix = Join([0xff, 0xd8], JpegFrame);
        foreach (var scan in new byte[][]
                 {
                     [0xff, 0xda, 0, 5, 1, 0, 0], // Short scan header.
                     [0xff, 0xda, 0, 6, 0, 0, 0, 0], // No components.
                     [0xff, 0xda, 0, 6, 5, 0, 0, 0], // Too many components.
                     [0xff, 0xda, 0, 6, 1, 0, 0, 0] // Missing component bytes.
                 })
        {
            Assert.False(Valid("image/jpeg", Join(prefix, scan, [0x12, 0xff, 0xd9])));
        }
        Assert.False(Valid("image/jpeg", Join(prefix, JpegScan, [0xff, 0x01, 0xff, 0xd7, 0xff, 0xd9])));
    }

    [Fact]
    public void GifChecksEveryFrameAndExtensionAndAllowsZeroPadding()
    {
        var frame = GifFrame();
        var localFrame = GifFrame(localTable: true);
        byte[] comment = [0x21, 0xfe, 2, 0x3b, 0x2c, 0];
        byte[] control = [0x21, 0xf9, 4, 0, 0, 0, 0, 0];
        byte[] application = [0x21, 0xff, 11, .. "NETSCAPE2.0"u8, 3, 1, 0, 0, 0];
        byte[] text = [0x21, 0x01, 12, .. new byte[12], 1, 0x41, 0];
        var image = Gif(2, 2, comment, control, application, text, frame, localFrame);

        Assert.True(Valid("image/gif", image));
        Assert.True(Valid("image/gif", Join(image, [0, 0])));
        var oldVersion = image.ToArray();
        oldVersion[4] = (byte)'7';
        Assert.True(Valid("image/gif", oldVersion));
    }

    [Fact]
    public void GifRejectsBadLaterBlocksAndMisplacedTrailers()
    {
        var frame = GifFrame();
        var badLzw = frame.ToArray();
        badLzw[10] = 1;
        var badLocal = GifFrame(localTable: true)[..12];
        var badData = frame.ToArray();
        badData[11] = 0xff;
        var badOffset = GifFrame(left: 2);
        var badSize = GifFrame(width: 0);
        var invalid = new[]
        {
            Gif(2, 2), Gif(2, 2, frame, [0x3b], frame), Gif(2, 2, frame, [0x77]),
            Gif(2, 2, frame, badLzw), Gif(2, 2, frame, badLocal), Gif(2, 2, frame, badData),
            Gif(2, 2, frame, badOffset), Gif(2, 2, frame, badSize),
            Gif(2, 2, frame, [0x21, 0xf9, 3, 0, 0, 0, 0]),
            Gif(2, 2, frame, [0x21, 0xf9, 4, 0, 0, 0, 0, 1, 0, 0]),
            Gif(2, 2, frame, [0x21, 0xfe, 4, 0x3b]),
            Join(Gif(2, 2, frame), [0x42]), Gif(2, 2, frame)[..^1],
            Gif(0, 2, frame)
        };

        foreach (var image in invalid)
        {
            Assert.False(Valid("image/gif", image));
        }
    }

    [Fact]
    public void GifBoundsCumulativeCanvasWork()
    {
        var frame = GifFrame();
        Assert.True(Valid("image/gif", Gif(8192, 4096, frame)));
        Assert.False(Valid("image/gif", Gif(8192, 4096, frame, frame)));
        Assert.False(Valid("image/gif", Gif(8193, 4096, frame)));
    }

    [Fact]
    public void GifRejectsOutOfRangeCodeSizesAndEmptyFrameData()
    {
        var frame = GifFrame();
        frame[10] = 9;
        Assert.False(Valid("image/gif", Gif(2, 2, frame)));
        Assert.False(Valid("image/gif", Gif(2, 2, Join(GifFrame()[..11], [0]))));
    }

    [Fact]
    public void WebPChecksAllChunksAndSupportsExtendedAndAnimatedImages()
    {
        var extended = WebPX(1, 1, 0x10);
        var alpha = Chunk("ALPH", [0, 0xff]);
        var frame = WebPFrame(0, 0, 1, 1, alpha, WebPLossy);
        var second = WebPFrame(2, 0, 1, 1, WebPLossless, Chunk("JUNK", [7]));
        var animation = WebP(WebPX(3, 1, 2), Chunk("ANIM", new byte[6]), frame, second, Chunk("JUNK", [1]));

        Assert.True(Valid("image/webp", WebP(WebPLossy, Chunk("JUNK", [1]))));
        Assert.True(Valid("image/webp", WebP(WebPLossless)));
        Assert.True(Valid("image/webp", WebP(extended, alpha, WebPLossy)));
        Assert.True(Valid("image/webp", WebP(extended, Chunk("ALPH", [1, 0x80]), WebPLossy)));
        Assert.True(Valid("image/webp", animation));
    }

    [Fact]
    public void WebPRejectsMalformedChunksAfterValidFrames()
    {
        var badPadding = Chunk("JUNK", [1]);
        badPadding[^1] = 9;
        var badSize = Chunk("JUNK", [1]);
        badSize[4] = 0xff;
        var badRiff = WebP(WebPLossy);
        badRiff[4]--;
        var badVersion = WebPLossless.ToArray();
        badVersion[12] |= 0xe0;
        var badSync = WebPLossy.ToArray();
        badSync[11] = 0;
        var invalid = new[]
        {
            badRiff, Join(WebP(WebPLossy), [0]), WebP(WebPLossy, [1]),
            WebP(WebPLossy, badPadding), WebP(WebPLossy, badSize),
            WebP(WebPLossy, WebPLossless), WebP(badVersion), WebP(badSync),
            WebP(WebPX(2, 1, 0), WebPLossy), WebP(WebPLossy, WebPX(1, 1, 0)),
            WebP(Chunk("VP8X", new byte[9]), WebPLossy), WebP(WebPX(1, 1, 0x80), WebPLossy),
            WebP(WebPX(1, 1, 0), Chunk("ALPH", [0, 1, 2]), WebPLossy),
            WebP(WebPX(1, 1, 0), Chunk("ALPH", [2, 1]), WebPLossy),
            WebP(WebPX(1, 1, 0), Chunk("ALPH", [0, 1]), WebPLossless),
            WebP(WebPX(1, 1, 0), WebPLossy, Chunk("ALPH", [0, 1])),
            WebP(Chunk("ALPH", [0, 1]), WebPLossy)
        };

        foreach (var image in invalid)
        {
            Assert.False(Valid("image/webp", image));
        }
    }

    [Fact]
    public void WebPRejectsInvalidLaterAnimationFramesAndBoundsWork()
    {
        var header = WebPX(3, 1, 2);
        var animation = Chunk("ANIM", new byte[6]);
        var frame = WebPFrame(0, 0, 1, 1, WebPLossy);
        var badFlags = frame.ToArray();
        badFlags[23] = 0x80;
        var invalid = new[]
        {
            WebP(header, frame), WebP(header, Chunk("ANIM", [1]), frame),
            WebP(header, animation, animation, frame), WebP(header, animation),
            WebP(header, animation, frame, WebPFrame(4, 0, 1, 1, WebPLossy)),
            WebP(header, animation, frame, WebPFrame(0, 0, 2, 1, WebPLossy)),
            WebP(header, animation, frame, badFlags),
            WebP(header, animation, frame, WebPFrame(0, 0, 1, 1, WebPLossy, [1])),
            WebP(header, animation, frame, WebPFrame(0, 0, 1, 1, WebPLossy, WebPLossless)),
            WebP(header, animation, frame, WebPFrame(0, 0, 1, 1, animation)),
            WebP(header, animation, frame, WebPFrame(0, 0, 1, 1, Chunk("ALPH", [0, 1]))),
            WebP(WebPX(8192, 4096, 2), animation, frame, frame)
        };

        foreach (var image in invalid)
        {
            Assert.False(Valid("image/webp", image));
        }
        Assert.True(Valid("image/webp", WebP(WebPX(8192, 4096, 2), animation, frame)));
    }

    [Fact]
    public void WebPChecksFrameAlphaOrderingLengthsAndNestedChunks()
    {
        var header = WebPX(1, 1, 2);
        var animation = Chunk("ANIM", new byte[6]);
        var rawAlpha = Chunk("ALPH", [0, 0xff]);
        var compressedAlpha = Chunk("ALPH", [1, 0x80]);
        Assert.True(Valid("image/webp", WebP(header, animation, WebPFrame(0, 0, 1, 1, rawAlpha, WebPLossy))));
        Assert.True(Valid("image/webp", WebP(header, animation, WebPFrame(0, 0, 1, 1, compressedAlpha, WebPLossy))));

        foreach (var chunks in new byte[][][]
                 {
                     [WebPLossy, rawAlpha], [rawAlpha, rawAlpha, WebPLossy],
                     [Chunk("ALPH", []), WebPLossy], [Chunk("ALPH", [0x40, 1]), WebPLossy],
                     [Chunk("ALPH", [2, 1]), WebPLossy], [Chunk("ALPH", [0x20, 1]), WebPLossy],
                     [Chunk("ALPH", [0, 1, 2]), WebPLossy], [rawAlpha, WebPLossless],
                     [WebPLossy, WebPLossless], [Chunk("VP8 ", [0])],
                     [WebPLossy, WebPX(1, 1, 0)], [WebPLossy, animation],
                     [WebPLossy, WebPFrame(0, 0, 1, 1, WebPLossy)], [WebPLossy, [1]]
                 })
        {
            Assert.False(Valid("image/webp", WebP(header, animation, WebPFrame(0, 0, 1, 1, chunks))));
        }

        Assert.False(Valid("image/webp", WebP(header, animation, Chunk("ANMF", new byte[15]))));
        var firstFrame = WebPFrame(0, 0, 1, 1, WebPLossy);
        Assert.False(Valid("image/webp", WebP(WebPX(1, 1, 2), animation, firstFrame, WebPFrame(0, 2, 1, 1, WebPLossy))));
        Assert.False(Valid("image/webp", WebP(WebPX(1, 2, 2), animation, firstFrame, WebPFrame(0, 0, 1, 2, WebPLossy))));
        Assert.False(Valid("image/webp", WebP(header, animation, rawAlpha)));
        Assert.False(Valid("image/webp", WebP(header, animation, WebPLossy)));
        Assert.False(Valid("image/webp", WebP(WebPX(1, 1, 0), rawAlpha, rawAlpha, WebPLossy)));
    }

    [Fact]
    public void WebPChecksExtendedReservedBytesAndLossyFrameHeader()
    {
        foreach (var index in new[] { 9, 10, 11 })
        {
            var header = WebPX(1, 1, 0);
            header[index] = 1;
            Assert.False(Valid("image/webp", WebP(header, WebPLossy)));
        }

        var interFrame = WebPLossy.ToArray();
        interFrame[8] |= 1;
        var noPartition = WebPLossy.ToArray();
        noPartition[8] = noPartition[9] = noPartition[10] = 0;
        var oversizedPartition = WebPLossy.ToArray();
        oversizedPartition[8] = 0xe0;
        oversizedPartition[9] = oversizedPartition[10] = 0xff;
        var zeroWidth = WebPLossy.ToArray();
        zeroWidth[14] = zeroWidth[15] = 0;
        var oversized = WebPLossy.ToArray();
        oversized[14] = oversized[16] = 0xff;
        oversized[15] = oversized[17] = 0x3f;
        foreach (var chunk in new[] { Chunk("VP8 ", new byte[10]), interFrame, noPartition, oversizedPartition, zeroWidth, oversized })
        {
            Assert.False(Valid("image/webp", WebP(chunk)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BitmapRleChecksRunsAbsoluteDataDeltasAndEndMarkers(bool fourBit)
    {
        // Two rows, with an encoded run, an absolute run, a delta and a partial final row.
        byte[] absolute = fourBit ? [0x12, 0x30] : [1, 2, 3, 0];
        var rle = Join([2, 0x11, 0, 3], absolute, [0, 0, 0, 2, 1, 0, 1, 0x22, 0, 1]);
        Assert.True(Valid("image/bmp", Bmp(5, 2, fourBit, rle)));
        Assert.True(Valid("image/bmp", Bmp(5, 2, fourBit, [5, 0x11, 0, 0, 5, 0x22, 0, 0, 0, 1])));
        Assert.True(Valid("image/bmp", Bmp(5, 2, fourBit, [0, 1])));

        foreach (var bad in new byte[][]
                 {
                     [6, 1, 0, 1], [4, 1, 2, 1, 0, 1], [0, 6, 1, 2, 3, 4, 5, 6, 0, 1],
                     [0, 3, 1], [0, 2, 5, 0, 0, 1], [0, 2, 6, 0, 0, 1], [0, 2, 0, 2, 0, 1], [0, 2, 1],
                     [0, 0, 0, 0, 1, 1, 0, 1], [0, 0, 0, 0, 0, 0, 0, 1],
                     [1, 1], [1, 1, 0], [1, 1, 0, 0, 1]
                 })
        {
            Assert.False(Valid("image/bmp", Bmp(5, 2, fourBit, bad)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BitmapRleHonorsDeclaredSizeAndRejectsTopDownCompression(bool fourBit)
    {
        var bitmap = Bmp(2, 2, fourBit, [2, 1, 0, 1]);
        BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(34), 4);
        Assert.True(Valid("image/bmp", bitmap));
        BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(34), 3);
        Assert.False(Valid("image/bmp", bitmap));
        BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(34), 5);
        Assert.False(Valid("image/bmp", bitmap));
        BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(34), 0);
        BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(22), -2);
        Assert.False(Valid("image/bmp", bitmap));
    }

    [Fact]
    public void BitmapChecksDibDimensionsFormatsAndCompression()
    {
        // A one-pixel core bitmap and the supported Windows DIB formats.
        var core = Convert.FromHexString("424D1E000000000000001A0000000C000000010001000100180000000000");
        Assert.True(Valid("image/bmp", core));
        foreach (var bits in new ushort[] { 1, 4, 8, 16, 24, 32 })
        {
            Assert.True(Valid("image/bmp", BitmapDib(bits)));
        }
        foreach (var bits in new ushort[] { 16, 32 })
        {
            Assert.True(Valid("image/bmp", BitmapDib(bits, 3)));
            Assert.True(Valid("image/bmp", BitmapDib(bits, 6)));
        }

        var topDown = BitmapDib(24);
        BinaryPrimitives.WriteInt32LittleEndian(topDown.AsSpan(22), -1);
        Assert.True(Valid("image/bmp", topDown));

        foreach (var (offset, value) in new[] { (18, -1), (18, 0), (18, 65536), (22, 0), (22, 65536), (22, int.MinValue) })
        {
            var bitmap = BitmapDib(24);
            BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(offset), value);
            Assert.False(Valid("image/bmp", bitmap));
        }
        var tooManyPixels = BitmapDib(24);
        BinaryPrimitives.WriteInt32LittleEndian(tooManyPixels.AsSpan(18), 65535);
        BinaryPrimitives.WriteInt32LittleEndian(tooManyPixels.AsSpan(22), 513);
        Assert.False(Valid("image/bmp", tooManyPixels));

        foreach (var (offset, value) in new (int, ushort)[] { (26, 0), (26, 2), (28, 0), (28, 2), (28, 64) })
        {
            var bitmap = BitmapDib(24);
            BinaryPrimitives.WriteUInt16LittleEndian(bitmap.AsSpan(offset), value);
            Assert.False(Valid("image/bmp", bitmap));
        }
        foreach (var compression in new uint[] { 1, 2, 3, 4, 6, 7 })
        {
            var bitmap = BitmapDib(24);
            BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(30), compression);
            Assert.False(Valid("image/bmp", bitmap));
        }
    }

    private static bool Valid(string type, byte[] image) => StaticSocialRaster.IsValid(type, image);

    private static byte[] Jpeg(byte[] entropy) => Join([0xff, 0xd8], JpegFrame, JpegScan, entropy, [0xff, 0xd9]);

    private static byte[] Gif(int width, int height, params byte[][] blocks)
    {
        var header = new byte[19];
        "GIF89a"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8), (ushort)height);
        header[10] = 0x80;
        header[16] = header[17] = header[18] = 0xff;
        return Join(header, Join(blocks), [0x3b]);
    }

    private static byte[] GifFrame(ushort left = 0, ushort width = 1, bool localTable = false)
    {
        var descriptor = new byte[10];
        descriptor[0] = 0x2c;
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(1), left);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(5), width);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor.AsSpan(7), 1);
        descriptor[9] = localTable ? (byte)0x80 : (byte)0;
        return Join(descriptor, localTable ? [0, 0, 0, 255, 255, 255] : [], [2, 2, 0x44, 0x01, 0]);
    }

    private static byte[] WebP(params byte[][] chunks)
    {
        var body = Join(chunks);
        var header = new byte[12];
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)(body.Length + 4));
        "WEBP"u8.CopyTo(header.AsSpan(8));
        return Join(header, body);
    }

    private static byte[] Chunk(string type, byte[] body)
    {
        var chunk = new byte[8 + body.Length + (body.Length & 1)];
        Encoding.ASCII.GetBytes(type).CopyTo(chunk, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), (uint)body.Length);
        body.CopyTo(chunk, 8);
        return chunk;
    }

    private static byte[] WebPX(int width, int height, byte flags)
    {
        var body = new byte[10];
        body[0] = flags;
        WriteUInt24(body.AsSpan(4), width - 1);
        WriteUInt24(body.AsSpan(7), height - 1);
        return Chunk("VP8X", body);
    }

    private static byte[] WebPFrame(int left, int top, int width, int height, params byte[][] chunks)
    {
        var header = new byte[16];
        WriteUInt24(header, left / 2);
        WriteUInt24(header.AsSpan(3), top / 2);
        WriteUInt24(header.AsSpan(6), width - 1);
        WriteUInt24(header.AsSpan(9), height - 1);
        return Chunk("ANMF", Join(header, Join(chunks)));
    }

    private static void WriteUInt24(Span<byte> target, int value)
    {
        target[0] = (byte)value;
        target[1] = (byte)(value >> 8);
        target[2] = (byte)(value >> 16);
    }

    private static byte[] Bmp(int width, int height, bool fourBit, byte[] rle)
    {
        var paletteBytes = 4 * (fourBit ? 16 : 256);
        var offset = 14 + 40 + paletteBytes;
        var bitmap = new byte[offset + rle.Length];
        "BM"u8.CopyTo(bitmap);
        BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(2), (uint)bitmap.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(10), (uint)offset);
        BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(22), height);
        BinaryPrimitives.WriteUInt16LittleEndian(bitmap.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bitmap.AsSpan(28), fourBit ? (ushort)4 : (ushort)8);
        BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(30), fourBit ? 2u : 1u);
        rle.CopyTo(bitmap, offset);
        return bitmap;
    }

    private static byte[] BitmapDib(ushort bits, uint compression = 0)
    {
        var paletteBytes = bits <= 8 ? 4 * (1 << bits) : 0;
        var maskBytes = compression == 3 ? 12 : compression == 6 ? 16 : 0;
        var offset = 54 + maskBytes + paletteBytes;
        var bitmap = new byte[offset + 4];
        "BM"u8.CopyTo(bitmap);
        BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(2), (uint)bitmap.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(10), (uint)offset);
        BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(18), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bitmap.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bitmap.AsSpan(28), bits);
        BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(30), compression);
        if (maskBytes != 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(54), bits == 16 ? compression == 6 ? 0x7c00u : 0xf800u : 0x00ff0000u);
            BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(58), bits == 16 ? compression == 6 ? 0x03e0u : 0x07e0u : 0x0000ff00u);
            BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(62), bits == 16 ? 0x001fu : 0x000000ffu);
            if (maskBytes == 16)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bitmap.AsSpan(66), bits == 16 ? 0x00008000u : 0xff000000u);
            }
        }
        return bitmap;
    }

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(part => part).ToArray();
}
