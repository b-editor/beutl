using System.Reactive;
using Beutl.Engine;
using Beutl.Serialization;

namespace Beutl.ProjectSystem;

public sealed partial class SceneDrawable
{
    private int _parameterOverridesVersion;

    internal int ParameterOverridesVersion => Volatile.Read(ref _parameterOverridesVersion);

    [SuppressResourceClassGeneration]
    public IListProperty<SceneParameterOverride> ParameterOverrides { get; } = new ListProperty<SceneParameterOverride>();

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);
        if (ParameterOverrides.Count == 0)
        {
            context.SetValue(nameof(ParameterOverrides), Unit.Default);
            return;
        }

        if (context is not JsonSerializationContext { IsWritingToStorage: true }
            || TryGetReferencedScene() is not { SuppressedStorageSource: null } source)
            return;

        // Only the currently resolved source is authoritative. A temporary reference failure or
        // switching to another scene must not destroy the earlier scene's values.
        SceneParameterOverride[] retained =
        [
            .. ParameterOverrides.Where(item => item.SourceSceneId.Value != source.Id.Value
                || source.Parameters.Any(parameter => parameter.Id.Value == item.ParameterId.Value)),
        ];
        if (retained.Length == 0)
            context.SetValue(nameof(ParameterOverrides), Unit.Default);
        else if (retained.Length != ParameterOverrides.Count)
            context.SetValue(nameof(ParameterOverrides), retained);
    }

    public Scene? TryGetReferencedScene() => SceneReference.ResolveStatic(this, ReferencedScene);

    public SceneParameterOverride? FindParameterOverride(Guid parameterId)
        => TryGetReferencedScene() is { } source ? FindParameterOverride(source.Id.Value, parameterId) : null;

    internal SceneParameterOverride? FindParameterOverride(Guid sourceSceneId, Guid parameterId)
        => ParameterOverrides.FirstOrDefault(item => item.SourceSceneId.Value == sourceSceneId
            && item.ParameterId.Value == parameterId);

    public string? GetEffectiveParameterJson(SceneParameter parameter)
    {
        if (TryGetReferencedScene() is not { } source || !source.TryGetParameterType(parameter, out Type? type)) return null;
        if (FindParameterOverride(source.Id.Value, parameter.Id.Value) is not { } slot)
            return parameter.GetDefaultJson();

        string candidate = slot.Animation.Value?.GetInputProperty()?.ValueType == type
            ? slot.GetJsonValue() : slot.JsonValue.Value;
        return SceneParameterValue.TryDecode(type, candidate, out _) ? candidate : parameter.GetDefaultJson();
    }

    public bool TrySetParameterOverride(SceneParameter parameter, string json)
    {
        if (TryGetReferencedScene() is not { } source
            || !source.TryGetParameterType(parameter, out Type? type)
            || !SceneParameterValue.TryDecode(type, json, out object? value)
            || !SceneParameterValue.TryEncode(type, value, out string normalized))
            return false;

        if (FindParameterOverride(source.Id.Value, parameter.Id.Value) is { } slot)
        {
            slot.JsonValue.Value = normalized;
            if (slot.Animation.Value?.GetInputProperty() is { } input && input.ValueType == type)
                input.Value = value;
        }
        else
        {
            var item = new SceneParameterOverride();
            item.SourceSceneId.Value = source.Id.Value;
            item.ParameterId.Value = parameter.Id.Value;
            item.JsonValue.Value = normalized;
            ParameterOverrides.Add(item);
        }
        return true;
    }

    /// <summary>Gets the native property for an authored placement input, without creating an override.</summary>
    public IExpressionProperty? FindParameterInputProperty(SceneParameter parameter)
    {
        if (TryGetReferencedScene() is not { } source || !source.TryGetParameterType(parameter, out Type? type))
            return null;

        var input = FindParameterOverride(source.Id.Value, parameter.Id.Value)?.Animation.Value?.GetInputProperty();
        return input?.ValueType == type ? input : null;
    }

    /// <summary>Creates the native input on first edit, starting from the effective static value.</summary>
    public IExpressionProperty? GetParameterInputProperty(SceneParameter parameter)
    {
        if (TryGetReferencedScene() is not { } source || !source.TryGetParameterType(parameter, out Type? type))
            return null;

        var slot = FindParameterOverride(source.Id.Value, parameter.Id.Value);
        if (slot?.Animation.Value?.GetInputProperty() is { } existing && existing.ValueType == type)
            return existing;

        string? json = GetEffectiveParameterJson(parameter);
        if (json is null || !SceneParameterValue.TryDecode(type, json, out object? value))
            return null;

        var animation = new SceneParameterAnimation { ValueKind = { Value = parameter.ValueKind.Value } };
        if (animation.GetInputProperty() is not { } input || input.ValueType != type)
            return null;

        input.Value = value;
        if (slot is not null)
        {
            slot.Animation.Value = animation;
        }
        else
        {
            var added = new SceneParameterOverride
            {
                SourceSceneId = { Value = source.Id.Value },
                ParameterId = { Value = parameter.Id.Value },
                JsonValue = { Value = json },
                Animation = { Value = animation },
            };
            ParameterOverrides.Add(added);
        }
        return input;
    }

    public bool ResetParameterOverride(Guid parameterId)
        => FindParameterOverride(parameterId) is { } slot && ParameterOverrides.Remove(slot);
}
