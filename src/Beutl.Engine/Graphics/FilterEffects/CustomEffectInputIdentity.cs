using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Media;

namespace Beutl.Graphics.Effects;

/// <summary>
/// What the targets an effect segment starts with were made from, when their recording alone determines them: the
/// stamp of the nodes that recorded them and the request settings they were drawn under.
/// </summary>
/// <remarks>
/// The renderer makes one only for a segment whose inputs hold no backdrop or other target access, no callback that does
/// not declare that it follows from its targets and data, and nothing a node kept out of the render cache or recorded
/// over inputs handed to it, and only while no content was dropped for want of a target. Where the targets lie is not part of it:
/// <see cref="CustomEffectTargetInput"/> adds that.
/// </remarks>
internal sealed record CustomEffectInputSource(
    RenderInputStamp Stamp,
    RenderIntent Intent,
    RenderRequestPurpose Purpose,
    float OutputScale,
    float MaxWorkingScale,
    FusionMode FusionMode,
    RenderCacheDeviceContextIdentity DeviceContext
);

/// <summary>
/// What one target of a custom effect callback holds: what it was made from and where its pixels lie. Two equal ones
/// stand for the same pixels.
/// </summary>
internal sealed record CustomEffectTargetInput(
    CustomEffectInputSource Source,
    float WorkingScale,
    Vector DeviceGridOffset,
    int Index,
    int Count,
    RenderPlacement Allocation,
    Rect Bounds,
    Rect OriginalBounds,
    Rect? CompleteBounds,
    Rect? ContentBounds,
    TextPartTag? TextPart,
    PixelSize BackingSize,
    bool PreserveImperativeRasterPlacement,
    bool KeepDeviceFootprintOnFlush,
    bool HoldsNoPixel
);

/// <summary>What all of a callback's targets hold together. Two equal ones stand for the same pixels in every target.</summary>
internal sealed class CustomEffectTargetsInput(CustomEffectTargetInput[] targets) : IEquatable<CustomEffectTargetsInput>
{
    private readonly CustomEffectTargetInput[] _targets = targets;

    public bool Equals(CustomEffectTargetsInput? other) =>
        other is not null && _targets.AsSpan().SequenceEqual(other._targets);

    public override bool Equals(object? obj) => obj is CustomEffectTargetsInput other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (CustomEffectTargetInput target in _targets)
            hash.Add(target);
        return hash.ToHashCode();
    }
}
