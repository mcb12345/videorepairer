namespace VideoRepairer.Core.Mp4;

/// <summary>
/// Just enough H.264 sequence-parameter-set parsing to read the frame size and to write a copy with a
/// different one. Used when a broken file was recorded at another resolution than the reference file.
/// </summary>
public sealed class H264Sps
{
    private readonly byte[] _rbsp;     // NAL payload with emulation prevention removed, header byte included
    private readonly int _sizeStart;   // bit offset of pic_width_in_mbs_minus1
    private readonly int _sizeEnd;     // bit offset just after pic_height_in_map_units_minus1
    private readonly int _cropStart;   // bit offset of frame_cropping_flag
    private readonly int _cropEnd;     // bit offset just after the cropping fields

    public int WidthInMbs { get; }
    public int HeightInMapUnits { get; }
    public bool FrameMbsOnly { get; }
    public int ChromaFormatIdc { get; }
    public int CropLeft { get; }
    public int CropRight { get; }
    public int CropTop { get; }
    public int CropBottom { get; }

    private int HeightInMbs => HeightInMapUnits * (FrameMbsOnly ? 1 : 2);
    private int CropUnitX => ChromaFormatIdc is 1 or 2 ? 2 : 1;
    private int CropUnitY => (ChromaFormatIdc == 1 ? 2 : 1) * (FrameMbsOnly ? 1 : 2);

    public int Width => WidthInMbs * 16 - (CropLeft + CropRight) * CropUnitX;
    public int Height => HeightInMbs * 16 - (CropTop + CropBottom) * CropUnitY;

    private H264Sps(byte[] rbsp, int chroma, int sizeStart, int sizeEnd, int width, int height,
        bool frameMbsOnly, int cropStart, int cropEnd, int[] crop)
    {
        _rbsp = rbsp;
        ChromaFormatIdc = chroma;
        _sizeStart = sizeStart;
        _sizeEnd = sizeEnd;
        WidthInMbs = width;
        HeightInMapUnits = height;
        FrameMbsOnly = frameMbsOnly;
        _cropStart = cropStart;
        _cropEnd = cropEnd;
        (CropLeft, CropRight, CropTop, CropBottom) = (crop[0], crop[1], crop[2], crop[3]);
    }

    public static H264Sps? TryParse(ReadOnlySpan<byte> nal)
    {
        if (nal.Length < 5 || (nal[0] & 0x1F) != 7) return null;
        var rbsp = Unescape(nal);
        var r = new BitReader(rbsp) { Position = 8 };
        try
        {
            int profile = (int)r.Bits(8);
            r.Bits(16); // constraint flags, level
            r.Ue();     // seq_parameter_set_id

            int chroma = 1;
            if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
            {
                chroma = (int)r.Ue();
                if (chroma == 3) r.Bits(1);
                r.Ue(); // bit_depth_luma_minus8
                r.Ue(); // bit_depth_chroma_minus8
                r.Bits(1);
                if (r.Bits(1) == 1) // seq_scaling_matrix_present_flag
                {
                    int lists = chroma == 3 ? 12 : 8;
                    for (int i = 0; i < lists; i++)
                    {
                        if (r.Bits(1) == 1) SkipScalingList(r, i < 6 ? 16 : 64);
                    }
                }
            }

            r.Ue(); // log2_max_frame_num_minus4
            uint pocType = r.Ue();
            if (pocType == 0)
            {
                r.Ue();
            }
            else if (pocType == 1)
            {
                r.Bits(1);
                r.Se();
                r.Se();
                uint cycle = r.Ue();
                if (cycle > 255) return null;
                for (int i = 0; i < cycle; i++) r.Se();
            }
            r.Ue();     // max_num_ref_frames
            r.Bits(1);  // gaps_in_frame_num_value_allowed_flag

            int sizeStart = r.Position;
            int width = (int)r.Ue() + 1;
            int height = (int)r.Ue() + 1;
            int sizeEnd = r.Position;

            bool frameMbsOnly = r.Bits(1) == 1;
            if (!frameMbsOnly) r.Bits(1);
            r.Bits(1); // direct_8x8_inference_flag

            int cropStart = r.Position;
            var crop = new int[4];
            if (r.Bits(1) == 1)
            {
                for (int i = 0; i < 4; i++) crop[i] = (int)r.Ue();
            }
            int cropEnd = r.Position;

            if (width > 1024 || height > 1024) return null;
            return new H264Sps(rbsp, chroma, sizeStart, sizeEnd, width, height, frameMbsOnly, cropStart, cropEnd, crop);
        }
        catch (EndOfStreamException)
        {
            return null;
        }
    }

