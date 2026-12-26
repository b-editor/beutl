using Beutl.Media;

namespace Beutl.FFmpegIpc;

// FFmpeg color tags as Beutl tags, shared by the host and the worker; building color spaces stays with the mapping.
internal static class FFColorMapping
{
    public static BitmapColorTransfer ToBitmap(FFColorTransfer trc) =>
        trc switch
        {
            FFColorTransfer.IEC61966_2_1 => BitmapColorTransfer.Srgb,
            FFColorTransfer.LINEAR => BitmapColorTransfer.Linear,
            FFColorTransfer.GAMMA22 => BitmapColorTransfer.TwoDotTwo,
            FFColorTransfer.BT2020_10 or FFColorTransfer.BT2020_12 => BitmapColorTransfer.Rec2020,
            FFColorTransfer.SMPTE2084 => BitmapColorTransfer.Pq,
            FFColorTransfer.ARIB_STD_B67 => BitmapColorTransfer.Hlg,
            FFColorTransfer.BT709
            or FFColorTransfer.SMPTE170M
            or FFColorTransfer.IEC61966_2_4
            or FFColorTransfer.BT1361_ECG => BitmapColorTransfer.Bt709,
            FFColorTransfer.GAMMA28 => BitmapColorTransfer.Gamma28,
            FFColorTransfer.SMPTE240M => BitmapColorTransfer.Smpte240M,
            FFColorTransfer.SMPTE428 => BitmapColorTransfer.Smpte428,
            _ => BitmapColorTransfer.Unknown,
        };

    public static BitmapColorPrimaries ToBitmap(FFColorPrimaries primaries) =>
        primaries switch
        {
            FFColorPrimaries.BT709 => BitmapColorPrimaries.Bt709,
            FFColorPrimaries.BT470M => BitmapColorPrimaries.Bt470M,
            FFColorPrimaries.BT470BG => BitmapColorPrimaries.Bt470BG,
            FFColorPrimaries.SMPTE170M => BitmapColorPrimaries.Smpte170M,
            FFColorPrimaries.SMPTE240M => BitmapColorPrimaries.Smpte240M,
            FFColorPrimaries.FILM => BitmapColorPrimaries.Film,
            FFColorPrimaries.BT2020 => BitmapColorPrimaries.Rec2020,
            FFColorPrimaries.SMPTE428 => BitmapColorPrimaries.Xyz,
            FFColorPrimaries.SMPTE431 => BitmapColorPrimaries.Smpte431,
            FFColorPrimaries.SMPTE432 => BitmapColorPrimaries.Dcip3,
            FFColorPrimaries.EBU3213 => BitmapColorPrimaries.Ebu3213,
            _ => BitmapColorPrimaries.Unknown,
        };
}
