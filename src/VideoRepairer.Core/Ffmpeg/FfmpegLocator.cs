namespace VideoRepairer.Core.Ffmpeg;

public sealed record FfmpegTools(string Ffmpeg, string? Ffprobe);

/// <summary>Finds ffmpeg and ffprobe: explicit path, then VIDEOREPAIRER_FFMPEG, then beside the app, then PATH.</summary>
public static class FfmpegLocator
{
    public const string EnvironmentVariable = "VIDEOREPAIRER_FFMPEG";

    public const string InstallHint =
        "ffmpeg was not found. Install it (on Windows: winget install Gyan.FFmpeg), " +
        "or pass --ffmpeg <path>, or set " + EnvironmentVariable + ".";

    /// <param name="explicitPath">Path to the ffmpeg executable or to the directory that holds it.</param>
    public static FfmpegTools? Find(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return FromPath(explicitPath);

        var fromEnv = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnv) && FromPath(fromEnv) is { } env) return env;

        if (FromPath(AppContext.BaseDirectory) is { } local) return local;

        var ffmpeg = SearchPath("ffmpeg");
        return ffmpeg is null ? null : new FfmpegTools(ffmpeg, Sibling(ffmpeg, "ffprobe") ?? SearchPath("ffprobe"));
    }

    private static FfmpegTools? FromPath(string path)
    {
        string? ffmpeg = Directory.Exists(path) ? InDirectory(path, "ffmpeg") : File.Exists(path) ? path : null;
        return ffmpeg is null ? null : new FfmpegTools(ffmpeg, Sibling(ffmpeg, "ffprobe") ?? SearchPath("ffprobe"));
    }

    private static string? Sibling(string ffmpeg, string name) =>
        Path.GetDirectoryName(Path.GetFullPath(ffmpeg)) is { } dir ? InDirectory(dir, name) : null;

    private static string? InDirectory(string directory, string name)
    {
        foreach (var candidate in ExecutableNames(name))
        {
            var full = Path.Combine(directory, candidate);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private static string? SearchPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (InDirectory(dir, name) is { } found) return found;
            }
            catch (ArgumentException)
            {
                // malformed PATH entry
            }
        }
        return null;
    }

    private static IEnumerable<string> ExecutableNames(string name) =>
        OperatingSystem.IsWindows() ? [name + ".exe"] : [name];
}
