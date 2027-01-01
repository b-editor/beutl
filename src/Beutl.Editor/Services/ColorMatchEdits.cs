using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics3D;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>Which elements can take the colors of another one, and the color grading that gives them.</summary>
internal static class ColorMatchEdits
{
    /// <summary>
    /// The object of <paramref name="element"/> whose picture colors are matched with: a video, an image, a scene, a 3D scene or
    /// a page. Texts and shapes have their colors in their own properties.
    /// </summary>
    public static Drawable? FindPicture(Element element)
    {
        // A 3D scene shows the objects before it.
        Drawable[] pictures = [.. element.Objects.OfType<Drawable>().Where(HasPicture)];
        return pictures.LastOrDefault(static drawable => drawable is Scene3D) ?? pictures.FirstOrDefault();
    }

    /// <summary>The effects that a correction of <paramref name="element"/> goes ahead of, or null where it can take none.</summary>
    public static FilterEffectGroup? FindEffects(Element element)
        => ElementEditability.IsEditable(element)
            && FindPicture(element) is { FilterEffect: { HasExpression: false, Value: FilterEffectGroup { IsEnabled.Value: true } group } }
                ? group : null;

    /// <summary>
    /// What is matched with what when the colors of <paramref name="clicked"/> are to be matched. Among several elements the
    /// others take its colors. Alone it takes those of the one before it on its layer, or else of the nearest one.
    /// </summary>
    public static (Element Reference, Element[] Targets)? Find(Scene scene, IReadOnlyCollection<Element> selected, Element clicked)
    {
        if (selected.Count > 1 && selected.Contains(clicked))
        {
            if (FindPicture(clicked) is null) return null;

            Element[] others =
            [
                .. selected.Where(element => element != clicked && FindEffects(element) is not null)
                    .OrderBy(static element => element.Start.Value).ThenBy(static element => element.ZIndex.Value),
            ];
            return others.Length > 0 ? (clicked, others) : null;
        }

        return FindEffects(clicked) is not null && FindReference(scene, [clicked]) is { } reference ? (reference, [clicked]) : null;
    }

    /// <summary>The element that <paramref name="targets"/> take the colors of unless another one is chosen.</summary>
    public static Element? FindReference(Scene scene, IReadOnlyCollection<Element> targets)
    {
        Element target = targets.First();
        MediaTime start = target.Start.Value;
        // One that the output does not show can still be chosen.
        Element[] others =
        [
            .. scene.Children.Where(element => !targets.Contains(element)
                && element.IsEnabled.Value && element.IsVisibleInOutput.Value && FindPicture(element) is not null),
        ];
        return others.Where(element => element.ZIndex.Value == target.ZIndex.Value && element.Start.Value < start)
                .MaxBy(static element => element.Start.Value)
            ?? others.OrderBy(element => DistanceBetween(element.Range, target.Range))
                .ThenBy(element => Math.Abs(element.ZIndex.Value - target.ZIndex.Value))
                .FirstOrDefault();
    }

    /// <summary>
    /// The color grading at the front of <paramref name="effects"/> that an earlier match made, which the next one replaces: it
    /// does nothing but set an exposure and a gain that leaves the luminance as it is.
    /// </summary>
    public static ColorGrading? FindEarlierMatch(FilterEffectGroup effects)
    {
        if (effects.Children.FirstOrDefault() is not ColorGrading { IsEnabled.Value: true } grading
            || grading.Gain.Value == GradingColor.One
            || Math.Abs(ColorMatching.Luminance(grading.Gain.Value.ToVector3()) - 1) > 1e-3f)
        {
            return null;
        }

        return grading.GetDisplayProperties().All(property => property is not IExpressionProperty { Expression: not null }
            && (ReferenceEquals(property, grading.Exposure) || ReferenceEquals(property, grading.Gain)
                || Equals(property.Value, property.DefaultValue)))
            ? grading : null;
    }

    /// <summary>Gives <paramref name="targets"/> the correction, as one step of the history.</summary>
    public static void Apply(IReadOnlyCollection<Element> targets, ColorCorrection correction, HistoryManager history)
    {
        history.ExecuteInTransaction(() =>
        {
            foreach (Element target in targets)
            {
                if (FindEffects(target) is not { } effects) continue;

                ColorGrading? grading = FindEarlierMatch(effects);
                if (grading is null)
                {
                    grading = new ColorGrading();
                    Set(grading, correction);
                    effects.Children.Insert(0, grading);
                }
                else
                {
                    Set(grading, correction);
                }
            }
        }, CommandNames.ColorMatch);
    }

    /// <summary>Sets what the match finds, with an exposure as fine as its field shows it.</summary>
    public static void Set(ColorGrading grading, ColorCorrection correction)
    {
        grading.Exposure.Value = MathF.Round(correction.Exposure, 2);
        grading.Gain.Value = GradingColor.FromVector3(correction.Gain);
    }

    private static bool HasPicture(Drawable drawable) => drawable.IsEnabled.Value && drawable switch
    {
        SourceVideo video => video.Source.Value is not null || video.Source.HasExpression,
        SourceImage image => image.Source.Value is not null || image.Source.HasExpression,
        SceneDrawable or Scene3D or HtmlClip => true,
        _ => false,
    };

    private static long DistanceBetween(TimeRange left, TimeRange right)
        => Math.Max(0, Math.Max(left.Start.Flicks - right.End.Flicks, right.Start.Flicks - left.End.Flicks));
}
