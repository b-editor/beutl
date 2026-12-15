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
        if (context is not JsonSerializationContext { IsWritingToStorage: true }
            || ParameterOverrides.Count == 0
            || TryGetReferencedScene() is not { SuppressedStorageSource: null } source)
            return;

        // Only the currently resolved source is authoritative. A temporary reference failure or
        // switching to another scene must not destroy the earlier scene's values.
        SceneParameterOverride[] retained =
        [
            .. ParameterOverrides.Where(item => item.SourceSceneId.Value != source.Id.Value
                || source.Parameters.Any(parameter => parameter.Id.Value == item.ParameterId.Value)),
        ];
        if (retained.Length != ParameterOverrides.Count)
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
        return FindParameterOverride(source.Id.Value, parameter.Id.Value) is { } slot
            && SceneParameterValue.TryDecode(type, slot.JsonValue.Value, out _)
            ? slot.GetJsonValue() : parameter.GetDefaultJson();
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

    public bool ResetParameterOverride(Guid parameterId)
        => FindParameterOverride(parameterId) is { } slot && ParameterOverrides.Remove(slot);
}
