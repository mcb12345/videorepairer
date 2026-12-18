using System.Text;

namespace VideoRepairer.Core.Detection;

public enum ContainerFormat
{
    Unknown,
    Mp4,
    Matroska,
    Avi,
    MpegTs,
    MpegPs,
    Flv,
    Asf,
    Ogg,
}

/// <summary>Identifies a container from its leading bytes, falling back to the file extension.</summary>
public static class FormatDetector
{
    private static readonly HashSet<string> Mp4TopLevelBoxes =
        ["ftyp", "moov", "mdat", "free", "skip", "wide", "moof", "styp", "pnot", "sidx"];

    private static readonly Dictionary<string, ContainerFormat> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp4"] = ContainerFormat.Mp4, [".m4v"] = ContainerFormat.Mp4, [".mov"] = ContainerFormat.Mp4,
        [".3gp"] = ContainerFormat.Mp4, [".qt"] = ContainerFormat.Mp4, [".lrv"] = ContainerFormat.Mp4,
        [".mkv"] = ContainerFormat.Matroska, [".webm"] = ContainerFormat.Matroska,
        [".avi"] = ContainerFormat.Avi,
        [".ts"] = ContainerFormat.MpegTs, [".m2ts"] = ContainerFormat.MpegTs, [".mts"] = ContainerFormat.MpegTs,
        [".mpg"] = ContainerFormat.MpegPs, [".mpeg"] = ContainerFormat.MpegPs, [".vob"] = ContainerFormat.MpegPs,
        [".flv"] = ContainerFormat.Flv,
        [".wmv"] = ContainerFormat.Asf, [".asf"] = ContainerFormat.Asf,
        [".ogv"] = ContainerFormat.Ogg, [".ogg"] = ContainerFormat.Ogg,
    };

    public static ContainerFormat Detect(string path)
    {
        using var fs = File.OpenRead(path);
        var header = new byte[1024];
        int read = fs.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        return Detect(header.AsSpan(0, read), Path.GetExtension(path));
    }

    public static ContainerFormat Detect(ReadOnlySpan<byte> h, string? extension = null)
    {
        var byMagic = DetectByMagic(h);
        if (byMagic != ContainerFormat.Unknown) return byMagic;
        return extension is not null && ByExtension.TryGetValue(extension, out var f) ? f : ContainerFormat.Unknown;
    }

    private static ContainerFormat DetectByMagic(ReadOnlySpan<byte> h)
    {
        if (h.Length >= 8 && Mp4TopLevelBoxes.Contains(Encoding.ASCII.GetString(h.Slice(4, 4))))
            return ContainerFormat.Mp4;
        if (h.StartsWith<byte>([0x1A, 0x45, 0xDF, 0xA3])) return ContainerFormat.Matroska;
        if (h.Length >= 12 && h.StartsWith("RIFF"u8) && h.Slice(8, 4).SequenceEqual("AVI "u8)) return ContainerFormat.Avi;
        if (h.StartsWith("FLV"u8)) return ContainerFormat.Flv;
        if (h.StartsWith<byte>([0x00, 0x00, 0x01, 0xBA])) return ContainerFormat.MpegPs;
        if (h.StartsWith<byte>([0x30, 0x26, 0xB2, 0x75])) return ContainerFormat.Asf;
        if (h.StartsWith("OggS"u8)) return ContainerFormat.Ogg;
        if (HasTsSync(h, 0, 188) || HasTsSync(h, 4, 192)) return ContainerFormat.MpegTs;
        return ContainerFormat.Unknown;
    }

    private static bool HasTsSync(ReadOnlySpan<byte> h, int first, int packetSize)
    {
        if (h.Length <= first + 2 * packetSize) return false;
        return h[first] == 0x47 && h[first + packetSize] == 0x47 && h[first + 2 * packetSize] == 0x47;
    }
}
