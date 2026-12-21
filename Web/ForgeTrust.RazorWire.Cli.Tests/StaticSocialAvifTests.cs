using System.Buffers.Binary;
using System.Text;

namespace ForgeTrust.RazorWire.Cli.Tests;

public sealed class StaticSocialAvifTests
{
    [Fact]
    public void AcceptsAnEncoderProducedStillWithAbsoluteOffsets()
    {
        // An opaque 2 x 2 RGB still produced with Pillow's AVIF encoder.
        var image = Convert.FromBase64String("AAAAIGZ0eXBhdmlmAAAAAGF2aWZtaWYxbWlhZk1BMUIAAADrbWV0YQAAAAAAAAAhaGRscgAAAAAAAAAAcGljdAAAAAAAAAAAAAAAAAAAAAAOcGl0bQAAAAAAAQAAAB5pbG9jAAAAAEQAAAEAAQAAAAEAAAETAAAAJwAAAChpaW5mAAAAAAABAAAAGmluZmUCAAAAAAEAAGF2MDFDb2xvcgAAAABqaXBycAAAAEtpcGNvAAAAFGlzcGUAAAAAAAAAAgAAAAIAAAAQcGl4aQAAAAADCAgIAAAADGF2MUOBAAwAAAAAE2NvbHJuY2x4AAEADQAGgAAAABdpcG1hAAAAAAAAAAEAAQQBAoMEAAAAL21kYXQSAAoIGAA2iAhoNCAyGRTHh4ZlAgggnlAAAABIWtlc1jCcKIWPgVw=");
        Assert.True(StaticSocialImage.Matches("image/avif", image));
    }

    // AV1 OBUs from an 8 × 8 still encoded by macOS ImageIO. The container is assembled
    // below so each test can change one item association or extent independently.
    private static readonly byte[] Still = Convert.FromHexString(
        "12000A0C0000000117E7FFC0810103423215100192000820822001533E940C6C6BEC15BD7EC7F0");

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public void AcceptsBoundedStillImagesWithAssociatedProperties(bool inline, bool wide, bool compatible)
    {
        var image = Create(inline, wide, compatible, metadata: true);
        Assert.Equal("image/avif", StaticSocialImage.RasterMediaType(image));
        Assert.True(StaticSocialImage.Matches("image/avif", image));
        for (var length = 0; length < image.Length; length++)
        {
            Assert.False(StaticSocialImage.Matches("image/avif", image[..length]));
        }
    }

    [Fact]
    public void AcceptsExtendedBrandAndMediaToEndOfFile()
    {
        var image = Create();
        var brandSize = BinaryPrimitives.ReadInt32BigEndian(image);
        var extended = Join(U32(1), "ftyp"u8.ToArray(), U32(0), U32((uint)(brandSize + 8)), image[8..]);
        // Moving the media eight bytes also moves its absolute extent.
        var location = FindBox(extended, "iloc");
        var offset = BinaryPrimitives.ReadUInt32BigEndian(extended.AsSpan(location + 14));
        BinaryPrimitives.WriteUInt32BigEndian(extended.AsSpan(location + 14), offset + 8);
        var media = FindBox(extended, "mdat");
        extended.AsSpan(media - 8, 4).Clear();
        Assert.True(StaticSocialImage.Matches("image/avif", extended));
        Assert.Equal("image/avif", StaticSocialImage.RasterMediaType(extended));
    }

    [Fact]
    public void RequiresThePrimaryItemToOwnTheDimensionsConfigAndPayload()
    {
        var image = Create();
        foreach (var invalid in new[]
                 {
                     Change(image, "pitm", 4, U16(2)),
                     Change(image, "infe", 4, U16(2)),
                     Change(image, "infe", 8, "grid"u8.ToArray()),
                     Change(image, "iloc", 8, U16(2)),
                     Change(image, "ipma", 8, U16(2)),
                     Change(image, "ipma", 11, [0x81, 0x81]),
                     Change(image, "ipma", 11, [0x81, 0x83]),
                     Change(image, "ipma", 11, [0x80, 0x82]),
                     Change(image, "ispe", 4, U32(9)),
                     Change(image, "ispe", 8, U32(0)),
                     Change(image, "ispe", 4, U32(65536)),
                     Change(image, "av1C", 0, [0x01]),
                     Change(image, "av1C", 1, [0x20]),
                     Change(image, "av1C", 1, [0x01]),
                     Change(image, "av1C", 2, [0x80]),
                     Change(image, "av1C", 3, [1]),
                     Change(image, "iloc", 10, U16(1)),
                     Change(image, "iloc", 12, U16(0)),
                     Change(image, "iloc", 14, U32(0)),
                     Change(image, "iloc", 14, U32(uint.MaxValue)),
                     Change(image, "iloc", 18, U32(0)),
                     Change(image, "iloc", 18, U32(uint.MaxValue))
                 })
        {
            Assert.False(StaticSocialImage.Matches("image/avif", invalid));
        }
    }

