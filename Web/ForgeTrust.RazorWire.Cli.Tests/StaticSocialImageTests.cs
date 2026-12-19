using System.Buffers.Binary;
using System.Text;

namespace ForgeTrust.RazorWire.Cli.Tests;

public sealed class StaticSocialImageTests
{
    private const string Jpeg = "/9j/4AAQSkZJRgABAQAASABIAAD/wAALCAABAAEBAREA/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/9sAQwACAgICAgIDAgIDBQMDAwUGBQUFBQYIBgYGBgYICggICAgICAoKCgoKCgoKDAwMDAwMDg4ODg4PDw8PDw8PDw8P/90ABAAB/9oACAEBAAA/APwDr//Z";
    private const string Gif = "R0lGODdhAQABAIAAAAAAAAAAACH5BAkAAAEALAAAAAABAAEAAAICRAEAOw==";
    // A 1 × 1 white canvas encoded by Chrome, using the VP8 chunk without the optional color profile.
    private const string WebPLossy = "UklGRiQAAABXRUJQVlA4IBgAAAAwAQCdASoBAAEAAUAmJaQAA3AA/vz0AAA=";
    private const string WebPLossless = "UklGRhoAAABXRUJQVlA4TA0AAAAvAAAAEAcQERGIiP4HAA==";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    private const string LargePng = "iVBORw0KGgoAAAANSUhEUgAAAQAAAAEACAAAAAB5Gfe6AAAAVElEQVR4nO3BAQEAAACAkP6v7ggKAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAGAEPAAFN9soGAAAAAElFTkSuQmCC";

    [Theory]
    [InlineData("image/jpeg", Jpeg)]
    [InlineData("image/jpg", Jpeg)]
    [InlineData("image/gif", Gif)]
    [InlineData("image/webp", WebPLossy)]
    [InlineData("image/webp", WebPLossless)]
    [InlineData("IMAGE/PNG", Png)]
    public void AcceptsCompleteImagesAndRejectsTruncation(string type, string encoded)
    {
        var image = Convert.FromBase64String(encoded);
        Assert.True(StaticSocialImage.Matches(type, image));
        Assert.False(StaticSocialImage.Matches(type, []));
        Assert.False(StaticSocialImage.Matches(type, "<html>not an image</html>"u8.ToArray()));
        for (var length = 1; length < image.Length; length++)
        {
            Assert.False(StaticSocialImage.Matches(type, image[..length]));
        }
    }

    [Fact]
    public void AllowsGifVersionsAndPaddingWhenSniffingAndMatching()
    {
        var jpeg = Convert.FromBase64String(Jpeg).Concat(new byte[] { 0, 0 }).ToArray();
        var gif = Convert.FromBase64String(Gif);
        gif[4] = (byte)'9';
        gif = gif.Concat(new byte[] { 0, 0 }).ToArray();
        Assert.True(StaticSocialImage.Matches("image/jpeg", jpeg));
        Assert.True(StaticSocialImage.Matches("image/gif", gif));
        Assert.Equal("image/jpeg", StaticSocialImage.RasterMediaType(jpeg));
        Assert.Equal("image/gif", StaticSocialImage.RasterMediaType(gif));
        Assert.Equal("image/png", StaticSocialImage.RasterMediaType(Convert.FromBase64String(Png)));
    }

    [Fact]
    public void JpegAllowsMarkerPaddingButRequiresCompleteSegments()
    {
        var jpeg = Convert.FromBase64String(Jpeg);
        Assert.True(StaticSocialImage.Matches("image/jpeg", Join(jpeg[..2], [0xff, 0xff, 0x01], jpeg[2..])));
        foreach (byte marker in new byte[] { 0, 0xd0, 0xd7, 0xd8, 0xd9 })
        {
            Assert.False(StaticSocialImage.Matches("image/jpeg", Join(jpeg[..2], [0xff, marker, 0, 2], jpeg[2..])));
        }

        Assert.True(StaticSocialImage.Matches("image/jpeg", Join(jpeg[..2], [0xff, 0xff], jpeg[2..])));
        Assert.False(StaticSocialImage.Matches("image/jpeg", Join(jpeg[..2], [0xff, 0xff])));
        foreach (var segment in new[] { "FFDB0001", "FFC00002", "FFC00008080001000100", "FFC00008080001000103" })
        {
            Assert.False(StaticSocialImage.Matches("image/jpeg", Join(jpeg[..2], Convert.FromHexString(segment), jpeg[2..])));
        }
    }

