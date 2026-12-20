using static System.Buffers.Binary.BinaryPrimitives;

namespace ForgeTrust.RazorWire.Cli;

internal static partial class StaticSocialRaster
{
    private const int MaxAvifItems = 16;
    private const int MaxAvifProperties = 32;

    /// <summary>Recognizes an AVIF brand in the file type box, including compatible brands.</summary>
    internal static bool HasAvifBrand(ReadOnlySpan<byte> data)
    {
        while (ReadBox(ref data, out var type, out var box, true))
        {
            if (type.SequenceEqual("ftyp"u8))
            {
                return ReadBrands(box, out var avif, out var sequence) && (avif || sequence);
            }
        }
        return false;
    }

    // Accept a single AV1 image with bounded extents and optional descriptive metadata.
    // Sequences, grids, auxiliary images, external data and unknown properties are unsupported.
    private static bool IsAvif(ReadOnlySpan<byte> data)
    {
        AvifBox meta = default, media = default;
        var hasBrand = false;
        var file = data;
        var length = file.Length;
        while (!data.IsEmpty)
        {
            if (!ReadBox(ref data, out var type, out var box, true))
            {
                return false;
            }
            var start = length - data.Length - box.Length;
            if (type.SequenceEqual("ftyp"u8))
            {
                if (hasBrand || !ReadBrands(box, out var avif, out var sequence) || !avif || sequence)
                {
                    return false;
                }
                hasBrand = true;
            }
            else if (type.SequenceEqual("meta"u8))
            {
                if (!meta.IsEmpty || box.IsEmpty)
                {
                    return false;
                }
                meta = new AvifBox(start, box.Length);
            }
            else if (type.SequenceEqual("mdat"u8))
            {
                if (!media.IsEmpty || box.IsEmpty)
                {
                    return false;
                }
                media = new AvifBox(start, box.Length);
            }
            else if (!type.SequenceEqual("free"u8) && !type.SequenceEqual("skip"u8))
            {
                return false;
            }
        }
        return hasBrand && !meta.IsEmpty && ReadAvifMeta(meta.Slice(file), meta.Start, media.Slice(file), media.Start);
    }

    private static bool ReadBrands(ReadOnlySpan<byte> box, out bool avif, out bool sequence)
    {
        avif = sequence = false;
        if (box.Length < 8 || box.Length % 4 != 0)
        {
            return false;
        }
        for (var i = 0; i < box.Length; i += 4)
        {
            if (i != 4)
            {
                avif |= box.Slice(i, 4).SequenceEqual("avif"u8);
                sequence |= box.Slice(i, 4).SequenceEqual("avis"u8);
            }
        }
        return true;
    }

