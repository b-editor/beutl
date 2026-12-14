using Beutl.Media;

namespace Beutl.ProjectSystem;

/// <summary>One instance's value for a <see cref="SceneParameter"/> of the scene its Drawable references.</summary>
/// <remarks>
/// The override applies to its own <see cref="SceneDrawable"/> only: the referenced scene and
/// every other instance of it keep the parameter's default while this instance evaluates with
/// the override. Set the slot <see cref="Kind"/> selects; the factory methods do both.
/// </remarks>
public sealed partial class SceneParameterOverride : Hierarchical, INotifyEdited
{
    public SceneParameterOverride()
    {
        ScanProperties<SceneParameterOverride>();
        foreach (IProperty property in Properties)
        {
            property.Edited += OnPropertyEdited;
        }
    }

    public event EventHandler? Edited;

    private void OnPropertyEdited(object? sender, EventArgs e) => Edited?.Invoke(sender, e);

    /// <summary>The <see cref="SceneParameter.ParameterName"/> this override supplies.</summary>
    public IProperty<string> ParameterName { get; } = new ValueOnlyProperty<string>(string.Empty)
    {
        Coerce = static (_, value) => value ?? string.Empty
    };

    /// <summary>Which value slot holds this override's value.</summary>
    public IProperty<SceneParameterValueKind> Kind { get; } = Property.CreateValue(SceneParameterValueKind.String);

    public IProperty<string> StringValue { get; } = new ValueOnlyProperty<string>(string.Empty)
    {
        Coerce = static (_, value) => value ?? string.Empty
    };

    public IProperty<double> NumberValue { get; } = Property.CreateValue(0d);

    public IProperty<bool> BoolValue { get; } = Property.CreateValue(false);

    public IProperty<Color> ColorValue { get; } = Property.CreateValue<Color>(default);

    public static SceneParameterOverride Create(string parameterName, string value)
    {
        ArgumentNullException.ThrowIfNull(parameterName);
        ArgumentNullException.ThrowIfNull(value);
        var result = new SceneParameterOverride { ParameterName = { Value = parameterName } };
        result.Kind.Value = SceneParameterValueKind.String;
        result.StringValue.Value = value;
        return result;
    }

    public static SceneParameterOverride Create(string parameterName, double value)
    {
        ArgumentNullException.ThrowIfNull(parameterName);
        var result = new SceneParameterOverride { ParameterName = { Value = parameterName } };
        result.Kind.Value = SceneParameterValueKind.Number;
        result.NumberValue.Value = value;
        return result;
    }

    public static SceneParameterOverride Create(string parameterName, float value)
        => Create(parameterName, (double)value);

    public static SceneParameterOverride Create(string parameterName, int value)
        => Create(parameterName, (double)value);

    public static SceneParameterOverride Create(string parameterName, bool value)
    {
        ArgumentNullException.ThrowIfNull(parameterName);
        var result = new SceneParameterOverride { ParameterName = { Value = parameterName } };
        result.Kind.Value = SceneParameterValueKind.Bool;
        result.BoolValue.Value = value;
        return result;
    }

    public static SceneParameterOverride Create(string parameterName, Color value)
    {
        ArgumentNullException.ThrowIfNull(parameterName);
        var result = new SceneParameterOverride { ParameterName = { Value = parameterName } };
        result.Kind.Value = SceneParameterValueKind.Color;
        result.ColorValue.Value = value;
        return result;
    }

    internal object? GetValue() => Kind.Value switch
    {
        SceneParameterValueKind.Number => NumberValue.Value,
        SceneParameterValueKind.Bool => BoolValue.Value,
        SceneParameterValueKind.Color => ColorValue.Value,
        _ => StringValue.Value
    };
}
