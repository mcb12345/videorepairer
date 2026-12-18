using VideoRepairer.Core.Ffmpeg;
using VideoRepairer.Core.Mp4;

namespace VideoRepairer.Core.Repair.Strategies;

/// <summary>
/// Recovers an MP4/MOV whose index (moov) is missing: scans the raw media data for H.264/H.265 NAL units
/// and audio frames, and has ffmpeg mux them into a new file. The video stream is piped straight into
/// ffmpeg, so the only large file written is the output itself.
/// </summary>
public sealed class Mp4IndexRebuildStrategy : IRepairStrategy
{
    private const long CodecProbeBytes = 64L * 1024 * 1024;

    public string Name => StrategyNames.Mp4IndexRebuild;
    public bool RequiresFfmpeg => false; // without it, the extracted streams are still saved

    public string OutputExtension(string inputExtension) =>
        inputExtension.ToLowerInvariant() is ".mp4" or ".mov" or ".m4v" ? inputExtension : ".mp4";

    public async Task<StrategyResult> RepairAsync(RepairContext context)
    {
        var options = context.Options;
        var ct = context.CancellationToken;
        var notes = new List<string>();

        ReferenceInfo? reference = null;
        if (options.ReferencePath is { } referencePath)
        {
            try
            {
                reference = ReferenceInfo.Load(referencePath);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return StrategyResult.Failed($"Could not use the reference file: {ex.Message}");
            }
        }

        Extraction? extraction;
        try
        {
            extraction = await Task.Run(() => Extract(context, reference, notes), ct).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            return StrategyResult.Failed("The input file changed or could not be read completely during the scan.");
        }
        if (extraction is null) return new StrategyResult(StrategyStatus.Failed, notes);

        if (context.Tools is null)
        {
            SaveStreams(context, extraction, notes);
            notes.Add("The streams were extracted but not combined into a video file, because that step needs ffmpeg. " + FfmpegLocator.InstallHint);
            return new StrategyResult(StrategyStatus.Partial, notes);
        }

        if (extraction.Codec == VideoCodec.H264 && reference is not null)
        {
            context.Progress?.Report(new RepairProgress("Checking the frame size"));
            var probe = await H264DimensionProbe.RunAsync(context.Tools, context.InputPath, extraction.ParameterSets, extraction.Nals, context.WorkDirectory, ct).ConfigureAwait(false);
            if (probe.Note is not null) notes.Add(probe.Note);
            extraction = extraction with { ParameterSets = probe.ParameterSets };
        }

        string? frameRate = options.FrameRate ?? reference?.FrameRate;
        notes.Add(frameRate is not null
            ? $"Original timestamps are lost with the index; frames were given a constant rate of {frameRate} fps."
            : "No frame rate is known, so ffmpeg chose one from the stream. If playback speed is wrong, pass --fps or a --reference file.");
        if (reference is null or { HasReorderedFrames: true })
        {
            notes.Add(reference is null
                ? "If this video uses B-frames, frames may be shown slightly out of order (stutter); re-encoding the repaired file fixes that."
                : "The reference uses B-frames. Their display order is stored in the lost index, so playback may stutter; re-encoding the repaired file fixes that.");
        }

        var run = await MuxAsync(context, extraction, frameRate, withAudio: extraction.AudioPath is not null).ConfigureAwait(false);
        if (!run.Succeeded && extraction.AudioPath is not null)
        {
            notes.Add("Muxing with the recovered audio failed, so the output is video-only. ffmpeg said: " + run.ErrorTail(3));
            run = await MuxAsync(context, extraction, frameRate, withAudio: false).ConfigureAwait(false);
        }

        if (options.KeepStreams || !run.Succeeded) SaveStreams(context, extraction, notes);
        if (!run.Succeeded)
        {
            notes.Add("ffmpeg could not mux the recovered video: " + run.ErrorTail());
            return new StrategyResult(StrategyStatus.Partial, notes);
        }
        return new StrategyResult(StrategyStatus.Completed, notes);
    }

    private sealed record Extraction(
        VideoCodec Codec,
        IReadOnlyList<byte[]> ParameterSets,
        IReadOnlyList<NalEntry> Nals,
        string? AudioPath,
        AudioInfo? Audio)
    {
        public string VideoExtension => Codec == VideoCodec.H264 ? ".h264" : ".h265";
    }