    private static bool ReadAvifMeta(ReadOnlySpan<byte> meta, int metaStart, ReadOnlySpan<byte> media, int mediaStart)
    {
        if (!ReadFullBox(ref meta, 0, 0, out _))
        {
            return false;
        }
        var contents = meta;
        AvifBox primaryBox = default, infoBox = default, locationsBox = default, propertiesBox = default;
        AvifBox referencesBox = default, inlineBox = default, handlerBox = default, dataInfoBox = default;
        var inlineStart = 0;
        while (!meta.IsEmpty)
        {
            if (!ReadBox(ref meta, out var type, out var box) || box.IsEmpty)
            {
                return false;
            }
            var start = contents.Length - meta.Length - box.Length;
            var body = new AvifBox(start, box.Length);
            if (type.SequenceEqual("pitm"u8) && primaryBox.IsEmpty) primaryBox = body;
            else if (type.SequenceEqual("iinf"u8) && infoBox.IsEmpty) infoBox = body;
            else if (type.SequenceEqual("iloc"u8) && locationsBox.IsEmpty) locationsBox = body;
            else if (type.SequenceEqual("iprp"u8) && propertiesBox.IsEmpty) propertiesBox = body;
            else if (type.SequenceEqual("iref"u8) && referencesBox.IsEmpty) referencesBox = body;
            else if (type.SequenceEqual("hdlr"u8) && handlerBox.IsEmpty) handlerBox = body;
            else if (type.SequenceEqual("dinf"u8) && dataInfoBox.IsEmpty) dataInfoBox = body;
            else if (type.SequenceEqual("idat"u8) && inlineBox.IsEmpty)
            {
                inlineBox = body;
                inlineStart = metaStart + 4 + start;
            }
            else return false;
        }

        var primary = primaryBox.Slice(contents);
        var info = infoBox.Slice(contents);
        var locations = locationsBox.Slice(contents);
        var properties = propertiesBox.Slice(contents);
        var references = referencesBox.Slice(contents);
        var inline = inlineBox.Slice(contents);
        var handler = handlerBox.Slice(contents);
        var dataInfo = dataInfoBox.Slice(contents);
        if (handler.Length < 24 || !handler[..8].SequenceEqual(new byte[8])
            || !handler[8..12].SequenceEqual("pict"u8)
            || (!dataInfo.IsEmpty && !IsLocalDataInfo(dataInfo))
            || !ReadPrimary(primary, out var primaryId) || !ReadItems(info, out var items)
            || !items.Any(item => item.Id == primaryId && item.Type == AvifItemType.Image && !item.Hidden)
            || items.Any(item => item.Id != primaryId && (item.Type == AvifItemType.Image || !item.Hidden))
            || !ReadReferences(references, items, primaryId)
            || !ReadLocations(locations, items, media, mediaStart, inline, inlineStart)
            || !ReadProperties(properties, primaryId, out var imageProperties))
        {
            return false;
        }
        var image = items.First(item => item.Id == primaryId);
        // Locations have already been checked against the containing data box.
        var container = image.Inline ? inline : media;
        var containerStart = image.Inline ? inlineStart : mediaStart;
        var payload = container.Slice(image.Start - containerStart, image.Length);
        return IsAv1Still(payload, imageProperties);
    }

    private static bool IsLocalDataInfo(ReadOnlySpan<byte> data)
    {
        if (!ReadBox(ref data, out var type, out var table) || !data.IsEmpty || !type.SequenceEqual("dref"u8)
            || !ReadFullBox(ref table, 0, 0, out _) || !ReadNumber(ref table, 4, out var count) || count != 1
            || !ReadBox(ref table, out type, out var url) || !table.IsEmpty || !type.SequenceEqual("url "u8))
        {
            return false;
        }
        return url.Length == 4 && url.SequenceEqual((ReadOnlySpan<byte>)[0, 0, 0, 1]);
    }

    private static bool ReadPrimary(ReadOnlySpan<byte> data, out uint id)
    {
        id = 0;
        if (!ReadFullBox(ref data, 1, 0, out var version)
            || !ReadNumber(ref data, version == 0 ? 2 : 4, out var value))
        {
            return false;
        }

        id = (uint)value;
        return id != 0 && data.IsEmpty;
    }

    private enum AvifItemType { Image, Exif, Mime }

    private sealed class AvifItem(uint id, AvifItemType type, bool hidden)
    {
        internal uint Id { get; } = id;
        internal AvifItemType Type { get; } = type;
        internal bool Hidden { get; } = hidden;
        internal bool Located { get; set; }
        internal bool Inline { get; set; }
        internal int Start { get; set; }
        internal int Length { get; set; }
    }

