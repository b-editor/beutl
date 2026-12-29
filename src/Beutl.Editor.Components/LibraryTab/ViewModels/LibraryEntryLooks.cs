using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Models;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Geometry = Avalonia.Media.Geometry;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.LibraryTab.ViewModels;

// Lines in a box of 64 x 36, and thinner dashed ones that they refer to.
internal sealed record LibraryDrawing(string Lines, string? Guides = null)
{
    public const double Width = 64;
    public const double Height = 36;

    public Geometry CreateLines() => Geometry.Parse(Lines);

    public Geometry? CreateGuides() => Guides == null ? null : Geometry.Parse(Guides);
}

// What stands for an entry of the library that has no picture: an object without a look of its own, an effect that needs a
// file or settings before it does anything, and everything that is heard.
internal static class LibraryEntryLooks
{
    private static readonly Dictionary<Type, Icon> s_icons = new()
    {
        [typeof(SourceVideo)] = Icon.Video,
        [typeof(SourceImage)] = Icon.Image,
        [typeof(SourceSound)] = Icon.MusicNote2,
        [typeof(HtmlClip)] = Icon.Globe,
        [typeof(NodeGraphDrawable)] = Icon.Flow,
        [typeof(CSharpScriptDrawable)] = Icon.Code,
        [typeof(Model3D)] = Icon.Cube,
        [typeof(DrawableGroup)] = Icon.Group,
        [typeof(SoundGroup)] = Icon.Speaker2,
        [typeof(SourceBackdrop)] = Icon.LayerDiagonal,
        [typeof(DrawableDecorator)] = Icon.Sparkle,
        [typeof(DrawableTimeController)] = Icon.TopSpeed,
        [typeof(PortalObject)] = Icon.GroupList,
        [typeof(SceneDrawable)] = Icon.MoviesAndTv,
        [typeof(SceneSound)] = Icon.SoundSource,

        [typeof(LayerEffect)] = Icon.Layer,
        [typeof(TextOnPathEffect)] = Icon.BezierCurveSquare,
        [typeof(PartsSplitEffect)] = Icon.PuzzlePiece,
        [typeof(NodeGraphFilterEffect)] = Icon.Flow,
        [typeof(CSharpScriptEffect)] = Icon.Code,
        [typeof(SKSLScriptEffect)] = Icon.Code,
        [typeof(GLSLScriptEffect)] = Icon.Code,
        [typeof(DepthMask)] = Icon.Cube,
        [typeof(Puppet)] = Icon.CursorClick,
        [typeof(LutEffect)] = Icon.Color,
        [typeof(DelayAnimationEffect)] = Icon.Timer,

        [typeof(TranslateTransform)] = Icon.ArrowMove,
        [typeof(ScaleTransform)] = Icon.Resize,
        [typeof(RotationTransform)] = Icon.ArrowRotateClockwise,
        [typeof(Rotation3DTransform)] = Icon.CubeArrowCurveDown,
    };

    private static readonly Dictionary<Type, Func<LibraryDrawing>> s_drawings = new()
    {
        [typeof(SkewTransform)] = () => new("M22 8H52L42 28H12Z"),

        [typeof(EqualizerEffect)] = () => new("M5 19C13 19 13 8 19 8S25 24 33 24S39 12 45 12S51 19 59 19", "M5 19H59"),
        [typeof(NoiseReductionEffect)] = () => new(
            "M5 18L7 11L9.5 24L12 9L14.5 26L17 13L19.5 23L22 16M34 18C38 7 42 7 46.5 18S55 29 59 18"),
        [typeof(CompressorEffect)] = () => new("M9 32L33 14L57 9", "M33 14L45 4"),
        [typeof(DuckingEffect)] = () => new("M5 11H20C24 11 24 25 28 25H37C41 25 41 11 45 11H59"),
        [typeof(LimiterEffect)] = () => new("M5 20L10 11H18L25 29L32 11H42L49 29L56 11H59", "M5 9H59"),
        [typeof(GateEffect)] = () => new(
            "M10 7V29M15 10V26M20 6V30M45 8V28M50 5V31M55 9V27M27 18H27.1M33 18H33.1M39 18H39.1", "M5 12H59M5 24H59"),
        [typeof(FadeEffect)] = () => new("M5 30L20 9H44L59 30"),
        [typeof(TimeStretchEffect)] = () => new(
            "M6 18H18M11 13L6 18L11 23M58 18H46M53 13L58 18L53 23M26 9V27M32 5V31M38 9V27"),
        [typeof(PitchShiftEffect)] = () => new(
            CreateCurve(5, 29, t => Math.Sin(Math.Tau * 1.5 * t)) + CreateCurve(35, 59, t => Math.Sin(Math.Tau * 3.5 * t))),
        [typeof(ResamplingEffect)] = () => new("M5 18H11V11H17V7H23V11H29V18H35V25H41V29H47V25H53V18H59"),
        [typeof(DelayEffect)] = () => new("M12 5V31M25 10V26M38 14V22M51 16.5V19.5"),
        [typeof(ReverbEffect)] = () => new(
            "M6 5V31M13 8V28M17 11V25M21 9V27M25 12V24M29 13V23M33 12V24M37 14V22M41 15V21M45 15V21M49 16V20M53 16V20M57 17V19",
            "M5 18H59"),
        [typeof(VibratoEffect)] = () => new(
            CreateCurve(5, 59, t => Math.Sin((Math.Tau * 5.5 * t) + (2.6 * Math.Sin(Math.Tau * 1.5 * t))))),
        [typeof(RingModulatorEffect)] = () => new(
            CreateCurve(5, 59, t => 1.2 * Math.Sin(Math.Tau * 1.5 * t) * Math.Sin(Math.Tau * 12 * t))),
    };

    // The icon that a type always has.
    public static Icon? FindIcon(Type type) => s_icons.TryGetValue(type, out Icon icon) ? icon : null;

    public static LibraryDrawing? FindDrawing(Type type) => s_drawings.GetValueOrDefault(type)?.Invoke();

    // The icon of what an extension adds, and of a picture that cannot be drawn on this machine.
    public static Icon GetDefaultIcon(LibraryKind kind, Type type) => kind switch
    {
        LibraryKind.Elements when type.IsAssignableTo(typeof(Object3D)) => Icon.Cube,
        LibraryKind.Elements when type.IsAssignableTo(typeof(Sound)) => Icon.MusicNote2,
        LibraryKind.Elements when type.IsAssignableTo(typeof(Drawable)) => Icon.Shapes,
        LibraryKind.Effects when type.IsAssignableTo(typeof(Transform)) => Icon.ArrowMove,
        LibraryKind.Effects => Icon.Wand,
        LibraryKind.Transitions => Icon.SlideTransition,
        LibraryKind.Audio => Icon.SoundWaveCircle,
        LibraryKind.Easings => Icon.BezierCurveSquare,
        LibraryKind.Nodes => Icon.Flow,
        _ => Icon.Square,
    };

    private static string CreateCurve(double from, double to, Func<double, double> valueAt)
    {
        const int Steps = 180;
        return string.Concat(Enumerable.Range(0, Steps + 1).Select(i =>
        {
            double t = i / (double)Steps;
            return FormattableString.Invariant($"{(i == 0 ? 'M' : 'L')}{from + ((to - from) * t):0.##} {18 - (10 * valueAt(t)):0.##}");
        }));
    }
}
