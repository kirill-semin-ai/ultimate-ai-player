using System.Buffers.Binary;
using System.Text;

namespace UltimateAiPlayer.Network;

// A narrow ISO BMFF contract for author-published, muxed AVC/AAC fragments.
// Validate only complete hashed segments before any bytes are sent to mpv.
internal static class PublisherMp4
{
    internal sealed record Track(bool Video, uint SampleDuration, uint SampleSize, uint SampleFlags);
    internal readonly record struct DecodeRange(ulong Start, ulong End);
    internal sealed record FragmentTiming(uint Sequence, IReadOnlyDictionary<uint, DecodeRange> Times);
    private readonly record struct Box(string Type, int Offset, int Data, int End)
    {
        public ReadOnlySpan<byte> Payload(ReadOnlySpan<byte> bytes) => bytes[Data..End];
    }
    private readonly record struct DataRange(long Start, long End, ulong Duration);

    internal static IReadOnlyDictionary<uint, Track> ValidateInitialization(ReadOnlySpan<byte> init)
    {
        var top = Boxes(init, 0, init.Length);
        RequireTypes(top, "ftyp", "moov");
        Require(One(top, "ftyp").Offset == 0 && One(top, "ftyp").Payload(init).Length >= 8);
        var movie = Children(init, One(top, "moov"));
        RequireTypes(movie, "mvhd", "trak", "mvex", "udta");
        _ = One(movie, "mvhd");
        foreach (var metadata in movie.Where(box => box.Type == "udta"))
            ValidateMetadata(init, metadata);

        var tracks = new Dictionary<uint, bool>();
        foreach (var track in movie.Where(box => box.Type == "trak"))
        {
            var (id, video) = ValidateTrack(init, track);
            Require(tracks.TryAdd(id, video));
        }
        Require(tracks.Count == 2 && tracks.Values.Count(video => video) == 1);
        var extension = Children(init, One(movie, "mvex"));
        RequireTypes(extension, "mehd", "trex");
        var definitions = new Dictionary<uint, Track>();
        foreach (var box in extension.Where(box => box.Type == "trex"))
        {
            var data = box.Payload(init);
            Require(data.Length == 24 && U32(data, 0) == 0 && U32(data, 8) == 1);
            var id = U32(data, 4);
            Require(tracks.TryGetValue(id, out var video) &&
                definitions.TryAdd(id, new Track(video, U32(data, 12), U32(data, 16), U32(data, 20))));
        }
        Require(definitions.Count == tracks.Count);
        return definitions;
    }