    private static bool ReadItems(ReadOnlySpan<byte> data, out List<AvifItem> items)
    {
        items = [];
        if (!ReadFullBox(ref data, 1, 0, out var version)
            || !ReadNumber(ref data, version == 0 ? 2 : 4, out var count) || count is 0 or > MaxAvifItems)
        {
            return false;
        }
        for (ulong i = 0; i < count; i++)
        {
            if (!ReadBox(ref data, out var type, out var entry) || !type.SequenceEqual("infe"u8)
                || entry.Length < 4 || entry[0] is not (2 or 3) || entry[1] != 0 || entry[2] != 0 || entry[3] > 1)
            {
                return false;
            }
            var hidden = entry[3] == 1;
            var idSize = entry[0] == 2 ? 2 : 4;
            entry = entry[4..];
            if (!ReadNumber(ref entry, idSize, out var id) || id == 0
                || items.Any(item => item.Id == id) || !ReadNumber(ref entry, 2, out var protection) || protection != 0
                || entry.Length < 5)
            {
                return false;
            }
            AvifItemType itemType;
            if (entry[..4].SequenceEqual("av01"u8)) itemType = AvifItemType.Image;
            else if (entry[..4].SequenceEqual("Exif"u8)) itemType = AvifItemType.Exif;
            else if (entry[..4].SequenceEqual("mime"u8)) itemType = AvifItemType.Mime;
            else return false;
            entry = entry[4..];
            var nameEnd = entry.IndexOf((byte)0);
            if (nameEnd < 0)
            {
                return false;
            }
            entry = entry[(nameEnd + 1)..];
            if (itemType == AvifItemType.Mime)
            {
                var mimeEnd = entry.IndexOf((byte)0);
                if (mimeEnd <= 0 || (entry.Length != mimeEnd + 1 && !entry[(mimeEnd + 1)..].SequenceEqual((ReadOnlySpan<byte>)[0])))
                {
                    return false;
                }
            }
            else if (!entry.IsEmpty)
            {
                return false;
            }
            items.Add(new AvifItem((uint)id, itemType, hidden));
        }
        return data.IsEmpty;
    }

    private static bool ReadReferences(ReadOnlySpan<byte> data, List<AvifItem> items, uint primary)
    {
        if (data.IsEmpty)
        {
            return items.Count == 1;
        }
        if (!ReadFullBox(ref data, 1, 0, out var version))
        {
            return false;
        }
        var size = version == 0 ? 2 : 4;
        HashSet<uint> seen = [];
        while (!data.IsEmpty)
        {
            if (!ReadBox(ref data, out var type, out var reference) || !type.SequenceEqual("cdsc"u8)
                || !ReadNumber(ref reference, size, out var from) || from == primary
                || !items.Any(item => item.Id == from) || !seen.Add((uint)from)
                || !ReadNumber(ref reference, 2, out var count) || count != 1
                || !ReadNumber(ref reference, size, out var to) || to != primary || !reference.IsEmpty)
            {
                return false;
            }
        }
        return seen.Count == items.Count - 1;
    }

    private static bool ReadLocations(ReadOnlySpan<byte> data, List<AvifItem> items,
        ReadOnlySpan<byte> media, int mediaStart, ReadOnlySpan<byte> inline, int inlineStart)
    {
        if (!ReadFullBox(ref data, 2, 0, out var version) || data.Length < 2)
        {
            return false;
        }
        var offsetSize = data[0] >> 4;
        var lengthSize = data[0] & 15;
        var baseSize = data[1] >> 4;
        var indexSize = data[1] & 15;
        if (offsetSize is not (0 or 4 or 8) || lengthSize is not (4 or 8) || baseSize is not (0 or 4 or 8)
            || indexSize is not (0 or 4 or 8) || (version == 0 && indexSize != 0))
        {
            return false;
        }
        data = data[2..];
        if (!ReadNumber(ref data, version < 2 ? 2 : 4, out var count) || count != (ulong)items.Count)
        {
            return false;
        }
        for (ulong i = 0; i < count; i++)
        {
            if (!ReadNumber(ref data, version < 2 ? 2 : 4, out var id))
            {
                return false;
            }
            var item = items.Find(item => item.Id == id);
            if (item is null || item.Located)
            {
                return false;
            }
            ulong method = 0;
            if ((version != 0 && (!ReadNumber(ref data, 2, out method) || method > 1))
                || !ReadNumber(ref data, 2, out var reference) || reference != 0
                || !ReadNumber(ref data, baseSize, out var baseOffset)
                || !ReadNumber(ref data, 2, out var extents) || extents != 1
                || !ReadNumber(ref data, indexSize, out var index) || index != 0
                || !ReadNumber(ref data, offsetSize, out var offset) || offset > ulong.MaxValue - baseOffset
                || !ReadNumber(ref data, lengthSize, out var size) || size == 0)
            {
                return false;
            }
            var container = method == 1 ? inline : media;
            var containerStart = method == 1 ? inlineStart : mediaStart;
            var start = baseOffset + offset;
            // File offsets are absolute. Only method 1 counts from the idat payload.
            if (method == 0)
            {
                if (start < (ulong)mediaStart)
                {
                    return false;
                }

                start -= (ulong)mediaStart;
            }

            if (start > (ulong)container.Length || size > (ulong)container.Length - start)
            {
                return false;
            }
            item.Start = containerStart + (int)start;
            item.Length = (int)size;
            item.Inline = method == 1;
            item.Located = true;
            if (items.Any(other => other != item && other.Located
                && item.Start < (long)other.Start + other.Length && other.Start < (long)item.Start + item.Length))
            {
                return false;
            }
        }
        return data.IsEmpty;
    }

