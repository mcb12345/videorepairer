using VideoRepairer.Core.Detection;
using VideoRepairer.Core.Ffmpeg;
using VideoRepairer.Core.Repair.Strategies;

namespace VideoRepairer.Core.Repair;

public enum RepairStatus
{
    Repaired,
    /// <summary>Data was recovered but not as a finished video file (see the messages).</summary>
    Partial,
    Failed,
    MissingDependency,
}

public sealed record RepairResult(
    RepairStatus Status,
    string InputPath,
    string? OutputPath,
    string? Strategy,
    Diagnosis? Diagnosis,
    IReadOnlyList<string> Messages,
    ProbeResult? Probe = null,
    int? DecodeErrors = null);

/// <summary>Diagnoses a file, runs the applicable strategies in order, verifies the output, and never touches the input.</summary>
public sealed class RepairEngine
{
    public async Task<RepairResult> RepairAsync(
        string inputPath,
        RepairOptions options,
        IProgress<RepairProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        inputPath = Path.GetFullPath(inputPath);
        if (!File.Exists(inputPath))
            return new RepairResult(RepairStatus.Failed, inputPath, null, null, null, ["File not found."]);

        var diagnosis = Diagnoser.Diagnose(inputPath);
        if (diagnosis.RecommendedStrategy == StrategyNames.None)
            return new RepairResult(RepairStatus.Failed, inputPath, null, null, diagnosis, diagnosis.Issues.Select(i => i.Message).ToList());

        var tools = FfmpegLocator.Find(options.FfmpegPath);
        if (tools is null && options.FfmpegPath is not null)
            return new RepairResult(RepairStatus.MissingDependency, inputPath, null, null, diagnosis, [$"ffmpeg was not found at '{options.FfmpegPath}'."]);

        bool rebuild = diagnosis.RecommendedStrategy == StrategyNames.Mp4IndexRebuild ||
                       (diagnosis.Format == ContainerFormat.Unknown && options.ReferencePath is not null);
        IRepairStrategy[] strategies = rebuild
            ? [new Mp4IndexRebuildStrategy()]
            : options.AllowReencode ? [new RemuxStrategy(), new ReencodeStrategy()] : [new RemuxStrategy()];

        var messages = new List<string>();
        foreach (var strategy in strategies)
        {
            if (strategy.RequiresFfmpeg && tools is null)
            {
                messages.Add(FfmpegLocator.InstallHint);
                return new RepairResult(RepairStatus.MissingDependency, inputPath, null, strategy.Name, diagnosis, messages);
            }

            var attempt = await RunStrategyAsync(strategy, inputPath, diagnosis, options, tools, progress, messages, cancellationToken).ConfigureAwait(false);
            if (attempt is not null) return attempt;
        }

        if (!rebuild && !options.AllowReencode && tools is not null)
            messages.Add("A stream copy was not enough. Try again with --reencode to decode and re-encode whatever is still readable.");
        return new RepairResult(RepairStatus.Failed, inputPath, null, strategies[^1].Name, diagnosis, messages);
    }

