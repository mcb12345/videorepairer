using VideoRepairer.Core.Detection;
using VideoRepairer.Core.Ffmpeg;
using VideoRepairer.Core.Mp4;
using VideoRepairer.Core.Repair;
using static VideoRepairer.Tests.SyntheticMp4;

namespace VideoRepairer.Tests;

public class FormatDetectorTests
{
    [Theory]
    [InlineData(new byte[] { 0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p' }, ContainerFormat.Mp4)]
    [InlineData(new byte[] { 0, 0, 0, 8, (byte)'m', (byte)'d', (byte)'a', (byte)'t' }, ContainerFormat.Mp4)]
    [InlineData(new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 1, 2, 3, 4 }, ContainerFormat.Matroska)]
    [InlineData(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'A', (byte)'V', (byte)'I', (byte)' ' }, ContainerFormat.Avi)]
    [InlineData(new byte[] { (byte)'F', (byte)'L', (byte)'V', 1, 5 }, ContainerFormat.Flv)]
    [InlineData(new byte[] { 0, 0, 1, 0xBA, 0x44 }, ContainerFormat.MpegPs)]
    [InlineData(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, ContainerFormat.Unknown)]
    public void DetectsByMagic(byte[] header, ContainerFormat expected) =>
        Assert.Equal(expected, FormatDetector.Detect(header));

    [Fact]
    public void DetectsTransportStreamBySyncBytes()
    {
        var data = new byte[188 * 3];
        data[0] = data[188] = data[376] = 0x47;
        Assert.Equal(ContainerFormat.MpegTs, FormatDetector.Detect(data));
    }

    [Fact]
    public void FallsBackToExtensionWhenHeaderIsDamaged() =>
        Assert.Equal(ContainerFormat.Mp4, FormatDetector.Detect(new byte[16], ".MOV"));
}

public class BoxReaderTests
{
    [Fact]
    public void ParsesHealthyFile()
    {
        var mp4 = SyntheticMp4.Build(frames: 20, seed: 1);
        var s = Mp4Structure.Read(new MemoryStream(mp4.Bytes));

        Assert.Equal(["ftyp", "mdat", "moov"], s.Boxes.Select(b => b.Type));
        Assert.Null(s.GarbageOffset);
        Assert.True(s.MoovUsable);
        Assert.False(s.MdatTruncated);
        Assert.Equal(2, s.Moov!.Children.Count(c => c.Type == "trak"));
        Assert.NotNull(s.Moov.Children.First(c => c.Type == "trak").Find("mdia", "minf", "stbl", "stsz"));
    }

    [Fact]
    public void FlagsTruncatedMdatAndScansToEndOfFile()
    {
        var mp4 = SyntheticMp4.Build(frames: 20, seed: 1);
        int cut = mp4.MoovOffset / 2;
        var s = Mp4Structure.Read(new MemoryStream(mp4.Bytes[..cut]));

        Assert.True(s.MdatTruncated);
        Assert.False(s.MoovUsable);
        Assert.Equal(new VideoRepairer.Core.ByteRange(mp4.MdatPayloadOffset, cut), s.MediaDataRange);
    }

    [Fact]
    public void MissingMoovLeavesMediaRangeAtMdatBounds()
    {
        var mp4 = SyntheticMp4.Build(frames: 20, seed: 1);
        var s = Mp4Structure.Read(new MemoryStream(mp4.WithoutMoov()));

        Assert.Null(s.Moov);
        Assert.Equal(new VideoRepairer.Core.ByteRange(mp4.MdatPayloadOffset, mp4.MoovOffset), s.MediaDataRange);
    }

    [Fact]
    public void Reads64BitSizes()
    {
        var payload = new byte[32];
        var large = Concat(U32(1), "mdat"u8.ToArray(), U32(0), U32(16 + 32), payload);
        var s = BoxReader.Read(new MemoryStream(Concat(Box("ftyp", new byte[8]), large, Box("free", new byte[4]))));

        Assert.Equal(["ftyp", "mdat", "free"], s.Boxes.Select(b => b.Type));
        Assert.Equal(16, s.Boxes[1].HeaderSize);
        Assert.Equal(32, s.Boxes[1].PayloadSize);
    }

