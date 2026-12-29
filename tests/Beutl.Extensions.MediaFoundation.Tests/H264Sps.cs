using System.Numerics;

namespace Beutl.Extensions.MediaFoundation.Tests;

// A sequence parameter set, written from named fields in the order of H.264 sections 7.3.2.1.1 and E.1.1. The defaults
// give a progressive High profile stream whose VUI declares BT.709.
internal sealed record H264Sps
{
    public int ProfileIdc { get; init; } = 100;
    public uint SeqParameterSetId { get; init; }
    public uint ChromaFormatIdc { get; init; } = 1;
    public bool SeparateColourPlane { get; init; }
    public uint BitDepthLumaMinus8 { get; init; }
    public uint BitDepthChromaMinus8 { get; init; }
    public bool TransformBypass { get; init; }

    // Null means no seq_scaling_matrix. A null element is a list that is not present; otherwise the element holds the
    // delta_scale values that the syntax reads for that list.
    public int[]?[]? ScalingLists { get; init; }

    public uint Log2MaxFrameNumMinus4 { get; init; }
    public uint PicOrderCntType { get; init; }
    public uint Log2MaxPicOrderCntLsbMinus4 { get; init; } = 2;
    public bool DeltaPicOrderAlwaysZero { get; init; }
    public int OffsetForNonRefPic { get; init; }
    public int OffsetForTopToBottomField { get; init; }
    public int[] OffsetsForRefFrame { get; init; } = [];
    public uint MaxNumRefFrames { get; init; } = 1;
    public bool GapsInFrameNumAllowed { get; init; }
    public uint PicWidthInMbsMinus1 { get; init; } = 5;
    public uint PicHeightInMapUnitsMinus1 { get; init; } = 1;
    public bool FrameMbsOnly { get; init; } = true;
    public bool MbAdaptiveFrameField { get; init; }
    public bool Direct8x8Inference { get; init; } = true;
    public (uint Left, uint Right, uint Top, uint Bottom)? FrameCrop { get; init; }
    public bool VuiParametersPresent { get; init; } = true;
    public int? AspectRatioIdc { get; init; }
    public (int Width, int Height) SampleAspectRatio { get; init; }
    public bool? OverscanAppropriate { get; init; }
    public bool VideoSignalTypePresent { get; init; } = true;
    public int VideoFormat { get; init; } = 5;
    public bool VideoFullRange { get; init; }
    public bool ColourDescriptionPresent { get; init; } = true;
    public int ColourPrimaries { get; init; } = 1;
    public int TransferCharacteristics { get; init; } = 1;
    public int MatrixCoefficients { get; init; } = 1;
    public (uint NumUnitsInTick, uint TimeScale)? TimingInfo { get; init; }

    // The profiles whose SPS goes on with chroma_format_idc.
    public bool HasChromaFields
        => ProfileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135;

    public int ScalingListCount => ChromaFormatIdc != 3 ? 8 : 12;

    // The Annex B form: a start code, the NAL unit header and the escaped payload.
    public byte[] ToAnnexB(byte nalHeader = 0x67)
    {
        var bits = new BitWriter();
        bits.U((uint)ProfileIdc, 8);
        bits.U(0, 8); // constraint_set0..5_flag and reserved_zero_2bits
        bits.U(30, 8); // level_idc
        bits.Ue(SeqParameterSetId);
        if (HasChromaFields)
            WriteChromaFields(bits);

        bits.Ue(Log2MaxFrameNumMinus4);
        bits.Ue(PicOrderCntType);
        if (PicOrderCntType == 0)
        {
            bits.Ue(Log2MaxPicOrderCntLsbMinus4);
        }
        else if (PicOrderCntType == 1)
        {
            bits.Flag(DeltaPicOrderAlwaysZero);
            bits.Se(OffsetForNonRefPic);
            bits.Se(OffsetForTopToBottomField);
            bits.Ue((uint)OffsetsForRefFrame.Length);
            foreach (int offset in OffsetsForRefFrame)
                bits.Se(offset);
        }

        bits.Ue(MaxNumRefFrames);
        bits.Flag(GapsInFrameNumAllowed);
        bits.Ue(PicWidthInMbsMinus1);
        bits.Ue(PicHeightInMapUnitsMinus1);
        bits.Flag(FrameMbsOnly);
        if (!FrameMbsOnly)
            bits.Flag(MbAdaptiveFrameField);
        bits.Flag(Direct8x8Inference);
        bits.Flag(FrameCrop != null);
        if (FrameCrop is { } crop)
        {
            bits.Ue(crop.Left);
            bits.Ue(crop.Right);
            bits.Ue(crop.Top);
            bits.Ue(crop.Bottom);
        }

        bits.Flag(VuiParametersPresent);
        if (VuiParametersPresent)
            WriteVui(bits);

        return [0, 0, 0, 1, nalHeader, .. Escape(bits.ToRbsp())];
    }

