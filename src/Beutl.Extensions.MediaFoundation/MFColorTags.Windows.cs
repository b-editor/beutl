using Beutl.Media;
using Vortice.MediaFoundation;

#if MF_BUILD_IN
namespace Beutl.Embedding.MediaFoundation.Decoding;
#else
namespace Beutl.Extensions.MediaFoundation.Decoding;
#endif

// The Media Foundation calls behind MFColorTags. Codecov ignores this file, so keep anything that does not need a media
// type in MFColorTags.cs, where tests on any OS reach it.
internal static partial class MFColorTags
{
    internal static VideoColorTags Read(IMFMediaType type)
    {
        var container = ReadAttributes(type);
        // The processed YUY2 type can drop a BT.2020 matrix and replace its transfer with BT.709.
        // The MP4 source provides the original Annex B SPS and PPS on the native H.264 type.
        if (type.GetGUID(MediaTypeAttributeKeys.Subtype, out Guid subtype).Success && subtype == VideoFormatGuids.H264
            && type.GetBlobSize(MediaTypeAttributeKeys.MpegSequenceHeader, out uint size).Success && size > 0)
        {
            byte[] header = new byte[size];
            if (type.GetBlob(MediaTypeAttributeKeys.MpegSequenceHeader, header).Success)
                return Merge(container, H264ColorTags.Read(header));
        }

        return Merge(container, default);
    }

    private static VideoColorTags ReadAttributes(IMFMediaType type)
    {
        var transfer = (VideoTransferFunction)MediaFactory.MFGetAttributeUInt32(
            type, MediaTypeAttributeKeys.TransferFunction, 0);

        return new VideoColorTags(
            Matrix: ToMatrix((VideoTransferMatrix)MediaFactory.MFGetAttributeUInt32(
                type, MediaTypeAttributeKeys.YuvMatrix, 0)),
            Range: ToRange((NominalRange)MediaFactory.MFGetAttributeUInt32(
                type, MediaTypeAttributeKeys.VideoNominalRange, 0)),
            Transfer: ToTransfer(transfer),
            Primaries: ToPrimaries((VideoPrimaries)MediaFactory.MFGetAttributeUInt32(
                type, MediaTypeAttributeKeys.VideoPrimaries, 0)));
    }

    // Untagged settings leave the type untagged. Input YUV pixels already match these output tags, and BgraToI420
    // writes the limited range that the YCbCr defaults declare.
    internal static void Apply(IMFMediaType type, VideoColorTags color)
    {
        if (color.Matrix == VideoColorMatrix.Unknown)
            return;

        type.Set(MediaTypeAttributeKeys.VideoPrimaries, (uint)(color.Primaries == BitmapColorPrimaries.Rec2020
            ? VideoPrimaries.Bt2020 : VideoPrimaries.Bt709)).CheckError();
        type.Set(MediaTypeAttributeKeys.TransferFunction, (uint)(color.Transfer == BitmapColorTransfer.Srgb
            ? VideoTransferFunction.FuncSRGB : VideoTransferFunction.Func709)).CheckError();
        type.Set(MediaTypeAttributeKeys.VideoNominalRange, (uint)NominalRange.Range16_235).CheckError();
        type.Set(MediaTypeAttributeKeys.YuvMatrix, (uint)(color.Matrix == VideoColorMatrix.Bt601
            ? VideoTransferMatrix.Bt601 : VideoTransferMatrix.Bt709)).CheckError();
    }
}