    [Fact]
    public void RejectsUnsupportedBrandsContainersAndProperties()
    {
        var image = Create();
        foreach (var invalid in new[]
                 {
                     Change(image, "ftyp", 0, "avis"u8.ToArray()),
                     Change(image, "ftyp", 0, "mif1"u8.ToArray()),
                     Change(image, "meta", 0, [1]),
                     Change(image, "hdlr", 8, "vide"u8.ToArray()),
                     Change(image, "ipco", 4, "clap"u8.ToArray()),
                     Change(image, "pixi", 4, [2]),
                     Change(image, "colr", 0, "prof"u8.ToArray()),
                     Change(image, "irot", 0, [0xff]),
                     Change(image, "imir", 0, [2]),
                     Change(image, "pasp", 4, U32(2)),
                     Change(image, "ipma", 3, [2]),
                     Join(image, Box("moov", [])),
                     Join(image, [0, 0, 0, 5, 0, 0, 0, 0]),
                     Join(image, Box("ftyp", "avif"u8.ToArray(), U32(0))),
                     Join(image, Box("mdat", [1]))
                 })
        {
            Assert.False(StaticSocialImage.Matches("image/avif", invalid));
        }

        var sequence = Box("ftyp", "avis"u8.ToArray(), U32(0));
        Assert.Equal("image/avif", StaticSocialImage.RasterMediaType(sequence));
        Assert.False(StaticSocialImage.Matches("image/avif", sequence));
        Assert.Null(StaticSocialImage.RasterMediaType(Box("ftyp", "mif1"u8.ToArray(), U32(0))));
        Assert.False(StaticSocialImage.Matches("image/avif", Box("ftyp", "avif"u8.ToArray(), U32(0), [1])));
    }

    [Fact]
    public void RejectsMalformedOrAnimatedAv1Payloads()
    {
        var invalidPayloads = new[]
        {
            Array.Empty<byte>(),
            Still[..^1],
            Still[..2],
            Still[2..16],
            Join(Still, Still),
            Join(Still, [0]),
            Join((byte[])[0x32, 2, 0x10, 0], Still),
            Join((byte[])[0x12, 0, 0x12, 0], Still[2..]),
            Join((byte[])[0x0e, 0], Still[2..]),
            Join((byte[])[0x0a, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80]),
            ChangeBytes(Still, 4, [0x20]),
            ChangeBytes(Still, 4, [0x04]),
            ChangeBytes(Still, 4, [0x02]),
            ChangeBytes(Still, 9, [0]),
            ChangeBytes(Still, 18, [0x30])
        };
        foreach (var payload in invalidPayloads)
        {
            Assert.False(StaticSocialImage.Matches("image/avif", Create(payload: payload)));
        }
    }

    [Fact]
    public void ChecksMetadataReferencesAndNonOverlappingExtents()
    {
        var image = Create(metadata: true);
        Assert.True(StaticSocialImage.Matches("image/avif", image));
        foreach (var invalid in new[]
                 {
                     Change(image, "cdsc", 0, U16(1)),
                     Change(image, "cdsc", 2, U16(2)),
                     Change(image, "cdsc", 4, U16(2)),
                     Change(image, "iref", 3, [1]),
                     Change(image, "infe", 3, [1]),
                     Change(image, "iloc", 6, U16(1)),
                     Change(image, "iloc", 22, U16(1)),
                     Change(image, "iloc", 28, U32(0))
                 })
        {
            Assert.False(StaticSocialImage.Matches("image/avif", invalid));
        }
    }

    [Fact]
    public void RejectsMissingDuplicateOrMalformedContainerStructures()
    {
        var image = Create(inline: true);
        var meta = FindBox(image, "meta");
        var malformedBrand = Box("ftyp", [0]);
        Assert.Null(StaticSocialImage.RasterMediaType(malformedBrand));
        foreach (var invalid in new[]
                 {
                     Join(image, Box("meta", [0])),
                     Join(image, Box("meta", [])),
                     Join(image, U32(1), Text("free")),
                     Join(image[..(meta - 8)], Box("meta", U32(0), [1])),
                     Join(image[..(meta - 8)], Box("meta", U32(0), Box("hdlr", []))),
                     Change(image, "hdlr", -4, Text("junk")),
                     Change(image, "hdlr", 0, [1]),
                     Change(image, "hdlr", -8, U32(15)),
                     Change(image, "pitm", 0, [2]),
                     Change(image, "pitm", 0, [1]),
                     Change(image, "pitm", 4, U16(0)),
                     Change(image, "ipco", -4, Text("ipma")),
                     Change(image, "ipco", -8, U32(8)),
                     Change(image, "ispe", -8, U32(0)),
                     Change(image, "ispe", 0, [1]),
                     Change(image, "ipma", 0, [2]),
                     Change(image, "ipma", 1, [1]),
                     Change(image, "ipma", 2, [1]),
                     Change(image, "ipma", 4, U32(2)),
                     Change(image, "ipma", 10, [9]),
                     Change(image, "ipma", 3, [1]),
                     Change(image, "pixi", 0, [1]),
                     Change(image, "pixi", 4, [1]),
                     Change(image, "pixi", 5, [9]),
                     Change(image, "colr", 10, [1]),
                     Change(image, "pasp", 0, U32(0))
                 })
        {
            Assert.False(StaticSocialImage.Matches("image/avif", invalid));
        }
    }

