using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Serialization;
using Beutl.Validation;

namespace Beutl.ProjectSystem;

public sealed partial class SceneExposedProperty : Hierarchical, INotifyEdited
{
    public SceneExposedProperty()
    {
        ScanProperties<SceneExposedProperty>();
        foreach (IProperty property in Properties)
            property.Edited += (_, _) => Edited?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? Edited;

    public IProperty<Guid> ElementId { get; } = Property.CreateValue<Guid>();
    public IProperty<Guid> ObjectId { get; } = Property.CreateValue<Guid>();
    public IProperty<string> PropertyName { get; } = Property.CreateValue(string.Empty);
    public IProperty<string> DisplayName { get; } = Property.CreateValue(string.Empty);
}

public sealed partial class ScenePropertyOverride : Hierarchical, INotifyEdited
{
    public ScenePropertyOverride()
    {
        ScanProperties<ScenePropertyOverride>();
        foreach (IProperty property in Properties)
            property.Edited += (_, _) => Edited?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? Edited;

    public IProperty<Guid> ExposureId { get; } = Property.CreateValue<Guid>();
    public IProperty<string> JsonValue { get; } = Property.CreateValue(string.Empty);

    // A regular file source: the project's serializer makes it relative, and asset
    // discovery, packaging and relinking see the same instance the renderer uses.
    public IProperty<ImageSource?> SourceImage { get; } = Property.CreateValue<ImageSource?>();

    public string GetJsonValue()
        => SourceImage.Value is { HasUri: true } source ? JsonSerializer.Serialize(source.Uri.LocalPath) : JsonValue.Value;

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        if (!context.Contains(nameof(SourceImage)))
            SourceImage.Value = null;
    }
}

public partial class Scene
{
    [NotAutoSerialized]
    public IListProperty<SceneExposedProperty> ExposedProperties { get; } = Property.CreateList<SceneExposedProperty>();

    public IProperty? ResolveExposedProperty(SceneExposedProperty exposure)
    {
        var element = Children.FirstOrDefault(e => e.Id.Value == exposure.ElementId.Value);
        return element?.FindById(exposure.ObjectId.Value, includeSelf: false) is EngineObject obj
            ? obj.Properties.FirstOrDefault(p => p.Name == exposure.PropertyName.Value && ScenePropertyOverrideCodec.IsSupported(p))
            : null;
    }
}

public static class ScenePropertyOverrideCodec
{
    public static bool IsSupported(IProperty property)
    {
        if (property.GetOwnerObject() is not EngineObject owner || owner.IsBaseField(property)
            || property is IListProperty || property.Name is "ReferencedScene")
            return false;

        Type type = Nullable.GetUnderlyingType(property.ValueType) ?? property.ValueType;
        return type.IsEnum || type == typeof(string) || type == typeof(bool)
            || type == typeof(byte) || type == typeof(short) || type == typeof(ushort)
            || type == typeof(int) || type == typeof(uint) || type == typeof(long)
            || type == typeof(ulong) || type == typeof(float) || type == typeof(double)
            || type == typeof(decimal) || type == typeof(Color) || type == typeof(Point)
            || type == typeof(Size) || type == typeof(Thickness) || type == typeof(PixelSize)
            || type == typeof(ImageSource);
    }

    public static string Serialize(IProperty property) => Write(property, property.Value);

    public static bool TryNormalize(IProperty property, string jsonValue, [NotNullWhen(true)] out string? normalized)
    {
        normalized = null;
        if (!TryRead(property, jsonValue, out object? value))
            return false;
        normalized = Write(property, value);
        return true;
    }

    internal static string Write(IProperty property, object? value)
        => property.ValueType == typeof(ImageSource)
            ? JsonSerializer.Serialize(value is ImageSource { HasUri: true } source ? source.Uri.LocalPath : null)
            : JsonSerializer.Serialize(value, property.ValueType, JsonHelper.SerializerOptions);

