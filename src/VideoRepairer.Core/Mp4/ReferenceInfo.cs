using System.Buffers.Binary;
using System.Text;

namespace VideoRepairer.Core.Mp4;

public enum AudioKind
{
    Aac,
    Pcm,
    Unsupported,
}

/// <summary>What AAC frames from this device look like, used to find frame boundaries without an index.</summary>
public sealed record AacModel(
    IReadOnlySet<ushort> Prefixes,
    IReadOnlySet<byte> LeadBytes,
    int MinSize,
    int MaxSize,
    double MeanSize,
    bool EndMarkerReliable = false,
    int FixedFrameSize = 0);

public sealed record AudioInfo(
    AudioKind Kind,
    string Format,
    int SampleRate,
    int Channels,
    int AacObjectType = 0,
    int AacFrequencyIndex = 0,
    int AacChannelConfig = 0,
    AacModel? Aac = null,
    string? PcmFfmpegFormat = null,
    int PcmBlockAlign = 0);

/// <summary>
/// Codec parameters and stream statistics read from a healthy file recorded by the same device
/// with the same settings as the broken one.
/// </summary>
public sealed class ReferenceInfo
{
    public required VideoCodec Codec { get; init; }
    public required int NalLengthSize { get; init; }
    /// <summary>VPS/SPS/PPS NAL units, without start codes or length prefixes.</summary>
    public required IReadOnlyList<byte[]> ParameterSets { get; init; }
    public required uint Timescale { get; init; }
    public required uint FrameDuration { get; init; }
    public required int MaxVideoSampleSize { get; init; }
    public required IReadOnlySet<byte> NalLeadBytes { get; init; }
    public required IReadOnlyList<int> GapSizes { get; init; }
    public AudioInfo? Audio { get; init; }
    /// <summary>The reference stores frames out of display order (it has a ctts table), so the device uses B-frames.</summary>
    public bool HasReorderedFrames { get; init; }

    /// <summary>Frame rate as an ffmpeg rational, or null if the reference has no usable timing.</summary>
    public string? FrameRate => Timescale > 0 && FrameDuration > 0 ? $"{Timescale}/{FrameDuration}" : null;

    private const int SamplesToInspect = 3000;

    public static ReferenceInfo Load(string path)
    {
        using var fs = File.OpenRead(path);
        return Load(fs);
    }

    public static ReferenceInfo Load(Stream stream)
    {
        var structure = Mp4Structure.Read(stream);
        if (!structure.MoovUsable)
            throw new InvalidDataException("The reference file has no usable index (moov). It must be a healthy, playable MP4/MOV.");

        VideoTrack? video = null;
        AudioInfo? audio = null;
        bool reordered = false;
        var videoChunks = new List<ByteRange>();
        var foundFormats = new List<string>();

        foreach (var trak in structure.Moov!.Children.Where(b => b.Type == "trak"))
        {
            var mdia = trak.Child("mdia");
            var stbl = mdia?.Find("minf", "stbl");
            if (mdia?.Child("hdlr") is not { } hdlr || mdia.Child("mdhd") is not { } mdhd ||
                stbl?.Child("stsd") is not { } stsdBox)
                continue;

            var hdlrData = BoxReader.ReadPayload(stream, hdlr);
            if (hdlrData.Length < 12) continue;
            string handler = Encoding.ASCII.GetString(hdlrData, 8, 4);

            var stsd = BoxReader.ReadPayload(stream, stsdBox);
            if (stsd.Length < 16) continue;
            var entry = stsd.AsSpan(8);
            string format = Encoding.Latin1.GetString(entry.Slice(4, 4));
            foundFormats.Add(format);

            var tables = SampleTables.Read(stream, stbl!);
            if (tables is null) continue;

            if (handler == "vide" && video is null)
            {
                video = VideoTrack.TryRead(stream, entry, mdhd, stbl!, tables);
                if (video is not null)
                {
                    videoChunks.AddRange(tables.Chunks());
                    reordered = stbl!.Child("ctts") is not null;
                }
            }
            else if (handler == "soun" && audio is null)
            {
                audio = ReadAudio(stream, entry, format, tables);
            }
        }

        if (video is null)
        {
            string found = foundFormats.Count > 0 ? string.Join(", ", foundFormats) : "none";
            throw new InvalidDataException($"The reference file has no H.264/H.265 video track (track formats found: {found}).");
        }

        return new ReferenceInfo
        {
            Codec = video.Codec,
            NalLengthSize = video.NalLengthSize,
            ParameterSets = video.ParameterSets,
            Timescale = video.Timescale,
            FrameDuration = video.FrameDuration,
            MaxVideoSampleSize = video.MaxSampleSize,
            NalLeadBytes = video.NalLeadBytes,
            GapSizes = CommonGaps(videoChunks),
            Audio = audio,
            HasReorderedFrames = reordered,
        };
    }