    private static Extraction? Extract(RepairContext context, ReferenceInfo? reference, List<string> notes)
    {
        var ct = context.CancellationToken;
        using var input = OpenInput(context);
        var range = context.Diagnosis.Mp4?.MediaDataRange ?? new ByteRange(0, input.Length);

        ScanOptions scanOptions;
        if (reference is not null)
        {
            int maxNal = (int)Math.Clamp(reference.MaxVideoSampleSize * 8L, 4 * 1024 * 1024, 64 * 1024 * 1024);
            scanOptions = new ScanOptions(reference.Codec, reference.NalLengthSize, maxNal,
                reference.NalLeadBytes, reference.Audio?.Aac?.LeadBytes, reference.GapSizes);
        }
        else
        {
            scanOptions = new ScanOptions(DetectCodec(input, range, ct));
        }

        var scanProgress = new InlineProgress<double>(f => context.Progress?.Report(new RepairProgress("Scanning media data", f)));
        var scan = MdatScanner.Scan(input, range, scanOptions, scanProgress, ct);

        if (scan.Frames == 0)
        {
            notes.Add(reference is null
                ? "No H.264/H.265 video was found in the media data. The video may use another codec, or a --reference file is needed to recognise it."
                : "No video matching the reference file was found. Check that the reference comes from the same device and recording settings.");
            return null;
        }
        if (reference is null && !scan.HasParameterSets)
        {
            notes.Add($"Found {scan.Frames:N0} video frames, but the stream does not carry its decoder parameters (SPS/PPS). " +
                      "Pass --reference with a healthy file recorded by the same device and settings.");
            return null;
        }

        string codecName = scanOptions.Codec == VideoCodec.H264 ? "H.264" : "H.265";
        notes.Add($"Found {scan.Frames:N0} {codecName} frames ({scan.Keyframes:N0} keyframes, {scan.VideoBytes:N0} bytes).");
        if (scan.Keyframes == 0)
            notes.Add("No keyframe was found, so the recovered video may not decode.");

        context.Progress?.Report(new RepairProgress("Extracting audio"));
        string? audioPath = ExtractAudio(context, input, scan, reference?.Audio, notes);
        return new Extraction(scanOptions.Codec, reference?.ParameterSets ?? [], scan.Nals, audioPath, reference?.Audio);
    }

    private static FileStream OpenInput(RepairContext context) =>
        new(context.InputPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096, FileOptions.SequentialScan);

    private static string? ExtractAudio(RepairContext context, Stream input, ScanResult scan, AudioInfo? audio, List<string> notes)
    {
        var ct = context.CancellationToken;
        long otherBytes = scan.OtherRegions.Sum(r => r.Length);

        if (audio is null)
        {
            if (otherBytes > 0)
                notes.Add($"{otherBytes:N0} bytes of non-video data (probably audio) were not recovered: identifying audio needs a --reference file with an audio track.");
            return null;
        }

        switch (audio.Kind)
        {
            case AudioKind.Aac:
            {
                var split = AudioFrameSplitter.SplitAac(input, scan.OtherRegions, audio.Aac!, ct);
                if (split.Frames.Count == 0)
                {
                    notes.Add("No AAC audio frames could be identified; the output is video-only.");
                    return null;
                }
                string path = Path.Combine(context.WorkDirectory, "audio.aac");
                using (var output = File.Create(path))
                    ElementaryStreamWriter.WriteAdts(input, output, split.Frames, audio, ct);
                notes.Add($"Recovered {split.Frames.Count:N0} AAC audio frames. Frame boundaries are inferred, so brief audio glitches are possible" +
                          (split.DroppedBytes > 0 ? $"; {split.DroppedBytes:N0} bytes could not be attributed and were left out." : "."));
                return path;
            }
            case AudioKind.Pcm:
            {
                string path = Path.Combine(context.WorkDirectory, "audio.pcm");
                long written;
                using (var output = File.Create(path))
                    written = ElementaryStreamWriter.WritePcm(input, output, scan.OtherRegions, audio.PcmBlockAlign, ct);
                if (written == 0) return null;
                notes.Add($"Recovered {written:N0} bytes of PCM audio. Any other data stored between video chunks is included and would be heard as noise.");
                return path;
            }
            default:
                notes.Add($"The reference's audio format '{audio.Format.Trim()}' is not supported for recovery; the output is video-only.");
                return null;
        }
    }

