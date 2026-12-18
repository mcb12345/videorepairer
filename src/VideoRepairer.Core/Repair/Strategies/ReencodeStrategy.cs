using VideoRepairer.Core.Ffmpeg;

namespace VideoRepairer.Core.Repair.Strategies;

/// <summary>
/// Decodes whatever is decodable and encodes it again (H.264 + AAC). Slow and lossy, so it only runs
/// when asked for, after a stream copy has failed to produce a valid file.
/// </summary>
public sealed class ReencodeStrategy : IRepairStrategy
{
    public string Name => StrategyNames.Reencode;
    public bool RequiresFfmpeg => true;

    public string OutputExtension(string inputExtension) =>
        inputExtension.ToLowerInvariant() is ".mp4" or ".m4v" or ".mov" or ".mkv" or ".ts" or ".flv" ? inputExtension : ".mkv";

    public async Task<StrategyResult> RepairAsync(RepairContext context)
    {
        var args = new List<string>
        {
            "-err_detect", "ignore_err", "-fflags", "+genpts+discardcorrupt",
            "-i", context.InputPath,
            "-map", "0:v:0", "-map", "0:a?",
            "-c:v", "libx264", "-preset", "medium", "-crf", "18", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "192k",
        };
        args.AddRange(FfmpegArguments.ContainerFlags(context.TempOutputPath));
        args.Add(context.TempOutputPath);

        var run = await FfmpegRunner.RunFfmpegAsync(context.Tools!.Ffmpeg, args,
            t => context.Progress?.Report(new RepairProgress("Re-encoding", null, t.ToString(@"hh\:mm\:ss"))),
            cancellationToken: context.CancellationToken).ConfigureAwait(false);

        return run.Succeeded
            ? new StrategyResult(StrategyStatus.Completed, ["The video was re-encoded to H.264/AAC (CRF 18); damaged frames were skipped or concealed."])
            : StrategyResult.Failed("Re-encode failed. ffmpeg said: " + run.ErrorTail());
    }
}
