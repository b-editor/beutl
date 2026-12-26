using Beutl.Agents;
using Beutl.Composition;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentHost;

internal sealed partial class BeutlAgentWorkspaceHost
{
    public async Task<AgentMarkedElements> FindMarkedElementsAsync(
        IEditorContext editor,
        MediaTime time,
        AgentNoteRegion region,
        CancellationToken cancellationToken
    )
    {
        var edit = (EditViewModel)editor;
        EnsureEditorAvailable(edit);
        Scene scene = edit.Scene;
        Element[] shown =
        [
            .. scene
                .Children.Where(element => element.IsEnabled.Value && element.Range.Contains(time))
                .OrderByDescending(element => element.ZIndex.Value),
        ];
        SceneRenderer renderer = edit.Renderer.Value;
        (Drawable[] hits, Rect?[] bounds) = await RenderThread.Dispatcher.InvokeAsync(
            () =>
            {
                if (renderer.IsDisposed)
                    return (Array.Empty<Drawable>(), Array.Empty<Rect?>());
                CompositionFrame frame = renderer.Compositor.EvaluateGraphics(time);
                var hit = SamplePoints(region)
                    .Select(point => renderer.HitTest(frame, point))
                    .OfType<Drawable>()
                    .Distinct<Drawable>(ReferenceEqualityComparer.Instance)
                    .ToArray();
                // The hit test has put the renderer on the frame, so it knows where everything is drawn.
                return (hit, shown.Select(element => BoundsOf(renderer, element)).ToArray());
            },
            ct: cancellationToken
        );

        var marked = hits.Select(hit => ElementOf(scene, shown, hit)).OfType<Element>().ToHashSet();
        var mark = new Rect((float)region.X, (float)region.Y, (float)region.Width, (float)region.Height);
        bool isPoint = region is { Width: 0, Height: 0 };
        // What the mark goes around comes first, before what lies behind it or in front of all of the frame.
        var inside = shown
            .Where((_, index) => !isPoint && bounds.Length > 0 && IsInside(bounds[index], mark))
            .ToHashSet();
        Element[] elements =
        [
            .. shown.Where(inside.Contains),
            .. shown.Where(element => marked.Contains(element) && !inside.Contains(element)),
        ];
        if (isPoint && elements is [var clicked, ..] && bounds[Array.IndexOf(shown, clicked)] is { } box)
        {
            // A click is on all of the element. On one that takes up most of the frame, where it is counts.
            var size = scene.FrameSize.Value;
            box = box.Intersect(new Rect(0, 0, size.Width, size.Height));
            if (box is { Width: >= 1, Height: >= 1 } && box.Width * box.Height <= size.Width * size.Height / 2f)
                region = AgentNoteMarks.Box(box.Left, box.Top, box.Right, box.Bottom);
        }
        return new(
            region,
            [
                .. elements.Select(element =>
                    AgentComposerLauncher.CreateNoteElement(element) with
                    {
                        IsBehind = !isPoint && !inside.Contains(element),
                    }
                ),
            ]
        );
    }

    private static bool IsInside(Rect? bounds, Rect mark) =>
        bounds is { Width: > 0, Height: > 0 } box
        && box.Intersect(mark) is var common
        && common.Width * common.Height >= box.Width * box.Height / 2;

    // The middle of the mark, and points spread over it.
    private static IEnumerable<Point> SamplePoints(AgentNoteRegion region)
    {
        if (region is { Width: 0, Height: 0 })
            return [new Point((float)region.X, (float)region.Y)];
        double[] steps = [0.5, 0.15, 0.85];
        return steps.SelectMany(x =>
            steps.Select(y => new Point((float)(region.X + region.Width * x), (float)(region.Y + region.Height * y)))
        );
    }

    private static Rect? BoundsOf(SceneRenderer renderer, Element element)
    {
        Rect? bounds = null;
        foreach (Drawable drawable in element.Objects.OfType<Drawable>())
        {
            if (renderer.GetBoundary(drawable) is { } box)
                bounds = bounds?.Union(box) ?? box;
        }
        return bounds;
    }

    // An object of a nested scene stands for the element that shows that scene, which is found by its layer.
    private static Element? ElementOf(Scene scene, Element[] shown, Drawable drawable) =>
        drawable.FindHierarchicalParent<Element>() is { } owner && scene.Children.Contains(owner)
            ? owner
            : shown.FirstOrDefault(element => element.ZIndex.Value == drawable.ZIndex.Value);

    public async Task<AgentAttachedFile> CaptureMarkedFrameAsync(
        IEditorContext editor,
        AgentNoteRegion region,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureEditorAvailable((EditViewModel)editor);
        using var frame = await editor.GetRequiredService<IFullScaleFrameRenderer>().DrawFrameAtFullScale();
        return await _attachmentStore.SaveAsync(
            "frame-",
            ".jpg",
            "image/jpeg",
            stream => AgentNoteMarks.WritePicture(frame, region, stream),
            cancellationToken
        );
    }
}
