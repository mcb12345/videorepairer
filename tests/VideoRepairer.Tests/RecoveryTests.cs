using System.Buffers.Binary;
using VideoRepairer.Core;
using VideoRepairer.Core.Mp4;
using VideoRepairer.Core.Repair;
using VideoRepairer.Core.Repair.Strategies;

namespace VideoRepairer.Tests;

public class ReferenceInfoTests
{
    [Fact]
    public void ReadsCodecParametersAndStatistics()
    {
        var mp4 = SyntheticMp4.Build(frames: 60, seed: 7);
        var info = ReferenceInfo.Load(new MemoryStream(mp4.Bytes));

        Assert.Equal(VideoCodec.H264, info.Codec);
        Assert.Equal(4, info.NalLengthSize);
        Assert.Equal([SyntheticMp4.Sps, SyntheticMp4.Pps], info.ParameterSets);
        Assert.Equal("30000/1001", info.FrameRate);
        Assert.Superset(new HashSet<byte> { 0x06, 0x65, 0x41 }, info.NalLeadBytes.ToHashSet());

        var audio = Assert.IsType<AudioInfo>(info.Audio);
        Assert.Equal(AudioKind.Aac, audio.Kind);
        Assert.Equal(48000, audio.SampleRate);
        Assert.Equal(2, audio.AacObjectType);
        Assert.Equal(2, audio.AacChannelConfig);
        Assert.Equal(new HashSet<ushort> { 0x211A, 0x211B }, audio.Aac!.Prefixes.ToHashSet());
        Assert.InRange(audio.Aac.MinSize, 150, 249);
        Assert.NotEmpty(info.GapSizes);
    }

    [Fact]
    public void RejectsFileWithoutIndex()
    {
        var broken = SyntheticMp4.Build(frames: 10, seed: 7).WithoutMoov();
        Assert.Throws<InvalidDataException>(() => ReferenceInfo.Load(new MemoryStream(broken)));
    }
}

public class MdatScannerTests
{
    private static ScanOptions OptionsFrom(ReferenceInfo r) =>
        new(r.Codec, r.NalLengthSize, 4 * 1024 * 1024, r.NalLeadBytes, r.Audio?.Aac?.LeadBytes, r.GapSizes);

    [Fact]
    public void FindsEveryNalAndAudioChunkUsingAReference()
    {
        var reference = ReferenceInfo.Load(new MemoryStream(SyntheticMp4.Build(frames: 60, seed: 7).Bytes));
        var broken = SyntheticMp4.Build(frames: 200, seed: 99);
        var data = broken.WithoutMoov();

        var scan = MdatScanner.Scan(new MemoryStream(data), new ByteRange(broken.MdatPayloadOffset, data.Length), OptionsFrom(reference));

        Assert.Equal(broken.Nals, scan.Nals);
        Assert.Equal(broken.AudioChunks, scan.OtherRegions);
        Assert.Equal(200, scan.Frames);
        Assert.Equal(20, scan.Keyframes);
    }

    [Fact]
    public void RecoversWholeFramesFromAFileCutMidFrame()
    {
        var reference = ReferenceInfo.Load(new MemoryStream(SyntheticMp4.Build(frames: 60, seed: 7).Bytes));
        var broken = SyntheticMp4.Build(frames: 200, seed: 99);
        var cutNal = broken.Nals[150];
        int cut = (int)cutNal.Offset + cutNal.Length / 2;

        var scan = MdatScanner.Scan(new MemoryStream(broken.Bytes[..cut]), new ByteRange(broken.MdatPayloadOffset, cut), OptionsFrom(reference));

        Assert.Equal(broken.Nals.Take(150), scan.Nals);
    }

    [Fact]
    public void SkipsJunkBeforeTheFirstFrame()
    {
        var reference = ReferenceInfo.Load(new MemoryStream(SyntheticMp4.Build(frames: 60, seed: 7).Bytes));
        var broken = SyntheticMp4.Build(frames: 50, seed: 99);
        var junk = new byte[5000];
        new Random(3).NextBytes(junk);
        var media = broken.Bytes[broken.MdatPayloadOffset..broken.MoovOffset];
        var data = SyntheticMp4.Concat(junk, media);

        var scan = MdatScanner.Scan(new MemoryStream(data), new ByteRange(0, data.Length), OptionsFrom(reference));

        long shift = junk.Length - broken.MdatPayloadOffset;
        Assert.Equal(broken.Nals.Select(n => n with { Offset = n.Offset + shift }), scan.Nals);
    }

    [Fact]
    public void WorksWithoutAReferenceOnVideoOnlyData()
    {
        var broken = SyntheticMp4.Build(frames: 100, seed: 5, withAudio: false, inBandParameterSets: true);
        var data = broken.WithoutMoov();

        var scan = MdatScanner.Scan(new MemoryStream(data), new ByteRange(broken.MdatPayloadOffset, data.Length), new ScanOptions(VideoCodec.H264));

        Assert.Equal(broken.Nals, scan.Nals);
        Assert.True(scan.HasParameterSets);
        Assert.Empty(scan.OtherRegions);
    }