    internal static bool TryRead(IProperty property, string jsonValue, out object? value)
    {
        value = null;
        if (!IsSupported(property) || string.IsNullOrWhiteSpace(jsonValue))
            return false;

        try
        {
            if (property.ValueType == typeof(ImageSource))
            {
                string? file = JsonSerializer.Deserialize<string>(jsonValue);
                if (file != null)
                {
                    if (!Path.IsPathFullyQualified(file))
                        return false;
                    var source = new ImageSource();
                    source.ReadFrom(UriHelper.CreateFromPath(Path.GetFullPath(file)));
                    value = source;
                }
            }
            else
            {
                value = JsonSerializer.Deserialize(jsonValue, property.ValueType, JsonHelper.SerializerOptions);
            }

            if (value is float f && !float.IsFinite(f) || value is double d && !double.IsFinite(d))
                return false;
            return property.GetValidator()?.Validate(new ValidationContext(property, null), value) is null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or FormatException)
        {
            return false;
        }
    }
}

public sealed partial class SceneDrawable
{
    [NotAutoSerialized, SuppressResourceClassGeneration]
    public IListProperty<ScenePropertyOverride> PropertyOverrides { get; } = Property.CreateList<ScenePropertyOverride>();

    // References authored by the editor normally leave the underlying value null.
    public Scene? ResolveSourceScene()
        => ReferencedScene.Expression switch
        {
            null => ReferencedScene.Value,
            IReferenceExpression { HasPropertyPath: false } reference => this.FindHierarchicalParent<Project>()?.Items
                .FirstOrDefault(item => item.Id.Value == reference.ObjectId) as Scene,
            _ => null,
        };

    public bool TrySetPropertyOverride(Guid exposureId, string jsonValue)
    {
        Scene? scene = ResolveSourceScene();
        var exposure = scene?.ExposedProperties.FirstOrDefault(p => p.Id.Value == exposureId);
        if (exposure == null || scene!.ResolveExposedProperty(exposure) is not { } property
            || !ScenePropertyOverrideCodec.TryRead(property, jsonValue, out object? decoded))
            return false;

        var image = decoded as ImageSource;
        string normalized = image is null ? ScenePropertyOverrideCodec.Write(property, decoded) : "null";
        if (PropertyOverrides.FirstOrDefault(p => p.ExposureId.Value == exposureId) is { } existing)
        {
            existing.JsonValue.Value = normalized;
            if (existing.SourceImage.Value is not { HasUri: true } oldImage
                || image is null || image.Uri != oldImage.Uri)
                existing.SourceImage.Value = image;
        }
        else
        {
            PropertyOverrides.Add(new ScenePropertyOverride
            {
                ExposureId = { Value = exposureId },
                JsonValue = { Value = normalized },
                SourceImage = { Value = image }
            });
        }
        return true;
    }

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);
        HashSet<Guid>? ids = ResolveSourceScene()?.ExposedProperties.Select(p => p.Id.Value).ToHashSet();
        ScenePropertyOverride[] included = PropertyOverrides.Where(p => ids?.Contains(p.ExposureId.Value) != false).ToArray();
        if (included.Length != 0)
            context.SetValue(nameof(PropertyOverrides), included);
    }

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        PropertyOverrides.DeserializeValue(context);
    }

    internal IReadOnlyDictionary<IProperty, object?>? ReadOverrides(Scene scene,
        Dictionary<IProperty, (string Json, object? Value)> decoded)
    {
        if (PropertyOverrides.Count == 0)
        {
            decoded.Clear();
            return null;
        }

        var values = new Dictionary<IProperty, object?>(ReferenceEqualityComparer.Instance);
        foreach (ScenePropertyOverride entry in PropertyOverrides)
        {
            var exposure = scene.ExposedProperties.FirstOrDefault(p => p.Id.Value == entry.ExposureId.Value);
            if (exposure == null || scene.ResolveExposedProperty(exposure) is not { } property)
                continue;

            if (entry.SourceImage.Value is { HasUri: true } image)
            {
                if (property.ValueType == typeof(ImageSource))
                    values[property] = image;
                continue;
            }

            // Previous files recorded only the absolute JSON value; keep reading it.
            string json = entry.JsonValue.Value;
            if (!decoded.TryGetValue(property, out var cached) || cached.Json != json)
            {
                if (!ScenePropertyOverrideCodec.TryRead(property, json, out object? value))
                    continue;
                decoded[property] = cached = (json, value);
            }
            values[property] = cached.Value;
        }
        foreach (IProperty key in decoded.Keys.Where(key => !values.ContainsKey(key)).ToArray())
            decoded.Remove(key);

        return values.Count > 0 ? values : null;
    }
}
