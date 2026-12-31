using Beutl.Controls;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Media;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.SubjectFraming;

// The shapes that a copy of a scene can have. A click makes the copy.
internal static class SceneShapeMenu
{
    private const double SameShape = 0.01;

    public static IEnumerable<FAMenuFlyoutItem> CreateItems(ISceneShapeCopier copier, Scene scene, string feature)
    {
        foreach (SceneFrameShape shape in FindShapes(scene.FrameSize.Value))
        {
            var item = new FAMenuFlyoutItem { Text = shape.Ratio, Tag = shape };
            ItemDetail.SetText(item, shape.SizeText);
            UsageTracking.SetFeature(item, feature);
            item.Click += (_, _) => _ = copier.CopyAsync(scene, shape.Size, shape.Ratio);
            yield return item;
        }
    }

    // Every shape but that of the scene, with a shorter side as long as that of the scene.
    internal static IEnumerable<SceneFrameShape> FindShapes(PixelSize frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0) return [];

        double scale = Math.Min(frame.Width, frame.Height) / 1080d;
        return SceneFrameShape.All
            .Where(shape => Math.Abs(((double)shape.Size.Width / shape.Size.Height / ((double)frame.Width / frame.Height)) - 1) > SameShape)
            .Select(shape => new SceneFrameShape(shape.Ratio, new PixelSize(ToEven(shape.Size.Width * scale), ToEven(shape.Size.Height * scale))));

        // Encoders take no odd sides.
        static int ToEven(double length) => Math.Max(2, (int)Math.Round(length / 2) * 2);
    }
}