    [Fact]
    public void RejectsUnboundItemIdsMalformedLocationsAndOverlappingMetadata()
    {
        var image = Create(inline: true, metadata: true);
        foreach (var invalid in new[]
                 {
                     Change(image, "iinf", 0, [2]),
                     Change(image, "iinf", 4, U16(0)),
                     Change(image, "iinf", 4, U16(17)),
                     Change(image, "infe", -4, Text("junk")),
                     Change(image, "infe", 0, [1]),
                     Change(image, "infe", 1, [1]),
                     Change(image, "infe", 2, [1]),
                     Change(image, "infe", 3, [2]),
                     Change(image, "infe", 4, U16(0)),
                     Change(image, "infe", 6, U16(1)),
                     Change(image, "infe", 12, [1]),
                     Change(image, "Exif", -12, U16(1)),
                     Change(image, "Exif", -13, [0]),
                     Change(image, "Exif", -4, Text("av01")),
                     Change(image, "Exif", -4, Text("mime")),
                     Change(image, "cdsc", -4, Text("dimg")),
                     Change(image, "cdsc", 0, U16(3)),
                     Change(image, "iloc", 0, [3]),
                     Change(image, "iloc", 4, [0x14]),
                     Change(image, "iloc", 4, [0x41]),
                     Change(image, "iloc", 5, [0x10]),
                     Change(image, "iloc", 5, [0x01]),
                     Change(image, "iloc", 10, U16(2)),
                     Change(image, "iloc", 24, U16(1)),
                     Change(image, "iloc", 32, U32(0))
                 })
        {
            Assert.False(StaticSocialImage.Matches("image/avif", invalid));
        }
    }

    [Fact]
    public void AllowsOnlySelfContainedDataReferences()
    {
        var local = Box("url ", U32(1));
        var info = Box("dinf", Box("dref", U32(0), U32(1), local));
        var image = Create(inline: true, dataInfo: info);
        Assert.True(StaticSocialImage.Matches("image/avif", image));
        foreach (var invalid in new[]
                 {
                     Change(image, "dref", -4, Text("skip")),
                     Change(image, "dref", 0, [1]),
                     Change(image, "dref", 4, U32(2)),
                     Change(image, "url ", -4, Text("urn ")),
                     Change(image, "url ", 3, [0]),
                     Create(inline: true, dataInfo: Box("dinf", [0])),
                     Create(inline: true, dataInfo: Box("dinf", Box("dref", U32(0), U32(1)))),
                     Create(inline: true, dataInfo: Box("dinf", Box("dref", U32(0), U32(1), Box("url ", [0]))))
                 })
        {
            Assert.False(StaticSocialImage.Matches("image/avif", invalid));
        }
    }

    [Fact]
    public void AllowsNamedHiddenMetadataWithOneMimeTypeAndOptionalEmptyEncoding()
    {
        var description = Join(Text("Description"), [0], Text("text/plain"), [0]);
        Assert.True(StaticSocialImage.Matches("image/avif", Create(metadata: true, mime: description)));
        Assert.True(StaticSocialImage.Matches("image/avif", Create(metadata: true, mime: Join(description, [0]))));
        Assert.False(StaticSocialImage.Matches("image/avif", Create(metadata: true, mime: Join(description, [1]))));
        Assert.False(StaticSocialImage.Matches("image/avif", Create(metadata: true, mime: Join(description, [0, 0]))));
    }

    [Fact]
    public void RejectsIncompleteAndUnrecognizedObus()
    {
        foreach (var payload in new[]
                 {
                     Join(Still, Still[16..]),
                     Join(Still, Still[2..16]),
                     Join(Still[..16], [0x32, 1, 0]),
                     Join(Still[..16], [0x1a, 1, 0]),
                     new byte[] { 0x0a, 1, 0 },
                     new byte[] { 0x0a, 2, 0, 0 },
                     new byte[] { 0x0a, 2, 0x18, 0 },
                     ChangeBytes(Still, 4, [4]),
                     ChangeBytes(Still, 4, [1]),
                     ChangeBytes(Still, 5, [0x80]),
                     ChangeBytes(Still, 6, [1])
                 })
        {
            Assert.False(StaticSocialImage.Matches("image/avif", Create(payload: payload)));
        }
    }