    /// <summary>The most frequent sizes of non-video data sitting between consecutive video chunks.</summary>
    private static List<int> CommonGaps(List<ByteRange> videoChunks)
    {
        videoChunks.Sort((a, b) => a.Start.CompareTo(b.Start));
        var counts = new Dictionary<int, int>();
        for (int i = 1; i < videoChunks.Count; i++)
        {
            long gap = videoChunks[i].Start - videoChunks[i - 1].End;
            if (gap is > 0 and < int.MaxValue)
                counts[(int)gap] = counts.GetValueOrDefault((int)gap) + 1;
        }
        return counts.OrderByDescending(kv => kv.Value).Take(12).Select(kv => kv.Key).ToList();
    }

    private static AudioInfo ReadAudio(Stream stream, ReadOnlySpan<byte> entry, string format, SampleTables tables)
    {
        if (entry.Length < 36) return new AudioInfo(AudioKind.Unsupported, format, 0, 0);

        int version = BinaryPrimitives.ReadUInt16BigEndian(entry[16..]);
        int channels = BinaryPrimitives.ReadUInt16BigEndian(entry[24..]);
        int bits = BinaryPrimitives.ReadUInt16BigEndian(entry[26..]);
        int sampleRate = BinaryPrimitives.ReadUInt16BigEndian(entry[32..]);
        uint lpcmFlags = 0;
        if (version == 2 && entry.Length >= 72)
        {
            sampleRate = (int)BinaryPrimitives.ReadDoubleBigEndian(entry[40..]);
            channels = (int)BinaryPrimitives.ReadUInt32BigEndian(entry[48..]);
            bits = (int)BinaryPrimitives.ReadUInt32BigEndian(entry[56..]);
            lpcmFlags = BinaryPrimitives.ReadUInt32BigEndian(entry[60..]);
        }

        if (format == "mp4a")
        {
            var asc = FindAudioSpecificConfig(entry);
            if (asc is not null && TryParseAsc(asc, out int objectType, out int freqIndex, out int channelConfig))
            {
                var model = BuildAacModel(stream, tables);
                if (model is not null)
                {
                    return new AudioInfo(AudioKind.Aac, format, AacSampleRates[freqIndex],
                        channelConfig, objectType, freqIndex, channelConfig, model);
                }
            }
            return new AudioInfo(AudioKind.Unsupported, format, sampleRate, channels);
        }

        bool littleEndianHint = FindBox(entry, "enda") is { Length: >= 2 } enda && enda[1] == 1;
        string? pcm = format switch
        {
            "sowt" => bits == 8 ? "s8" : "s16le",
            "twos" => bits == 8 ? "s8" : "s16be",
            "raw " => "u8",
            "in24" => littleEndianHint ? "s24le" : "s24be",
            "in32" => littleEndianHint ? "s32le" : "s32be",
            "fl32" => littleEndianHint ? "f32le" : "f32be",
            "fl64" => littleEndianHint ? "f64le" : "f64be",
            "lpcm" when version == 2 => LpcmFormat(bits, lpcmFlags),
            _ => null,
        };
        if (pcm is null || channels <= 0 || sampleRate <= 0)
            return new AudioInfo(AudioKind.Unsupported, format, sampleRate, channels);

        int bytesPerSample = pcm switch
        {
            "s8" or "u8" => 1,
            "s16le" or "s16be" => 2,
            "s24le" or "s24be" => 3,
            "f64le" or "f64be" => 8,
            _ => 4,
        };
        return new AudioInfo(AudioKind.Pcm, format, sampleRate, channels,
            PcmFfmpegFormat: pcm, PcmBlockAlign: bytesPerSample * channels);
    }

