using Beutl.Media;
using Vortice.MediaFoundation;

#if MF_BUILD_IN
namespace Beutl.Embedding.MediaFoundation.Decoding;
#else
namespace Beutl.Extensions.MediaFoundation.Decoding;
#endif

// Translates between Media Foundation's color attributes and Beutl's color tags. The members that work on a media
// type need Windows and are in MFColorTags.Windows.cs.
internal static partial class MFColorTags
{
    internal static VideoColorTags Merge(VideoColorTags container, VideoColorTags stream)
    {
        // YUY2 is 8-bit SDR. Keep the HDR signal until the effective transfer is known.
        var transfer = container.Transfer == BitmapColorTransfer.Unknown ? stream.Transfer : container.Transfer;
        if (transfer is BitmapColorTransfer.Pq or BitmapColorTransfer.Hlg)
            return default;

        return new VideoColorTags(transfer,
            container.Primaries == BitmapColorPrimaries.Unknown ? stream.Primaries : container.Primaries,
            container.Matrix == VideoColorMatrix.Unknown ? stream.Matrix : container.Matrix,
            container.Range == VideoColorRange.Unknown ? stream.Range : container.Range);
    }

    private static VideoColorMatrix ToMatrix(VideoTransferMatrix matrix) => matrix switch
    {
        VideoTransferMatrix.Bt709 => VideoColorMatrix.Bt709,
        VideoTransferMatrix.Bt601 => VideoColorMatrix.Bt601,
        VideoTransferMatrix.Bt202010 or VideoTransferMatrix.Bt202012 => VideoColorMatrix.Bt2020,
        _ => VideoColorMatrix.Unknown,
    };

    private static VideoColorRange ToRange(NominalRange range) => range switch
    {
        NominalRange.Range0_255 => VideoColorRange.Full,
        NominalRange.Range16_235 => VideoColorRange.Limited,
        _ => VideoColorRange.Unknown,
    };

    internal static BitmapColorTransfer ToTransfer(VideoTransferFunction transfer) => transfer switch
    {
        VideoTransferFunction.Func2084 => BitmapColorTransfer.Pq,
        VideoTransferFunction.FuncHlg => BitmapColorTransfer.Hlg,
        VideoTransferFunction.Func10 => BitmapColorTransfer.Linear,
        VideoTransferFunction.Func22 => BitmapColorTransfer.TwoDotTwo,
        VideoTransferFunction.Func28 => BitmapColorTransfer.Gamma28,
        VideoTransferFunction.Func709 => BitmapColorTransfer.Bt709,
        VideoTransferFunction.Func2020 or VideoTransferFunction.Func2020Const => BitmapColorTransfer.Rec2020,
        VideoTransferFunction.Func240m => BitmapColorTransfer.Smpte240M,
        VideoTransferFunction.FuncSRGB => BitmapColorTransfer.Srgb,
        _ => BitmapColorTransfer.Unknown,
    };

    private static BitmapColorPrimaries ToPrimaries(VideoPrimaries primaries) => primaries switch
    {
        VideoPrimaries.Bt709 => BitmapColorPrimaries.Bt709,
        VideoPrimaries.Bt4702SysM => BitmapColorPrimaries.Bt470M,
        VideoPrimaries.Bt4702SysBG => BitmapColorPrimaries.Bt470BG,
        VideoPrimaries.Smpte170m or VideoPrimaries.SmpteC => BitmapColorPrimaries.Smpte170M,
        VideoPrimaries.Smpte240m => BitmapColorPrimaries.Smpte240M,
        VideoPrimaries.Ebu3213 => BitmapColorPrimaries.Ebu3213,
        VideoPrimaries.Bt2020 => BitmapColorPrimaries.Rec2020,
        VideoPrimaries.Xyz => BitmapColorPrimaries.Xyz,
        VideoPrimaries.DciP3 => BitmapColorPrimaries.Smpte431,
        VideoPrimaries.DisplayP3 => BitmapColorPrimaries.Dcip3,
        _ => BitmapColorPrimaries.Unknown,
    };
}
