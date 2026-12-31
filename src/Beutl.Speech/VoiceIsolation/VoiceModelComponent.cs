using Beutl.Language;

namespace Beutl.Speech.VoiceIsolation;

// DPDFNet2 for 48 kHz, as Ceva publishes it.
internal sealed class VoiceModelComponent(string homeDirectory) : SpeechModelComponent(homeDirectory, "voice-isolation")
{
    public const string ModelFile = "dpdfnet2_48khz_hr.onnx";

    protected override IReadOnlyList<SpeechModelFile> Files { get; } =
    [
        new("https://huggingface.co/Ceva-IP/DPDFNet/resolve/dd6818d00f50c836fed43a6243ebe49116de5964/onnx/" + ModelFile, ModelFile, 10493337,
            "7f0575a5cec0ba4ffd8f8bd657e06d007e4ccdd955d76faab922b9d3291dc14b"),
    ];

    protected override string Version => "1";

    public override string Id => "dpdfnet";

    public override string DisplayName => "DPDFNet";

    internal override string Purpose => ComponentStrings.DpdfNet_Purpose;

    internal override string IconName => "PersonVoice";
}
