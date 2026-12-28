using System.ComponentModel.DataAnnotations;
using Beutl.Language;
using Beutl.Media.Encoding;

namespace Beutl.Extensions.AVFoundation.Encoding;

public sealed class AVFVideoEncoderSettings : VideoEncoderSettings
{
    public AVFVideoEncoderSettings()
        : base(-1, -1)
    {
        ScanProperties<AVFVideoEncoderSettings>();
    }

    [Display(Name = nameof(Strings.Codec), ResourceType = typeof(Strings))]
    public IProperty<VideoCodec> Codec { get; } = Property.CreateValue(VideoCodec.H264);

    // AVAssetWriter takes 0 to 1; -1 leaves the quality to the encoder.
    [Display(Name = nameof(Strings.JpegQuality), ResourceType = typeof(Strings))]
    [Range(-1f, 1f)]
    public IProperty<float> JPEGQuality { get; } = Property.CreateValue<float>(-1);

    [Display(Name = nameof(Strings.CodecProfile), ResourceType = typeof(Strings))]
    public IProperty<VideoProfileLevelH264> ProfileLevelH264 { get; } = Property.CreateValue(VideoProfileLevelH264.Default);

    [Display(Name = nameof(Strings.ColorTransfer), ResourceType = typeof(Strings))]
    /// <summary>
    /// Transfer characteristic embedded in the encoded stream. Setting Pq or Hlg selects the
    /// HDR encoder path (HEVC Main10 profile, 16bpc pixel pipeline, matching color
    /// attachments on the input pixel buffers).
    /// </summary>
    public IProperty<ColorTransferCharacteristic> ColorTransfer { get; } = Property.CreateValue(ColorTransferCharacteristic.Default);

    [Display(Name = nameof(Strings.ColorPrimaries), ResourceType = typeof(Strings))]
    public IProperty<ColorPrimariesType> ColorPrimaries { get; } = Property.CreateValue(ColorPrimariesType.Default);

    [Display(Name = nameof(Strings.YCbCrMatrix), ResourceType = typeof(Strings))]
    public IProperty<YCbCrMatrixType> YCbCrMatrix { get; } = Property.CreateValue(YCbCrMatrixType.Default);

    public bool IsHdr =>
        ColorTransfer.Value == ColorTransferCharacteristic.Pq ||
        ColorTransfer.Value == ColorTransferCharacteristic.Hlg;

    public override IReadOnlyList<VideoDynamicRange> DynamicRanges => [VideoDynamicRange.Sdr, VideoDynamicRange.Hdr10, VideoDynamicRange.Hlg];

    public override VideoDynamicRange? GetDynamicRange() => ColorTransfer.Value switch
    {
        ColorTransferCharacteristic.Pq => VideoDynamicRange.Hdr10,
        ColorTransferCharacteristic.Hlg => VideoDynamicRange.Hlg,
        ColorTransferCharacteristic.Default when ColorPrimaries.Value == ColorPrimariesType.Default => VideoDynamicRange.Sdr,
        _ => null,
    };

    public override void SetDynamicRange(VideoDynamicRange range)
    {
        bool isHdr = range != VideoDynamicRange.Sdr;
        if (isHdr) Codec.Value = VideoCodec.HEVC;
        ColorTransfer.Value = range switch
        {
            VideoDynamicRange.Hdr10 => ColorTransferCharacteristic.Pq,
            VideoDynamicRange.Hlg => ColorTransferCharacteristic.Hlg,
            _ => ColorTransferCharacteristic.Default,
        };
        ColorPrimaries.Value = isHdr ? ColorPrimariesType.Rec2020 : ColorPrimariesType.Default;
        YCbCrMatrix.Value = isHdr ? YCbCrMatrixType.Rec2020 : YCbCrMatrixType.Default;
    }

    // JPEG has a quality instead of a bit rate, and each of its frames stands alone. HDR is HEVC whatever the codec says.
    public override bool IsUsed(IProperty property)
    {
        bool isJpeg = Codec.Value == VideoCodec.JPEG && !IsHdr;
        return ReferenceEquals(property, JPEGQuality) ? isJpeg
            : ReferenceEquals(property, Bitrate) || ReferenceEquals(property, KeyframeRate) ? !isJpeg
            : !ReferenceEquals(property, ProfileLevelH264) || (Codec.Value is VideoCodec.Default or VideoCodec.H264 && !IsHdr);
    }

    public enum VideoCodec
    {
        [Display(Name = nameof(Strings.Automatic), ResourceType = typeof(Strings))] Default = 0,
        [Display(Name = "H.264")] H264 = 1,
        [Display(Name = "JPEG")] JPEG = 2,
        [Display(Name = "HEVC (H.265)")] HEVC = 3,
    }

    public enum VideoProfileLevelH264
    {
        [Display(Name = nameof(Strings.Automatic), ResourceType = typeof(Strings))] Default = 0,
        [Display(Name = "Baseline 3.0")] Baseline30 = 1,
        [Display(Name = "Baseline 3.1")] Baseline31 = 2,
        [Display(Name = "Baseline 4.1")] Baseline41 = 3,
        [Display(Name = "Main 3.0")] Main30 = 4,
        [Display(Name = "Main 3.1")] Main31 = 5,
        [Display(Name = "Main 3.2")] Main32 = 6,
        [Display(Name = "Main 4.1")] Main41 = 7,
    }

    public enum ColorTransferCharacteristic
    {
        [Display(Name = nameof(Strings.Automatic), ResourceType = typeof(Strings))] Default = 0,
        [Display(Name = "sRGB")] Srgb = 1,
        [Display(Name = "Linear")] Linear = 2,
        [Display(Name = "BT.709")] Bt709 = 3,
        [Display(Name = "PQ (HDR10 / SMPTE ST 2084)")] Pq = 4,
        [Display(Name = "HLG (ITU-R BT.2100)")] Hlg = 5,
        [Display(Name = "SMPTE 240M")] Smpte240M = 9,
    }

    public enum ColorPrimariesType
    {
        [Display(Name = nameof(Strings.Automatic), ResourceType = typeof(Strings))] Default = 0,
        [Display(Name = "BT.709")] Bt709 = 2,
        [Display(Name = "Rec.2020 / BT.2020")] Rec2020 = 8,
        [Display(Name = "DCI-P3 (D65)")] Dcip3 = 11,
        [Display(Name = "SMPTE 170M")] Smpte170M = 5,
    }

    public enum YCbCrMatrixType
    {
        [Display(Name = nameof(Strings.Automatic), ResourceType = typeof(Strings))] Default = 0,
        [Display(Name = "BT.709")] Bt709 = 1,
        [Display(Name = "BT.601")] Bt601 = 2,
        [Display(Name = "Rec.2020 / BT.2020")] Rec2020 = 3,
        [Display(Name = "SMPTE 240M")] Smpte240M = 4,
    }
}