    [Fact]
    public void WebPRejectsIncompleteChunksIncludingMissingPadding()
    {
        var lossless = RiffChunk("VP8L", [0x2f, 0, 0, 0, 0]);
        var frame = Convert.FromBase64String(WebPLossy)[12..];
        Assert.False(StaticSocialImage.Matches("image/webp", WebP(frame[..^1])));
        Assert.False(StaticSocialImage.Matches("image/webp", WebP(lossless[..^1])));
        Assert.False(StaticSocialImage.Matches("image/webp", WebP(lossless)));
        Assert.False(StaticSocialImage.Matches("image/webp", WebP(RiffChunk("VP8L", new byte[8]))));
        Assert.False(StaticSocialImage.Matches("image/webp", WebP(RiffChunk("VP8X", new byte[9]), frame)));
        Assert.Null(StaticSocialImage.RasterMediaType("RIFF........"u8));
        Assert.Equal("image/gif", StaticSocialImage.RasterMediaType(Convert.FromBase64String(Gif)));
    }

    [Fact]
    public void AvifRequiresBoundedBoxesAndSupportsExtendedSizesAndFinalMediaToEof()
    {
        var brand = Box("ftyp", "avif"u8.ToArray(), new byte[4]);
        var dimensions = Box("ispe", new byte[4], Be32(1), Be32(1));
        var meta = Box("meta", new byte[4], Box("iprp", Box("ipco", dimensions)));
        var media = Join(Be32(0), "mdat"u8.ToArray(), [0x32, 1, 0]);
        var extended = Join(Be32(1), "ftyp"u8.ToArray(), Be32(0), Be32(24), brand[8..]);
        Assert.True(StaticSocialImage.Matches("image/avif", Join(extended, meta, media)));
        Assert.Equal("image/avif", StaticSocialImage.RasterMediaType(brand));
        Assert.Equal("image/avif", StaticSocialImage.RasterMediaType(Box("ftyp", "avis"u8.ToArray(), Be32(0))));
        foreach (var invalid in new[]
                 {
                     extended[..12], Box("ftyp"), Box("ftyp", brand[8..], [1]),
                     Box("free"), Join(Be32(5), brand[4..]), Join(Be32(1000), brand[4..])
                 })
        {
            Assert.False(StaticSocialImage.Matches("image/avif", Join(invalid, meta, media)));
        }

        var tooDeep = Enumerable.Range(0, 11).Aggregate(dimensions, (child, _) => Box("ipco", child));
        foreach (var invalid in new[] { Box("meta"), Box("ispe", [0]), Box("av01"), Box("ipco", [1]), tooDeep })
        {
            Assert.False(StaticSocialImage.Matches("image/avif", Join(brand, invalid, media)));
        }

        Assert.False(StaticSocialImage.Matches("image/avif", extended[..12]));
    }

    [Fact]
    public void BitmapAndIconHeadersMustDescribeTheirPayloads()
    {
        var dib = Dib(2, 2, 32, 0, true, out _);
        foreach (var invalid in new[] { Array.Empty<byte>(), new byte[22] })
        {
            Assert.False(StaticSocialImage.Matches("image/bmp", invalid));
            Assert.False(StaticSocialImage.Matches("image/x-icon", invalid));
        }

        var ico = Icon(dib, 2, 2);
        Assert.False(StaticSocialImage.Matches("image/x-icon", ico[..10]));
        Assert.False(StaticSocialImage.Matches("image/x-icon", ico[..^1]));
        Assert.False(StaticSocialImage.Matches("image/x-icon", Icon(dib, 2, 2, 0)));
        Assert.False(StaticSocialImage.Matches("image/x-icon", Icon(dib, 1, 2)));
        Assert.False(StaticSocialImage.Matches("image/x-icon", Icon(dib, 2, 1)));
        BinaryPrimitives.WriteUInt32LittleEndian(ico.AsSpan(18), uint.MaxValue);
        Assert.False(StaticSocialImage.Matches("image/x-icon", ico));
        foreach (var invalid in new[] { dib[..4], dib[..20], new byte[12] })
        {
            Assert.False(StaticSocialImage.Matches("image/x-icon", Icon(invalid, 2, 2)));
        }

        var palette = Dib(2, 2, 8, 0, false, out var pixels);
        BinaryPrimitives.WriteUInt32LittleEndian(palette.AsSpan(32), 256);
        Assert.True(StaticSocialImage.Matches("image/bmp", Bmp(palette, pixels)));
    }

