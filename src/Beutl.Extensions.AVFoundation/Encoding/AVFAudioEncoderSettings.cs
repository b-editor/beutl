using System.ComponentModel.DataAnnotations;
using Beutl.Language;
using Beutl.Media.Encoding;

namespace Beutl.Extensions.AVFoundation.Encoding;

public sealed class AVFAudioEncoderSettings : AudioEncoderSettings
{
    public AVFAudioEncoderSettings()
        : base(-1)
    {
        ScanProperties<AVFAudioEncoderSettings>();
    }

    [Display(Name = nameof(Strings.Codec), ResourceType = typeof(Strings))]
    public IProperty<AudioFormatType> Format { get; } = Property.CreateValue(AudioFormatType.MPEG4AAC);

    [Display(Name = nameof(Strings.BitDepth), ResourceType = typeof(Strings))]
    public IProperty<BitDepth> LinearPcmBitDepth { get; } = Property.CreateValue(BitDepth.Bits16);

    [Display(Name = nameof(Strings.BigEndian), ResourceType = typeof(Strings))]
    public IProperty<bool> LinearPcmBigEndian { get; } = Property.CreateValue(false);

    [Display(Name = nameof(Strings.FloatingPoint), ResourceType = typeof(Strings))]
    public IProperty<bool> LinearPcmFloat { get; } = Property.CreateValue(false);

    [Display(Name = nameof(Strings.NonInterleaved), ResourceType = typeof(Strings))]
    public IProperty<bool> LinearPcmNonInterleaved { get; } = Property.CreateValue(false);

    [Display(Name = nameof(Strings.EncoderQuality), ResourceType = typeof(Strings))]
    public IProperty<AudioQuality> Quality { get; } = Property.CreateValue(AudioQuality.Default);

    public override bool IsUsed(IProperty property)
    {
        bool isPcm = Format.Value == AudioFormatType.LinearPCM;
        bool isLossless = isPcm || Format.Value == AudioFormatType.AppleLossless;
        return ReferenceEquals(property, LinearPcmBitDepth) ? isLossless
            : ReferenceEquals(property, LinearPcmBigEndian) || ReferenceEquals(property, LinearPcmFloat)
                || ReferenceEquals(property, LinearPcmNonInterleaved) ? isPcm
            : !isLossless || (!ReferenceEquals(property, Bitrate) && !ReferenceEquals(property, Quality));
    }

    public override int GetClosestBitrate(int bitrate) => GetClosestBitrate(bitrate, SampleRate.Value > 0 ? SampleRate.Value : 48000);

    // The AAC of the system takes no more than this, as kAudioConverterApplicableEncodeBitRates tells it. An export with more
    // would fail.
    internal int GetClosestBitrate(int bitrate, int sampleRate)
    {
        if (Format.Value != AudioFormatType.MPEG4AAC) return bitrate;

        (int mono, int stereo, int surround) = sampleRate switch
        {
            >= 44100 => (256_000, 320_000, 768_000),
            >= 32000 => (96_000, 192_000, 448_000),
            _ => (64_000, 128_000, 320_000),
        };
        return Math.Min(bitrate, Channels.Value switch { 1 => mono, 2 => stereo, _ => surround });
    }

    public enum BitDepth
    {
        [Display(Name = "8 bit")] Bits8 = 8,
        [Display(Name = "16 bit")] Bits16 = 16,
        [Display(Name = "24 bit")] Bits24 = 24,
        [Display(Name = "32 bit")] Bits32 = 32
    }

    public enum AudioQuality
    {
        [Display(Name = nameof(Strings.Automatic), ResourceType = typeof(Strings))] Default = -1,
        [Display(Name = nameof(Strings.EncoderQuality_Lowest), ResourceType = typeof(Strings))] Min = 0,
        [Display(Name = nameof(Strings.EncoderQuality_Low), ResourceType = typeof(Strings))] Low = 32, // 0x00000020
        [Display(Name = nameof(Strings.EncoderQuality_Standard), ResourceType = typeof(Strings))] Medium = 64, // 0x00000040
        [Display(Name = nameof(Strings.EncoderQuality_High), ResourceType = typeof(Strings))] High = 96, // 0x00000060
        [Display(Name = nameof(Strings.EncoderQuality_Highest), ResourceType = typeof(Strings))] Max = 127, // 0x0000007F
    }

    public enum AudioFormatType
    {
        [Display(Name = "MP1")] MPEGLayer1 = 778924081, // 0x2E6D7031
        [Display(Name = "MP2")] MPEGLayer2 = 778924082, // 0x2E6D7032
        [Display(Name = "MP3")] MPEGLayer3 = 778924083, // 0x2E6D7033
        Audible = 1096107074, // 0x41554442
        MACE3 = 1296122675, // 0x4D414333
        MACE6 = 1296122678, // 0x4D414336
        QDesign2 = 1363430706, // 0x51444D32
        QDesign = 1363430723, // 0x51444D43
        QUALCOMM = 1365470320, // 0x51636C70
        [Display(Name = "AAC")] MPEG4AAC = 1633772320, // 0x61616320
        [Display(Name = "AAC-ELD")] MPEG4AAC_ELD = 1633772389, // 0x61616365
        [Display(Name = "AAC-ELD SBR")] MPEG4AAC_ELD_SBR = 1633772390, // 0x61616366
        [Display(Name = "AAC-ELD v2")] MPEG4AAC_ELD_V2 = 1633772391, // 0x61616367
        [Display(Name = "HE-AAC")] MPEG4AAC_HE = 1633772392, // 0x61616368
        [Display(Name = "AAC-LD")] MPEG4AAC_LD = 1633772396, // 0x6161636C
        [Display(Name = "HE-AAC v2")] MPEG4AAC_HE_V2 = 1633772400, // 0x61616370
        MPEG4AAC_Spatial = 1633772403, // 0x61616373
        [Display(Name = "AC-3")] AC3 = 1633889587, // 0x61632D33
        AES3 = 1634038579, // 0x61657333
        [Display(Name = "Apple Lossless")] AppleLossless = 1634492771, // 0x616C6163
        ALaw = 1634492791, // 0x616C6177
        ParameterValueStream = 1634760307, // 0x61707673
        CAC3 = 1667326771, // 0x63616333
        MPEG4CELP = 1667591280, // 0x63656C70
        MPEG4HVXC = 1752594531, // 0x68767863
        iLBC = 1768710755, // 0x696C6263
        AppleIMA4 = 1768775988, // 0x696D6134
        [Display(Name = "PCM")] LinearPCM = 1819304813, // 0x6C70636D
        MIDIStream = 1835623529, // 0x6D696469
        DVIIntelIMA = 1836253201, // 0x6D730011
        MicrosoftGSM = 1836253233, // 0x6D730031
        AMR = 1935764850, // 0x73616D72
        TimeCode = 1953066341, // 0x74696D65
        MPEG4TwinVQ = 1953986161, // 0x74777671
        ULaw = 1970037111, // 0x756C6177
    }
}
