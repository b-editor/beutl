using Beutl.Engine;

namespace Beutl.NodeGraph;

/// <summary>Holds the value of a scene input that was made of a port whose value is not a property of an object.</summary>
[SuppressResourceClassGeneration]
public sealed class PortValueHolder<T> : EngineObject
{
    public PortValueHolder()
    {
        ScanProperties<PortValueHolder<T>>();
    }

    public IExpressionProperty<T> Value { get; } = Property.CreateAnimatable<T>();
}
