using Beutl.Embedding.MediaFoundation.Decoding;
using Beutl.Media;

namespace Beutl.Extensions.MediaFoundation.Tests;

[TestFixture]
public class MFColorTagsTests
{
    [Test]
    public void Merge_ContainerWinsPerField_AndEffectiveHdrClearsAllFields()
    {
        VideoColorTags[] colors =
        [
            default,
            new(BitmapColorTransfer.Bt709, BitmapColorPrimaries.Bt709, VideoColorMatrix.Bt709, VideoColorRange.Limited),
            new(BitmapColorTransfer.Srgb, BitmapColorPrimaries.Smpte170M, VideoColorMatrix.Bt601, VideoColorRange.Full),
            new(BitmapColorTransfer.Rec2020, BitmapColorPrimaries.Rec2020, VideoColorMatrix.Bt2020, VideoColorRange.Limited),
            new(BitmapColorTransfer.Pq, BitmapColorPrimaries.Rec2020, VideoColorMatrix.Bt2020, VideoColorRange.Full),
            new(BitmapColorTransfer.Hlg, BitmapColorPrimaries.Rec2020, VideoColorMatrix.Bt2020, VideoColorRange.Limited),
        ];

        foreach (var source in colors.Skip(1))
            foreach (var stream in colors)
                for (int mask = 0; mask < 16; mask++)
                {
                    // Overlay the same subset of known fields on an empty container and on the original stream.
                    VideoColorTags Overlay(VideoColorTags basis) => new(
                        (mask & 1) != 0 ? source.Transfer : basis.Transfer,
                        (mask & 2) != 0 ? source.Primaries : basis.Primaries,
                        (mask & 4) != 0 ? source.Matrix : basis.Matrix,
                        (mask & 8) != 0 ? source.Range : basis.Range);

                    var container = Overlay(default);
                    var expected = Overlay(stream);
                    if (expected.Transfer is BitmapColorTransfer.Pq or BitmapColorTransfer.Hlg)
                        expected = default;

                    Assert.That(MFColorTags.Merge(container, stream), Is.EqualTo(expected),
                        $"Container {container}, stream {stream}");
                }
    }

    // Baseline SPS with no VUI, no video signal, full range without colour description,
    // and limited range with all three colour description codes set to 2 (unspecified).
    [TestCase("0000016742001EFBC8", VideoColorRange.Unknown)]
    [TestCase("0000016742001EFBD004", VideoColorRange.Unknown)]
    [TestCase("0000016742001EFBD36020", VideoColorRange.Full)]
    [TestCase("0000016742001EFBD35020202020", VideoColorRange.Limited)]
    public void Sps_UnspecifiedFieldsStayUnknown(string hex, VideoColorRange range)
    {
        Assert.That(H264ColorTags.Read(Convert.FromHexString(hex)), Is.EqualTo(new VideoColorTags { Range = range }));
    }

    // Extended SAR with an escaped 00 00 01 before the colour description, and the
    // High profile Annex B sequence header (SPS + PPS) from vui-709.mp4.
    [TestCase("000000016742001EFBDFF900000301035010101020")]
    [TestCase("0000016764000AACD9465B016A020202800000030080000019078912CB00000168EBE0432C8B")]
    public void Sps_ReadsBt709(string hex)
    {
        var expected = new VideoColorTags(BitmapColorTransfer.Bt709, BitmapColorPrimaries.Bt709,
            VideoColorMatrix.Bt709, VideoColorRange.Limited);
        Assert.That(H264ColorTags.Read(Convert.FromHexString(hex)), Is.EqualTo(expected));
    }

    [TestCase("0000016764000AACD9465B016A121C12800000030080000019078912CB", BitmapColorTransfer.Rec2020)]
    [TestCase("0000016764000AACD9465B016A122012800000030080000019078912CB", BitmapColorTransfer.Pq)]
    [TestCase("0000016764000AACD9465B016A122412800000030080000019078912CB", BitmapColorTransfer.Hlg)]
    public void Sps_PreservesTransferForMerge(string hex, BitmapColorTransfer transfer)
    {
        var expected = new VideoColorTags(transfer, BitmapColorPrimaries.Rec2020,
            VideoColorMatrix.Bt2020, VideoColorRange.Limited);
        Assert.That(H264ColorTags.Read(Convert.FromHexString(hex)), Is.EqualTo(expected));
    }

    [Test]
    public void Sps_MalformedOrTruncated_ReturnsDefault()
    {
        byte[] header = Convert.FromHexString("0000016764000AACD9465B016A02020280");
        for (int length = 0; length < header.Length; length++)
        {
            Assert.That(H264ColorTags.Read(header.AsSpan(0, length)), Is.EqualTo(default(VideoColorTags)),
                $"Length {length}");
        }

        foreach (string hex in new[] { "00000168EBE0432C8B", "0000016742001E0000000000", "00000167FF0000" })
            Assert.That(H264ColorTags.Read(Convert.FromHexString(hex)), Is.EqualTo(default(VideoColorTags)), hex);
    }
}
