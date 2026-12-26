namespace Beutl.Graphics.Effects;

/// <summary>Execution requirements of an opaque custom effect.</summary>
[Flags]
internal enum CustomFilterEffectOptions
{
    None = 0,

    /// <summary>The callback owns the recorded suffix and explicitly chooses whether and how often to execute it.</summary>
    ControlsContinuation = 1,

    /// <summary>The callback reads or replaces the enclosing composition target. Recorded as ordered target work.</summary>
    AccessesTarget = 2,

    /// <summary>
    /// The callback leaves the content where it is: it copies, flattens, crops or grows its targets in whole device
    /// pixels, draws over or around the content, and moves nothing. Its content then keeps the sub-pixel position the
    /// composition gives it, and reaches the callback on buffers laid on the device grid, whose bounds are the whole
    /// pixels the content touches. What the callback maps onto the content, such as a brush, goes on
    /// <see cref="EffectTarget.ContentBounds"/>, which it sets on the targets it makes when it knows where their
    /// content lies.
    /// </summary>
    KeepsPlacement = 4,

    /// <summary>The callback can read existing raster placements, including their device-pixel aprons.</summary>
    AcceptsMaterializedTargets = 8,

    /// <summary>
    /// What the callback leaves follows from its targets and its data alone, and it keeps work from one frame to the
    /// next for targets whose <see cref="CustomFilterEffectContext.GetInputIdentity"/> is the one they had. The
    /// recording then stamps the nodes the targets are made from, and a later callback with this option still learns
    /// whether its targets changed.
    /// </summary>
    ReusesWorkForUnchangedInput = 16,
}
