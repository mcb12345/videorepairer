using VideoRepairer.Core.Ffmpeg;
using VideoRepairer.Core.Mp4;
using VideoRepairer.Core.Repair;

namespace VideoRepairer.Tests;

/// <summary>Runs only when ffmpeg is installed; otherwise the test is reported as skipped.</summary>
public sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute()
    {
        if (FfmpegLocator.Find() is not { Ffprobe: not null })
            Skip = "ffmpeg and ffprobe are not installed.";
    }
}

/// <summary>Real encoder output, really broken, repaired end to end.</summary>
public class FfmpegEndToEndTests
{
    private static readonly FfmpegTools Tools = FfmpegLocator.Find()!;

    private static async Task<string> GenerateAsync(TempDirectory dir, string name, int seconds, params string[] codecArgs)
    {
        string path = Path.Combine(dir.Path, name);
        string[] args =
        [
            "-f", "lavfi", "-i", $"testsrc2=duration={seconds}:size=320x240:rate=30",
            "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}",
            .. codecArgs, path,
        ];
        var run = await FfmpegRunner.RunFfmpegAsync(Tools.Ffmpeg, args);
        Assert.True(run.Succeeded, run.ErrorTail());
        return path;
    }

    private static readonly string[] H264Aac = ["-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-ac", "2"];

    // No B-frames: their display order lives in the index and is not reconstructed (see README).
    private static readonly string[] H264AacNoBFrames = [.. H264Aac, "-bf", "0"];

    private static long VideoPackets(ProbeResult probe) => probe.Streams.First(s => s.Type == "video").Packets ?? -1;

    [FfmpegFact]
    public async Task RebuildsAnMp4WhoseIndexWasNeverWritten()
    {
        using var dir = new TempDirectory();
        string reference = await GenerateAsync(dir, "reference.mp4", 4, H264AacNoBFrames);
        string original = await GenerateAsync(dir, "original.mp4", 5, H264AacNoBFrames);

        using (var fs = File.OpenRead(original))
        {
            var structure = Mp4Structure.Read(fs);
            Assert.True(structure.Moov!.Offset > structure.FirstMdat!.Offset, "expected ffmpeg to write moov after mdat");
            File.WriteAllBytes(Path.Combine(dir.Path, "broken.mp4"), File.ReadAllBytes(original)[..(int)structure.Moov.Offset]);
        }
        string broken = Path.Combine(dir.Path, "broken.mp4");
        Assert.False((await FfprobeAnalyzer.ProbeAsync(Tools.Ffprobe!, broken)).Success, "the broken file should be unreadable before repair");

        var result = await new RepairEngine().RepairAsync(broken, new RepairOptions { ReferencePath = reference, DeepVerify = true });

        Assert.True(result.Status == RepairStatus.Repaired, string.Join(Environment.NewLine, result.Messages));
        Assert.Equal(StrategyNames.Mp4IndexRebuild, result.Strategy);

        var before = await FfprobeAnalyzer.ProbeAsync(Tools.Ffprobe!, original, countPackets: true);
        var after = await FfprobeAnalyzer.ProbeAsync(Tools.Ffprobe!, result.OutputPath!, countPackets: true);
        Assert.Equal(VideoPackets(before), VideoPackets(after));
        Assert.True(after.HasAudio, "audio should have been recovered");
        Assert.Equal(0, result.DecodeErrors);
    }

    [FfmpegFact]
    public async Task SalvagesATruncatedMatroskaFile()
    {
        using var dir = new TempDirectory();
        string original = await GenerateAsync(dir, "original.mkv", 5, H264Aac);
        var bytes = File.ReadAllBytes(original);
        string broken = dir.File("broken.mkv", bytes[..(bytes.Length * 6 / 10)]);

        var result = await new RepairEngine().RepairAsync(broken, new RepairOptions());

        Assert.True(result.Status == RepairStatus.Repaired, string.Join(Environment.NewLine, result.Messages));
        Assert.Equal(StrategyNames.Remux, result.Strategy);
        Assert.True(result.Probe!.HasVideo);
        Assert.NotNull(result.Probe.Duration);
    }

    [FfmpegFact]
    public async Task RemuxesAHealthyFileUnchangedInFrameCount()
    {
        using var dir = new TempDirectory();
        string original = await GenerateAsync(dir, "original.mp4", 3, H264Aac);

        var result = await new RepairEngine().RepairAsync(original, new RepairOptions());

        Assert.True(result.Status == RepairStatus.Repaired, string.Join(Environment.NewLine, result.Messages));
        var before = await FfprobeAnalyzer.ProbeAsync(Tools.Ffprobe!, original, countPackets: true);
        var after = await FfprobeAnalyzer.ProbeAsync(Tools.Ffprobe!, result.OutputPath!, countPackets: true);
        Assert.Equal(VideoPackets(before), VideoPackets(after));
    }
}
