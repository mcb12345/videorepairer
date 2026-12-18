using VideoRepairer.Core.Detection;
using VideoRepairer.Core.Mp4;

namespace VideoRepairer.Core.Repair;

public enum IssueSeverity
{
    Info,
    Warning,
    Error,
}

public sealed record Issue(IssueSeverity Severity, string Message);

public static class StrategyNames
{
    public const string None = "none";
    public const string Mp4IndexRebuild = "mp4-index-rebuild";
    public const string Remux = "remux";
    public const string Reencode = "reencode";
}

public sealed record Diagnosis(
    string Path,
    long FileSize,
    ContainerFormat Format,
    IReadOnlyList<Issue> Issues,
    Mp4Structure? Mp4,
    string RecommendedStrategy);

/// <summary>Inspects a file without ffmpeg and decides which repair applies.</summary>
public static class Diagnoser
{
    public static Diagnosis Diagnose(string path)
    {
        using var fs = File.OpenRead(path);
        long size = fs.Length;
        var issues = new List<Issue>();

        if (size == 0)
        {
            issues.Add(new(IssueSeverity.Error, "The file is empty: there is nothing to recover."));
            return new Diagnosis(path, 0, ContainerFormat.Unknown, issues, null, StrategyNames.None);
        }

        var header = new byte[1024];
        int read = fs.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        var format = FormatDetector.Detect(header.AsSpan(0, read), System.IO.Path.GetExtension(path));

        if (format == ContainerFormat.Mp4)
        {
            var mp4 = Mp4Structure.Read(fs);
            string strategy = DiagnoseMp4(mp4, issues);
            return new Diagnosis(path, size, format, issues, mp4, strategy);
        }

        if (format == ContainerFormat.Unknown)
        {
            issues.Add(new(IssueSeverity.Warning,
                "Unrecognized container. ffmpeg will be asked to probe it; if this is headerless MP4 media data, pass --reference to scan it for video."));
        }
        else
        {
            issues.Add(new(IssueSeverity.Info, $"{format} container. Stream-level inspection and repair of this format is done by ffmpeg."));
        }
        return new Diagnosis(path, size, format, issues, null, StrategyNames.Remux);
    }

    private static string DiagnoseMp4(Mp4Structure mp4, List<Issue> issues)
    {
        if (!mp4.HasFtyp)
            issues.Add(new(IssueSeverity.Warning, "No file-type header (ftyp) at the start of the file."));
        if (mp4.GarbageOffset is { } garbage)
            issues.Add(new(IssueSeverity.Warning, $"Data at offset {garbage:N0} is not a valid box; the structure is damaged or cut off from there."));
        if (mp4.IsFragmented)
            issues.Add(new(IssueSeverity.Info, "The file is fragmented MP4 (moof boxes)."));

        if (mp4.MoovUsable)
        {
            if (mp4.MdatTruncated)
            {
                var mdat = mp4.Boxes.First(b => b.Type == "mdat" && b.Truncated);
                long missing = mdat.DeclaredSize - mdat.Size;
                issues.Add(new(IssueSeverity.Error, $"Media data is truncated: {missing:N0} bytes that the index expects are missing. The part that exists can be salvaged."));
            }
            else if (!mp4.HasMdat && !mp4.IsFragmented)
            {
                issues.Add(new(IssueSeverity.Error, "The index (moov) is present but there is no media data (mdat) box."));
            }
            else if (issues.All(i => i.Severity == IssueSeverity.Info))
            {
                issues.Add(new(IssueSeverity.Info, "The container structure looks intact. Any damage is inside the streams; a remux will clean up what it can."));
            }
            return StrategyNames.Remux;
        }

        if (mp4.Moov is { Truncated: true })
            issues.Add(new(IssueSeverity.Error, "The index (moov) is cut off, so players cannot locate the frames."));
        else if (mp4.Moov is null)
            issues.Add(new(IssueSeverity.Error, "The index (moov) is missing: the recording was never finalized. Players cannot open this file."));
        else
            issues.Add(new(IssueSeverity.Error, "The index (moov) describes no tracks."));

        if (mp4.MediaDataRange is { } range)
            issues.Add(new(IssueSeverity.Info, $"{range.Length:N0} bytes of media data are present and can be scanned for video and audio."));
        else
            issues.Add(new(IssueSeverity.Warning, "No media data (mdat) box was found; the whole file will be scanned for video."));

        return StrategyNames.Mp4IndexRebuild;
    }
}
