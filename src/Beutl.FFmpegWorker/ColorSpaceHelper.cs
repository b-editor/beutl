using Beutl.FFmpegIpc;
using Beutl.Media;
using FFmpeg.AutoGen.Abstractions;

namespace Beutl.FFmpegWorker;

// Thin FFmpeg layer over the shared Beutl.Media.BitmapColorSpaceMapping: it only converts between the
// native FFmpeg color tags and Beutl tags, and leaves building color spaces to the mapping.
internal static class ColorSpaceHelper
{
    public static bool IsHdrTransfer(AVColorTransferCharacteristic trc) =>
        BitmapColorSpaceMapping.IsHdrTransfer(ToTransfer(trc));

    public static BitmapColorSpace BuildTargetColorSpace(
        AVColorTransferCharacteristic trc,
        AVColorPrimaries primaries
    ) => BitmapColorSpaceMapping.BuildTargetColorSpace(ToTransfer(trc), ToPrimaries(primaries));

    public static BitmapColorSpace BuildHdrColorSpace(AVColorTransferCharacteristic trc, AVColorPrimaries primaries) =>
        BitmapColorSpaceMapping.BuildHdrColorSpace(ToTransfer(trc), ToPrimaries(primaries));

    public static unsafe VideoColorTags ReadTags(AVCodecParameters* codec) =>
        new(
            ToTransfer(codec->color_trc),
            ToPrimaries(codec->color_primaries),
            codec->color_space switch
            {
                AVColorSpace.AVCOL_SPC_RGB => VideoColorMatrix.Identity,
                AVColorSpace.AVCOL_SPC_BT709 => VideoColorMatrix.Bt709,
                AVColorSpace.AVCOL_SPC_BT470BG or AVColorSpace.AVCOL_SPC_SMPTE170M => VideoColorMatrix.Bt601,
                AVColorSpace.AVCOL_SPC_BT2020_NCL or AVColorSpace.AVCOL_SPC_BT2020_CL => VideoColorMatrix.Bt2020,
                _ => VideoColorMatrix.Unknown,
            },
            codec->color_range switch
            {
                AVColorRange.AVCOL_RANGE_MPEG => VideoColorRange.Limited,
                AVColorRange.AVCOL_RANGE_JPEG => VideoColorRange.Full,
                _ => VideoColorRange.Unknown,
            }
        );

    // FFColorTransfer and FFColorPrimaries carry FFmpeg's int values, so the shared table reads the native tags too.
    private static BitmapColorTransfer ToTransfer(AVColorTransferCharacteristic trc) =>
        FFColorMapping.ToBitmap((FFColorTransfer)(int)trc);

    private static BitmapColorPrimaries ToPrimaries(AVColorPrimaries primaries) =>
        FFColorMapping.ToBitmap((FFColorPrimaries)(int)primaries);

    // Only the values VideoColorDefaults returns need a mapping; the rest stay unspecified.
    public static AVColorTransferCharacteristic ToFFmpeg(BitmapColorTransfer transfer) =>
        transfer switch
        {
            BitmapColorTransfer.Srgb => AVColorTransferCharacteristic.AVCOL_TRC_IEC61966_2_1,
            BitmapColorTransfer.Bt709 => AVColorTransferCharacteristic.AVCOL_TRC_BT709,
            _ => AVColorTransferCharacteristic.AVCOL_TRC_UNSPECIFIED,
        };

    public static AVColorPrimaries ToFFmpeg(BitmapColorPrimaries primaries) =>
        primaries switch
        {
            BitmapColorPrimaries.Bt709 => AVColorPrimaries.AVCOL_PRI_BT709,
            BitmapColorPrimaries.Rec2020 => AVColorPrimaries.AVCOL_PRI_BT2020,
            _ => AVColorPrimaries.AVCOL_PRI_UNSPECIFIED,
        };

    public static AVColorSpace ToFFmpeg(VideoColorMatrix matrix) =>
        matrix switch
        {
            VideoColorMatrix.Identity => AVColorSpace.AVCOL_SPC_RGB,
            VideoColorMatrix.Bt709 => AVColorSpace.AVCOL_SPC_BT709,
            VideoColorMatrix.Bt601 => AVColorSpace.AVCOL_SPC_SMPTE170M,
            VideoColorMatrix.Bt2020 => AVColorSpace.AVCOL_SPC_BT2020_NCL,
            _ => AVColorSpace.AVCOL_SPC_UNSPECIFIED,
        };

    public static AVColorRange ToFFmpeg(VideoColorRange range) =>
        range switch
        {
            VideoColorRange.Limited => AVColorRange.AVCOL_RANGE_MPEG,
            VideoColorRange.Full => AVColorRange.AVCOL_RANGE_JPEG,
            _ => AVColorRange.AVCOL_RANGE_UNSPECIFIED,
        };
}
