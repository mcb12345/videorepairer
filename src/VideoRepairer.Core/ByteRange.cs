namespace VideoRepairer.Core;

/// <summary>A half-open byte range [Start, End) in a file.</summary>
public readonly record struct ByteRange(long Start, long End)
{
    public long Length => End - Start;
}
