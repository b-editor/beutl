using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Beutl;

public static class TypeDisplayHelpers
{
    // The culture the name was resolved in: a name read under another culture (for example a reader that
    // temporarily switches to the invariant culture to read the neutral text) must not stick for this one.
    private record DisplayInfo(string Name, string? Description, CultureInfo Culture);

    static TypeDisplayHelpers()
    {
        TypeUnloadNotifier.TypesUnloading += Unregister;
    }

    private static readonly ConditionalWeakTable<Type, DisplayInfo> s_displayCache = new();
    private static readonly ConditionalWeakTable<MemberInfo, DisplayInfo> s_memberDisplayCache = new();

    private static DisplayInfo GetDisplayInfo(Type type) => GetDisplayInfo(s_displayCache, type);

    private static DisplayInfo GetDisplayInfo(MemberInfo member) => GetDisplayInfo(s_memberDisplayCache, member);

    private static DisplayInfo GetDisplayInfo<TKey>(ConditionalWeakTable<TKey, DisplayInfo> cache, TKey key)
        where TKey : MemberInfo
    {
        CultureInfo culture = CultureInfo.CurrentUICulture;
        if (cache.TryGetValue(key, out DisplayInfo? info) && culture.Equals(info.Culture))
        {
            return info;
        }

        cache.Remove(key);
        return cache.GetOrAdd(key, CreateDisplayInfo);
    }

    private static DisplayInfo CreateDisplayInfo(MemberInfo member)
    {
        var displayAttribute = member.GetCustomAttribute<DisplayAttribute>();
        var name = displayAttribute?.GetName() ?? member.Name;
        var description = displayAttribute?.GetDescription();
        return new DisplayInfo(name, description, CultureInfo.CurrentUICulture);
    }

    public static string GetLocalizedName(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        return GetDisplayInfo(type).Name;
    }

    public static string? GetLocalizedDescription(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        return GetDisplayInfo(type).Description;
    }

    public static string GetLocalizedName(MemberInfo member)
    {
        ArgumentNullException.ThrowIfNull(member);

        return GetDisplayInfo(member).Name;
    }

    public static string? GetLocalizedDescription(MemberInfo member)
    {
        ArgumentNullException.ThrowIfNull(member);

        return GetDisplayInfo(member).Description;
    }

    private static void Unregister(Type[] types)
    {
        foreach (Type type in types)
        {
            s_displayCache.Remove(type);
            foreach (var kvp in s_memberDisplayCache.Where(kvp => kvp.Key.DeclaringType == type))
            {
                s_memberDisplayCache.Remove(kvp.Key);
            }
        }
    }
}
