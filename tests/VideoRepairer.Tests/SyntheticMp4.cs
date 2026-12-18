using System.Buffers.Binary;
using System.Text;
using VideoRepairer.Core;
using VideoRepairer.Core.Mp4;

namespace VideoRepairer.Tests;

/// <summary>
/// Builds a small, structurally valid MP4 (H.264 + AAC sample entries, real sample tables) whose
/// frame payloads are random bytes behind realistic NAL/AAC headers. It records where every NAL and
/// audio frame was placed, so tests can compare recovery results against ground truth.
/// </summary>
internal sealed class SyntheticMp4
{
    public static readonly byte[] Sps = [0x67, 0x64, 0x00, 0x1F, 0xAC, 0xD9, 0x40, 0x50, 0x05, 0xBB];
    public static readonly byte[] Pps = [0x68, 0xEB, 0xE3, 0xCB, 0x22, 0xC0];

    public required byte[] Bytes { get; init; }
    public required int MoovOffset { get; init; }
    public required int MdatPayloadOffset { get; init; }
    public required List<NalEntry> Nals { get; init; }
    public required List<ByteRange> AudioFrames { get; init; }
    public required List<ByteRange> AudioChunks { get; init; }
    public required int FrameCount { get; init; }

    /// <summary>The file as an interrupted recording would leave it: everything before the index.</summary>
    public byte[] WithoutMoov() => Bytes[..MoovOffset];

    public static SyntheticMp4 Build(int frames, int seed, bool withAudio = true, bool inBandParameterSets = false)
    {
        var random = new Random(seed);
        var file = new MemoryStream();
        file.Write(Box("ftyp", "isom"u8.ToArray(), U32(0x200), "isomiso2avc1mp41"u8.ToArray()));

        long mdatStart = file.Position;
        file.Write(new byte[8]); // patched below

        var nals = new List<NalEntry>();
        var audioFrames = new List<ByteRange>();
        var audioChunks = new List<ByteRange>();
        var videoSampleSizes = new List<uint>();
        var videoChunkOffsets = new List<uint>();
        var audioSampleSizes = new List<uint>();
        var audioChunkOffsets = new List<uint>();
        var audioSamplesPerChunk = new List<uint>();

        void WriteNal(byte[] nal)
        {
            file.Write(U32((uint)nal.Length));
            nals.Add(new NalEntry(file.Position, nal.Length, (byte)(nal[0] & 0x1F)));
            file.Write(nal);
        }

        byte[] Payload(int min, int max, params byte[] head)
        {
            var data = new byte[random.Next(min, max)];
            random.NextBytes(data);
            head.CopyTo(data, 0);
            return data;
        }

        for (int i = 0; i < frames; i++)
        {
            long sampleStart = file.Position;
            videoChunkOffsets.Add((uint)sampleStart);
            if (i % 10 == 0)
            {
                if (inBandParameterSets)
                {
                    WriteNal(Sps);
                    WriteNal(Pps);
                }
                WriteNal(Payload(24, 48, 0x06, 0x05));             // SEI
                WriteNal(Payload(900, 1500, 0x65, 0x88, 0x84));    // IDR slice, first_mb = 0
            }
            else
            {
                WriteNal(Payload(300, 700, 0x41, 0x9A));           // P slice, first_mb = 0
            }
            videoSampleSizes.Add((uint)(file.Position - sampleStart));

            if (!withAudio) continue;
            long chunkStart = file.Position;
            audioChunkOffsets.Add((uint)chunkStart);
            uint inChunk = (uint)(1 + i % 2);
            audioSamplesPerChunk.Add(inChunk);
            for (int a = 0; a < inChunk; a++)
            {
                var frame = Payload(150, 250, 0x21, (byte)(0x1A + random.Next(2)));
                // Random bodies would sometimes contain a frame-start pattern by chance, which makes the
                // boundaries genuinely ambiguous. Keep the ground truth unambiguous.
                for (int b = 2; b < frame.Length; b++)
                {
                    if (frame[b] == 0x21) frame[b] = 0x20;
                }
                audioFrames.Add(new ByteRange(file.Position, file.Position + frame.Length));
                audioSampleSizes.Add((uint)frame.Length);
                file.Write(frame);
            }
            audioChunks.Add(new ByteRange(chunkStart, file.Position));
        }

        long mdatEnd = file.Position;
        file.Position = mdatStart;
        file.Write(U32((uint)(mdatEnd - mdatStart)));
        file.Write("mdat"u8);
        file.Position = mdatEnd;

        var videoStsc = Concat(U32(0), U32(1), U32(1), U32(1), U32(1));
        var traks = new List<byte[]>
        {
            Trak("vide", 30000, VideoSampleEntry(), Stts((uint)frames, 1001), videoStsc, videoSampleSizes, videoChunkOffsets),
        };
        if (withAudio)
        {
            var stsc = new List<byte[]> { U32(0), U32((uint)audioSamplesPerChunk.Count) };
            for (int c = 0; c < audioSamplesPerChunk.Count; c++)
                stsc.AddRange([U32((uint)c + 1), U32(audioSamplesPerChunk[c]), U32(1)]);
            traks.Add(Trak("soun", 48000, AudioSampleEntry(), Stts((uint)audioSampleSizes.Count, 1024),
                Concat([.. stsc]), audioSampleSizes, audioChunkOffsets));
        }
        file.Write(Box("moov", [Box("mvhd", new byte[100]), .. traks]));

        return new SyntheticMp4
        {
            Bytes = file.ToArray(),
            MoovOffset = (int)mdatEnd,
            MdatPayloadOffset = (int)mdatStart + 8,
            Nals = nals,
            AudioFrames = audioFrames,
            AudioChunks = audioChunks,
            FrameCount = frames,
        };
    }