    /// <summary>With no reference, try both codecs on the start of the data and keep the one that explains more of it.</summary>
    private static VideoCodec DetectCodec(Stream input, ByteRange range, CancellationToken ct)
    {
        var probe = new ByteRange(range.Start, Math.Min(range.End, range.Start + CodecProbeBytes));
        long h264 = MdatScanner.Scan(input, probe, new ScanOptions(VideoCodec.H264), cancellationToken: ct).VideoBytes;
        long hevc = MdatScanner.Scan(input, probe, new ScanOptions(VideoCodec.Hevc), cancellationToken: ct).VideoBytes;
        return hevc > h264 ? VideoCodec.Hevc : VideoCodec.H264;
    }

    /// <summary>Writes the recovered video as an Annex B elementary stream.</summary>
    private static void WriteVideo(RepairContext context, Extraction e, Stream output, string stage)
    {
        using var input = OpenInput(context);
        var buffered = new BufferedStream(output, 1024 * 1024); // not disposed: the caller owns the output stream
        var progress = new InlineProgress<double>(f => context.Progress?.Report(new RepairProgress(stage, f)));
        ElementaryStreamWriter.WriteAnnexB(input, buffered, e.ParameterSets, e.Nals, progress, context.CancellationToken);
        buffered.Flush();
    }

    private static Task<ProcessResult> MuxAsync(RepairContext context, Extraction e, string? frameRate, bool withAudio)
    {
        var args = new List<string>();
        if (frameRate is not null) args.AddRange(["-r", frameRate]);
        args.AddRange(["-fflags", "+genpts", "-f", e.Codec == VideoCodec.H264 ? "h264" : "hevc", "-i", "pipe:0"]);

        bool aac = withAudio && e.Audio!.Kind == AudioKind.Aac;
        bool pcm = withAudio && e.Audio!.Kind == AudioKind.Pcm;
        if (aac) args.AddRange(["-f", "aac", "-i", e.AudioPath!]);
        if (pcm)
        {
            args.AddRange(["-f", e.Audio!.PcmFfmpegFormat!, "-ar", e.Audio.SampleRate.ToString(), "-ac", e.Audio.Channels.ToString(), "-i", e.AudioPath!]);
        }

        args.AddRange(["-map", "0:v:0"]);
        if (withAudio) args.AddRange(["-map", "1:a:0"]);
        args.AddRange(["-c:v", "copy"]);
        if (e.Codec == VideoCodec.Hevc) args.AddRange(["-tag:v", "hvc1"]);
        if (aac) args.AddRange(["-c:a", "copy", "-bsf:a", "aac_adtstoasc"]);
        if (pcm)
        {
            // MOV carries PCM as-is; MP4 players generally do not, so encode it there.
            bool mov = Path.GetExtension(context.TempOutputPath).Equals(".mov", StringComparison.OrdinalIgnoreCase);
            args.AddRange(mov ? ["-c:a", "pcm_" + e.Audio!.PcmFfmpegFormat] : ["-c:a", "aac", "-b:a", "256k"]);
        }
        args.AddRange(["-movflags", "+faststart", context.TempOutputPath]);

        return FfmpegRunner.RunFfmpegAsync(context.Tools!.Ffmpeg, args,
            writeStdin: (stdin, _) => Task.Run(() => WriteVideo(context, e, stdin, "Writing repaired file")),
            cancellationToken: context.CancellationToken);
    }

    /// <summary>Saves the extracted streams beside the output: the fallback when no finished file can be produced.</summary>
    private static void SaveStreams(RepairContext context, Extraction e, List<string> notes)
    {
        bool CanWrite(string target)
        {
            if (!File.Exists(target) || context.Options.Overwrite) return true;
            notes.Add($"Did not save the extracted stream because '{target}' already exists (use --force to overwrite).");
            return false;
        }

        string videoTarget = Path.ChangeExtension(context.FinalOutputPath, e.VideoExtension);
        if (CanWrite(videoTarget))
        {
            using (var output = File.Create(videoTarget))
                WriteVideo(context, e, output, "Saving video stream");
            notes.Add($"Saved extracted stream: {videoTarget}");
        }

        if (e.AudioPath is not null && File.Exists(e.AudioPath))
        {
            string audioTarget = Path.ChangeExtension(context.FinalOutputPath, Path.GetExtension(e.AudioPath));
            if (CanWrite(audioTarget))
            {
                File.Move(e.AudioPath, audioTarget, overwrite: true);
                notes.Add($"Saved extracted stream: {audioTarget}");
            }
        }
    }
}
