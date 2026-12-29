using Beutl.Media;

#if MF_BUILD_IN
namespace Beutl.Embedding.MediaFoundation.Decoding;
#else
namespace Beutl.Extensions.MediaFoundation.Decoding;
#endif

// H.264 sections 7.3.2.1.1 and E.1.1. Read only the SPS prefix through video_signal_type.
internal static class H264ColorTags
{
    public static VideoColorTags Read(ReadOnlySpan<byte> header)
    {
        ReadOnlySpan<byte> startCode = [0, 0, 1];
        int start;
        while ((start = header.IndexOf(startCode)) >= 0)
        {
            header = header[(start + 3)..];
            if (header.IsEmpty || header[0] is not (0x27 or 0x47 or 0x67))
                continue;

            int end = header.IndexOf(startCode);
            var bits = new BitReader(header[1..(end < 0 ? header.Length : end)]);
            return ReadSps(ref bits);
        }

        return default;
    }

    private static VideoColorTags ReadSps(ref BitReader bits)
    {
        int profile = bits.Read(8);
        bits.Read(16); // constraints and level_idc
        if (bits.Golomb() > 31)
            return default;

        if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            int chroma = bits.Golomb();
            if (chroma > 3)
                return default;
            if (chroma == 3)
                bits.Read(1);
            if (bits.Golomb() > 6 || bits.Golomb() > 6)
                return default;
            bits.Read(1);
            if (bits.Flag())
                SkipScalingLists(ref bits, chroma == 3 ? 12 : 8);
        }
        else if (profile is not (66 or 77 or 88))
        {
            return default;
        }

        if (bits.Golomb() > 12) // log2_max_frame_num_minus4
            return default;
        switch (bits.Golomb()) // pic_order_cnt_type
        {
            case 0:
                if (bits.Golomb() > 12)
                    return default;
                break;
            case 1:
                bits.Read(1);
                bits.Golomb();
                bits.Golomb();
                int cycle = bits.Golomb();
                if (cycle > 255)
                    return default;
                for (int i = 0; i < cycle; i++)
                    bits.Golomb();
                break;
            case 2:
                break;
            default:
                return default;
        }

        bits.Golomb(); // max_num_ref_frames
        bits.Read(1);
        bits.Golomb(); // width and height in macroblocks/map units
        bits.Golomb();
        if (!bits.Flag()) // frame_mbs_only_flag
            bits.Read(1);
        bits.Read(1);
        if (bits.Flag()) // frame cropping
        {
            for (int i = 0; i < 4; i++)
                bits.Golomb();
        }

        if (!bits.Flag()) // vui_parameters_present_flag
            return default;
        if (bits.Flag() && bits.Read(8) == 255) // extended sample aspect ratio
        {
            bits.Read(16);
            bits.Read(16);
        }
        if (bits.Flag()) // overscan
            bits.Read(1);
        if (!bits.Flag()) // video_signal_type_present_flag
            return default;

        bits.Read(3); // video_format
        var range = bits.Flag() ? VideoColorRange.Full : VideoColorRange.Limited;
        if (!bits.Flag())
            return bits.HasVuiTail() ? new VideoColorTags { Range = range } : default;

        // H.273 code points differ from both the MF and Beutl enums.
        var primaries = bits.Read(8) switch
        {
            1 => BitmapColorPrimaries.Bt709,
            4 => BitmapColorPrimaries.Bt470M,
            5 => BitmapColorPrimaries.Bt470BG,
            6 => BitmapColorPrimaries.Smpte170M,
            7 => BitmapColorPrimaries.Smpte240M,
            8 => BitmapColorPrimaries.Film,
            9 => BitmapColorPrimaries.Rec2020,
            10 => BitmapColorPrimaries.Xyz,
            11 => BitmapColorPrimaries.Smpte431,
            12 => BitmapColorPrimaries.Dcip3,
            22 => BitmapColorPrimaries.Ebu3213,
            _ => BitmapColorPrimaries.Unknown,
        };
        var transfer = bits.Read(8) switch
        {
            1 or 6 => BitmapColorTransfer.Bt709,
            4 => BitmapColorTransfer.TwoDotTwo,
            5 => BitmapColorTransfer.Gamma28,
            7 => BitmapColorTransfer.Smpte240M,
            8 => BitmapColorTransfer.Linear,
            13 => BitmapColorTransfer.Srgb,
            14 or 15 => BitmapColorTransfer.Rec2020,
            16 => BitmapColorTransfer.Pq,
            17 => BitmapColorTransfer.Smpte428,
            18 => BitmapColorTransfer.Hlg,
            _ => BitmapColorTransfer.Unknown,
        };
        var matrix = bits.Read(8) switch
        {
            0 => VideoColorMatrix.Identity,
            1 => VideoColorMatrix.Bt709,
            5 or 6 => VideoColorMatrix.Bt601,
            9 or 10 => VideoColorMatrix.Bt2020,
            _ => VideoColorMatrix.Unknown,
        };
        return bits.HasVuiTail() ? new VideoColorTags(transfer, primaries, matrix, range) : default;
    }

    private static void SkipScalingLists(ref BitReader bits, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (!bits.Flag())
                continue;

            int scale = 8;
            for (int j = 0; j < (i < 6 ? 16 : 64) && scale != 0; j++)
            {
                int code = bits.Golomb();
                int delta = (code & 1) == 0 ? -code / 2 : code / 2 + 1;
                scale = (scale + delta) & 255;
            }
        }
    }

    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _index;
        private int _remaining;
        private int _current;

        private bool Invalid { get; set; }

        // Even with every optional section absent, six more VUI flags and the RBSP stop bit must fit.
        public bool HasVuiTail()
        {
            Read(7);
            return !Invalid;
        }

        public bool Flag() => Read(1) != 0;

        public int Golomb()
        {
            int zeros = 0;
            while (!Flag())
            {
                if (Invalid || ++zeros > 30)
                {
                    Invalid = true;
                    return 0;
                }
            }
            return (1 << zeros) - 1 + Read(zeros);
        }

        public int Read(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++)
            {
                if (_remaining == 0)
                {
                    // Skip emulation_prevention_three_byte in the encoded NAL.
                    if (_index >= 2 && _index < _data.Length && _data[_index] == 3
                        && _data[_index - 1] == 0 && _data[_index - 2] == 0)
                        _index++;
                    if (_index >= _data.Length)
                    {
                        Invalid = true;
                        return 0;
                    }
                    _current = _data[_index++];
                    _remaining = 8;
                }
                value = (value << 1) | ((_current >> --_remaining) & 1);
            }
            return value;
        }
    }
}
