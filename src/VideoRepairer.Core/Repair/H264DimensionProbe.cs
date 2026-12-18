using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using VideoRepairer.Core.Ffmpeg;
using VideoRepairer.Core.Mp4;

namespace VideoRepairer.Core.Repair;

/// <param name="ParameterSets">Parameter sets to use for the recovered stream (the SPS may have been rewritten).</param>
/// <param name="Note">What was found, for the user; null when the reference already fits.</param>
/// <param name="Matched">False when the reference does not fit and no fitting size was found.</param>
public sealed record DimensionProbeResult(IReadOnlyList<byte[]> ParameterSets, string? Note, bool Matched);

/// <summary>
/// A reference file supplies the decoder parameters, but its frame size may differ from the broken
/// recording (screen and window recorders use whatever size the window had). A wrong size makes every
/// frame decode as garbage. This finds the real size by trial: for each candidate width, the first
/// keyframe is decoded with a deliberately oversized height; only the true width decodes without errors,
/// and the number of macroblocks the decoder had to conceal then gives the true height.
/// </summary>
public static partial class H264DimensionProbe
{
    private const int ProbeHeight = 512;       // in macroblocks; taller than any real frame
    private const int MaxWidth = 512;          // in macroblocks (8192 pixels)
    private const int ValidationNals = 120;
    private const long MaxProbeBytes = 48L * 1024 * 1024;
    private static readonly byte[] StartCode = [0, 0, 0, 1];

    [GeneratedRegex(@"concealing (\d+) DC")]
    private static partial Regex ConcealedPattern();

