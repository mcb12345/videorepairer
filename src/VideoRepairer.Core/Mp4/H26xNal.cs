namespace VideoRepairer.Core.Mp4;

public enum VideoCodec
{
    H264,
    Hevc,
}

public readonly record struct NalInfo(
    byte Type,
    bool IsVcl,
    bool IsFirstSlice,
    bool StartsAccessUnit,
    bool IsKeyframe,
    bool IsParameterSet);

/// <summary>Plausibility checks on the first bytes of an H.264/H.265 NAL unit.</summary>
public static class H26xNal
{
    /// <summary>Bytes of NAL payload the parser wants to see (fewer are fine for short NALs).</summary>
    public const int PeekBytes = 12;

    public static bool TryParse(VideoCodec codec, ReadOnlySpan<byte> nal, out NalInfo info) =>
        codec == VideoCodec.H264 ? TryParseH264(nal, out info) : TryParseHevc(nal, out info);

    private static bool TryParseH264(ReadOnlySpan<byte> nal, out NalInfo info)
    {
        info = default;
        if (nal.Length < 1) return false;
        byte b = nal[0];
        if ((b & 0x80) != 0) return false;
        int refIdc = (b >> 5) & 3;
        byte type = (byte)(b & 0x1F);

        switch (type)
        {
            case 1 or 5:
                if (type == 5 && refIdc == 0) return false;
                if (nal.Length < 4) return false;
                int bit = 8;
                if (!TryReadUe(nal, ref bit, out uint firstMb)) return false;
                if (!TryReadUe(nal, ref bit, out uint sliceType) || sliceType > 9) return false;
                if (!TryReadUe(nal, ref bit, out uint ppsId) || ppsId > 255) return false;
                bool first = firstMb == 0;
                info = new NalInfo(type, true, first, first, type == 5, false);
                return true;
            case 6 or 9 or 10 or 11 or 12:
                if (refIdc != 0) return false;
                info = new NalInfo(type, false, false, type is 6 or 9, false, false);
                return true;
            case 7 or 8:
                if (refIdc == 0) return false;
                info = new NalInfo(type, false, false, true, false, true);
                return true;
            default:
                return false;
        }
    }

    private static bool TryParseHevc(ReadOnlySpan<byte> nal, out NalInfo info)
    {
        info = default;
        if (nal.Length < 3) return false;
        if ((nal[0] & 0x80) != 0) return false;
        byte type = (byte)((nal[0] >> 1) & 0x3F);
        int layerId = ((nal[0] & 1) << 5) | (nal[1] >> 3);
        int temporalIdPlus1 = nal[1] & 7;
        if (layerId != 0 || temporalIdPlus1 == 0) return false;

        bool irap = type is >= 16 and <= 21;
        bool vcl = type <= 9 || irap;
        bool paramSet = type is >= 32 and <= 34;
        bool nonVcl = type is >= 32 and <= 40;
        if (!vcl && !nonVcl) return false;
        if ((irap || paramSet) && temporalIdPlus1 != 1) return false;

        bool first = vcl && (nal[2] & 0x80) != 0;
        bool startsAu = first || type is 32 or 33 or 34 or 35 or 39;
        info = new NalInfo(type, vcl, first, startsAu, irap, paramSet);
        return true;
    }

    /// <summary>Reads an unsigned Exp-Golomb value. Ignores emulation prevention, which is fine this early in a NAL.</summary>
    private static bool TryReadUe(ReadOnlySpan<byte> data, ref int bitPos, out uint value)
    {
        value = 0;
        int zeros = 0;
        while (true)
        {
            if (!TryReadBit(data, ref bitPos, out int bit)) return false;
            if (bit == 1) break;
            if (++zeros > 31) return false;
        }
        uint suffix = 0;
        for (int i = 0; i < zeros; i++)
        {
            if (!TryReadBit(data, ref bitPos, out int bit)) return false;
            suffix = (suffix << 1) | (uint)bit;
        }
        value = (uint)((1UL << zeros) - 1) + suffix;
        return true;
    }

    private static bool TryReadBit(ReadOnlySpan<byte> data, ref int bitPos, out int bit)
    {
        int index = bitPos >> 3;
        if (index >= data.Length)
        {
            bit = 0;
            return false;
        }
        bit = (data[index] >> (7 - (bitPos & 7))) & 1;
        bitPos++;
        return true;
    }
}