    [Fact]
    public void RejectsJpegWithoutDimensionsOrScanData()
    {
        var jpeg = Convert.FromBase64String(Jpeg);
        var frame = jpeg.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xff, 0xc0]);
        var scan = jpeg.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xff, 0xda]);
        Assert.True(frame >= 0 && scan > frame);
        var noWidth = jpeg.ToArray();
        noWidth[frame + 7] = noWidth[frame + 8] = 0;
        var badLength = jpeg.ToArray();
        badLength[4] = badLength[5] = 0xff;
        var noScan = jpeg[..scan].Concat(new byte[] { 0xff, 0xd9 }).ToArray();
        Assert.False(StaticSocialImage.Matches("image/jpeg", noWidth));
        Assert.False(StaticSocialImage.Matches("image/jpeg", badLength));
        Assert.False(StaticSocialImage.Matches("image/jpeg", noScan));
        Assert.False(StaticSocialImage.Matches("image/jpeg", jpeg[..^2]));
    }

    [Fact]
    public void RejectsGifWithoutDimensionsOrImageBlocks()
    {
        var gif = Convert.FromBase64String(Gif);
        var noWidth = gif.ToArray();
        noWidth[6] = noWidth[7] = 0;
        var descriptor = gif.AsSpan().IndexOf((byte)0x2c);
        Assert.True(descriptor >= 0);
        var noFrame = gif.ToArray();
        noFrame[descriptor + 5] = noFrame[descriptor + 6] = 0;
        var noData = gif.ToArray();
        noData[descriptor + 11] = 0;
        Assert.False(StaticSocialImage.Matches("image/gif", noWidth));
        Assert.False(StaticSocialImage.Matches("image/gif", noFrame));
        Assert.False(StaticSocialImage.Matches("image/gif", noData));
        Assert.False(StaticSocialImage.Matches("image/gif", gif[..descriptor]));
    }

    [Fact]
    public void ChecksWebPChunksAndAnimatedFrames()
    {
        var webp = Convert.FromBase64String(WebPLossy);
        var lossless = Convert.FromBase64String(WebPLossless);
        var badSize = webp.ToArray();
        badSize[4] = 0xff;
        var badSync = webp.ToArray();
        badSync[23] = 0;
        var badVersion = lossless.ToArray();
        badVersion[24] |= 0xe0;
        Assert.False(StaticSocialImage.Matches("image/webp", badSize));
        Assert.False(StaticSocialImage.Matches("image/webp", badSync));
        Assert.False(StaticSocialImage.Matches("image/webp", badVersion));

        var frame = new byte[16].Concat(webp[12..]).ToArray();
        var animation = WebP(
            RiffChunk("VP8X", [2, 0, 0, 0, 0, 0, 0, 0, 0, 0]),
            RiffChunk("ANIM", new byte[6]),
            RiffChunk("ANMF", frame));
        Assert.True(StaticSocialImage.Matches("image/webp", animation));
        Assert.True(StaticSocialImage.Matches("image/webp", WebP(RiffChunk("JUNK", [1]), webp[12..])));
        Assert.False(StaticSocialImage.Matches("image/webp", WebP(RiffChunk("VP8X", new byte[10]))));
        Assert.False(StaticSocialImage.Matches("image/webp", WebP(RiffChunk("ANMF", new byte[16]))));
        var oversized = new byte[10];
        oversized[4] = oversized[5] = oversized[6] = 0xff;
        Assert.False(StaticSocialImage.Matches("image/webp", WebP(RiffChunk("VP8X", oversized), webp[12..])));
        Assert.Equal("image/webp", StaticSocialImage.RasterMediaType(animation));
    }

    [Fact]
    public void ChecksAvifBrandsDimensionsAndMediaData()
    {
        var dimensions = Box("ispe", new byte[4], Be32(1), Be32(1));
        var meta = Box("meta", new byte[4], Box("iprp", Box("ipco", dimensions)));
        var media = Box("mdat", [0x32, 1, 0]);
        var avif = Join(Box("ftyp", "avif"u8.ToArray(), new byte[4]), meta, media);
        Assert.True(StaticSocialImage.Matches("image/avif", avif));
        Assert.False(StaticSocialImage.Matches("image/avif", avif[..^1]));
        Assert.False(StaticSocialImage.Matches("image/avif", Box("ftyp", "avif"u8.ToArray(), new byte[4])));
        Assert.False(StaticSocialImage.Matches("image/avif", Join(Box("ftyp", "avif"u8.ToArray(), new byte[4]), meta)));
        Assert.False(StaticSocialImage.Matches("image/avif", Join(Box("ftyp", "avif"u8.ToArray(), new byte[4]), media)));
        var zeroSize = Box("ispe", new byte[4], Be32(0), Be32(1));
        Assert.False(StaticSocialImage.Matches("image/avif", Join(
            Box("ftyp", "avif"u8.ToArray(), new byte[4]),
            Box("meta", new byte[4], Box("iprp", Box("ipco", zeroSize))), media)));

        var compatible = Join(Box("free", [0, 0]), Box("ftyp", "mif1"u8.ToArray(), new byte[4], "avif"u8.ToArray()),
            Box("meta", new byte[4], Box("iprp", Box("ipco", dimensions)), Box("idat", [0x32, 1, 0])));
        Assert.True(StaticSocialImage.Matches("image/avif", compatible));
        Assert.Equal("image/avif", StaticSocialImage.RasterMediaType(compatible));
        var wrongBrand = Join(Box("ftyp", "mif1"u8.ToArray(), new byte[4]), meta, media);
        Assert.False(StaticSocialImage.Matches("image/avif", wrongBrand));
        Assert.Null(StaticSocialImage.RasterMediaType(wrongBrand));
    }

    [Fact]
    public void ChecksBitmapAndIconPayloads()
    {
        var dib = Dib(1, 1, 24, 0, false, out var pixels);
        var bmp = Bmp(dib, pixels);
        Assert.True(StaticSocialImage.Matches("image/bmp", bmp));
        Assert.Equal("image/bmp", StaticSocialImage.RasterMediaType(bmp));
        Assert.False(StaticSocialImage.Matches("image/bmp", bmp[..^1]));
        var badOffset = bmp.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badOffset.AsSpan(10), 14);
        Assert.False(StaticSocialImage.Matches("image/bmp", badOffset));
        var noHeight = bmp.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(noHeight.AsSpan(22), 0);
        Assert.False(StaticSocialImage.Matches("image/bmp", noHeight));

        var icon = Icon(Dib(1, 1, 32, 0, true, out _), 1, 1);
        var pngIcon = Icon(Convert.FromBase64String(Png), 1, 1);
        Assert.True(StaticSocialImage.Matches("image/x-icon", icon));
        Assert.True(StaticSocialImage.Matches("image/vnd.microsoft.icon", pngIcon));
        Assert.Equal("image/vnd.microsoft.icon", StaticSocialImage.RasterMediaType(icon));
        Assert.False(StaticSocialImage.Matches("image/x-icon", icon[..^1]));
        Assert.False(StaticSocialImage.Matches("image/x-icon", Icon(Convert.FromBase64String(Png), 2, 1)));
        var badEntry = icon.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(badEntry.AsSpan(18), 6);
        Assert.False(StaticSocialImage.Matches("image/x-icon", badEntry));
    }

    [Fact]
    public void BoundsCumulativeIconWorkEvenWhenEntriesOverlap()
    {
        var image = Convert.FromBase64String(LargePng);
        Assert.True(StaticSocialImage.Matches("image/x-icon", Icon(image, 0, 0, 2)));
        Assert.False(StaticSocialImage.Matches("image/x-icon", Icon(image, 0, 0, 513)));
    }

    [Fact]
    public void BoundsCumulativeIconBytesBeforeDecoding()
    {
        // A valid PNG with a 1 KiB text value makes the byte limit independent of the pixel limit.
        var png = Convert.FromBase64String(Png);
        var text = Join("Comment"u8.ToArray(), [0], Enumerable.Repeat((byte)'x', 1024).ToArray());
        var padded = Join(png[..^12], Be32((uint)text.Length), "tEXt"u8.ToArray(), text, Be32(0xf5c84f8b), png[^12..]);
        Assert.True(StaticSocialImage.Matches("image/x-icon", Icon(padded, 1, 1)));
        Assert.False(StaticSocialImage.Matches("image/x-icon", Icon(padded, 1, 1, ushort.MaxValue)));
    }

    [Theory]
    [InlineData(8, 1)]
    [InlineData(4, 2)]
    [InlineData(16, 3)]
    [InlineData(32, 6)]
    public void AcceptsSupportedBitmapEncodings(int bits, int compression)
    {
        var dib = Dib(2, 2, (ushort)bits, (uint)compression, false, out var pixels);
        Assert.True(StaticSocialImage.Matches("image/bmp", Bmp(dib, pixels)));
        if (compression is 1 or 2)
        {
            dib[^1] = 0;
            Assert.False(StaticSocialImage.Matches("image/bmp", Bmp(dib, pixels)));
        }
    }

    [Fact]
    public void AcceptsCoreBitmapHeadersAndAvifSequenceDimensions()
    {
        var core = Convert.FromHexString("0C000000010001000100180000000000");
        Assert.True(StaticSocialImage.Matches("image/bmp", Bmp(core, 12)));

        var sample = new byte[78];
        BinaryPrimitives.WriteUInt16BigEndian(sample.AsSpan(24), 1);
        BinaryPrimitives.WriteUInt16BigEndian(sample.AsSpan(26), 1);
        var stsd = Box("stsd", new byte[4], Be32(1), Box("av01", sample));
        var movie = Box("moov", Box("trak", Box("mdia", Box("minf", Box("stbl", stsd)))));
        var avif = Join(Box("ftyp", "avis"u8.ToArray(), new byte[4]), movie, Box("mdat", [0x32, 1, 0]));
        Assert.True(StaticSocialImage.Matches("image/avif", avif));
    }

    [Fact]
    public void RequiresASingleCompleteSvgRootWithoutAnExternalDtd()
    {
        const string svg = "<svg xmlns='http://www.w3.org/2000/svg'><circle r='1'/></svg>";
        Assert.True(StaticSocialImage.Matches("IMAGE/SVG+XML", Encoding.UTF8.GetBytes(svg)));
        foreach (var xml in new[] { "<html/>", "<svg/>", svg + svg, "<!DOCTYPE svg>" + svg, svg[..^6] })
        {
            Assert.False(StaticSocialImage.Matches("image/svg+xml", Encoding.UTF8.GetBytes(xml)));
        }

        Assert.False(StaticSocialImage.Matches("image/unknown", "not a supported image"u8.ToArray()));
    }

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(part => part).ToArray();

    private static byte[] Be32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Box(string type, params byte[][] parts)
    {
        var body = Join(parts);
        return Join(Be32((uint)(8 + body.Length)), Encoding.ASCII.GetBytes(type), body);
    }

    private static byte[] RiffChunk(string type, byte[] body)
    {
        var bytes = new byte[8 + body.Length + (body.Length & 1)];
        Encoding.ASCII.GetBytes(type).CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)body.Length);
        body.CopyTo(bytes, 8);
        return bytes;
    }

    private static byte[] WebP(params byte[][] chunks)
    {
        var body = Join(chunks);
        var bytes = new byte[12 + body.Length];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), (uint)(4 + body.Length));
        "WEBP"u8.CopyTo(bytes.AsSpan(8));
        body.CopyTo(bytes, 12);
        return bytes;
    }

    private static byte[] Dib(int width, int height, ushort bits, uint compression, bool icon, out int pixels)
    {
        var palette = bits <= 8 ? 1 << bits : 0;
        var masks = compression == 3 ? 12 : compression == 6 ? 16 : 0;
        pixels = 40 + 4 * palette + masks;
        var stride = ((width * bits + 31) / 32) * 4;
        var payload = compression is 1 or 2 ? 4 : stride * height;
        var bytes = new byte[pixels + payload + (icon ? ((width + 31) / 32) * 4 * height : 0)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), icon ? height * 2 : height);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(14), bits);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), compression);
        if (compression is 1 or 2)
        {
            bytes[pixels] = 1;
            bytes[pixels + 3] = 1;
        }

        if (masks > 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40), bits == 16 ? 0x7c00u : 0x00ff0000u);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(44), bits == 16 ? 0x03e0u : 0x0000ff00u);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(48), bits == 16 ? 0x001fu : 0x000000ffu);
            if (masks == 16)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(52), 0xff000000);
            }
        }

        return bytes;
    }

    private static byte[] Bmp(byte[] dib, int pixels)
    {
        var bytes = new byte[14 + dib.Length];
        "BM"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(2), (uint)bytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(10), (uint)(14 + pixels));
        dib.CopyTo(bytes, 14);
        return bytes;
    }

    private static byte[] Icon(byte[] image, byte width, byte height, ushort count = 1)
    {
        var offset = 6 + 16 * count;
        var bytes = new byte[offset + image.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), count);
        for (var i = 6; i < offset; i += 16)
        {
            bytes[i] = width;
            bytes[i + 1] = height;
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i + 4), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i + 6), 32);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i + 8), (uint)image.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i + 12), (uint)offset);
        }

        image.CopyTo(bytes, offset);
        return bytes;
    }
}
