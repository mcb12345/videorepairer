namespace VideoRepairer.Core.Mp4;

/// <summary>Writes recovered samples as self-describing elementary streams that ffmpeg (and VLC) can read.</summary>
public static class ElementaryStreamWriter
{
    private static readonly byte[] StartCode = [0, 0, 0, 1];

    /// <summary>Annex B H.264/H.265: every NAL preceded by a start code, parameter sets first.</summary>
    public static void WriteAnnexB(
        Stream input,
        Stream output,
        IEnumerable<byte[]> parameterSets,
        IReadOnlyList<NalEntry> nals,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        foreach (var set in parameterSets)
        {
            output.Write(StartCode);
            output.Write(set);
        }

        var buffer = new byte[1024 * 1024];
        for (int i = 0; i < nals.Count; i++)
        {
            if ((i & 0x3FF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report((double)i / nals.Count);
            }
            output.Write(StartCode);
            Copy(input, output, nals[i].Offset, nals[i].Length, buffer);
        }
        progress?.Report(1);
    }

    /// <summary>ADTS AAC: each raw frame gets a 7-byte header carrying the codec configuration.</summary>
    public static void WriteAdts(
        Stream input,
        Stream output,
        IReadOnlyList<ByteRange> frames,
        AudioInfo audio,
        CancellationToken cancellationToken = default)
    {
        var buffer = new byte[16 * 1024];
        Span<byte> header = stackalloc byte[7];
        int profile = audio.AacObjectType - 1;
        int freq = audio.AacFrequencyIndex;
        int channels = audio.AacChannelConfig;

        for (int i = 0; i < frames.Count; i++)
        {
            if ((i & 0xFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            int frameLength = (int)frames[i].Length + 7;
            header[0] = 0xFF;
            header[1] = 0xF1; // MPEG-4, no CRC
            header[2] = (byte)((profile << 6) | (freq << 2) | (channels >> 2));
            header[3] = (byte)(((channels & 3) << 6) | (frameLength >> 11));
            header[4] = (byte)((frameLength >> 3) & 0xFF);
            header[5] = (byte)(((frameLength & 7) << 5) | 0x1F);
            header[6] = 0xFC;
            output.Write(header);
            Copy(input, output, frames[i].Start, (int)frames[i].Length, buffer);
        }
    }

    /// <summary>Raw PCM: the non-video regions concatenated, each trimmed to whole sample frames.</summary>
    public static long WritePcm(
        Stream input,
        Stream output,
        IReadOnlyList<ByteRange> regions,
        int blockAlign,
        CancellationToken cancellationToken = default)
    {
        var buffer = new byte[1024 * 1024];
        long written = 0;
        foreach (var region in regions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long usable = region.Length - region.Length % blockAlign;
            Copy(input, output, region.Start, usable, buffer);
            written += usable;
        }
        return written;
    }

    private static void Copy(Stream input, Stream output, long offset, long length, byte[] buffer)
    {
        if (input.Position != offset) input.Position = offset;
        while (length > 0)
        {
            int chunk = (int)Math.Min(buffer.Length, length);
            input.ReadExactly(buffer, 0, chunk);
            output.Write(buffer, 0, chunk);
            length -= chunk;
        }
    }
}
