using Beutl.Animation.Easings;
using Beutl.Language;

namespace Beutl.Controls.PropertyEditors;

// Where an easing of a family is slow: at its start, at its end, or at both.
internal enum EasingWay
{
    In,
    Out,
    InOut,
}

// The built-in easings are called "Sine · Ease in" and the like: a family and the way it is used. Every list of easings has
// them in this order.
internal static class EasingFamilies
{
    private const string Separator = " · ";

    // The families up to this one follow each other from gentle to pronounced.
    public const int StrengthCount = 6;

    // The cubic ones, which an easing without a family turns into.
    private const int DefaultFamily = 2;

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

    public static readonly EasingWay[] Ways = [EasingWay.In, EasingWay.Out, EasingWay.InOut];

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
        => Find(type) is { } place ? $"{GetFamily(displayName)} {GetShortName(place.Way)}" : displayName;

    // For a menu, which has the room.
    public static string GetName(EasingWay way) => GetUse(way switch
    {
        EasingWay.In => GraphicsStrings.CubicEaseIn,
        EasingWay.Out => GraphicsStrings.CubicEaseOut,
        _ => GraphicsStrings.CubicEaseInOut,
    });

    // For the head of a column or a switch.
    public static string GetShortName(EasingWay way) => way switch
    {
        EasingWay.In => Strings.Library_EaseIn,
        EasingWay.Out => Strings.Library_EaseOut,
        _ => Strings.Library_EaseInOut,
    };

    public static (int Family, EasingWay Way)? Find(Type? type)
    {
        if (type is null) return null;

        for (int i = 0; i < Families.Length; i++)
        {
            (Type @in, Type @out, Type inOut) = Families[i];
            if (type == @in) return (i, EasingWay.In);
            if (type == @out) return (i, EasingWay.Out);
            if (type == inOut) return (i, EasingWay.InOut);
        }

        return null;
    }

    public static Type Get(int family, EasingWay way) => way switch
    {
        EasingWay.In => Families[family].In,
        EasingWay.Out => Families[family].Out,
        _ => Families[family].InOut,
    };

    // The easing of the same family that goes the given way.
    public static Easing WithWay(Easing? easing, EasingWay way, int? family = null)
        => (Easing)Activator.CreateInstance(Get(Find(easing?.GetType())?.Family ?? family ?? DefaultFamily, way))!;

    // Whether it goes straight. The one that a keyframe starts with is a spline that does.
    public static bool IsLinear(Easing? easing) => easing is LinearEasing || IsStraightSpline(easing);

    public static bool IsStraightSpline(Easing? easing) => easing is SplineEasing { X1: 0, Y1: 0, X2: 1, Y2: 1 };

    // A spline that starts and ends as fast as easing does, so that the shape stays about the same when its handles come.
    public static SplineEasing ToSpline(Easing? easing)
    {
        const float Third = 1f / 3;
        switch (easing)
        {
            case null or LinearEasing:
                return new SplineEasing(Third, Third, 1 - Third, 1 - Third);
            case SplineEasing spline when !IsStraightSpline(spline):
                return new SplineEasing(spline.X1, spline.Y1, spline.X2, spline.Y2);
            case SplineEasing:
                return new SplineEasing(Third, Third, 1 - Third, 1 - Third);
            case HoldEasing:
                return new SplineEasing(Third, 0, 1 - Third, 1);
        }

        // One that starts at any speed, as a circle does, would have its handle far outside the curve.
        const float Step = 0.0001f, Least = -1, Most = 2;
        float start = easing.Ease(Step) / Step * Third;
        float end = 1 - (1 - easing.Ease(1 - Step)) / Step * Third;
        return new SplineEasing(
            Third, float.IsFinite(start) ? Math.Clamp(start, Least, Most) : Third,
            1 - Third, float.IsFinite(end) ? Math.Clamp(end, Least, Most) : 1 - Third);
    }
}
