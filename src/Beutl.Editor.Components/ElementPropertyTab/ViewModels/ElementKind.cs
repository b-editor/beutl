using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.ProjectSystem;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// Says what an element is.
internal static class ElementKind
{
    // The object that an element is about. One that works on other layers has the object that collects them before it.
    public static EngineObject? FindMainObject(Element element)
        => element.Objects.FirstOrDefault(obj => obj is not PortalObject) ?? element.Objects.FirstOrDefault();

    // The object of an element that has no other, which has no eye of its own then.
    public static EngineObject? FindOnlyObject(Element element) => element.Objects is [var only] ? only : null;

    public static string GetName(EngineObject? obj)
        => obj is null ? "" : TypeDisplayHelpers.GetLocalizedName(obj.GetType());

    public static Icon GetIcon(EngineObject? obj) => obj switch
    {
        TextBlock => Icon.TextT,
        SourceImage => Icon.Image,
        SourceVideo => Icon.Video,
        SceneDrawable or SceneSound => Icon.MoviesAndTv,
        Sound => Icon.MusicNote2,
        Scene3D => Icon.Cube,
        HtmlClip => Icon.Globe,
        Shape => Icon.Shapes,
        DrawableGroup or SoundGroup or DrawableDecorator or PortalObject => Icon.GroupList,
        DrawableTimeController => Icon.Timer,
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