    [Fact]
    public void ZeroSizeBoxExtendsToEndOfFile()
    {
        var data = Concat(Box("ftyp", new byte[8]), U32(0), "mdat"u8.ToArray(), new byte[100]);
        var s = BoxReader.Read(new MemoryStream(data));

        Assert.Equal(100, s.Boxes[1].PayloadSize);
        Assert.False(s.Boxes[1].Truncated);
    }

    [Fact]
    public void ReportsGarbageAfterValidBoxes()
    {
        var data = Concat(Box("ftyp", new byte[8]), new byte[64]);
        var s = BoxReader.Read(new MemoryStream(data));

        Assert.Single(s.Boxes);
        Assert.Equal(16, s.GarbageOffset);
    }
}

public class DiagnoserTests
{
    [Fact]
    public void HealthyMp4IsRoutedToRemux()
    {
        using var dir = new TempDirectory();
        var d = Diagnoser.Diagnose(dir.File("ok.mp4", SyntheticMp4.Build(10, 1).Bytes));

        Assert.Equal(ContainerFormat.Mp4, d.Format);
        Assert.Equal(StrategyNames.Remux, d.RecommendedStrategy);
        Assert.DoesNotContain(d.Issues, i => i.Severity == IssueSeverity.Error);
    }

    [Fact]
    public void UnfinalizedMp4IsRoutedToIndexRebuild()
    {
        using var dir = new TempDirectory();
        var d = Diagnoser.Diagnose(dir.File("broken.mp4", SyntheticMp4.Build(10, 1).WithoutMoov()));

        Assert.Equal(StrategyNames.Mp4IndexRebuild, d.RecommendedStrategy);
        Assert.Contains(d.Issues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("moov"));
    }

    [Fact]
    public void TruncatedMediaWithIndexUpFrontIsRoutedToRemux()
    {
        // "Fast start" layout: moov before mdat, then the file is cut short.
        var mp4 = SyntheticMp4.Build(10, 1);
        var moov = mp4.Bytes[mp4.MoovOffset..];
        var mdat = mp4.Bytes[(mp4.MdatPayloadOffset - 8)..(mp4.MoovOffset - 500)];
        using var dir = new TempDirectory();
        var d = Diagnoser.Diagnose(dir.File("cut.mp4", Concat(Box("ftyp", new byte[8]), moov, mdat)));

        Assert.Equal(StrategyNames.Remux, d.RecommendedStrategy);
        Assert.Contains(d.Issues, i => i.Message.Contains("500 bytes"));
    }

    [Fact]
    public void EmptyFileCannotBeRepaired()
    {
        using var dir = new TempDirectory();
        Assert.Equal(StrategyNames.None, Diagnoser.Diagnose(dir.File("empty.mp4", [])).RecommendedStrategy);
    }

    [Fact]
    public void OtherContainersAreRoutedToRemux()
    {
        using var dir = new TempDirectory();
        var d = Diagnoser.Diagnose(dir.File("a.mkv", [0x1A, 0x45, 0xDF, 0xA3, 0, 0, 0, 0]));

        Assert.Equal(ContainerFormat.Matroska, d.Format);
        Assert.Equal(StrategyNames.Remux, d.RecommendedStrategy);
    }
}

public class FfprobeAnalyzerTests
{
    [Fact]
    public void ParsesStreamsAndDuration()
    {
        const string json = """
            {"streams":[{"codec_type":"video","codec_name":"h264","width":1920,"height":1080,"nb_read_packets":"90"},
                        {"codec_type":"audio","codec_name":"aac"}],
             "format":{"format_name":"mov,mp4,m4a,3gp,3g2,mj2","duration":"3.003000"}}
            """;
        var probe = FfprobeAnalyzer.Parse(json);

        Assert.True(probe.Success);
        Assert.True(probe.HasVideo && probe.HasAudio);
        Assert.Equal(90, probe.Streams[0].Packets);
        Assert.Equal(TimeSpan.FromSeconds(3.003), probe.Duration);
    }

    [Fact]
    public void NoStreamsMeansFailure() =>
        Assert.False(FfprobeAnalyzer.Parse("""{"streams":[],"format":{}}""").Success);
}
