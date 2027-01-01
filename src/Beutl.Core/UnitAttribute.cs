namespace Beutl;

public enum PropertyUnit
{
    Percent,
    Degrees,
    Ratio,
    Pixels,
    Megabytes,
    Gibibytes,
    FramesPerSecond,
    Seconds,
    Milliseconds
}

[AttributeUsage(AttributeTargets.Property, Inherited = true, AllowMultiple = false)]
public sealed class UnitAttribute(PropertyUnit unit) : Attribute
{
    public PropertyUnit Unit { get; } = unit;
}
