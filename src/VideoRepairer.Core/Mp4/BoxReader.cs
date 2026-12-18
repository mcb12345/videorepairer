using System.Buffers.Binary;
using System.Text;

namespace VideoRepairer.Core.Mp4;

/// <param name="DeclaredSize">Size written in the header (0 means "to end of file").</param>
/// <param name="Size">Bytes actually present in the file for this box, header included.</param>
public sealed record Mp4Box(
    string Type,
    long Offset,
    int HeaderSize,
    long DeclaredSize,
    long Size,
    bool Truncated,
    IReadOnlyList<Mp4Box> Children)
{
    public long PayloadOffset => Offset + HeaderSize;
    public long PayloadSize => Size - HeaderSize;
    public long End => Offset + Size;

    public Mp4Box? Child(string type) => Children.FirstOrDefault(c => c.Type == type);

    public Mp4Box? Find(params string[] path)
    {
        var box = this;
        foreach (var type in path)
        {
            box = box.Child(type);
            if (box is null) return null;
        }
        return box;
    }

    public IEnumerable<Mp4Box> Descendants()
    {
        foreach (var c in Children)
        {
            yield return c;
            foreach (var d in c.Descendants()) yield return d;
        }
    }
}

/// <param name="GarbageOffset">Offset where top-level parsing hit something that is not a box header.</param>
public sealed record BoxParseResult(IReadOnlyList<Mp4Box> Boxes, long? GarbageOffset);

/// <summary>Walks MP4/MOV boxes without trusting them: tolerates truncation, zero sizes and trailing junk.</summary>
public static class BoxReader
{
    private static readonly HashSet<string> Containers =
        ["moov", "trak", "mdia", "minf", "stbl", "edts", "dinf", "mvex", "moof", "traf"];

    public static BoxParseResult Read(Stream stream)
    {
        long? garbage = null;
        var boxes = ReadRange(stream, 0, stream.Length, topLevel: true, ref garbage);
        return new BoxParseResult(boxes, garbage);
    }

    private static List<Mp4Box> ReadRange(Stream stream, long start, long end, bool topLevel, ref long? garbage)
    {
        var boxes = new List<Mp4Box>();
        Span<byte> header = stackalloc byte[16];
        long pos = start;
        while (pos < end)
        {
            if (end - pos < 8)
            {
                if (topLevel) garbage = pos;
                break;
            }

            stream.Position = pos;
            stream.ReadExactly(header[..8]);
            long declared = BinaryPrimitives.ReadUInt32BigEndian(header);
            var typeBytes = header.Slice(4, 4);
            if (!IsValidType(typeBytes))
            {
                if (topLevel) garbage = pos;
                break;
            }
            string type = Encoding.Latin1.GetString(typeBytes);

            int headerSize = 8;
            long size;
            if (declared == 1)
            {
                if (end - pos < 16)
                {
                    if (topLevel) garbage = pos;
                    break;
                }
                stream.ReadExactly(header.Slice(8, 8));
                ulong large = BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
                if (large < 16 || large > long.MaxValue)
                {
                    if (topLevel) garbage = pos;
                    break;
                }
                declared = (long)large;
                headerSize = 16;
                size = declared;
            }
            else if (declared == 0)
            {
                size = end - pos;
            }
            else if (declared < 8)
            {
                if (topLevel) garbage = pos;
                break;
            }
            else
            {
                size = declared;
            }

            bool truncated = pos + size > end;
            if (truncated) size = end - pos;

            IReadOnlyList<Mp4Box> children = [];
            if (Containers.Contains(type))
            {
                long? ignored = null;
                children = ReadRange(stream, pos + headerSize, pos + size, topLevel: false, ref ignored);
            }

            boxes.Add(new Mp4Box(type, pos, headerSize, declared, size, truncated, children));
            pos += size;
        }
        return boxes;
    }

    private static bool IsValidType(ReadOnlySpan<byte> t)
    {
        foreach (byte b in t)
        {
            if ((b < 0x20 || b > 0x7E) && b != 0xA9) return false;
        }
        return true;
    }

    public static byte[] ReadPayload(Stream stream, Mp4Box box, int maxBytes = 256 * 1024 * 1024)
    {
        if (box.PayloadSize > maxBytes)
            throw new InvalidDataException($"Box '{box.Type}' is unexpectedly large ({box.PayloadSize} bytes).");
        var data = new byte[box.PayloadSize];
        stream.Position = box.PayloadOffset;
        stream.ReadExactly(data);
        return data;
    }
}
