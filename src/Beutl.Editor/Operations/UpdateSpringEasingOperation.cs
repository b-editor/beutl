using Beutl.Animation.Easings;
using Beutl.Editor.Infrastructure;

namespace Beutl.Editor.Operations;

public sealed class UpdateSpringEasingOperation(
    SpringEasing easing,
    string propertyPath,
    float newValue,
    float oldValue)
    : ChangeOperation, IPropertyPathProvider, IMergableChangeOperation
{
    public CoreObject? Parent { get; set; }

    public SpringEasing Easing { get; set; } = easing;

    public string PropertyPath { get; set; } = propertyPath;

    public float NewValue { get; set; } = newValue;

    public float OldValue { get; set; } = oldValue;

    public override void Apply()
    {
        SetValue(Easing, PropertyPath, NewValue);
    }

    public override void Revert()
    {
        SetValue(Easing, PropertyPath, OldValue);
    }

    private static void SetValue(SpringEasing easing, string propertyPath, float value)
    {
        string propertyName = PropertyPathHelper.GetPropertyNameFromPath(propertyPath);

        if (!easing.TrySetParameter(propertyName, value))
        {
            throw new ArgumentException($"Unknown property name: {propertyName}", nameof(propertyPath));
        }
    }

    // float.Equals, unlike ==, treats an untouched NaN parameter as unchanged.
    public bool IsNoop => NewValue.Equals(OldValue);

    public bool TryMerge(ChangeOperation other)
    {
        if (other is not UpdateSpringEasingOperation op)
        {
            return false;
        }

        if (op.Easing != Easing)
        {
            return false;
        }

        if (op.PropertyPath != PropertyPath)
        {
            return false;
        }

        NewValue = op.NewValue;
        return true;
    }
}