    [Fact]
    public void RandomDataYieldsNoVideo()
    {
        var noise = new byte[2 * 1024 * 1024];
        new Random(11).NextBytes(noise);
        var reference = ReferenceInfo.Load(new MemoryStream(SyntheticMp4.Build(frames: 60, seed: 7).Bytes));

        var scan = MdatScanner.Scan(new MemoryStream(noise), new ByteRange(0, noise.Length), OptionsFrom(reference));

        Assert.Empty(scan.Nals);
    }
}

public class H26xNalTests
{
    [Theory]
    [InlineData(new byte[] { 0x65, 0x88, 0x84, 0x00, 0x10 }, 5, true, true)]   // IDR, first_mb 0
    [InlineData(new byte[] { 0x41, 0x9A, 0x00, 0x10, 0x20 }, 1, true, false)]  // P slice, first_mb 0
    [InlineData(new byte[] { 0x41, 0x4D, 0x40, 0x10, 0x20 }, 1, false, false)] // P slice, first_mb 1: continues a picture
    public void ParsesH264Slices(byte[] nal, int type, bool startsPicture, bool keyframe)
    {
        Assert.True(H26xNal.TryParse(VideoCodec.H264, nal, out var info));
        Assert.Equal(type, info.Type);
        Assert.Equal(startsPicture, info.IsFirstSlice);
        Assert.Equal(keyframe, info.IsKeyframe);
    }

    [Theory]
    [InlineData(new byte[] { 0x80, 0x88, 0x84, 0x00 })] // forbidden bit set
    [InlineData(new byte[] { 0x05, 0x88, 0x84, 0x00 })] // IDR with nal_ref_idc 0
    [InlineData(new byte[] { 0x22, 0x88, 0x84, 0x00 })] // data partitioning, not supported
    [InlineData(new byte[] { 0x7F, 0x00, 0x00, 0x00 })] // unspecified type
    public void RejectsNonNalBytesAsH264(byte[] data) =>
        Assert.False(H26xNal.TryParse(VideoCodec.H264, data, out _));

    [Fact]
    public void ParsesHevcHeaders()
    {
        Assert.True(H26xNal.TryParse(VideoCodec.Hevc, [0x26, 0x01, 0xAF, 0x00], out var idr)); // IDR_W_RADL, first slice
        Assert.True(idr.IsKeyframe && idr.IsFirstSlice);
        Assert.True(H26xNal.TryParse(VideoCodec.Hevc, [0x40, 0x01, 0x0C, 0x01], out var vps));
        Assert.True(vps.IsParameterSet);
        Assert.False(H26xNal.TryParse(VideoCodec.Hevc, [0x26, 0x09, 0xAF, 0x00], out _)); // nonzero layer id
    }
}

public class AudioFrameSplitterTests
{
    [Fact]
    public void RecoversExactFrameBoundaries()
    {
        var reference = ReferenceInfo.Load(new MemoryStream(SyntheticMp4.Build(frames: 60, seed: 7).Bytes));
        var broken = SyntheticMp4.Build(frames: 200, seed: 99);

        var split = AudioFrameSplitter.SplitAac(new MemoryStream(broken.Bytes), broken.AudioChunks, reference.Audio!.Aac!);

        Assert.Equal(broken.AudioFrames, split.Frames);
        Assert.Equal(0, split.DroppedBytes);
    }

    [Fact]
    public void SplitsALongRunOfFramesInOneRegion()
    {
        var model = new AacModel(new HashSet<ushort> { 0x211A }, new HashSet<byte> { 0x21 }, 180, 220, 200);
        var random = new Random(4);
        var expected = new List<(int, int)>();
        var data = new MemoryStream();
        for (int i = 0; i < 40; i++)
        {
            var frame = new byte[random.Next(180, 221)];
            random.NextBytes(frame);
            frame[0] = 0x21;
            frame[1] = 0x1A;
            expected.Add(((int)data.Position, (int)data.Position + frame.Length));
            data.Write(frame);
        }

        Assert.Equal(expected, AudioFrameSplitter.SplitRegion(data.ToArray(), model));
    }

    [Fact]
    public void KeepsThePrefixWhenTheTailIsNotAudio()
    {
        var model = new AacModel(new HashSet<ushort> { 0x211A }, new HashSet<byte> { 0x21 }, 180, 220, 200);
        // Two frames, then 600 bytes that no frame of a plausible size can cover.
        var data = new byte[1000];
        data[0] = data[200] = data[400] = 0x21;
        data[1] = data[201] = data[401] = 0x1A;

        var frames = AudioFrameSplitter.SplitRegion(data, model);

        Assert.Equal(new[] { (0, 200), (200, 400) }, frames);
    }
}

