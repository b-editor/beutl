using Beutl.Audio;
using Beutl.Editor.Html;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.ProjectSystem;
using Reactive.Bindings.Extensions;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// Says what an element is.
internal static class ElementKind
{
    // The object that an element is about. One that works on other layers has the object that collects them before it.
    public static EngineObject? FindMainObject(Element element)
        => element.Objects.FirstOrDefault(obj => obj is not PortalObject) ?? element.Objects.FirstOrDefault();

    // The object of an element that has no other, which has no eye of its own then.
    public static EngineObject? FindOnlyObject(Element element)
    {
        GroupElement? group = GroupElement.Of(element);
        EngineObject? only = null;
        foreach (EngineObject obj in element.Objects)
        {
            if (IsAside(element, group, obj)) continue;
            if (only is not null) return null;
            only = obj;
        }

        return only;
    }

    // Whether the object only serves the one that the element is about: a portal that its group speaks for, or what ties a
    // picture or a sound to the HTML page it is from.
    public static bool IsAside(Element element, GroupElement? group, EngineObject obj) => obj switch
    {
        PortalObject portal => group?.Covers(portal) == true,
        HtmlClip clip => HtmlCompositionElements.IsTieOfMedia(element, clip),
        _ => false,
    };

    public static string GetName(EngineObject? obj)
        => obj is null ? "" : TypeDisplayHelpers.GetLocalizedName(obj.GetType());

    // An element without a name goes by what it is.
    public static string GetLabel(Element element) => GetLabel(element.Name.Value, GetName(FindMainObject(element)));

    public static string GetLabel(string? name, string kind) => string.IsNullOrWhiteSpace(name) ? kind : name;

    public static IObservable<EngineObject?> ObserveMainObject(Element element)
        => element.Objects.CollectionChangedAsObservable()
            .Select(_ => 0)
            .StartWith(0)
            .Select(_ => FindMainObject(element))
            .DistinctUntilChanged();

    public static Icon GetIcon(EngineObject? obj) => GetGroupIcon(obj) ?? obj switch
    {
        TextBlock => Icon.TextT,
        SourceImage => Icon.Image,
        SourceVideo => Icon.Video,
        SceneDrawable or SceneSound => Icon.MoviesAndTv,
        Sound => Icon.MusicNote2,
        HtmlClip => Icon.Globe,
        Shape => Icon.Shapes,
        DrawableGroup => Icon.Group,
        PortalObject => Icon.GroupList,
        _ => Icon.Square,
    };

    // Tells the kinds of groups apart. A plain group of pictures needs none.
    public static Icon? GetGroupIcon(EngineObject? obj) => obj switch
    {
        Scene3D or Object3D => Icon.Cube,
        DrawableTimeController => Icon.TopSpeed,
        DrawableDecorator => Icon.Sparkle,
        SoundGroup => Icon.Speaker2,
        _ => null,
    };

    // Seconds for what lasts less than a minute, and minutes and hours above that.
    public static string FormatLength(MediaTime length, string secondsFormat = "0.00")
    {
        double seconds = length.ToSeconds();
        if (seconds < 60)
            return string.Format(CultureInfo.CurrentCulture, Strings.PropertyPanel_Seconds, seconds.ToString(secondsFormat, CultureInfo.InvariantCulture));

        TimeSpan time = TimeSpan.FromSeconds(Math.Round(seconds));
        return time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);
    }
}
