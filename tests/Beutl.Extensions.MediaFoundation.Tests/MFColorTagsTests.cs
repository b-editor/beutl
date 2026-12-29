using Beutl.Embedding.MediaFoundation.Decoding;
using Beutl.Media;
using Vortice.MediaFoundation;

namespace Beutl.Extensions.MediaFoundation.Tests;

[TestFixture]
public class MFColorTagsTests
{
    // H.273 tables 2, 3 and 4: the code points that have a tag in Beutl. The others are reserved, unspecified or without a
    // tag, such as the logarithmic transfers and the FCC, SMPTE 240M and YCgCo matrices.
    private static readonly Dictionary<int, BitmapColorPrimaries> s_primaries = new()
    {
        [1] = BitmapColorPrimaries.Bt709,
        [4] = BitmapColorPrimaries.Bt470M,
        [5] = BitmapColorPrimaries.Bt470BG,
        [6] = BitmapColorPrimaries.Smpte170M,
        [7] = BitmapColorPrimaries.Smpte240M,
        [8] = BitmapColorPrimaries.Film,
        [9] = BitmapColorPrimaries.Rec2020,
        [10] = BitmapColorPrimaries.Xyz, // SMPTE ST 428-1
        [11] = BitmapColorPrimaries.Smpte431, // RP 431-2, DCI-P3
        [12] = BitmapColorPrimaries.Dcip3, // EG 432-1, P3-D65
        [22] = BitmapColorPrimaries.Ebu3213,
    };

    private static readonly Dictionary<int, BitmapColorTransfer> s_transfers = new()
    {
        [1] = BitmapColorTransfer.Bt709,
        [4] = BitmapColorTransfer.TwoDotTwo,
        [5] = BitmapColorTransfer.Gamma28,
        [6] = BitmapColorTransfer.Bt709, // SMPTE 170M has the BT.709 curve.
        [7] = BitmapColorTransfer.Smpte240M,
        [8] = BitmapColorTransfer.Linear,
        [13] = BitmapColorTransfer.Srgb,
        [14] = BitmapColorTransfer.Rec2020, // 10-bit
        [15] = BitmapColorTransfer.Rec2020, // 12-bit
        [16] = BitmapColorTransfer.Pq,
        [17] = BitmapColorTransfer.Smpte428,
        [18] = BitmapColorTransfer.Hlg,
    };

    private static readonly Dictionary<int, VideoColorMatrix> s_matrices = new()
    {
        [0] = VideoColorMatrix.Identity,
        [1] = VideoColorMatrix.Bt709,
        [5] = VideoColorMatrix.Bt601, // BT.470 System B, G
        [6] = VideoColorMatrix.Bt601, // SMPTE 170M
        [9] = VideoColorMatrix.Bt2020, // non-constant luminance
        [10] = VideoColorMatrix.Bt2020, // constant luminance
    };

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

