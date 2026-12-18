using System.Globalization;
using System.Text.Json;

namespace VideoRepairer.Core.Ffmpeg;

public sealed record ProbeStream(string Type, string Codec, int Width, int Height, long? Packets);

public sealed record ProbeResult(bool Success, IReadOnlyList<ProbeStream> Streams, TimeSpan? Duration, string? FormatName, string Error)
{
    public bool HasVideo => Streams.Any(s => s.Type == "video");
    public bool HasAudio => Streams.Any(s => s.Type == "audio");

    public string Describe()
    {
        var parts = Streams.Select(s => s.Type == "video" ? $"{s.Codec} {s.Width}x{s.Height}" : $"{s.Codec} ({s.Type})");
        string duration = Duration is { } d ? d.ToString(@"hh\:mm\:ss\.ff", CultureInfo.InvariantCulture) : "unknown duration";
        return $"{string.Join(" + ", parts)}, {duration}";
    }
}

public static class FfprobeAnalyzer
{
    /// <param name="countPackets">Reads the whole file to count packets per stream (slow on large files).</param>
    public static async Task<ProbeResult> ProbeAsync(string ffprobe, string path, bool countPackets = false, CancellationToken cancellationToken = default)
    {
        var args = new List<string> { "-v", "error", "-print_format", "json", "-show_format", "-show_streams" };
        if (countPackets) args.Add("-count_packets");
        args.Add(path);

        var run = await FfmpegRunner.RunAsync(ffprobe, args, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!run.Succeeded)
            return new ProbeResult(false, [], null, null, run.ErrorTail());

        try
        {
            return Parse(run.StandardOutput, run.ErrorTail());
        }
        catch (JsonException ex)
        {
            return new ProbeResult(false, [], null, null, "ffprobe output could not be parsed: " + ex.Message);
        }
    }

    public static ProbeResult Parse(string json, string error = "")
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var streams = new List<ProbeStream>();
        if (root.TryGetProperty("streams", out var streamArray) && streamArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in streamArray.EnumerateArray())
            {
                streams.Add(new ProbeStream(
                    Text(s, "codec_type") ?? "unknown",
                    Text(s, "codec_name") ?? "unknown",
                    Number(s, "width"),
                    Number(s, "height"),
                    long.TryParse(Text(s, "nb_read_packets"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : null));
            }
        }

        TimeSpan? duration = null;
        string? formatName = null;
        if (root.TryGetProperty("format", out var format))
        {
            formatName = Text(format, "format_name");
            if (double.TryParse(Text(format, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds > 0)
                duration = TimeSpan.FromSeconds(seconds);
        }
        return new ProbeResult(streams.Count > 0, streams, duration, formatName, error);
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : 0;
}