    public static async Task<DimensionProbeResult> RunAsync(
        FfmpegTools tools,
        string inputPath,
        IReadOnlyList<byte[]> parameterSets,
        IReadOnlyList<NalEntry> nals,
        string workDirectory,
        CancellationToken cancellationToken = default)
    {
        var unchanged = new DimensionProbeResult(parameterSets, null, true);

        int spsIndex = -1;
        H264Sps? sps = null;
        for (int i = 0; i < parameterSets.Count && sps is null; i++)
        {
            sps = H264Sps.TryParse(parameterSets[i]);
            spsIndex = i;
        }
        int firstKey = -1;
        for (int i = 0; i < nals.Count && firstKey < 0; i++)
        {
            if (nals[i].Type == 5) firstKey = i;
        }
        if (sps is null || firstKey < 0 || nals[firstKey].Length > MaxProbeBytes) return unchanged;

        byte[] keyframe = ReadNals(inputPath, nals, firstKey, 1);
        byte[] opening = ReadNals(inputPath, nals, firstKey, ValidationNals);

        byte[] Stream(byte[] spsNal, byte[] frames)
        {
            var ms = new MemoryStream();
            for (int i = 0; i < parameterSets.Count; i++)
            {
                ms.Write(StartCode);
                ms.Write(i == spsIndex ? spsNal : parameterSets[i]);
            }
            ms.Write(frames);
            return ms.ToArray();
        }

        // Does the reference fit as it is?
        var asIs = await DecodeAsync(tools, Stream(parameterSets[spsIndex], opening), frames: 60, cancellationToken).ConfigureAwait(false);
        if (asIs is { Errors: 0, ConcealedMbs: 0 })
        {
            // A height that is too small decodes without complaint, so measure it at the reference's width.
            var measured = await DecodeAsync(tools, Stream(sps.WithSize(sps.WidthInMbs, ProbeHeight), keyframe), frames: 1, cancellationToken).ConfigureAwait(false);
            int rows = (sps.WidthInMbs * ProbeHeight - measured.ConcealedMbs) / sps.WidthInMbs;
            if (measured.Errors != 0 || measured.ConcealedMbs <= 0 || rows == sps.HeightInMapUnits) return unchanged;
        }

        // Try every width; the reference's own width first is not needed, the scan is quick.
        var candidates = new ConcurrentBag<(int Width, int Height)>();
        await Parallel.ForEachAsync(Enumerable.Range(1, MaxWidth),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount), CancellationToken = cancellationToken },
            async (width, ct) =>
            {
                var probe = await DecodeAsync(tools, Stream(sps.WithSize(width, ProbeHeight), keyframe), frames: 1, ct).ConfigureAwait(false);
                if (probe.Errors != 0 || probe.ConcealedMbs <= 0) return;
                int decoded = width * ProbeHeight - probe.ConcealedMbs;
                if (decoded > 0 && decoded % width == 0) candidates.Add((width, decoded / width));
            }).ConfigureAwait(false);

        foreach (var (width, height) in candidates.OrderBy(c => c.Width))
        {
            var check = await DecodeAsync(tools, Stream(sps.WithSize(width, height), opening), frames: 60, cancellationToken).ConfigureAwait(false);
            if (check is not { Errors: 0, ConcealedMbs: 0 }) continue;

            var (cropRight, cropBottom) = await DetectPaddingAsync(tools, Stream(sps.WithSize(width, height), keyframe),
                width * 16, height * 16 * (sps.FrameMbsOnly ? 1 : 2), workDirectory, cancellationToken).ConfigureAwait(false);
            byte[] fitted = sps.WithSize(width, height, cropRight, cropBottom);
            var fittedSps = H264Sps.TryParse(fitted)!;

            var sets = parameterSets.ToArray();
            sets[spsIndex] = fitted;
            return new DimensionProbeResult(sets,
                $"The reference file's frame size ({sps.Width}x{sps.Height}) does not match this recording. " +
                $"The real size was detected as {fittedSps.Width}x{fittedSps.Height} and used instead.", true);
        }

        return new DimensionProbeResult(parameterSets,
            "The reference file's decoder settings do not match this recording, and a matching frame size could not be found. " +
            "The output will probably be corrupted: use a reference recorded by the same device or app with the same settings.", false);
    }

    private readonly record struct DecodeOutcome(int Errors, int ConcealedMbs);

    private static async Task<DecodeOutcome> DecodeAsync(FfmpegTools tools, byte[] stream, int frames, CancellationToken ct)
    {
        var run = await FfmpegRunner.RunFfmpegAsync(tools.Ffmpeg,
            ["-loglevel", "level+info", "-enable_er", "1", "-f", "h264", "-i", "pipe:0", "-frames:v", frames.ToString(), "-f", "null", "-"],
            writeStdin: (stdin, token) => stdin.WriteAsync(stream, token).AsTask(),
            cancellationToken: ct).ConfigureAwait(false);

        int errors = run.Succeeded ? 0 : 1, concealed = 0;
        foreach (var line in run.StandardError.Split('\n'))
        {
            if (line.Contains("[error]") || line.Contains("[fatal]")) errors++;
            var match = ConcealedPattern().Match(line);
            if (match.Success) concealed = Math.Max(concealed, int.Parse(match.Groups[1].Value)); // ffmpeg may print the line twice
        }
        return new DecodeOutcome(errors, concealed);
    }

    /// <summary>
    /// Coded sizes are multiples of 16; the real picture may be up to 15 pixels smaller, with the last
    /// row or column repeated to fill the gap. Counts exactly repeated edge rows and columns.
    /// </summary>
    private static async Task<(int Right, int Bottom)> DetectPaddingAsync(FfmpegTools tools, byte[] stream, int width, int height, string workDirectory, CancellationToken ct)
    {
        string path = Path.Combine(workDirectory, "probe.gray");
        try
        {
            var run = await FfmpegRunner.RunFfmpegAsync(tools.Ffmpeg,
                ["-loglevel", "error", "-f", "h264", "-i", "pipe:0", "-frames:v", "1", "-pix_fmt", "gray", "-f", "rawvideo", path],
                writeStdin: (stdin, token) => stdin.WriteAsync(stream, token).AsTask(),
                cancellationToken: ct).ConfigureAwait(false);
            if (!run.Succeeded || !File.Exists(path)) return (0, 0);

            byte[] pixels = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            if (pixels.Length != width * height) return (0, 0);

            int bottom = 0;
            while (bottom < 15 && pixels.AsSpan((height - 1 - bottom) * width, width).SequenceEqual(pixels.AsSpan((height - 2 - bottom) * width, width)))
                bottom++;

            int right = 0;
            while (right < 15 && ColumnsEqual(pixels, width, height, width - 1 - right, width - 2 - right))
                right++;

            // A flat picture (black frame) repeats everywhere and says nothing about padding.
            if (bottom == 15 && right == 15) return (0, 0);
            return (right & ~1, bottom & ~1);
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    private static bool ColumnsEqual(byte[] pixels, int width, int height, int a, int b)
    {
        for (int y = 0; y < height; y++)
        {
            if (pixels[y * width + a] != pixels[y * width + b]) return false;
        }
        return true;
    }

    private static byte[] ReadNals(string inputPath, IReadOnlyList<NalEntry> nals, int first, int count)
    {
        // End on a picture: a trailing delimiter with no picture after it makes the decoder report an error.
        int end = Math.Min(nals.Count, first + count);
        while (end > first + 1 && nals[end - 1].Type is not (1 or 5)) end--;

        using var input = File.OpenRead(inputPath);
        var ms = new MemoryStream();
        for (int i = first; i < end && ms.Length < MaxProbeBytes; i++)
        {
            var buffer = new byte[nals[i].Length];
            input.Position = nals[i].Offset;
            input.ReadExactly(buffer);
            ms.Write(StartCode);
            ms.Write(buffer);
        }
        return ms.ToArray();
    }
}