    private static string? LpcmFormat(int bits, uint flags)
    {
        bool isFloat = (flags & 1) != 0;
        string endian = (flags & 2) != 0 ? "be" : "le";
        return (isFloat, bits) switch
        {
            (true, 32) => "f32" + endian,
            (true, 64) => "f64" + endian,
            (false, 8) => (flags & 4) != 0 ? "s8" : "u8",
            (false, 16) => "s16" + endian,
            (false, 24) => "s24" + endian,
            (false, 32) => "s32" + endian,
            _ => null,
        };
    }

    private static AacModel? BuildAacModel(Stream stream, SampleTables tables)
    {
        var prefixes = new HashSet<ushort>();
        var leads = new HashSet<byte>();
        int min = int.MaxValue, max = 0, count = 0;
        long total = 0;
        int inspected = 0, withEndMarker = 0;
        var sizeCounts = new Dictionary<int, int>();
        Span<byte> two = stackalloc byte[2];

        foreach (var (offset, size) in tables.Samples())
        {
            if (size < 4) continue;
            min = Math.Min(min, size);
            max = Math.Max(max, size);
            total += size;
            sizeCounts[size] = sizeCounts.GetValueOrDefault(size) + 1;
            count++;
            if (count <= SamplesToInspect)
            {
                stream.Position = offset;
                if (stream.ReadAtLeast(two, 2, throwOnEndOfStream: false) < 2) break;
                prefixes.Add(BinaryPrimitives.ReadUInt16BigEndian(two));
                leads.Add(two[0]);

                stream.Position = offset + size - 2;
                if (stream.ReadAtLeast(two, 2, throwOnEndOfStream: false) < 2) break;
                inspected++;
                if (AudioFrameSplitter.EndsWithEndMarker(two)) withEndMarker++;
            }
        }
        if (count == 0) return null;
        bool endMarkerReliable = inspected >= 20 && withEndMarker >= inspected * 0.98;
        // Constant-bitrate encoders pad every frame to the same size, which makes splitting exact.
        var commonest = sizeCounts.MaxBy(kv => kv.Value);
        int fixedSize = commonest.Value >= count * 0.9 ? commonest.Key : 0;
        return new AacModel(prefixes, leads, min, max, (double)total / count, endMarkerReliable, fixedSize);
    }

