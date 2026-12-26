namespace Beutl.Engine;

/// <summary>
/// Marks an <see cref="EngineObject"/> that consumes content flowing into it on the timeline.
/// </summary>
/// <remarks>
/// Adding an object that implements this interface to an element automatically inserts a PortalObject before it.
/// </remarks>
public interface IFlowOperator { }

/// <summary>
/// Opts a flow operator into the timeline's missing-input warning by describing the input it needs.
/// </summary>
/// <remarks>
/// <para>
/// Implement this interface alongside <see cref="IFlowOperator"/> to show an actionable warning on the
/// operator's timeline clip while no compatible input reaches it anywhere in the clip's range. Operators that
/// implement only <see cref="IFlowOperator"/> keep working without a warning.
/// </para>
/// <para>
/// A compatible input may arrive through a Portal, earlier same-element objects, or the operator's own nested
/// content. Once it reaches the operator during any part of its clip, the warning clears using the same rules as
/// the built-in flow operators.
/// </para>
/// </remarks>
public interface IFlowInputOperator : IFlowOperator
{
    /// <summary>
    /// Gets the kind of input the operator needs to receive.
    /// </summary>
    /// <remarks>
    /// Return <see cref="FlowInputKind.None"/> when the operator has no input requirement; the timeline then
    /// skips its missing-input warning.
    /// </remarks>
    FlowInputKind RequiredInput { get; }

    /// <summary>
    /// Gets the kinds of input the operator consumes and hides from operators after it.
    /// </summary>
    /// <remarks>Defaults to <see cref="RequiredInput"/>.</remarks>
    FlowInputKind ConsumedInputs => RequiredInput;

    /// <summary>
    /// Gets whether the operator's own nested content currently supplies its input.
    /// </summary>
    /// <remarks>Defaults to <see langword="false"/>.</remarks>
    bool HasNestedInput => false;

    /// <summary>
    /// Gets the warning shown when the operator has no compatible input.
    /// </summary>
    /// <remarks>
    /// The message is formatted with the operator's localized display name as argument 0.
    /// </remarks>
    string MissingInputMessage { get; }
}

/// <summary>
/// Identifies a kind of content that can flow between timeline objects.
/// </summary>
[Flags]
public enum FlowInputKind
{
    None = 0,
    Drawable = 1,
    Object3D = 2,
    Light3D = 4,
    Sound = 8,
    Any = Drawable | Object3D | Light3D | Sound,
}