    private static byte[] Trak(string handler, uint timescale, byte[] sampleEntry, byte[] stts, byte[] stsc, List<uint> sizes, List<uint> chunkOffsets)
    {
        var mdhd = Box("mdhd", U32(0), U32(0), U32(0), U32(timescale), U32(0), U32(0));
        var hdlr = Box("hdlr", U32(0), U32(0), Encoding.ASCII.GetBytes(handler), new byte[12], [0]);
        var stsd = Box("stsd", U32(0), U32(1), sampleEntry);
        var stsz = Box("stsz", [U32(0), U32(0), U32((uint)sizes.Count), .. sizes.Select(U32)]);
        var stco = Box("stco", [U32(0), U32((uint)chunkOffsets.Count), .. chunkOffsets.Select(U32)]);
        var stbl = Box("stbl", stsd, Box("stts", stts), Box("stsc", stsc), stsz, stco);
        return Box("trak", Box("tkhd", new byte[84]), Box("mdia", mdhd, hdlr, Box("minf", stbl)));
    }

    private static byte[] Stts(uint count, uint delta) => Concat(U32(0), U32(1), U32(count), U32(delta));

    private static byte[] VideoSampleEntry()
    {
        var avcC = Box("avcC",
            [0x01, 0x64, 0x00, 0x1F, 0xFF, 0xE1], U16((ushort)Sps.Length), Sps,
            [0x01], U16((ushort)Pps.Length), Pps);
        return Box("avc1", new byte[6], U16(1), new byte[70], avcC);
    }

    private static byte[] AudioSampleEntry()
    {
        byte[] esds = Box("esds", U32(0),
            [0x03, 25, 0x00, 0x01, 0x00],
            [0x04, 17, 0x40, 0x15, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
            [0x05, 2, 0x11, 0x90],             // AAC-LC, 48 kHz, stereo
            [0x06, 1, 0x02]);
        return Box("mp4a", new byte[6], U16(1), new byte[8], U16(2), U16(16), U32(0), U32(48000u << 16), esds);
    }

    public static byte[] Box(string type, params byte[][] parts)
    {
        var body = Concat(parts);
        return Concat(U32((uint)body.Length + 8), Encoding.ASCII.GetBytes(type), body);
    }

    public static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        int at = 0;
        foreach (var p in parts)
        {
            p.CopyTo(result, at);
            at += p.Length;
        }
        return result;
    }

    public static byte[] U32(uint value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        return b;
    }

    public static byte[] U16(ushort value)
    {
        var b = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, value);
        return b;
    }
}

internal sealed class TempDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("videorepairer-tests-").FullName;

    public string File(string name, byte[] content)
    {
        string path = System.IO.Path.Combine(Path, name);
        System.IO.File.WriteAllBytes(path, content);
        return path;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
    }
}
