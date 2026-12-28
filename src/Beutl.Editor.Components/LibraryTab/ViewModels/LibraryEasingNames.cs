using Beutl.Animation.Easings;

namespace Beutl.Editor.Components.LibraryTab.ViewModels;

// The built-in easings are called "Sine · Ease in" and the like: a family and the way it is used.
internal static class LibraryEasingNames
{
    private const string Separator = " · ";

    // The ones without a family, which come first.
    public static readonly Type[] Basic = [typeof(LinearEasing), typeof(HoldEasing), typeof(SplineEasing), typeof(SpringEasing)];

    // The easings of each family, by the way they are used.
    public static readonly (Type In, Type Out, Type InOut)[] Families =
    [
        (typeof(SineEaseIn), typeof(SineEaseOut), typeof(SineEaseInOut)),
        (typeof(QuadraticEaseIn), typeof(QuadraticEaseOut), typeof(QuadraticEaseInOut)),
        (typeof(CubicEaseIn), typeof(CubicEaseOut), typeof(CubicEaseInOut)),
        (typeof(QuarticEaseIn), typeof(QuarticEaseOut), typeof(QuarticEaseInOut)),
        (typeof(QuinticEaseIn), typeof(QuinticEaseOut), typeof(QuinticEaseInOut)),
        (typeof(ExponentialEaseIn), typeof(ExponentialEaseOut), typeof(ExponentialEaseInOut)),
        (typeof(CircularEaseIn), typeof(CircularEaseOut), typeof(CircularEaseInOut)),
        (typeof(BackEaseIn), typeof(BackEaseOut), typeof(BackEaseInOut)),
        (typeof(ElasticEaseIn), typeof(ElasticEaseOut), typeof(ElasticEaseInOut)),
        (typeof(BounceEaseIn), typeof(BounceEaseOut), typeof(BounceEaseInOut)),
    ];

    public static string GetFamily(string displayName)
    {
        int end = displayName.IndexOf(Separator, StringComparison.Ordinal);
        return end < 0 ? displayName : displayName[..end];
    }

    // The way it is used, without the family.
    public static string GetUse(string displayName)
    {
        int start = displayName.IndexOf(Separator, StringComparison.Ordinal);
        return start < 0 ? displayName : displayName[(start + Separator.Length)..];
    }

    public static string GetRowName(Type type, string displayName)
    {
        string? use = Families.Select(family =>
                type == family.In ? Strings.Library_EaseIn
                : type == family.Out ? Strings.Library_EaseOut
                : type == family.InOut ? Strings.Library_EaseInOut
                : null)
            .FirstOrDefault(name => name != null);
        return use == null ? displayName : $"{GetFamily(displayName)} {use}";
    }
}
