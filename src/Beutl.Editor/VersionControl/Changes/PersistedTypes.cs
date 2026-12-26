using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Beutl.Engine;
using Beutl.Language;
using Beutl.Serialization;

namespace Beutl.Editor.VersionControl.Changes;

// The type of a persisted object: the one its $type names, which a former name also resolves to, or else the one its
// slot declares, as an object in a slot of a sealed type has no $type.
internal readonly record struct PersistedType(Type? Type, string? Name)
{
    public static PersistedType Of(JsonObject obj, Type? declaredType) =>
        obj.TryGetDiscriminator(out string? name)
            ? new PersistedType(TypeFormat.ToType(name), name)
            : new PersistedType(declaredType, null);

    // Names that do not resolve are compared as written.
    public bool IsSameAs(PersistedType other) =>
        Type is not null || other.Type is not null
            ? Type == other.Type
            : string.Equals(Name, other.Name, StringComparison.Ordinal);

    // The localized name of the type, or for a type that is not loaded, the last part of its name. A generic type
    // without a display name is shown without its arity, as "LayerInputPort" for LayerInputPort`1.
    public string DisplayName
    {
        get
        {
            if (Type is null)
            {
                return SimpleName(Name);
            }

            string name = TypeDisplayHelpers.GetLocalizedName(Type);
            int arity = Type.IsGenericType ? name.IndexOf('`') : -1;
            return arity > 0 ? name[..arity] : name;
        }
    }

    public static string SimpleName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return string.Empty;
        }

        int genericStart = name.IndexOf('<');
        string head = genericStart < 0 ? name : name[..genericStart];
        int start = head.LastIndexOfAny([':', '.', ']']) + 1;
        return start < head.Length ? head[start..] : name;
    }
}

// What the C# types say about persisted members: the property a member is saved from, its name and value type, its
// former names, and the members a fresh instance saves.
internal static class PersistedMembers
{
    // Keyed weakly, so a plugin's types can still unload.
    private static readonly ConditionalWeakTable<Type, DefaultMembers> s_defaults = new();
    private static readonly ConditionalWeakTable<Type, FormerNames> s_formerNames = new();