    // Section 7.4.1.1: an emulation_prevention_three_byte goes wherever two zero bytes would be followed by 0..3.
    private static List<byte> Escape(byte[] rbsp)
    {
        var payload = new List<byte>(rbsp.Length);
        int zeros = 0;
        foreach (byte value in rbsp)
        {
            if (zeros == 2 && value <= 3)
            {
                payload.Add(3);
                zeros = 0;
            }

            payload.Add(value);
            zeros = value == 0 ? zeros + 1 : 0;
        }

        return payload;
    }

    private void WriteChromaFields(BitWriter bits)
    {
        bits.Ue(ChromaFormatIdc);
        if (ChromaFormatIdc == 3)
            bits.Flag(SeparateColourPlane);
        bits.Ue(BitDepthLumaMinus8);
        bits.Ue(BitDepthChromaMinus8);
        bits.Flag(TransformBypass);
        bits.Flag(ScalingLists != null); // seq_scaling_matrix_present_flag
        if (ScalingLists == null)
            return;

        if (ScalingLists.Length != ScalingListCount)
            throw new InvalidOperationException($"{ScalingListCount} scaling lists are needed.");

        foreach (int[]? list in ScalingLists)
        {
            bits.Flag(list != null); // seq_scaling_list_present_flag
            foreach (int delta in list ?? [])
                bits.Se(delta);
        }
    }

    private void WriteVui(BitWriter bits)
    {
        bits.Flag(AspectRatioIdc != null);
        if (AspectRatioIdc is { } idc)
        {
            bits.U((uint)idc, 8);
            if (idc == 255) // Extended_SAR
            {
                bits.U((uint)SampleAspectRatio.Width, 16);
                bits.U((uint)SampleAspectRatio.Height, 16);
            }
        }

        bits.Flag(OverscanAppropriate != null);
        if (OverscanAppropriate is { } appropriate)
            bits.Flag(appropriate);

        bits.Flag(VideoSignalTypePresent);
        if (VideoSignalTypePresent)
        {
            bits.U((uint)VideoFormat, 3);
            bits.Flag(VideoFullRange);
            bits.Flag(ColourDescriptionPresent);
            if (ColourDescriptionPresent)
            {
                bits.U((uint)ColourPrimaries, 8);
                bits.U((uint)TransferCharacteristics, 8);
                bits.U((uint)MatrixCoefficients, 8);
            }
        }

        bits.Flag(false); // chroma_loc_info_present_flag
        bits.Flag(TimingInfo != null);
        if (TimingInfo is { } timing)
        {
            bits.U(timing.NumUnitsInTick, 32);
            bits.U(timing.TimeScale, 32);
            bits.Flag(true); // fixed_frame_rate_flag
        }

        bits.Flag(false); // nal_hrd_parameters_present_flag
        bits.Flag(false); // vcl_hrd_parameters_present_flag
        bits.Flag(false); // pic_struct_present_flag
        bits.Flag(false); // bitstream_restriction_flag
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = [];
        private int _current;
        private int _count;

        public void U(ulong value, int width)
        {
            for (int i = width - 1; i >= 0; i--)
            {
                _current = (_current << 1) | (int)((value >> i) & 1);
                if (++_count == 8)
                {
                    _bytes.Add((byte)_current);
                    _current = 0;
                    _count = 0;
                }
            }
        }

        public void Flag(bool value) => U(value ? 1u : 0u, 1);

        // ue(v), section 9.1: as many leading zeros as the bits of value + 1 after its first one.
        public void Ue(uint value)
        {
            ulong code = value + 1UL;
            int width = 64 - BitOperations.LeadingZeroCount(code);
            U(0, width - 1);
            U(code, width);
        }

        // se(v), table 9-3: 1, -1, 2, -2, ... have the code numbers 1, 2, 3, 4, ...
        public void Se(int value) => Ue((uint)(value > 0 ? (2L * value) - 1 : -2L * value));

        // Ends the payload with rbsp_trailing_bits: a one, then zeros up to the next byte.
        public byte[] ToRbsp()
        {
            Flag(true);
            while (_count != 0)
                Flag(false);

            return [.. _bytes];
        }
    }
}
