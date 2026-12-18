using System.Buffers.Binary;

namespace VideoRepairer.Core.Mp4;

/// <param name="NalLengthSize">Bytes in each NAL length prefix (from avcC/hvcC; almost always 4).</param>
/// <param name="KnownNalLeadBytes">First bytes of NALs seen in the reference; used only when resynchronising.</param>
/// <param name="AudioLeadBytes">First bytes of audio frames seen in the reference.</param>
/// <param name="KnownGapSizes">Sizes of non-video stretches between video chunks seen in the reference.</param>
public sealed record ScanOptions(
    VideoCodec Codec,
    int NalLengthSize = 4,
    int MaxNalSize = 16 * 1024 * 1024,
    IReadOnlySet<byte>? KnownNalLeadBytes = null,
    IReadOnlySet<byte>? AudioLeadBytes = null,
    IReadOnlyList<int>? KnownGapSizes = null);

/// <param name="Offset">File offset of the NAL payload (after its length prefix).</param>
public readonly record struct NalEntry(long Offset, int Length, byte Type);

public sealed class ScanResult
{
    public List<NalEntry> Nals { get; } = [];
    public List<ByteRange> OtherRegions { get; } = [];
    public long VideoBytes { get; set; }
    public int Frames { get; set; }
    public int Keyframes { get; set; }
    public bool HasParameterSets { get; set; }
}

/// <summary>
/// Finds length-prefixed H.264/H.265 NAL units in raw media data that has no index.
/// Everything that does not validate as video is reported as an "other" region (audio, metadata).
/// </summary>
public static class MdatScanner
{
    public static ScanResult Scan(
        Stream stream,
        ByteRange range,
        ScanOptions options,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var result = new ScanResult();
        var reader = new WindowReader(stream);
        int prefix = options.NalLengthSize;
        Span<byte> head = stackalloc byte[4 + H26xNal.PeekBytes];

        long pos = range.Start;
        long otherStart = -1;
        bool inRun = false;
        long nextReport = pos;

        while (pos < range.End)
        {
            if (pos >= nextReport)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report((double)(pos - range.Start) / Math.Max(1, range.Length));
                nextReport = pos + 8 * 1024 * 1024;
            }

            int want = (int)Math.Min(prefix + H26xNal.PeekBytes, range.End - pos);
            int got = reader.Peek(pos, head[..want]);
            if (TryNal(head[..got], pos, range.End, options, out int length, out NalInfo info) &&
                (inRun || IsCredibleRunStart(reader, head[..got], pos + prefix + length, range.End, options, info)))
            {
                if (otherStart >= 0)
                {
                    result.OtherRegions.Add(new ByteRange(otherStart, pos));
                    otherStart = -1;
                }
                result.Nals.Add(new NalEntry(pos + prefix, length, info.Type));
                result.VideoBytes += length;
                if (info.IsFirstSlice)
                {
                    result.Frames++;
                    if (info.IsKeyframe) result.Keyframes++;
                }
                if (info.IsParameterSet) result.HasParameterSets = true;
                pos += prefix + length;
                inRun = true;
            }
            else
            {
                if (otherStart < 0) otherStart = pos;
                inRun = false;
                pos++;
            }
        }

        if (otherStart >= 0) result.OtherRegions.Add(new ByteRange(otherStart, range.End));
        progress?.Report(1);
        return result;
    }

    /// <summary>Does <paramref name="head"/> (length prefix + first payload bytes) look like a NAL that fits before <paramref name="end"/>?</summary>
    private static bool TryNal(ReadOnlySpan<byte> head, long pos, long end, ScanOptions o, out int length, out NalInfo info)
    {
        length = 0;
        info = default;
        int prefix = o.NalLengthSize;
        if (head.Length <= prefix) return false;

        uint len = prefix switch
        {
            4 => BinaryPrimitives.ReadUInt32BigEndian(head),
            3 => (uint)(head[0] << 16 | head[1] << 8 | head[2]),
            2 => BinaryPrimitives.ReadUInt16BigEndian(head),
            _ => head[0],
        };
        if (len < 2 || len > (uint)o.MaxNalSize || pos + prefix + len > end) return false;

        var payload = head[prefix..];
        if (payload.Length > len) payload = payload[..(int)len];
        if (!H26xNal.TryParse(o.Codec, payload, out info)) return false;
        length = (int)len;
        return true;
    }

    /// <summary>
    /// After non-video data, a candidate must clear a higher bar than inside a run, because every byte
    /// offset is tried and random data passes the basic checks about once per few thousand offsets.
    /// </summary>
    private static bool IsCredibleRunStart(WindowReader reader, ReadOnlySpan<byte> head, long next, long end, ScanOptions o, NalInfo info)
    {
        if (!info.StartsAccessUnit) return false;
        if (o.KnownNalLeadBytes is { } known && !known.Contains(head[o.NalLengthSize])) return false;

        int prefix = o.NalLengthSize;
        if (end - next <= prefix + 2) return true; // candidate runs to the end of the data

        Span<byte> buf = stackalloc byte[4 + H26xNal.PeekBytes];
        int got = reader.PeekFar(next, buf[..(int)Math.Min(buf.Length, end - next)]);
        if (TryNal(buf[..got], next, end, o, out _, out _)) return true;
        if (o.AudioLeadBytes is { } audio && got > 0 && audio.Contains(buf[0])) return true;

        if (o.KnownGapSizes is { } gaps)
        {
            foreach (int gap in gaps)
            {
                long after = next + gap;
                if (after == end) return true;
                if (after > end) continue;
                got = reader.PeekFar(after, buf[..(int)Math.Min(buf.Length, end - after)]);
                if (TryNal(buf[..got], after, end, o, out _, out NalInfo afterInfo) && afterInfo.StartsAccessUnit) return true;
            }
        }
        return false;
    }
}

/// <summary>Sequential-friendly random access: one sliding buffer for the main walk, direct reads for rare look-aheads.</summary>
internal sealed class WindowReader(Stream stream, int bufferSize = 256 * 1024)
{
    private readonly byte[] _buffer = new byte[bufferSize];
    private long _start;
    private int _length;
    private bool _reachedEnd;

    public int Peek(long pos, Span<byte> dest)
    {
        bool inside = pos >= _start && pos + dest.Length <= _start + _length;
        bool tailOfFile = _reachedEnd && pos >= _start;
        if (!inside && !tailOfFile) Fill(pos);
        return CopyFromBuffer(pos, dest);
    }

    public int PeekFar(long pos, Span<byte> dest)
    {
        if (pos >= _start && pos + dest.Length <= _start + _length) return CopyFromBuffer(pos, dest);
        stream.Position = pos;
        return stream.ReadAtLeast(dest, dest.Length, throwOnEndOfStream: false);
    }

    private int CopyFromBuffer(long pos, Span<byte> dest)
    {
        long available = Math.Min(dest.Length, _start + _length - pos);
        if (available <= 0) return 0;
        _buffer.AsSpan((int)(pos - _start), (int)available).CopyTo(dest);
        return (int)available;
    }

    private void Fill(long pos)
    {
        stream.Position = pos;
        _start = pos;
        _length = stream.ReadAtLeast(_buffer, _buffer.Length, throwOnEndOfStream: false);
        _reachedEnd = _length < _buffer.Length;
    }
}