    private static (uint Id, bool Video) ValidateTrack(ReadOnlySpan<byte> init, Box track)
    {
        var header = Children(init, track);
        RequireTypes(header, "tkhd", "mdia", "edts");
        var trackHeader = One(header, "tkhd").Payload(init);
        Require(trackHeader.Length >= 24 && trackHeader[0] is 0 or 1);
        var id = U32(trackHeader, trackHeader[0] == 0 ? 12 : 20);
        Require(id != 0);
        foreach (var edit in header.Where(box => box.Type == "edts"))
        {
            var editBoxes = Children(init, edit);
            RequireTypes(editBoxes, "elst");
            ValidateEdits(One(editBoxes, "elst").Payload(init));
        }

        var media = Children(init, One(header, "mdia"));
        RequireTypes(media, "mdhd", "hdlr", "minf");
        _ = One(media, "mdhd");
        var handler = One(media, "hdlr").Payload(init);
        Require(handler.Length >= 12 && U32(handler, 0) == 0);
        var video = handler[8..12].SequenceEqual("vide"u8);
        Require(video || handler[8..12].SequenceEqual("soun"u8));

        var information = Children(init, One(media, "minf"));
        RequireTypes(information, video ? "vmhd" : "smhd", "dinf", "stbl");
        _ = One(information, video ? "vmhd" : "smhd");
        ValidateDataReferences(init, One(information, "dinf"));
        var tables = Children(init, One(information, "stbl"));
        RequireTypes(tables, "stsd", "stts", "stsc", "stsz", "stco", "co64", "ctts", "stss");
        foreach (var box in tables.Where(box => box.Type != "stsd"))
        {
            var table = box.Payload(init);
            var countAt = box.Type == "stsz" ? 8 : 4;
            Require(table.Length == countAt + 4 && U32(table, countAt) == 0);
        }

        var sampleDescriptions = One(tables, "stsd");
        Require(U32(sampleDescriptions.Payload(init), 0) == 0 && U32(sampleDescriptions.Payload(init), 4) == 1);
        var formats = Boxes(init, sampleDescriptions.Data + 8, sampleDescriptions.End);
        Require(formats.Count == 1 && formats[0].Type == (video ? "avc1" : "mp4a"));
        var format = formats[0];
        var sample = format.Payload(init);
        var fixedLength = video ? 78 : 28;
        Require(sample.Length >= fixedLength && U16(sample, 6) == 1 && (video || U16(sample, 8) == 0));
        var options = Boxes(init, format.Data + fixedLength, format.End);
        if (video)
        {
            Require(U16(sample, 24) is >= 16 and <= 4096 && U16(sample, 26) is >= 16 and <= 2160);
            RequireTypes(options, "avcC", "pasp", "colr", "btrt", "clap", "fiel");
            var config = One(options, "avcC").Payload(init);
            Require(config.Length >= 7 && config[0] == 1);
        }
        else
        {
            RequireTypes(options, "esds", "btrt");
            ValidateAudio(One(options, "esds").Payload(init));
        }
        return (id, video);
    }

    private static void ValidateEdits(ReadOnlySpan<byte> data)
    {
        var header = U32(data, 0);
        var count = U32(data, 4);
        Require(header is 0 or 0x01000000 && count is >= 1 and <= 4);
        var size = header == 0 ? 12 : 20;
        Require(data.Length == 8 + count * size);
        for (var offset = 8; offset < data.Length; offset += size)
        {
            var time = header == 0 ? unchecked((int)U32(data, offset + 4)) :
                BinaryPrimitives.ReadInt64BigEndian(data[(offset + 8)..]);
            Require(time >= -1 && U32(data, offset + size - 4) == 0x00010000);
        }
    }

    private static void ValidateDataReferences(ReadOnlySpan<byte> init, Box info)
    {
        var options = Children(init, info);
        RequireTypes(options, "dref");
        var references = One(options, "dref");
        var header = references.Payload(init);
        Require(U32(header, 0) == 0 && U32(header, 4) == 1);
        var locations = Boxes(init, references.Data + 8, references.End);
        Require(locations.Count == 1 && locations[0].Type == "url ");
        var location = locations[0].Payload(init);
        Require(location.Length == 4 && U32(location, 0) == 1);
    }

    private static void ValidateAudio(ReadOnlySpan<byte> data)
    {
        Require(U32(data, 0) == 0);
        var offset = 4;
        var elementary = Descriptor(data, ref offset, 3);
        Require(elementary.Length >= 3);
        var flags = elementary[2];
        Require((flags & 0x60) == 0); // External URL and start time dependencies are out of scope.
        offset = (flags & 0x80) == 0 ? 3 : 5;
        var decoder = Descriptor(elementary, ref offset, 4);
        Require(decoder.Length >= 13 && decoder[0] == 0x40 && decoder[1] >> 2 == 5);
        offset = 13;
        var spec = Descriptor(decoder, ref offset, 5);
        Require(spec.Length >= 2 && spec[0] >> 3 == 2); // AAC LC.
    }

