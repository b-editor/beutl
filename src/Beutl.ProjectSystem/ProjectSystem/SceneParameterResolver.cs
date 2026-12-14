namespace Beutl.ProjectSystem;

// Resolves a scene's parameters for one evaluation: each declared parameter's default,
// replaced by an instance override of the same name when one is supplied. The result is
// the pair EvaluationContext carries: values by parameter name (for GetProp) and values
// bound to a target property by (object id, property name). Nothing here writes to the
// scene or its objects; both dictionaries are fresh per evaluation.
internal static class SceneParameterResolver
{
    public static (IReadOnlyDictionary<string, object?> Values,
        IReadOnlyDictionary<(Guid ObjectId, string PropertyName), object?> PropertyOverrides)
        ResolveDefaults(Scene scene)
        => Resolve(scene, null);

    public static (IReadOnlyDictionary<string, object?> Values,
        IReadOnlyDictionary<(Guid ObjectId, string PropertyName), object?> PropertyOverrides)
        Resolve(Scene scene, IEnumerable<SceneParameterOverride>? overrides)
    {
        ArgumentNullException.ThrowIfNull(scene);

        Dictionary<string, SceneParameterOverride>? byName = null;
        if (overrides is not null)
        {
            byName = new Dictionary<string, SceneParameterOverride>(StringComparer.Ordinal);
            foreach (SceneParameterOverride candidate in overrides)
            {
                string name = candidate.ParameterName.Value;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    byName.TryAdd(name, candidate);
                }
            }
        }

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var bindings = new Dictionary<(Guid ObjectId, string PropertyName), object?>();
        foreach (SceneParameter parameter in scene.Parameters)
        {
            string name = parameter.ParameterName.Value;
            if (string.IsNullOrWhiteSpace(name) || values.ContainsKey(name))
                continue;

            object? effective = byName is not null && byName.TryGetValue(name, out SceneParameterOverride? instanceOverride)
                ? instanceOverride.GetValue()
                : parameter.GetDefaultValue();
            values[name] = effective;

            if (parameter.TargetObjectId.Value is { } targetId
                && targetId != Guid.Empty
                && !string.IsNullOrWhiteSpace(parameter.TargetPropertyName.Value))
            {
                bindings[(targetId, ResolvePropertyName(scene, targetId, parameter.TargetPropertyName.Value))] = effective;
            }
        }

        return (values, bindings);
    }

    // The binding is keyed by the property's own name, so an author may write the target
    // property in any casing and still bind it.
    private static string ResolvePropertyName(Scene scene, Guid targetId, string propertyName)
    {
        if (scene.FindById(targetId) is CoreObject target)
        {
            foreach (IProperty property in target.Properties)
            {
                string? name = null;
                try
                {
                    name = property.Name;
                }
                catch (InvalidOperationException)
                {
                }

                if (string.Equals(name, propertyName, StringComparison.OrdinalIgnoreCase))
                    return name!;
            }
        }

        return propertyName;
    }
}