    /// <summary>Returns a final result, or null when this strategy failed and the next one should be tried.</summary>
    private static async Task<RepairResult?> RunStrategyAsync(
        IRepairStrategy strategy, string inputPath, Diagnosis diagnosis, RepairOptions options, FfmpegTools? tools,
        IProgress<RepairProgress>? progress, List<string> messages, CancellationToken ct)
    {
        RepairResult Fail(string message)
        {
            messages.Add(message);
            return new RepairResult(RepairStatus.Failed, inputPath, null, strategy.Name, diagnosis, messages);
        }

        string finalPath = Path.GetFullPath(options.OutputPath ?? Path.Combine(
            Path.GetDirectoryName(inputPath)!,
            Path.GetFileNameWithoutExtension(inputPath) + ".repaired" + strategy.OutputExtension(Path.GetExtension(inputPath))));

        if (string.Equals(finalPath, inputPath, StringComparison.OrdinalIgnoreCase))
            return Fail("The output path is the input file. The input is never modified; choose another output.");
        if (File.Exists(finalPath) && !options.Overwrite)
            return Fail($"'{finalPath}' already exists. Use --force to overwrite it, or -o to choose another output.");

        string outputDirectory = Path.GetDirectoryName(finalPath)!;
        string workDirectory = Path.Combine(outputDirectory, ".videorepairer-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(workDirectory);
            var context = new RepairContext
            {
                InputPath = inputPath,
                TempOutputPath = Path.Combine(workDirectory, "output" + Path.GetExtension(finalPath)),
                FinalOutputPath = finalPath,
                WorkDirectory = workDirectory,
                Diagnosis = diagnosis,
                Options = options,
                Tools = tools,
                Progress = progress,
                CancellationToken = ct,
            };

            var result = await strategy.RepairAsync(context).ConfigureAwait(false);
            messages.AddRange(result.Notes);

            switch (result.Status)
            {
                case StrategyStatus.Failed:
                    return null;
                case StrategyStatus.Partial:
                    return new RepairResult(
                        tools is null ? RepairStatus.MissingDependency : RepairStatus.Partial,
                        inputPath, null, strategy.Name, diagnosis, messages);
            }

            ProbeResult? probe = null;
            if (tools?.Ffprobe is { } ffprobe)
            {
                progress?.Report(new RepairProgress("Verifying"));
                probe = await FfprobeAnalyzer.ProbeAsync(ffprobe, context.TempOutputPath, cancellationToken: ct).ConfigureAwait(false);
                if (!probe.Success || !probe.HasVideo)
                {
                    messages.Add($"The {strategy.Name} output failed verification: " +
                                 (probe.Success ? "it contains no video stream." : probe.Error));
                    return null;
                }
            }
            else
            {
                messages.Add("ffprobe was not found beside ffmpeg, so the output was not verified.");
            }

            int? decodeErrors = null;
            if (options.DeepVerify && tools is not null)
            {
                progress?.Report(new RepairProgress("Decoding the output to check it"));
                static int Lines(ProcessResult r) =>
                    r.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;

                // Video and audio are checked separately: a single bad audio frame can abort ffmpeg's
                // audio pipeline, and that must not condemn an otherwise good file.
                var video = await FfmpegRunner.RunFfmpegAsync(tools.Ffmpeg,
                    ["-v", "error", "-i", context.TempOutputPath, "-map", "0:v", "-f", "null", "-"], cancellationToken: ct).ConfigureAwait(false);
                if (!video.Succeeded)
                {
                    messages.Add($"The {strategy.Name} output could not be decoded: {video.ErrorTail(3)}");
                    return null;
                }
                decodeErrors = Lines(video);

                if (probe is null or { HasAudio: true })
                {
                    var audio = await FfmpegRunner.RunFfmpegAsync(tools.Ffmpeg,
                        ["-v", "error", "-i", context.TempOutputPath, "-map", "0:a?", "-f", "null", "-"], cancellationToken: ct).ConfigureAwait(false);
                    int audioErrors = Lines(audio);
                    decodeErrors += audioErrors;
                    messages.Add(audioErrors == 0
                        ? "Decode check: video and audio decode without errors."
                        : $"Decode check: video has {Lines(video):N0} error lines, audio has {audioErrors:N0}" +
                          (audio.Succeeded ? "." : "; the audio check stopped early at a badly damaged frame, so there may be more."));
                }
            }

            File.Move(context.TempOutputPath, finalPath, overwrite: options.Overwrite);
            return new RepairResult(RepairStatus.Repaired, inputPath, finalPath, strategy.Name, diagnosis, messages, probe, decodeErrors);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail($"{strategy.Name} stopped on an I/O error: {ex.Message}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDirectory)) Directory.Delete(workDirectory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Leaving a scratch directory behind is not worth failing the repair over.
            }
        }
    }
}
