using VideoRepairer.Core.Ffmpeg;

namespace VideoRepairer.Core.Repair.Strategies;

/// <summary>
/// Lossless stream copy into a fresh container. ffmpeg's demuxers rebuild missing indexes (AVI, MKV cues),
/// regenerate timestamps and drop corrupt packets on the way through.
/// </summary>
public sealed class RemuxStrategy : IRepairStrategy
{
    private static readonly HashSet<string> MuxableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".3gp", ".mkv", ".webm", ".avi", ".ts", ".m2ts", ".mts",
        ".mpg", ".mpeg", ".vob", ".flv", ".wmv", ".asf", ".ogv", ".ogg",
    };

    public string Name => StrategyNames.Remux;
    public bool RequiresFfmpeg => true;

    public string OutputExtension(string inputExtension) => inputExtension.ToLowerInvariant() switch
    {
        ".lrv" => ".mp4",
        ".qt" => ".mov",
        var ext when MuxableExtensions.Contains(ext) => inputExtension,
        _ => ".mkv",
    };

    public async Task<StrategyResult> RepairAsync(RepairContext context)
    {
        var args = new List<string>
        {
            "-err_detect", "ignore_err", "-fflags", "+genpts+discardcorrupt",
            "-i", context.InputPath,
            "-map", "0:v?", "-map", "0:a?", "-map", "0:s?",
            "-c", "copy",
        };
        args.AddRange(FfmpegArguments.ContainerFlags(context.TempOutputPath));
        args.Add(context.TempOutputPath);

        var run = await FfmpegRunner.RunFfmpegAsync(context.Tools!.Ffmpeg, args,
            t => context.Progress?.Report(new RepairProgress("Remuxing", null, t.ToString(@"hh\:mm\:ss"))),
            cancellationToken: context.CancellationToken).ConfigureAwait(false);

        return run.Succeeded
            ? new StrategyResult(StrategyStatus.Completed, ["Streams were copied into a new container without re-encoding."])
            : StrategyResult.Failed("Stream copy failed. ffmpeg said: " + run.ErrorTail());
    }
}

internal static class FfmpegArguments
{
    public static IEnumerable<string> ContainerFlags(string outputPath) =>
        Path.GetExtension(outputPath).ToLowerInvariant() is ".mp4" or ".m4v" or ".mov"
            ? ["-movflags", "+faststart"]
            : [];
}