    internal static readonly int[] AacSampleRates =
        [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    /// <summary>Digs the AudioSpecificConfig out of the esds descriptor chain inside an mp4a sample entry.</summary>
    private static byte[]? FindAudioSpecificConfig(ReadOnlySpan<byte> entry)
    {
        if (FindBox(entry, "esds") is not { Length: > 4 } esds) return null;
        var d = esds[4..]; // skip version and flags
        int pos = 0;

        if (!ReadDescriptorHeader(d, ref pos, out int tag, out _) || tag != 0x03) return null;
        if (pos + 3 > d.Length) return null;
        byte esFlags = d[pos + 2];
        pos += 3;
        if ((esFlags & 0x80) != 0) pos += 2;
        if ((esFlags & 0x40) != 0 && pos < d.Length) pos += 1 + d[pos];
        if ((esFlags & 0x20) != 0) pos += 2;

        if (!ReadDescriptorHeader(d, ref pos, out tag, out _) || tag != 0x04) return null;
        if (pos + 13 > d.Length) return null;
        byte objectTypeIndication = d[pos];
        if (objectTypeIndication is not (0x40 or 0x66 or 0x67 or 0x68)) return null; // not AAC
        pos += 13;

        if (!ReadDescriptorHeader(d, ref pos, out tag, out int length) || tag != 0x05) return null;
        if (length < 2 || pos + length > d.Length) return null;
        return d.Slice(pos, length).ToArray();
    }

    private static bool ReadDescriptorHeader(ReadOnlySpan<byte> d, ref int pos, out int tag, out int length)
    {
        tag = 0;
        length = 0;
        if (pos >= d.Length) return false;
        tag = d[pos++];
        for (int i = 0; i < 4; i++)
        {
            if (pos >= d.Length) return false;
            byte b = d[pos++];
            length = (length << 7) | (b & 0x7F);
            if ((b & 0x80) == 0) return true;
        }
        return true;
    }

    private static bool TryParseAsc(ReadOnlySpan<byte> asc, out int objectType, out int freqIndex, out int channelConfig)
    {
        objectType = asc[0] >> 3;
        freqIndex = ((asc[0] & 7) << 1) | (asc[1] >> 7);
        channelConfig = (asc[1] >> 3) & 0x0F;
        // SBR/PS signalled explicitly: the core stream is still AAC-LC at the base rate.
        if (objectType is 5 or 29) objectType = 2;
        return objectType is >= 1 and <= 4 && freqIndex < AacSampleRates.Length && channelConfig is >= 1 and <= 7;
    }

    /// <summary>Finds a child box by type anywhere inside a sample entry and returns its payload.</summary>
    internal static ReadOnlySpan<byte> FindBox(ReadOnlySpan<byte> data, string type)
    {
        Span<byte> needle = stackalloc byte[4];
        Encoding.ASCII.GetBytes(type, needle);
        int from = 8;
        while (from < data.Length)
        {
            int hit = data[from..].IndexOf(needle);
            if (hit < 0) break;
            int typeAt = from + hit;
            int boxAt = typeAt - 4;
            if (boxAt >= 0)
            {
                long size = BinaryPrimitives.ReadUInt32BigEndian(data[boxAt..]);
                if (size >= 8 && boxAt + size <= data.Length)
                    return data.Slice(boxAt + 8, (int)size - 8);
            }
            from = typeAt + 1;
        }
        return default;
    }

    private sealed record VideoTrack(
        VideoCodec Codec,
        int NalLengthSize,
        List<byte[]> ParameterSets,
        uint Timescale,
        uint FrameDuration,
        int MaxSampleSize,
        HashSet<byte> NalLeadBytes)
    {
        public static VideoTrack? TryRead(Stream stream, ReadOnlySpan<byte> entry, Mp4Box mdhd, Mp4Box stbl, SampleTables tables)
        {
            VideoCodec codec;
            int lengthSize;
            List<byte[]>? sets;
            if (FindBox(entry, "avcC") is { Length: > 6 } avcC)
            {
                codec = VideoCodec.H264;
                sets = ParseAvcC(avcC, out lengthSize);
            }
            else if (FindBox(entry, "hvcC") is { Length: > 23 } hvcC)
            {
                codec = VideoCodec.Hevc;
                sets = ParseHvcC(hvcC, out lengthSize);
            }
            else
            {
                return null;
            }
            if (sets is null || sets.Count == 0) return null;

            var mdhdData = BoxReader.ReadPayload(stream, mdhd);
            uint timescale = mdhdData.Length >= 24 && mdhdData[0] == 1
                ? BinaryPrimitives.ReadUInt32BigEndian(mdhdData.AsSpan(20))
                : mdhdData.Length >= 16 ? BinaryPrimitives.ReadUInt32BigEndian(mdhdData.AsSpan(12)) : 0;

            uint frameDuration = 0;
            if (stbl.Child("stts") is { } sttsBox)
            {
                var stts = BoxReader.ReadPayload(stream, sttsBox);
                var totals = new Dictionary<uint, long>();
                uint entries = stts.Length >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(stts.AsSpan(4)) : 0;
                for (int i = 0; i < entries && 16 + i * 8 <= stts.Length; i++)
                {
                    uint count = BinaryPrimitives.ReadUInt32BigEndian(stts.AsSpan(8 + i * 8));
                    uint delta = BinaryPrimitives.ReadUInt32BigEndian(stts.AsSpan(12 + i * 8));
                    totals[delta] = totals.GetValueOrDefault(delta) + count;
                }
                if (totals.Count > 0) frameDuration = totals.MaxBy(kv => kv.Value).Key;
            }

            // Learn which NAL header bytes this encoder emits, and how big its frames get.
            var leads = new HashSet<byte>();
            int maxSize = 0, inspected = 0;
            var lengthBytes = new byte[lengthSize + 1];
            foreach (var (offset, size) in tables.Samples())
            {
                maxSize = Math.Max(maxSize, size);
                if (inspected++ >= SamplesToInspect) continue;
                long p = offset, end = offset + size;
                while (p + lengthSize < end)
                {
                    stream.Position = p;
                    if (stream.ReadAtLeast(lengthBytes, lengthBytes.Length, throwOnEndOfStream: false) < lengthBytes.Length) break;
                    long nalLength = 0;
                    for (int i = 0; i < lengthSize; i++) nalLength = (nalLength << 8) | lengthBytes[i];
                    if (nalLength < 1 || p + lengthSize + nalLength > end) break;
                    leads.Add(lengthBytes[lengthSize]);
                    p += lengthSize + nalLength;
                }
            }
            foreach (var set in sets) leads.Add(set[0]);

            return new VideoTrack(codec, lengthSize, sets, timescale, frameDuration, maxSize, leads);
        }

        private static List<byte[]>? ParseAvcC(ReadOnlySpan<byte> d, out int lengthSize)
        {
            lengthSize = (d[4] & 3) + 1;
            var sets = new List<byte[]>();
            int pos = 5;
            int spsCount = d[pos++] & 0x1F;
            if (!ReadSets(d, ref pos, spsCount, sets)) return null;
            if (pos >= d.Length) return null;
            int ppsCount = d[pos++];
            return ReadSets(d, ref pos, ppsCount, sets) ? sets : null;
        }

        private static List<byte[]>? ParseHvcC(ReadOnlySpan<byte> d, out int lengthSize)
        {
            lengthSize = (d[21] & 3) + 1;
            var sets = new List<byte[]>();
            int arrays = d[22];
            int pos = 23;
            for (int a = 0; a < arrays; a++)
            {
                if (pos + 3 > d.Length) return null;
                int count = BinaryPrimitives.ReadUInt16BigEndian(d[(pos + 1)..]);
                pos += 3;
                if (!ReadSets(d, ref pos, count, sets)) return null;
            }
            return sets;
        }

        private static bool ReadSets(ReadOnlySpan<byte> d, ref int pos, int count, List<byte[]> sets)
        {
            for (int i = 0; i < count; i++)
            {
                if (pos + 2 > d.Length) return false;
                int length = BinaryPrimitives.ReadUInt16BigEndian(d[pos..]);
                pos += 2;
                if (length == 0 || pos + length > d.Length) return false;
                sets.Add(d.Slice(pos, length).ToArray());
                pos += length;
            }
            return true;
        }
    }
}

/// <summary>The stsz/stsc/stco tables of one track: where every sample and chunk sits in the file.</summary>
internal sealed class SampleTables
{
    private uint _uniformSize;
    private uint _sampleCount;
    private uint[] _sizes = [];
    private long[] _chunkOffsets = [];
    private (uint FirstChunk, uint SamplesPerChunk)[] _stsc = [];

