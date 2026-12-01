using Beutl.Editor.PropertyEditors;

namespace Beutl.Editor.Components.PropertyEditors;

// How expressions name a property: its path, and the GetProperty<T> call that reads it.
internal static class PropertyPaths
{
    public static string Path(CoreObject owner, IProperty property) => $"{{{owner.Id.Value}}}.{property.Name}";

    public static string GetPropertyCode(CoreObject owner, IProperty property)
        => $"GetProperty<{GetTypeAlias(property.ValueType)}>(\"{Path(owner, property)}\")";

    // The type as C# code names it without usings: keywords, "Outer.Inner" for a nested type and the type
    // arguments in angle brackets, where Type.FullName gives "Outer+Inner" and "List`1[[...]]".
    internal static string GetTypeAlias(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
            return $"{GetTypeAlias(underlying)}?";
        if (type.IsArray)
            return $"{GetTypeAlias(type.GetElementType()!)}[{new string(',', type.GetArrayRank() - 1)}]";
        if (CSharpTypeKeywords.TryGetCSharpKeyword(type, out string? keyword))
            return keyword;

        string name = type.Name;
        int tick = name.IndexOf('`');
        if (tick >= 0)
            name = $"{name[..tick]}<{string.Join(", ", type.GetGenericArguments().Select(GetTypeAlias))}>";

        if (type.IsNested)
            return $"{GetTypeAlias(type.DeclaringType!)}.{name}";
        return type.Namespace is { } ns ? $"{ns}.{name}" : name;
    }
}
