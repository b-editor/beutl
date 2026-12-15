using System.Text.Json;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Serialization;

namespace Beutl.ProjectSystem;

public sealed partial class SceneParameter : Hierarchical, INotifyEdited
{
    public SceneParameter()
    {
        ScanProperties<SceneParameter>();
        Id.ValueChanged += RaiseEdited;
        Name.ValueChanged += RaiseEdited;
        ValueKind.Edited += RaiseEdited;
        DefaultJson.Edited += RaiseEdited;
        Targets.Edited += RaiseEdited;
    }

    public IProperty<string> ValueKind { get; } = Property.CreateValue(string.Empty);

    public IProperty<string> DefaultJson { get; } = Property.CreateValue(string.Empty);

    public IListProperty<SceneParameterTarget> Targets { get; } = new ListProperty<SceneParameterTarget>();

    public event EventHandler? Edited;

    public string GetDefaultJson() => DefaultJson.Value;

    private void RaiseEdited(object? sender, EventArgs args) => Edited?.Invoke(this, args);
}

public sealed partial class SceneParameterTarget : Hierarchical, INotifyEdited
{
    public SceneParameterTarget()
    {
        ScanProperties<SceneParameterTarget>();
        ObjectId.Edited += RaiseEdited;
        PropertyName.Edited += RaiseEdited;
    }

    public IProperty<Guid> ObjectId { get; } = Property.CreateValue(Guid.Empty);

    public IProperty<string> PropertyName { get; } = Property.CreateValue(string.Empty);

    public event EventHandler? Edited;

    private void RaiseEdited(object? sender, EventArgs args) => Edited?.Invoke(this, args);
}

public sealed partial class SceneParameterOverride : Hierarchical, INotifyEdited
{
    public SceneParameterOverride()
    {
        ScanProperties<SceneParameterOverride>();
        SourceSceneId.Edited += RaiseEdited;
        ParameterId.Edited += RaiseEdited;
        JsonValue.Edited += RaiseEdited;
        Animation.Edited += RaiseEdited;
    }

    public IProperty<Guid> SourceSceneId { get; } = Property.CreateValue(Guid.Empty);

    public IProperty<Guid> ParameterId { get; } = Property.CreateValue(Guid.Empty);

    public IProperty<string> JsonValue { get; } = Property.CreateValue(string.Empty);

    public event EventHandler? Edited;

    public IProperty<SceneParameterAnimation?> Animation { get; } = Property.CreateValue<SceneParameterAnimation?>();

    public string GetJsonValue()
        => Animation.Value?.GetInputProperty() is { } input && SceneParameterValue.TryEncode(input.ValueType, input.Value, out string json)
            ? json : JsonValue.Value;

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);
        if (Animation.Value is not null)
            context.SetValue(nameof(JsonValue), GetJsonValue());
    }

    private void RaiseEdited(object? sender, EventArgs args) => Edited?.Invoke(this, args);
}

/// <summary>The JSON representation shared by the inspector and editing tools for supported scene parameter values.</summary>
public static class SceneParameterValue
{
    // These names are part of the scene format. Do not store assembly-qualified CLR names.
    private static readonly IReadOnlyDictionary<string, Type> s_types = new Dictionary<string, Type>
    {
        ["text"] = typeof(string),
        ["boolean"] = typeof(bool),
        ["int32"] = typeof(int),
        ["single"] = typeof(float),
        ["double"] = typeof(double),
        ["color"] = typeof(Color),
        ["point"] = typeof(Point),
        ["size"] = typeof(Size),
        ["pixelSize"] = typeof(PixelSize),
        ["vector"] = typeof(Vector),
    };

    internal static string? GetKind(Type type)
        => s_types.FirstOrDefault(pair => pair.Value == type).Key;

    internal static Type? GetValueType(string kind)
        => s_types.GetValueOrDefault(kind);

    public static bool TryEncode(Type type, object? value, out string json)
    {
        json = string.Empty;
        if (GetKind(type) is null || !IsValidValue(type, value)) return false;
        try
        {
            json = value switch
            {
                Color color => JsonSerializer.Serialize(color.ToString()),
                _ => JsonSerializer.Serialize(value, type),
            };
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool IsValidValue(Type type, object? value)
        => value?.GetType() == type && (value switch
        {
            float number => float.IsFinite(number),
            double precise => double.IsFinite(precise),
            Point point => float.IsFinite(point.X) && float.IsFinite(point.Y),
            Size size => float.IsFinite(size.Width) && float.IsFinite(size.Height),
            Vector vector => float.IsFinite(vector.X) && float.IsFinite(vector.Y),
            _ => true,
        });

    public static bool TryDecode(Type type, string json, out object? value)
    {
        value = null;
        if (GetKind(type) is null) return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Null) return false;

            if (type == typeof(Color))
            {
                if (root.ValueKind != JsonValueKind.String || !Color.TryParse(root.GetString()!, out Color color))
                    return false;
                value = color;
            }
            else
            {
                value = root.Deserialize(type);
            }

            return value is not null && TryEncode(type, value, out _);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or NotSupportedException or FormatException or OverflowException)
        {
            return false;
        }
    }
}