    public static SampleTables? Read(Stream stream, Mp4Box stbl)
    {
        var stsz = stbl.Child("stsz");
        var stsc = stbl.Child("stsc");
        var stco = stbl.Child("stco");
        var co64 = stbl.Child("co64");
        if (stsz is null || stsc is null || (stco is null && co64 is null)) return null;

        var t = new SampleTables();

        var z = BoxReader.ReadPayload(stream, stsz);
        if (z.Length < 12) return null;
        t._uniformSize = BinaryPrimitives.ReadUInt32BigEndian(z.AsSpan(4));
        t._sampleCount = BinaryPrimitives.ReadUInt32BigEndian(z.AsSpan(8));
        if (t._uniformSize == 0)
        {
            long available = (z.Length - 12) / 4;
            t._sampleCount = (uint)Math.Min(t._sampleCount, available);
            t._sizes = new uint[t._sampleCount];
            for (int i = 0; i < t._sizes.Length; i++)
                t._sizes[i] = BinaryPrimitives.ReadUInt32BigEndian(z.AsSpan(12 + i * 4));
        }

        var c = BoxReader.ReadPayload(stream, stsc);
        if (c.Length < 8) return null;
        long runs = Math.Min(BinaryPrimitives.ReadUInt32BigEndian(c.AsSpan(4)), (c.Length - 8) / 12);
        t._stsc = new (uint, uint)[runs];
        for (int i = 0; i < runs; i++)
        {
            t._stsc[i] = (BinaryPrimitives.ReadUInt32BigEndian(c.AsSpan(8 + i * 12)),
                          BinaryPrimitives.ReadUInt32BigEndian(c.AsSpan(12 + i * 12)));
        }

        bool wide = stco is null;
        var o = BoxReader.ReadPayload(stream, (stco ?? co64)!);
        if (o.Length < 8) return null;
        int width = wide ? 8 : 4;
        long chunks = Math.Min(BinaryPrimitives.ReadUInt32BigEndian(o.AsSpan(4)), (o.Length - 8) / width);
        t._chunkOffsets = new long[chunks];
        for (int i = 0; i < chunks; i++)
        {
            t._chunkOffsets[i] = wide
                ? (long)BinaryPrimitives.ReadUInt64BigEndian(o.AsSpan(8 + i * 8))
                : BinaryPrimitives.ReadUInt32BigEndian(o.AsSpan(8 + i * 4));
        }
        return t;
    }