    /// <summary>Returns this SPS as a NAL with a different coded size; everything else is copied bit for bit.</summary>
    /// <param name="cropRightPixels">Pixels to hide at the right edge (rounded down to the crop unit).</param>
    /// <param name="cropBottomPixels">Pixels to hide at the bottom edge (rounded down to the crop unit).</param>
    public byte[] WithSize(int widthInMbs, int heightInMapUnits, int cropRightPixels = 0, int cropBottomPixels = 0)
    {
        var w = new BitWriter();
        w.Copy(_rbsp, 0, _sizeStart);
        w.Ue((uint)widthInMbs - 1);
        w.Ue((uint)heightInMapUnits - 1);
        w.Copy(_rbsp, _sizeEnd, _cropStart);

        int right = cropRightPixels / CropUnitX, bottom = cropBottomPixels / CropUnitY;
        if (right > 0 || bottom > 0)
        {
            w.Bits(1, 1);
            w.Ue(0);
            w.Ue((uint)right);
            w.Ue(0);
            w.Ue((uint)bottom);
        }
        else
        {
            w.Bits(0, 1);
        }

        // The rest (VUI, then the stop bit and alignment zeros) keeps its own trailing bits; the copy ends
        // at the stop bit and the writer re-aligns.
        w.Copy(_rbsp, _cropEnd, LastSetBit(_rbsp) + 1);
        return Escape(w.ToArrayAligned());
    }

    private static void SkipScalingList(BitReader r, int size)
    {
        int last = 8, next = 8;
        for (int j = 0; j < size; j++)
        {
            if (next != 0) next = (last + r.Se() + 256) % 256;
            last = next == 0 ? last : next;
        }
    }

    private static int LastSetBit(byte[] data)
    {
        for (int i = data.Length - 1; i >= 0; i--)
        {
            if (data[i] == 0) continue;
            return i * 8 + 7 - System.Numerics.BitOperations.TrailingZeroCount(data[i]);
        }
        return -1;
    }

    private static byte[] Unescape(ReadOnlySpan<byte> nal)
    {
        var result = new List<byte>(nal.Length);
        int zeros = 0;
        foreach (byte b in nal)
        {
            if (zeros >= 2 && b == 3)
            {
                zeros = 0;
                continue;
            }
            zeros = b == 0 ? zeros + 1 : 0;
            result.Add(b);
        }
        return [.. result];
    }

    private static byte[] Escape(byte[] rbsp)
    {
        var result = new List<byte>(rbsp.Length + 8);
        int zeros = 0;
        foreach (byte b in rbsp)
        {
            if (zeros >= 2 && b <= 3)
            {
                result.Add(3);
                zeros = 0;
            }
            zeros = b == 0 ? zeros + 1 : 0;
            result.Add(b);
        }
        return [.. result];
    }

    private sealed class BitReader(byte[] data)
    {
        public int Position { get; set; }

        public uint Bits(int count)
        {
            uint value = 0;
            for (int i = 0; i < count; i++)
            {
                int index = Position >> 3;
                if (index >= data.Length) throw new EndOfStreamException();
                value = (value << 1) | (uint)((data[index] >> (7 - (Position & 7))) & 1);
                Position++;
            }
            return value;
        }

        public uint Ue()
        {
            int zeros = 0;
            while (Bits(1) == 0)
            {
                if (++zeros > 31) throw new EndOfStreamException();
            }
            return (uint)((1UL << zeros) - 1) + (zeros == 0 ? 0 : Bits(zeros));
        }

        public int Se()
        {
            uint k = Ue();
            return (k & 1) == 1 ? (int)((k + 1) / 2) : -(int)(k / 2);
        }
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = [];
        private int _bitCount;

        public void Bits(uint value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                if ((_bitCount & 7) == 0) _bytes.Add(0);
                if (((value >> i) & 1) == 1) _bytes[^1] |= (byte)(0x80 >> (_bitCount & 7));
                _bitCount++;
            }
        }

        public void Ue(uint value)
        {
            ulong v = (ulong)value + 1;
            int length = 64 - System.Numerics.BitOperations.LeadingZeroCount(v);
            Bits(0, length - 1);
            for (int i = length - 1; i >= 0; i--) Bits((uint)((v >> i) & 1), 1);
        }

        public void Copy(byte[] source, int fromBit, int toBit)
        {
            for (int p = fromBit; p < toBit; p++)
                Bits((uint)((source[p >> 3] >> (7 - (p & 7))) & 1), 1);
        }

        /// <summary>The copied data already ends with the RBSP stop bit; pad with zeros to a whole byte.</summary>
        public byte[] ToArrayAligned() => [.. _bytes];
    }
}
