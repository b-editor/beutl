using System.ComponentModel.DataAnnotations;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Engine;
using Beutl.Language;
using static Beutl.Audio.Effects.ReverbParameters;

namespace Beutl.Audio.Effects;

[Display(Name = nameof(AudioStrings.ReverbEffect), ResourceType = typeof(AudioStrings))]
public sealed partial class ReverbEffect : AudioEffect
{
    public ReverbEffect()
    {
        ScanProperties<ReverbEffect>();
    }

    [Range(DecayMin, DecayMax)]
    [Display(Name = nameof(AudioStrings.ReverbEffect_Decay), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    [Unit(PropertyUnit.Seconds)]
    [DisplayFormat(DataFormatString = "0.00##")]
    public IExpressionProperty<float> Decay { get; } = Property.CreateAnimatable(DecayDefault);

    [Range(SizeMin, SizeMax)]
    [Display(Name = nameof(AudioStrings.ReverbEffect_Size), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Size { get; } = Property.CreateAnimatable(SizeDefault);

    [Range(DampingMin, DampingMax)]
    [Display(Name = nameof(AudioStrings.ReverbEffect_Damping), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Damping { get; } = Property.CreateAnimatable(DampingDefault);

    [Range(PreDelayMin, PreDelayMax)]
    [Display(Name = nameof(AudioStrings.ReverbEffect_PreDelay), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    [Unit(PropertyUnit.Milliseconds)]
    public IExpressionProperty<float> PreDelay { get; } = Property.CreateAnimatable(PreDelayDefault);

    [Range(MixMin, MixMax)]
    [Display(Name = nameof(AudioStrings.ReverbEffect_Mix), ResourceType = typeof(AudioStrings))]
    [SuppressResourceClassGeneration]
    [Unit(PropertyUnit.Percent)]
    public IExpressionProperty<float> Mix { get; } = Property.CreateAnimatable(MixDefault);

    public override AudioNode CreateNode(AudioContext context, AudioNode inputNode)
    {
        var node = context.AddNode(new ReverbNode
        {
            Decay = Decay,
            Size = Size,
            Damping = Damping,
            PreDelay = PreDelay,
            Mix = Mix,
        });
        context.Connect(inputNode, node);
        return node;
    }
}