        // The same holds without a colour description, where the range is the only tag.
        byte[] rangeOnly = new H264Sps { ColourDescriptionPresent = false }.ToAnnexB();
        for (int length = 0; length < rangeOnly.Length; length++)
        {
            Assert.That(H264ColorTags.Read(rangeOnly.AsSpan(0, length)), Is.EqualTo(default(VideoColorTags)),
                $"Range only, length {length}");
        }
    }

    // The functions of MFVideoTransferFunction. Merge can only clear the tags of an HDR video if PQ and HLG stay.
    [TestCase(VideoTransferFunction.Func2084, BitmapColorTransfer.Pq)]
    [TestCase(VideoTransferFunction.FuncHlg, BitmapColorTransfer.Hlg)]
    [TestCase(VideoTransferFunction.Func10, BitmapColorTransfer.Linear)]
    [TestCase(VideoTransferFunction.Func22, BitmapColorTransfer.TwoDotTwo)]
    [TestCase(VideoTransferFunction.Func28, BitmapColorTransfer.Gamma28)]
    [TestCase(VideoTransferFunction.Func709, BitmapColorTransfer.Bt709)]
    [TestCase(VideoTransferFunction.Func2020, BitmapColorTransfer.Rec2020)]
    [TestCase(VideoTransferFunction.Func2020Const, BitmapColorTransfer.Rec2020)]
    [TestCase(VideoTransferFunction.Func240m, BitmapColorTransfer.Smpte240M)]
    [TestCase(VideoTransferFunction.FuncSRGB, BitmapColorTransfer.Srgb)]
    [TestCase((VideoTransferFunction)0, BitmapColorTransfer.Unknown)]
    public void ToTransfer_MapsTheMediaFoundationFunctions(VideoTransferFunction function, BitmapColorTransfer transfer)
    {
        Assert.That(MFColorTags.ToTransfer(function), Is.EqualTo(transfer));
    }

    [Test]
    public void Sps_MapsEveryColourCodeOfH273()
    {
        Assert.Multiple(() =>
        {
            for (int code = 0; code <= 255; code++)
            {
                // One field takes the code, and the other two stay BT.709.
                H264Sps[] streams =
                [
                    new() { ColourPrimaries = code },
                    new() { TransferCharacteristics = code },
                    new() { MatrixCoefficients = code },
                ];
                foreach (H264Sps sps in streams)
                {
                    Assert.That(H264ColorTags.Read(sps.ToAnnexB()), Is.EqualTo(TagsOf(sps)),
                        $"Codes {sps.ColourPrimaries}/{sps.TransferCharacteristics}/{sps.MatrixCoefficients}");
                }
            }
        });
    }

    // The colour tags of the VUI are read whatever syntax comes before them. Every optional part of the SPS and the VUI
    // moves them to another bit position, and some put emulation prevention bytes in front of them.
    [Test]
    public void Sps_ReadsColourAfterEveryCombinationOfOptionalSyntax()
    {
        (string Name, Func<H264Sps, H264Sps> Apply)[] profiles =
        [
            ("Baseline", sps => sps with { ProfileIdc = 66 }),
            ("Main", sps => sps with { ProfileIdc = 77 }),
            ("Extended", sps => sps with { ProfileIdc = 88 }),
            ("High 4:2:0", sps => sps),
            ("High 4:0:0", sps => sps with { ChromaFormatIdc = 0 }),
            ("High 10", sps => sps with { ProfileIdc = 110, BitDepthLumaMinus8 = 2, BitDepthChromaMinus8 = 2 }),
            ("High 4:2:2", sps => sps with { ProfileIdc = 122, ChromaFormatIdc = 2 }),
            ("High 4:4:4", sps => sps with { ProfileIdc = 244, ChromaFormatIdc = 3 }),
            ("High 4:4:4 with separate planes", sps => sps with
            {
                ProfileIdc = 244, ChromaFormatIdc = 3, SeparateColourPlane = true,
                BitDepthLumaMinus8 = 6, BitDepthChromaMinus8 = 6,
            }),
            ("CAVLC 4:4:4", sps => sps with { ProfileIdc = 44, ChromaFormatIdc = 3, TransformBypass = true }),
            .. new[] { 83, 86, 118, 128, 134, 135, 138, 139 }.Select(
                (int profile) => ($"Profile {profile}", (Func<H264Sps, H264Sps>)(sps => sps with { ProfileIdc = profile }))),
        ];
        (string Name, Func<int, int[]?[]?> Lists)[] scalingMatrices =
        [
            ("no scaling matrix", _ => null),
            ("no list present", count => new int[]?[count]),
            ("lists of every kind", count => [.. Enumerable.Range(0, count).Select(i => ScalingList(i % 7, i))]),
            ("every list in full", count => [.. Enumerable.Range(0, count).Select(i => ScalingList(6, i))]),
        ];
        int[] longCycle = Alternating(255, 3);
        (string Name, Func<H264Sps, H264Sps> Apply)[] pictureOrders =
        [
            ("POC type 0", sps => sps),
            ("POC type 0 with the longest counts", sps => sps with
            {
                Log2MaxFrameNumMinus4 = 12, Log2MaxPicOrderCntLsbMinus4 = 12,
            }),
            ("POC type 1 without a cycle", sps => sps with { PicOrderCntType = 1, DeltaPicOrderAlwaysZero = true }),
            ("POC type 1 with long offsets", sps => sps with
            {
                PicOrderCntType = 1, OffsetForNonRefPic = -(1 << 29), OffsetForTopToBottomField = 1 << 29,
                OffsetsForRefFrame = [1, -1, 0, 1 << 29],
            }),
            ("POC type 1 with 255 reference frames", sps => sps with
            {
                PicOrderCntType = 1, OffsetsForRefFrame = longCycle,
            }),
            ("POC type 2", sps => sps with { PicOrderCntType = 2 }),
        ];
        (string Name, Func<H264Sps, H264Sps> Apply)[] pictures =
        [
            ("progressive", sps => sps),
            ("progressive and cropped", sps => sps with { FrameCrop = (0, 0, 0, 4), Direct8x8Inference = false }),
            ("field pictures", sps => sps with { FrameMbsOnly = false, FrameCrop = (0, 0, 0, 2) }),
            ("MBAFF with a large crop", sps => sps with
            {
                FrameMbsOnly = false, MbAdaptiveFrameField = true, FrameCrop = (1023, 511, 255, 127),
                PicWidthInMbsMinus1 = 479, PicHeightInMapUnitsMinus1 = 134,
                MaxNumRefFrames = 16, GapsInFrameNumAllowed = true,
            }),
        ];
        (string Name, Func<H264Sps, H264Sps> Apply)[] vuiStarts =
        [
            ("nothing before the signal type", sps => sps),
            ("square pixels and overscan", sps => sps with { AspectRatioIdc = 1, OverscanAppropriate = false }),
            ("extended aspect ratio", sps => sps with
            {
                AspectRatioIdc = 255, SampleAspectRatio = (64, 45), OverscanAppropriate = true,
            }),
            ("zero aspect ratio and timing", sps => sps with { AspectRatioIdc = 255, TimingInfo = (1, 60) }),
            ("overscan and timing", sps => sps with
            {
                OverscanAppropriate = true, VideoFormat = 0, TimingInfo = (1001, 60000),
            }),
        ];
        (string Name, Func<H264Sps, H264Sps> Apply, Func<H264Sps, VideoColorTags> Expected)[] signals =
        [
            ("colour description", sps => sps, TagsOf),
            ("full range", sps => sps with { VideoFullRange = true }, TagsOf),
            ("no colour description", sps => sps with { ColourDescriptionPresent = false },
                _ => new VideoColorTags { Range = VideoColorRange.Limited }),
            ("full range without colour description",
                sps => sps with { ColourDescriptionPresent = false, VideoFullRange = true },
                _ => new VideoColorTags { Range = VideoColorRange.Full }),
            ("no video signal type", sps => sps with { VideoSignalTypePresent = false }, _ => default),
            ("no VUI", sps => sps with { VuiParametersPresent = false }, _ => default),
        ];
        (int Primaries, int Transfer, int Matrix)[] colours =
        [
            (1, 1, 1), (6, 6, 6), (9, 14, 9), (12, 13, 0), (5, 4, 5), (22, 18, 10),
        ];

        int count = 0;
        int escaped = 0;
        foreach (var profile in profiles)
        {
            H264Sps profiled = profile.Apply(new H264Sps());
            foreach (var scaling in profiled.HasChromaFields ? scalingMatrices : scalingMatrices[..1])
            {
                H264Sps scaled = profiled with { ScalingLists = scaling.Lists(profiled.ScalingListCount) };
                foreach (var order in pictureOrders)
                    foreach (var picture in pictures)
                        foreach (var start in vuiStarts)
                            foreach (var signal in signals)
                            {
                                var colour = colours[count++ % colours.Length];
                                H264Sps sps = signal.Apply(start.Apply(picture.Apply(order.Apply(scaled with
                                {
                                    ColourPrimaries = colour.Primaries,
                                    TransferCharacteristics = colour.Transfer,
                                    MatrixCoefficients = colour.Matrix,
                                }))));
                                byte[] stream = sps.ToAnnexB();
                                if (stream.AsSpan(5).IndexOf([(byte)0, (byte)0, (byte)3]) >= 0)
                                    escaped++;

                                VideoColorTags expected = signal.Expected(sps);
                                VideoColorTags actual = H264ColorTags.Read(stream);
                                if (actual != expected)
                                {
                                    Assert.Fail($"{profile.Name}, {scaling.Name}, {order.Name}, {picture.Name}, "
                                        + $"{start.Name}, {signal.Name}, codes {colour}: {actual}, not {expected}");
                                }
                            }
            }
        }

        Assert.That(escaped, Is.GreaterThan(0), "No combination needed an emulation prevention byte.");
    }

    // The largest value that H.264 allows for each field, and one more (sections 7.4.2.1.1 and E.2.1).
    [Test]
    public void Sps_ValuesOutOfRange_SupplyNoTags()
    {
        (string Field, H264Sps Largest, H264Sps TooLarge)[] fields =
        [
            ("seq_parameter_set_id", new() { SeqParameterSetId = 31 }, new() { SeqParameterSetId = 32 }),
            ("chroma_format_idc", new() { ChromaFormatIdc = 3 }, new() { ChromaFormatIdc = 4 }),
            ("bit_depth_luma_minus8", new() { BitDepthLumaMinus8 = 6 }, new() { BitDepthLumaMinus8 = 7 }),
            ("bit_depth_chroma_minus8", new() { BitDepthChromaMinus8 = 6 }, new() { BitDepthChromaMinus8 = 7 }),
            ("log2_max_frame_num_minus4", new() { Log2MaxFrameNumMinus4 = 12 }, new() { Log2MaxFrameNumMinus4 = 13 }),
            ("pic_order_cnt_type", new() { PicOrderCntType = 2 }, new() { PicOrderCntType = 3 }),
            ("log2_max_pic_order_cnt_lsb_minus4",
                new() { Log2MaxPicOrderCntLsbMinus4 = 12 }, new() { Log2MaxPicOrderCntLsbMinus4 = 13 }),
            ("num_ref_frames_in_pic_order_cnt_cycle",
                new() { PicOrderCntType = 1, OffsetsForRefFrame = new int[255] },
                new() { PicOrderCntType = 1, OffsetsForRefFrame = new int[256] }),
        ];

        Assert.Multiple(() =>
        {
            foreach (var (field, largest, tooLarge) in fields)
            {
                Assert.That(H264ColorTags.Read(largest.ToAnnexB()), Is.EqualTo(TagsOf(largest)), field);
                Assert.That(H264ColorTags.Read(tooLarge.ToAnnexB()), Is.EqualTo(default(VideoColorTags)), field);
            }
        });
    }

    // Annex A and the annexes for scalable and multiview video define no such profile_idc.
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(99)]
    [TestCase(101)]
    [TestCase(255)]
    public void Sps_UnknownProfile_SuppliesNoTags(int profileIdc)
    {
        Assert.That(H264ColorTags.Read(new H264Sps { ProfileIdc = profileIdc }.ToAnnexB()),
            Is.EqualTo(default(VideoColorTags)));
    }

    [Test]
    public void Sps_IsReadAmongOtherNalUnits()
    {
        var sps = new H264Sps();
        byte[] accessUnitDelimiter = [0, 0, 0, 1, 0x09, 0xF0];
        byte[] sei = [0, 0, 1, 0x06, 0x05, 0x01, 0xAA, 0x80];
        byte[] pictureParameterSet = [0, 0, 1, 0x68, 0xEB, 0xE0, 0x43, 0x2C, 0x8B];

        Assert.Multiple(() =>
        {
            // nal_ref_idc is 1, 2 or 3 for an SPS.
            foreach (byte header in (byte[])[0x27, 0x47, 0x67])
            {
                byte[] unit = sps.ToAnnexB(header);
                Assert.That(H264ColorTags.Read([.. accessUnitDelimiter, .. sei, .. pictureParameterSet, .. unit]),
                    Is.EqualTo(TagsOf(sps)), $"0x{header:X2} after other units");
                // A start code of three bytes, and a unit that follows.
                Assert.That(H264ColorTags.Read([.. unit[1..], .. pictureParameterSet]),
                    Is.EqualTo(TagsOf(sps)), $"0x{header:X2} before another unit");
            }

            Assert.That(H264ColorTags.Read(sps.ToAnnexB(0x6F)), Is.EqualTo(default(VideoColorTags)), "Subset SPS");
            Assert.That(H264ColorTags.Read(sps.ToAnnexB(0x65)), Is.EqualTo(default(VideoColorTags)), "Coded slice");
            Assert.That(H264ColorTags.Read([.. pictureParameterSet, 0, 0, 1]),
                Is.EqualTo(default(VideoColorTags)), "Ends with a start code");
        });
    }

    private static VideoColorTags TagsOf(H264Sps sps) => new(
        s_transfers.GetValueOrDefault(sps.TransferCharacteristics),
        s_primaries.GetValueOrDefault(sps.ColourPrimaries),
        s_matrices.GetValueOrDefault(sps.MatrixCoefficients),
        sps.VideoFullRange ? VideoColorRange.Full : VideoColorRange.Limited);

    // The delta_scale values of one scaling list: the first six lists have 16 entries, the others 64. The syntax stops
    // reading once (lastScale + delta_scale + 256) % 256 is 0.
    private static int[]? ScalingList(int kind, int index)
    {
        int size = index < 6 ? 16 : 64;
        return kind switch
        {
            0 => null, // not present
            1 => new int[size], // 8 everywhere
            2 => [-8], // 0 at once, which selects the default matrix
            3 => [4, 4, -16], // 12, 16, 0
            4 => [127, 121], // 135, then 256 % 256
            5 => [-128, -128, -8], // 136, 8, 0
            _ => Alternating(size, 127), // 135, 8, 135, 8 and so on to the end
        };
    }

    private static int[] Alternating(int length, int value)
        => [.. Enumerable.Range(0, length).Select(i => i % 2 == 0 ? value : -value)];
}