    private uint SizeOf(uint sampleIndex) => _uniformSize != 0 ? _uniformSize : _sizes[sampleIndex];

    private IEnumerable<(long Offset, uint FirstSample, uint SampleCount)> ChunkLayout()
    {
        uint sample = 0;
        int run = 0;
        for (int chunk = 0; chunk < _chunkOffsets.Length && sample < _sampleCount; chunk++)
        {
            while (run + 1 < _stsc.Length && _stsc[run + 1].FirstChunk <= chunk + 1) run++;
            uint perChunk = _stsc.Length > 0 ? _stsc[run].SamplesPerChunk : 0;
            if (perChunk == 0) yield break;
            uint count = Math.Min(perChunk, _sampleCount - sample);
            yield return (_chunkOffsets[chunk], sample, count);
            sample += count;
        }
    }

    public IEnumerable<ByteRange> Chunks()
    {
        foreach (var (offset, first, count) in ChunkLayout())
        {
            long size = 0;
            if (_uniformSize != 0) size = (long)_uniformSize * count;
            else for (uint i = 0; i < count; i++) size += _sizes[first + i];
            yield return new ByteRange(offset, offset + size);
        }
    }

    public IEnumerable<(long Offset, int Size)> Samples()
    {
        foreach (var (offset, first, count) in ChunkLayout())
        {
            long p = offset;
            for (uint i = 0; i < count; i++)
            {
                uint size = SizeOf(first + i);
                yield return (p, (int)Math.Min(size, int.MaxValue));
                p += size;
            }
        }
    }
}