    private readonly record struct AvifProperties(uint Width, uint Height, int Profile, int Level, int Tier);

    // Retain offsets while walking boxes, then take slices from the original input.
    private readonly record struct AvifBox(int Start, int Length)
    {
        /// <summary>Whether this box is absent from the current container.</summary>
        internal bool IsEmpty => Length == 0;

        /// <summary>Returns the validated payload from its original container.</summary>
        internal ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> data) => data.Slice(Start, Length);
    }

    [Flags]
    private enum AvifProperty
    {
        None = 0,
        SpatialExtents = 1 << 0,
        Av1Configuration = 1 << 1,
        PixelInformation = 1 << 2,
        ColourInformation = 1 << 3,
        Rotation = 1 << 4,
        Mirror = 1 << 5,
        ContentLightLevel = 1 << 6,
        PixelAspectRatio = 1 << 7,
        Required = SpatialExtents | Av1Configuration
    }

    private static bool ReadProperties(ReadOnlySpan<byte> data, uint primary, out AvifProperties image)
    {
        image = default;
        var contents = data;
        AvifBox containerBox = default, associationsBox = default;
        while (!data.IsEmpty)
        {
            if (!ReadBox(ref data, out var type, out var box) || box.IsEmpty) return false;
            var body = new AvifBox(contents.Length - data.Length - box.Length, box.Length);
            if (type.SequenceEqual("ipco"u8) && containerBox.IsEmpty) containerBox = body;
            else if (type.SequenceEqual("ipma"u8) && associationsBox.IsEmpty) associationsBox = body;
            else return false;
        }
        var container = containerBox.Slice(contents);
        var associations = associationsBox.Slice(contents);
        // Keep property bodies as offsets into the bounded property container.
        var properties = new (AvifBox Box, AvifProperty Kind)[MaxAvifProperties];
        var rest = container;
        var count = 0;
        while (!rest.IsEmpty)
        {
            if (count == MaxAvifProperties || !ReadBox(ref rest, out var type, out var box)
                || !ReadProperty(type, box, out var kind))
            {
                return false;
            }
            properties[count++] = (new AvifBox(container.Length - rest.Length - box.Length, box.Length), kind);
        }
        if (count == 0 || associations.Length < 4 || associations[0] > 1 || associations[1] != 0
            || associations[2] != 0 || associations[3] > 1)
        {
            return false;
        }
        var version = associations[0];
        var wide = associations[3] == 1;
        associations = associations[4..];
        if (!ReadNumber(ref associations, 4, out var entries) || entries != 1
            || !ReadNumber(ref associations, version == 0 ? 2 : 4, out var id) || id != primary
            || !ReadNumber(ref associations, 1, out var associationCount) || associationCount != (ulong)count)
        {
            return false;
        }
        uint indexes = 0;
        var kinds = AvifProperty.None;
        for (ulong i = 0; i < associationCount; i++)
        {
            if (!ReadNumber(ref associations, wide ? 2 : 1, out var association)) return false;
            var index = (int)(association & (wide ? 0x7fffu : 0x7fu));
            if (index == 0 || index > count) return false;
            var bit = 1u << (index - 1);
            var property = properties[index - 1];
            if ((indexes & bit) != 0 || (kinds & property.Kind) != 0) return false;
            indexes |= bit;
            kinds |= property.Kind;
            var box = property.Box.Slice(container);
            if (property.Kind == AvifProperty.SpatialExtents)
            {
                image = image with { Width = ReadUInt32BigEndian(box[4..]), Height = ReadUInt32BigEndian(box[8..]) };
            }
            else if (property.Kind == AvifProperty.Av1Configuration)
            {
                image = image with { Profile = box[1] >> 5, Level = box[1] & 31, Tier = box[2] >> 7 };
            }
        }
        return associations.IsEmpty && (kinds & AvifProperty.Required) == AvifProperty.Required
            && SocialImageLimits.HasValidDimensions(image.Width, image.Height);
    }

    private static bool ReadProperty(ReadOnlySpan<byte> type, ReadOnlySpan<byte> box, out AvifProperty kind)
    {
        kind = AvifProperty.None;
        if (type.SequenceEqual("ispe"u8))
        {
            kind = AvifProperty.SpatialExtents;
            return box.Length == 12 && ReadUInt32BigEndian(box) == 0;
        }
        if (type.SequenceEqual("av1C"u8))
        {
            kind = AvifProperty.Av1Configuration;
            return box.Length == 4 && box[0] == 0x81 && (box[1] >> 5) <= 2
                && (box[1] & 31) <= 23 && box[3] == 0;
        }
        if (type.SequenceEqual("pixi"u8))
        {
            kind = AvifProperty.PixelInformation;
            return box.Length >= 6 && ReadUInt32BigEndian(box) == 0 && box[4] is 1 or 3
                && box.Length == 5 + box[4] && !box[5..].ContainsAnyExcept((ReadOnlySpan<byte>)[8, 10, 12]);
        }
        if (type.SequenceEqual("colr"u8))
        {
            kind = AvifProperty.ColourInformation;
            return box.Length == 11 && box.StartsWith("nclx"u8) && (box[10] & 0x7f) == 0;
        }
        if (type.SequenceEqual("irot"u8))
        {
            kind = AvifProperty.Rotation;
            return box.Length == 1 && (box[0] & 0xfc) == 0;
        }
        if (type.SequenceEqual("imir"u8))
        {
            kind = AvifProperty.Mirror;
            return box.Length == 1 && (box[0] & 0xfe) == 0;
        }
        if (type.SequenceEqual("clli"u8))
        {
            kind = AvifProperty.ContentLightLevel;
            return box.Length == 4;
        }
        if (type.SequenceEqual("pasp"u8))
        {
            kind = AvifProperty.PixelAspectRatio;
            return box.Length == 8 && ReadUInt32BigEndian(box) != 0
                && ReadUInt32BigEndian(box) == ReadUInt32BigEndian(box[4..]);
        }
        return false;
    }

    private static bool IsAv1Still(ReadOnlySpan<byte> data, AvifProperties image)
    {
        var sequence = false;
        var frame = false;
        var delimiter = false;
        var reduced = false;
        while (!data.IsEmpty)
        {
            var header = data[0];
            data = data[1..];
            // Require a size field and reject extensions and reserved bits.
            if ((header & 0x87) != 2 || !ReadObuLength(ref data, out var size) || size > (ulong)data.Length)
            {
                return false;
            }
            var obu = data[..(int)size];
            data = data[(int)size..];
            switch ((header >> 3) & 15)
            {
                case 1:
                    if (sequence || frame || !ReadSequenceHeader(obu, image, out reduced)) return false;
                    sequence = true;
                    break;
                case 2:
                    if (delimiter || sequence || !obu.IsEmpty) return false;
                    delimiter = true;
                    break;
                case 6:
                    // A non-reduced header must show a key frame directly.
                    if (!sequence || frame || obu.Length < 2 || (!reduced && (obu[0] & 0xf0) != 0x10))
                    {
                        return false;
                    }
                    frame = true;
                    break;
                default:
                    return false;
            }
        }
        return sequence && frame;
    }

    private static bool ReadSequenceHeader(ReadOnlySpan<byte> data, AvifProperties image, out bool reduced)
    {
        reduced = false;
        if (data.Length is < 2 or > 1024) return false;
        var bits = new AvifBits(data);
        if (!bits.Read(3, out var profile) || profile != image.Profile || !bits.Read(1, out var still)
            || !bits.Read(1, out var reducedFlag) || (reducedFlag != 0 && still == 0))
        {
            return false;
        }
        reduced = reducedFlag != 0;
        if (!reduced)
        {
            // Timing, decoder model, multiple operating points and display delay are unsupported.
            if (!bits.Read(1, out var timing) || timing != 0 || !bits.Read(1, out var delay) || delay != 0
                || !bits.Read(5, out var count) || count != 0 || !bits.Read(12, out var id) || id != 0)
            {
                return false;
            }
        }
        if (!bits.Read(5, out var level) || level != image.Level) return false;
        var tier = 0;
        if (!reduced && level > 7 && !bits.Read(1, out tier)) return false;
        return tier == image.Tier && bits.Read(4, out var widthBits) && bits.Read(4, out var heightBits)
            && bits.Read(widthBits + 1, out var width) && bits.Read(heightBits + 1, out var height)
            && (uint)(width + 1) == image.Width && (uint)(height + 1) == image.Height && bits.Remaining >= 8;
    }

    private ref struct AvifBits(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _offset;
        internal readonly int Remaining => _data.Length * 8 - _offset;

        internal bool Read(int count, out int value)
        {
            value = 0;
            if (count > Remaining) return false;
            for (var i = 0; i < count; i++, _offset++)
            {
                value = (value << 1) | ((_data[_offset / 8] >> (7 - _offset % 8)) & 1);
            }
            return true;
        }
    }

    private static bool ReadObuLength(ref ReadOnlySpan<byte> data, out ulong size)
    {
        size = 0;
        for (var i = 0; i < 8 && !data.IsEmpty; i++)
        {
            var value = data[0];
            data = data[1..];
            size |= (ulong)(value & 0x7f) << (7 * i);
            if ((value & 0x80) == 0) return true;
        }
        return false;
    }

    private static bool ReadFullBox(ref ReadOnlySpan<byte> data, byte maxVersion, int flags, out byte version)
    {
        version = 0;
        if (data.Length < 4 || data[0] > maxVersion || (ReadUInt32BigEndian(data) & 0xffffff) != flags)
        {
            return false;
        }
        version = data[0];
        data = data[4..];
        return true;
    }

    private static bool ReadNumber(ref ReadOnlySpan<byte> data, int size, out ulong value)
    {
        value = 0;
        if (size > data.Length) return false;
        for (var i = 0; i < size; i++) value = (value << 8) | data[i];
        data = data[size..];
        return true;
    }

    private static bool ReadBox(ref ReadOnlySpan<byte> data, out ReadOnlySpan<byte> type,
        out ReadOnlySpan<byte> box, bool allowToEnd = false)
    {
        type = box = default;
        if (data.Length < 8) return false;
        ulong size = ReadUInt32BigEndian(data);
        var header = 8;
        if (size == 1)
        {
            if (data.Length < 16) return false;
            size = ReadUInt64BigEndian(data[8..]);
            header = 16;
        }
        else if (size == 0 && allowToEnd)
        {
            size = (ulong)data.Length;
        }
        if (size < (ulong)header || size > (ulong)data.Length) return false;
        type = data.Slice(4, 4);
        box = data.Slice(header, (int)size - header);
        data = data[(int)size..];
        return true;
    }
}