    // Pairs the members of two versions of an object as the reader finds them: a property under its name, or else under
    // the first of its former names that the version holds (FormerPersistedNames.ResolveMemberKey). A key is null on a
    // side that does not hold the member.
    public static IEnumerable<(string Name, string? OldKey, string? NewKey)> PairMembers(
        JsonObject? oldObject,
        JsonObject? newObject,
        Type? type
    )
    {
        FormerNames formerNames = type is null ? FormerNames.None : s_formerNames.GetValue(type, CreateFormerNames);
        var paired = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in PersistedJson.MemberNames(oldObject, newObject))
        {
            string name = formerNames.CurrentNames.GetValueOrDefault(key, key);
            if (paired.Add(name))
            {
                yield return (name, formerNames.FindKey(oldObject, name), formerNames.FindKey(newObject, name));
            }
        }
    }

    // A property hidden with new, such as ClipTransition.Duration, is the one of the most derived type.
    public static PropertyInfo? FindProperty(Type? type, string name)
    {
        for (Type? current = type; current is not null; current = current.BaseType)
        {
            try
            {
                if (
                    current.GetProperty(
                        name,
                        BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
                    ) is
                    { } property
                )
                {
                    return property;
                }
            }
            catch (AmbiguousMatchException)
            {
                return null;
            }
        }

        return null;
    }

    // An object's name and whether it is on carry no name of their own, as no editor row shows them.
    public static string DisplayName(Type? owner, string member) =>
        (FindProperty(owner, member) is { } property ? TypeDisplayHelpers.GetLocalizedName(property) : member) switch
        {
            nameof(CoreObject.Name) => Strings.Name,
            nameof(EngineObject.IsEnabled) => Strings.VersionChange_Enabled,
            var name => name,
        };

    // T of an IProperty<T> member, or the type of a plain property.
    public static Type? ValueType(Type? owner, string member)
    {
        if (FindProperty(owner, member) is not { } property)
        {
            return null;
        }

        Type type = property.PropertyType;
        if (IsGenericProperty(type))
        {
            return type.GetGenericArguments()[0];
        }

        foreach (Type contract in type.GetInterfaces())
        {
            if (IsGenericProperty(contract))
            {
                return contract.GetGenericArguments()[0];
            }
        }

        return typeof(IProperty).IsAssignableFrom(type) ? null : type;
    }

    // The type of the items of a list member, such as T of an IListProperty<T>.
    public static Type? ItemType(Type? owner, string member) =>
        ValueType(owner, member) is { IsGenericType: true } list && list.GetGenericArguments() is [Type item]
            ? item
            : null;

    // The members a fresh instance of type saves, or null when one cannot be made or saved here.
    public static JsonObject? GetDefaults(Type type) =>
        s_defaults.GetValue(type, static t => new DefaultMembers(CreateDefaults(t))).Json;

    private static bool IsGenericProperty(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IProperty<>);

    private static JsonObject? CreateDefaults(Type type)
    {
        // Only a type the serializer could create from a file is created, never any type a file names.
        if (
            !typeof(ICoreSerializable).IsAssignableFrom(type)
            || type.IsAbstract
            || type.ContainsGenericParameters
            || type.GetConstructor(Type.EmptyTypes) is null
        )
        {
            return null;
        }

        try
        {
            var instance = (ICoreSerializable)Activator.CreateInstance(type)!;
            try
            {
                // Parsed again, so its values compare like those read from a file.
                return JsonNode.Parse(CoreSerializer.SerializeToJsonObject(instance).ToJsonString()) as JsonObject;
            }
            finally
            {
                (instance as IDisposable)?.Dispose();
            }
        }
        catch (Exception)
        {
            // Creating or saving an object out of the editor can fail in any way; it then has no known default.
            return null;
        }
    }

    private static FormerNames CreateFormerNames(Type type)
    {
        var currentNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var formerKeys = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (Type? current = type; current is not null; current = current.BaseType)
        {
            foreach (
                PropertyInfo property in current.GetProperties(
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )
            )
            {
                // A property hidden with new is the derived one's.
                if (!seen.Add(property.Name))
                {
                    continue;
                }

                string[] keys;
                try
                {
                    keys = property
                        .GetCustomAttributes<FormerPersistedNameAttribute>(inherit: false)
                        .Select(attribute => attribute.Name)
                        .Where(name => name.Length > 0)
                        .ToArray();
                }
                catch (Exception)
                {
                    // An attribute of a plugin's property can come from an assembly that does not load.
                    continue;
                }

                if (keys.Length == 0)
                {
                    continue;
                }

                formerKeys[property.Name] = keys;
                foreach (string key in keys)
                {
                    currentNames.TryAdd(key, property.Name);
                }
            }
        }

        return currentNames.Count == 0 ? FormerNames.None : new FormerNames(currentNames, formerKeys);
    }

    private sealed class DefaultMembers(JsonObject? json)
    {
        public JsonObject? Json { get; } = json;
    }

    private sealed class FormerNames(Dictionary<string, string> currentNames, Dictionary<string, string[]> formerKeys)
    {
        public static readonly FormerNames None = new(
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, string[]>(StringComparer.Ordinal)
        );

        // The current name of each former name.
        public Dictionary<string, string> CurrentNames { get; } = currentNames;

        public string? FindKey(JsonObject? obj, string name)
        {
            if (obj is null)
            {
                return null;
            }

            if (obj.ContainsKey(name))
            {
                return name;
            }

            foreach (string key in formerKeys.GetValueOrDefault(name) ?? [])
            {
                if (obj.ContainsKey(key))
                {
                    return key;
                }
            }

            return null;
        }
    }
}
