using Beutl.Media;

namespace Beutl.ProjectSystem;

/// <summary>A named parameter a scene exposes to the <see cref="SceneDrawable"/>s that reference it.</summary>
/// <remarks>
/// The parameter's name is the key an instance's <see cref="SceneParameterOverride"/> and an
/// expression's <c>GetProp(name)</c> use. When <see cref="TargetObjectId"/> and
/// <see cref="TargetPropertyName"/> name a property of an object in this scene, the effective
/// value replaces that property for the evaluating instance's frame alone; the stored property
/// is never written. Without a target the parameter is only readable from expressions.
/// </remarks>
public sealed partial class SceneParameter : Hierarchical, INotifyEdited
{
    public SceneParameter()
    {
        ScanProperties<SceneParameter>();
        foreach (IProperty property in Properties)
        {
            property.Edited += OnPropertyEdited;
        }
    }

    public SceneParameter(string parameterName, SceneParameterValueKind kind = SceneParameterValueKind.String)
        : this()
    {
        ArgumentNullException.ThrowIfNull(parameterName);
        ParameterName.Value = parameterName;
        Kind.Value = kind;
    }

    public event EventHandler? Edited;

    private void OnPropertyEdited(object? sender, EventArgs e) => Edited?.Invoke(sender, e);

    /// <summary>The key overrides and expressions use for this parameter.</summary>
    public IProperty<string> ParameterName { get; } = new ValueOnlyProperty<string>(string.Empty)
    {
        Coerce = static (_, value) => value ?? string.Empty
    };

    /// <summary>Which value slot holds this parameter's default.</summary>
    public IProperty<SceneParameterValueKind> Kind { get; } = Property.CreateValue(SceneParameterValueKind.String);

    /// <summary>The object in this scene whose property the effective value replaces, or null while unbound.</summary>
    public IProperty<Guid?> TargetObjectId { get; } = Property.CreateValue<Guid?>(null);

    /// <summary>The bound property's name, such as Text or Width. Empty while unbound.</summary>
    public IProperty<string> TargetPropertyName { get; } = new ValueOnlyProperty<string>(string.Empty)
    {
        Coerce = static (_, value) => value ?? string.Empty
    };

    public IProperty<string> StringValue { get; } = new ValueOnlyProperty<string>(string.Empty)
    {
        Coerce = static (_, value) => value ?? string.Empty
    };

    public IProperty<double> NumberValue { get; } = Property.CreateValue(0d);

    public IProperty<bool> BoolValue { get; } = Property.CreateValue(false);

    public IProperty<Color> ColorValue { get; } = Property.CreateValue<Color>(default);

    /// <summary>Binds this parameter to a property of an object in its scene.</summary>
    public SceneParameter Bind(Guid targetObjectId, string targetPropertyName)
    {
        ArgumentNullException.ThrowIfNull(targetPropertyName);
        TargetObjectId.Value = targetObjectId;
        TargetPropertyName.Value = targetPropertyName;
        return this;
    }

    /// <summary>Sets the string default and selects the string slot.</summary>
    public SceneParameter WithDefault(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Kind.Value = SceneParameterValueKind.String;
        StringValue.Value = value;
        return this;
    }

    /// <summary>Sets the numeric default and selects the number slot.</summary>
    public SceneParameter WithDefault(double value)
    {
        Kind.Value = SceneParameterValueKind.Number;
        NumberValue.Value = value;
        return this;
    }

    /// <summary>Sets the boolean default and selects the bool slot.</summary>
    public SceneParameter WithDefault(bool value)
    {
        Kind.Value = SceneParameterValueKind.Bool;
        BoolValue.Value = value;
        return this;
    }

    /// <summary>Sets the color default and selects the color slot.</summary>
    public SceneParameter WithDefault(Color value)
    {
        Kind.Value = SceneParameterValueKind.Color;
        ColorValue.Value = value;
        return this;
    }

    internal object? GetDefaultValue() => Kind.Value switch
    {
        SceneParameterValueKind.Number => NumberValue.Value,
        SceneParameterValueKind.Bool => BoolValue.Value,
        SceneParameterValueKind.Color => ColorValue.Value,
        _ => StringValue.Value
    };
}