    private static byte[] Create(bool inline = false, bool wide = false, bool compatible = false,
        bool metadata = false, byte[]? payload = null, byte[]? dataInfo = null, byte[]? mime = null)
    {
        payload ??= Still;
        var exif = Convert.FromHexString("000000004D4D002A00000008000000000000");
        var brand = compatible
            ? Box("ftyp", "mif1"u8.ToArray(), U32(0), "avif"u8.ToArray())
            : Box("ftyp", "avif"u8.ToArray(), U32(0), "mif1"u8.ToArray());
        byte[] Id(uint id) => wide ? U32(id) : U16((ushort)id);
        byte[] Entry(uint id, string type, bool hidden) => Box("infe",
            [(byte)(wide ? 3 : 2), 0, 0, (byte)(hidden ? 1 : 0)], Id(id), U16(0), Text(type), [0]);
        byte[] Location(uint id, uint offset, int length) => Join(Id(id),
            wide || inline ? U16((ushort)(inline ? 1 : 0)) : [], U16(0), U16(1), U32(offset), U32((uint)length));

        var info = Box("iinf", [(byte)(wide ? 1 : 0), 0, 0, 0],
            wide ? U32(metadata ? 2u : 1u) : U16((ushort)(metadata ? 2 : 1)),
            Entry(1, "av01", false), mime is not null
                ? Box("infe", [2, 0, 0, 1], Id(2), U16(0), Text("mime"), mime)
                : metadata ? Entry(2, "Exif", true) : []);
        var references = metadata
            ? Box("iref", [(byte)(wide ? 1 : 0), 0, 0, 0], Box("cdsc", Id(2), U16(1), Id(1)))
            : [];
        var props = Box("iprp",
            Box("ipco",
                Box("ispe", U32(0), U32(8), U32(8)),
                Box("av1C", [0x81, 0, 0x0c, 0]),
                Box("pixi", U32(0), [3, 8, 8, 8]),
                Box("colr", "nclx"u8.ToArray(), [0, 1, 0, 1, 0, 1, 0]),
                Box("irot", [0]), Box("imir", [0]), Box("clli", [0, 1, 0, 1]), Box("pasp", U32(1), U32(1))),
            Box("ipma", [(byte)(wide ? 1 : 0), 0, 0, (byte)(wide ? 1 : 0)], U32(1), Id(1), [8],
                wide ? Join(Enumerable.Range(1, 8).Select(i => U16((ushort)(0x8000 | i))).ToArray())
                    : Enumerable.Range(1, 8).Select(i => (byte)(0x80 | i)).ToArray()));
        var handler = Box("hdlr", U32(0), U32(0), "pict"u8.ToArray(), new byte[12]);
        var primary = Box("pitm", [(byte)(wide ? 1 : 0), 0, 0, 0], Id(1));
        byte[] Meta(uint offset)
        {
            var locations = Box("iloc", [(byte)(wide ? 2 : inline ? 1 : 0), 0, 0, 0, 0x44, 0],
                wide ? U32(metadata ? 2u : 1u) : U16((ushort)(metadata ? 2 : 1)),
                Location(1, offset, payload.Length),
                metadata ? Location(2, offset + (uint)payload.Length, exif.Length) : []);
            return Box("meta", U32(0), handler, primary, dataInfo ?? [], info, references, props, locations,
                inline ? Box("idat", payload, metadata ? exif : []) : []);
        }
        if (inline)
        {
            return Join(brand, Meta(0));
        }
        var meta = Meta(0);
        meta = Meta((uint)(brand.Length + meta.Length + 8));
        return Join(brand, meta, Box("mdat", payload, metadata ? exif : []));
    }

    private static int FindBox(byte[] data, string type)
    {
        var index = data.AsSpan().IndexOf(Text(type));
        Assert.True(index >= 4);
        return index + 4;
    }

    private static byte[] Change(byte[] data, string type, int offset, byte[] replacement)
        => ChangeBytes(data, FindBox(data, type) + offset, replacement);

    private static byte[] ChangeBytes(byte[] data, int offset, byte[] replacement)
    {
        var copy = data.ToArray();
        replacement.CopyTo(copy, offset);
        return copy;
    }

    private static byte[] Box(string type, params byte[][] parts)
    {
        var body = Join(parts);
        return Join(U32((uint)(body.Length + 8)), Text(type), body);
    }

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(part => part).ToArray();
    private static byte[] Text(string text) => Encoding.ASCII.GetBytes(text);
    private static byte[] U16(ushort value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        return bytes;
    }
    private static byte[] U32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }
}