    private static ReadOnlySpan<byte> Descriptor(ReadOnlySpan<byte> data, ref int cursor, byte expected)
    {
        Require(cursor < data.Length && data[cursor++] == expected);
        var length = 0;
        for (var i = 0; i < 4; i++)
        {
            Require(cursor < data.Length);
            var next = data[cursor++];
            length = (length << 7) | next & 0x7f;
            if ((next & 0x80) == 0)
            {
                Require(length <= data.Length - cursor);
                var value = data.Slice(cursor, length);
                cursor += length;
                return value;
            }
        }
        throw PublisherMseManifest.Invalid();
    }

    internal static FragmentTiming ValidateFragment(ReadOnlySpan<byte> fragment, IReadOnlyDictionary<uint, Track> tracks)
    {
        var top = Boxes(fragment, 0, fragment.Length);
        RequireTypes(top, "styp", "moof", "mdat");
        var movie = One(top, "moof");
        var data = One(top, "mdat");
        Require(movie.End == data.Offset && data.End == fragment.Length && top.Count <= 3);
        var children = Children(fragment, movie);
        RequireTypes(children, "mfhd", "traf");
        var sequence = One(children, "mfhd").Payload(fragment);
        Require(sequence.Length == 8 && U32(sequence, 0) == 0);

        var times = new Dictionary<uint, DecodeRange>();
        var ranges = new List<DataRange>();
        foreach (var track in children.Where(box => box.Type == "traf"))
        {
            var contents = Children(fragment, track);
            RequireTypes(contents, "tfhd", "tfdt", "trun");
            var header = One(contents, "tfhd").Payload(fragment);
            var headerFlags = U32(header, 0);
            Require((headerFlags & ~0x02003au) == 0 && (headerFlags & 0x020000) != 0);
            var id = U32(header, 4);
            if (!tracks.TryGetValue(id, out var metadata) || times.ContainsKey(id))
                throw PublisherMseManifest.Invalid();
            var offset = 8;
            if ((headerFlags & 2) != 0)
                Require(Take32(header, ref offset) == 1);
            var duration = (headerFlags & 8) != 0 ? Take32(header, ref offset) : metadata.SampleDuration;
            var size = (headerFlags & 0x10) != 0 ? Take32(header, ref offset) : metadata.SampleSize;
            var flags = (headerFlags & 0x20) != 0 ? Take32(header, ref offset) : metadata.SampleFlags;
            Require(offset == header.Length);
            var decodeTime = One(contents, "tfdt").Payload(fragment);
            var timeHeader = U32(decodeTime, 0);
            Require(timeHeader == 0 && decodeTime.Length == 8 || timeHeader == 0x01000000 && decodeTime.Length == 12);
            var start = timeHeader == 0 ? U32(decodeTime, 4) : BinaryPrimitives.ReadUInt64BigEndian(decodeTime[4..]);

            var runs = contents.Where(box => box.Type == "trun").ToArray();
            Require(runs.Length != 0);
            ulong length = 0;
            for (var index = 0; index < runs.Length; index++)
            {
                var run = ReadRun(runs[index].Payload(fragment), movie.Offset, duration, size, flags, metadata.Video && index == 0);
                Require(run.Start >= data.Data && run.End <= data.End);
                ranges.Add(run);
                length += run.Duration;
            }
            Require(ulong.MaxValue - start >= length);
            times.Add(id, new DecodeRange(start, start + length));
        }
        Require(times.Count == tracks.Count);
        long next = data.Data;
        foreach (var range in ranges.OrderBy(range => range.Start))
        {
            Require(next == range.Start && range.End > range.Start);
            next = range.End;
        }
        Require(next == data.End);
        return new FragmentTiming(U32(sequence, 4), times);
    }

