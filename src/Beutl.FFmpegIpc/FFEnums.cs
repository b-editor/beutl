using System.ComponentModel.DataAnnotations;
using Beutl.Language;

namespace Beutl.FFmpegIpc;

/// <summary>
/// よく使うAVPixelFormat値の定数。FFmpegVideoEncoderSettings.Formatで使用。
/// </summary>
public static class FFPixelFormat
{
    public const int None = -1;
    public const int YUV420P = 0;
    public const int YUV420P10LE = 62;

    // With an alpha channel, for ProRes 4444.
    public const int YUVA444P10LE = 91;
}

/// <summary>
/// FFmpegのAVColorPrimaries互換enum。int値はFFmpeg定数と一致。
/// </summary>
public enum FFColorPrimaries
{
    [Display(Name = "BT.709")] BT709 = 1,
    [Display(Name = nameof(Strings.Automatic), ResourceType = typeof(Strings))] UNSPECIFIED = 2,
    [Display(Name = "BT.470 M")] BT470M = 4,
    [Display(Name = "BT.470 BG")] BT470BG = 5,
    [Display(Name = "SMPTE 170M")] SMPTE170M = 6,
    [Display(Name = "SMPTE 240M")] SMPTE240M = 7,
    [Display(Name = "Film")] FILM = 8,
    [Display(Name = "BT.2020")] BT2020 = 9,
    [Display(Name = "SMPTE 428")] SMPTE428 = 10,
    SMPTEST428_1 = 10,
    [Display(Name = "DCI-P3")] SMPTE431 = 11,
    [Display(Name = "Display P3")] SMPTE432 = 12,
    [Display(Name = "EBU 3213")] EBU3213 = 22,
    JEDEC_P22 = 22
}

/// <summary>
/// FFmpegのAVColorTransferCharacteristic互換enum。int値はFFmpeg定数と一致。
/// </summary>
public enum FFColorTransfer
{
    [Display(Name = "BT.709")] BT709 = 1,
    [Display(Name = nameof(Strings.Automatic), ResourceType = typeof(Strings))] UNSPECIFIED = 2,
    [Display(Name = "Gamma 2.2")] GAMMA22 = 4,
    [Display(Name = "Gamma 2.8")] GAMMA28 = 5,
    [Display(Name = "SMPTE 170M")] SMPTE170M = 6,
    [Display(Name = "SMPTE 240M")] SMPTE240M = 7,
    [Display(Name = "Linear")] LINEAR = 8,
    [Display(Name = "Log")] LOG = 9,
    [Display(Name = "Log (sqrt)")] LOG_SQRT = 10,
    [Display(Name = "xvYCC")] IEC61966_2_4 = 11,
    [Display(Name = "BT.1361")] BT1361_ECG = 12,
    [Display(Name = "sRGB")] IEC61966_2_1 = 13,
    [Display(Name = "BT.2020 (10 bit)")] BT2020_10 = 14,
    [Display(Name = "BT.2020 (12 bit)")] BT2020_12 = 15,
    [Display(Name = "PQ (HDR10)")] SMPTE2084 = 16,
    SMPTEST2084 = 16,
    [Display(Name = "SMPTE 428")] SMPTE428 = 17,
    SMPTEST428_1 = 17,
    [Display(Name = "HLG")] ARIB_STD_B67 = 18
}

/// <summary>
/// FFmpegのAVColorSpace互換enum。int値はFFmpeg定数と一致。
/// </summary>
public enum FFColorSpace
{
    RGB = 0,
    [Display(Name = "BT.709")] BT709 = 1,
    [Display(Name = nameof(Strings.Automatic), ResourceType = typeof(Strings))] UNSPECIFIED = 2,
    FCC = 4,
    [Display(Name = "BT.470 BG")] BT470BG = 5,
    [Display(Name = "SMPTE 170M")] SMPTE170M = 6,
    [Display(Name = "SMPTE 240M")] SMPTE240M = 7,
    [Display(Name = "YCgCo")] YCGCO = 8,
    YCOCG = 8,
    [Display(Name = "BT.2020")] BT2020_NCL = 9,
    [Display(Name = "BT.2020 (CL)")] BT2020_CL = 10,
    SMPTE2085 = 11,
    CHROMA_DERIVED_NCL = 12,
    CHROMA_DERIVED_CL = 13,
    [Display(Name = "ICtCp")] ICTCP = 14,
    IPT_C2 = 15,
    YCGCO_RE = 16,
    YCGCO_RO = 17
}

/// <summary>
/// FFmpegのAVColorRange互換enum。int値はFFmpeg定数と一致。
/// </summary>
public enum FFColorRange
{
    [Display(Name = nameof(Strings.Automatic), ResourceType = typeof(Strings))] UNSPECIFIED = 0,
    [Display(Name = nameof(Strings.ColorRange_Limited), ResourceType = typeof(Strings))] MPEG = 1,
    [Display(Name = nameof(Strings.ColorRange_Full), ResourceType = typeof(Strings))] JPEG = 2,
}
