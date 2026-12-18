namespace VideoRepairer.Core.Mp4;

/// <summary>Top-level layout of an MP4/MOV file and what is wrong with it.</summary>
public sealed record Mp4Structure(IReadOnlyList<Mp4Box> Boxes, long FileSize, long? GarbageOffset)
{
    public Mp4Box? Moov => Boxes.FirstOrDefault(b => b.Type == "moov");
    public Mp4Box? FirstMdat => Boxes.FirstOrDefault(b => b.Type == "mdat");

    public bool HasFtyp => Boxes.Any(b => b.Type == "ftyp");
    public bool HasMdat => FirstMdat is not null;
    public bool MdatTruncated => Boxes.Any(b => b.Type == "mdat" && b.Truncated);
    public bool IsFragmented => Boxes.Any(b => b.Type == "moof") || Moov?.Child("mvex") is not null;

    /// <summary>The index exists, is complete, and describes at least one track.</summary>
    public bool MoovUsable =>
        Moov is { Truncated: false } moov &&
        moov.Children.Any(t => t.Type == "trak" && t.Find("mdia", "minf", "stbl") is not null);

    /// <summary>Where raw media bytes live, for scanning when the index is unusable.</summary>
    public ByteRange? MediaDataRange
    {
        get
        {
            if (FirstMdat is not { } mdat) return null;
            int mdatCount = Boxes.Count(b => b.Type == "mdat");
            bool trustworthy = mdatCount == 1 && !mdat.Truncated && mdat.PayloadSize > 0 && GarbageOffset is null;
            return new ByteRange(mdat.PayloadOffset, trustworthy ? mdat.End : FileSize);
        }
    }

    public static Mp4Structure Read(Stream stream)
    {
        var parsed = BoxReader.Read(stream);
        return new Mp4Structure(parsed.Boxes, stream.Length, parsed.GarbageOffset);
    }
}