public class Mp4IndexRebuildTests
{
    private static RepairContext Context(TempDirectory dir, string input, string? reference) => new()
    {
        InputPath = input,
        TempOutputPath = Path.Combine(dir.Path, "work", "output.mp4"),
        FinalOutputPath = Path.Combine(dir.Path, "fixed.mp4"),
        WorkDirectory = Directory.CreateDirectory(Path.Combine(dir.Path, "work")).FullName,
        Diagnosis = Diagnoser.Diagnose(input),
        Options = new RepairOptions { ReferencePath = reference },
        Tools = null, // no ffmpeg: the strategy must still deliver the elementary streams
    };

    [Fact]
    public async Task ExtractsByteExactStreamsFromAnUnfinalizedFile()
    {
        using var dir = new TempDirectory();
        var broken = SyntheticMp4.Build(frames: 200, seed: 99);
        string input = dir.File("broken.mp4", broken.WithoutMoov());
        string reference = dir.File("good.mp4", SyntheticMp4.Build(frames: 60, seed: 7).Bytes);

        var result = await new Mp4IndexRebuildStrategy().RepairAsync(Context(dir, input, reference));

        Assert.Equal(StrategyStatus.Partial, result.Status);

        var expectedVideo = new MemoryStream();
        foreach (var nal in new[] { SyntheticMp4.Sps, SyntheticMp4.Pps }.Concat(broken.Nals.Select(n => broken.Bytes[(int)n.Offset..(int)(n.Offset + n.Length)])))
        {
            expectedVideo.Write([0, 0, 0, 1]);
            expectedVideo.Write(nal);
        }
        Assert.Equal(expectedVideo.ToArray(), File.ReadAllBytes(Path.Combine(dir.Path, "fixed.h264")));

        var adts = File.ReadAllBytes(Path.Combine(dir.Path, "fixed.aac"));
        var frames = new List<byte[]>();
        for (int p = 0; p < adts.Length;)
        {
            Assert.Equal(0xFFF1, BinaryPrimitives.ReadUInt16BigEndian(adts.AsSpan(p)));
            Assert.Equal(0x4C, adts[p + 2]);         // AAC-LC, 48 kHz
            Assert.Equal(0x80, adts[p + 3] & 0xC0);  // stereo
            int length = ((adts[p + 3] & 3) << 11) | (adts[p + 4] << 3) | (adts[p + 5] >> 5);
            frames.Add(adts[(p + 7)..(p + length)]);
            p += length;
        }
        Assert.Equal(broken.AudioFrames.Select(f => broken.Bytes[(int)f.Start..(int)f.End]), frames);
        Assert.Equal(broken.WithoutMoov(), File.ReadAllBytes(input)); // input untouched
    }

    [Fact]
    public async Task AsksForAReferenceWhenTheStreamHasNoParameterSets()
    {
        using var dir = new TempDirectory();
        string input = dir.File("broken.mp4", SyntheticMp4.Build(frames: 50, seed: 99, withAudio: false).WithoutMoov());

        var result = await new Mp4IndexRebuildStrategy().RepairAsync(Context(dir, input, reference: null));

        Assert.Equal(StrategyStatus.Failed, result.Status);
        Assert.Contains(result.Notes, n => n.Contains("--reference"));
    }

    [Fact]
    public async Task RejectsABrokenReference()
    {
        using var dir = new TempDirectory();
        var broken = SyntheticMp4.Build(frames: 50, seed: 99).WithoutMoov();
        string input = dir.File("broken.mp4", broken);
        string reference = dir.File("alsobroken.mp4", broken);

        var result = await new Mp4IndexRebuildStrategy().RepairAsync(Context(dir, input, reference));

        Assert.Equal(StrategyStatus.Failed, result.Status);
        Assert.Contains(result.Notes, n => n.Contains("reference"));
    }
}

public class RepairEngineTests
{
    [Fact]
    public async Task RefusesToOverwriteAnExistingOutput()
    {
        using var dir = new TempDirectory();
        string input = dir.File("clip.mp4", SyntheticMp4.Build(frames: 20, seed: 1).WithoutMoov());
        string existing = dir.File("clip.repaired.mp4", [1, 2, 3]);

        var result = await new RepairEngine().RepairAsync(input, new RepairOptions());

        Assert.Equal(RepairStatus.Failed, result.Status);
        Assert.Contains(result.Messages, m => m.Contains("already exists"));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(existing));
        Assert.Empty(Directory.GetDirectories(dir.Path)); // scratch directory cleaned up
    }

    [Fact]
    public async Task RefusesToWriteOverTheInput()
    {
        using var dir = new TempDirectory();
        string input = dir.File("clip.mp4", SyntheticMp4.Build(frames: 20, seed: 1).WithoutMoov());

        var result = await new RepairEngine().RepairAsync(input, new RepairOptions { OutputPath = input, Overwrite = true });

        Assert.Equal(RepairStatus.Failed, result.Status);
    }

    [Fact]
    public async Task ReportsAMissingFile()
    {
        var result = await new RepairEngine().RepairAsync(Path.Combine(Path.GetTempPath(), "does-not-exist-4821.mp4"), new RepairOptions());
        Assert.Equal(RepairStatus.Failed, result.Status);
    }
}