    private static DataRange ReadRun(ReadOnlySpan<byte> data, int moof, uint defaultDuration, uint defaultSize,
        uint defaultFlags, bool requireSync)
    {
        var header = U32(data, 0);
        Require((header & ~0x01000f05u) == 0 && (header & 1) != 0 && (header & 0x404) != 0x404);
        var count = U32(data, 4);
        Require(count is > 0 and <= 100_000);
        var cursor = 8;
        var start = moof + (long)unchecked((int)Take32(data, ref cursor));
        var firstFlags = (header & 4) != 0 ? Take32(data, ref cursor) : defaultFlags;
        long length = 0;
        ulong time = 0;
        for (var sample = 0; sample < count; sample++)
        {
            var duration = (header & 0x100) != 0 ? Take32(data, ref cursor) : defaultDuration;
            var size = (header & 0x200) != 0 ? Take32(data, ref cursor) : defaultSize;
            var flags = (header & 0x400) != 0 ? Take32(data, ref cursor) : firstFlags;
            if ((header & 0x800) != 0)
                _ = Take32(data, ref cursor);
            Require(duration > 0 && size > 0 && (!requireSync || sample > 0 || (flags & 0x10000) == 0));
            length += size;
            time += duration;
        }
        Require(cursor == data.Length);
        return new(start, start + length, time);
    }

    private static void ValidateMetadata(ReadOnlySpan<byte> init, Box userData)
    {
        // FFmpeg writes a simple encoder tag even when metadata is stripped.
        // Admit only that exact structural shape, with a printable plain value.
        var wrapper = Children(init, userData);
        RequireTypes(wrapper, "meta");
        var meta = One(wrapper, "meta");
        Require(U32(meta.Payload(init), 0) == 0);
        var fields = Boxes(init, meta.Data + 4, meta.End);
        RequireTypes(fields, "hdlr", "ilst");
        var handler = One(fields, "hdlr").Payload(init);
        Require(handler.Length == 25 && U32(handler, 0) == 0 && handler[8..16].SequenceEqual("mdirappl"u8));
        var tags = Children(init, One(fields, "ilst"));
        RequireTypes(tags, "©too");
        var encoder = Children(init, One(tags, "©too"));
        RequireTypes(encoder, "data");
        var value = One(encoder, "data").Payload(init);
        Require(value.Length is > 8 and <= 256 && U32(value, 0) == 1 && U32(value, 4) == 0);
        foreach (var symbol in value[8..])
            Require(symbol is >= 32 and <= 126);
    }

    private static List<Box> Children(ReadOnlySpan<byte> data, Box box) =>
        Boxes(data, box.Data, box.End);

    private static List<Box> Boxes(ReadOnlySpan<byte> data, int start, int end)
    {
        Require(start >= 0 && end <= data.Length && start <= end);
        var result = new List<Box>();
        for (var offset = start; offset < end;)
        {
            Require(end - offset >= 8 && result.Count < 128);
            var length = U32(data, offset);
            Require(length >= 8 && length <= end - offset);
            var type = Encoding.Latin1.GetString(data.Slice(offset + 4, 4));
            if (type is "pssh" or "senc" or "saiz" or "saio" or "sinf" or "tenc" or "encv" or "enca" or "uuid" or "sgpd" or "sbgp")
                throw AdaptiveManifest.Protected();
            var next = offset + (int)length;
            result.Add(new(type, offset, offset + 8, next));
            offset = next;
        }
        return result;
    }

    private static void RequireTypes(IEnumerable<Box> boxes, params string[] names) =>
        Require(boxes.All(box => names.Contains(box.Type, StringComparer.Ordinal)));

    private static Box One(IEnumerable<Box> boxes, string name)
    {
        var matches = boxes.Where(box => box.Type == name).Take(2).ToArray();
        Require(matches.Length == 1);
        return matches[0];
    }

    private static uint Take32(ReadOnlySpan<byte> data, ref int cursor)
    {
        var value = U32(data, cursor);
        cursor += 4;
        return value;
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset)
    {
        Require(offset >= 0 && offset <= data.Length - 4);
        return BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
    }

    private static ushort U16(ReadOnlySpan<byte> data, int offset)
    {
        Require(offset >= 0 && offset <= data.Length - 2);
        return BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
    }

    private static void Require(bool valid)
    {
        if (!valid)
            throw PublisherMseManifest.Invalid();
    }
}
