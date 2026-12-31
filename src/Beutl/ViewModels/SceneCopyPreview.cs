using System.Collections.Concurrent;
using System.Collections.Immutable;
using Beutl.Audio.Composing;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.ViewModels;

// A copy of an editor's scene, which its preview shows and plays in place of the scene, such as the scene before the edits of
// an agent. It has a renderer, a cache and a composer of its own, so what the editor keeps for its scene stays as it is.
internal sealed class SceneCopyPreview : IDisposable
{
    private readonly ImmutableArray<(Guid Id, Element Element, Drawable[] Drawables)> _marked;
    // Written on the render thread as the frames are drawn, which is ahead of when they are shown.
    private readonly ConcurrentDictionary<int, ImmutableDictionary<Guid, Point[]>> _corners = new();

    public SceneCopyPreview(EditViewModel editor, Scene scene, IReadOnlySet<Guid> marked)
    {
        Scene = scene;
        _marked =
        [
            .. scene.Children.Where(element => marked.Contains(element.Id.Value))
                .Select(element => (element.Id.Value, element, element.Objects.OfType<Drawable>().ToArray())),
        ];
        Renderer = editor.CreatePreviewRenderer(scene, editor.Renderer.Value.OutputScale, disableResourceShare: true);
        FrameCache = editor.CreateFrameCache(Renderer);
        Composer = editor.CreateComposer(scene, disableResourceShare: true);
    }

    public Scene Scene { get; }

    public SceneRenderer Renderer { get; }

    public FrameCacheManager FrameCache { get; }

    public SceneComposer Composer { get; }

    // Where the marked elements are that this frame shows, by their Ids. Null for a frame that was not drawn yet.
    public ImmutableDictionary<Guid, Point[]>? FindCorners(int frame) => _corners.GetValueOrDefault(frame);

    // On the render thread, once the renderer has drawn the frame.
    public void Measure(int frame, MediaTime time)
    {
        if (_corners.ContainsKey(frame)) return;

        Size size = Scene.FrameSize.Value.ToSize(1);
        var corners = ImmutableDictionary.CreateBuilder<Guid, Point[]>();
        foreach ((Guid id, Element element, Drawable[] drawables) in _marked)
        {
            if (element.Range.Contains(time) && PlayerViewModel.FindCorners(Renderer, drawables, size) is { } box)
                corners[id] = box;
        }

        _corners[frame] = corners.ToImmutable();
    }

    // On the render thread, in the frame that the renderer has evaluated last.
    public Point[]? MeasureNow(Guid id)
        => _marked.FirstOrDefault(item => item.Id == id).Drawables is { } drawables
            ? PlayerViewModel.FindCorners(Renderer, drawables, Scene.FrameSize.Value.ToSize(1)) : null;

    // Once nothing plays or draws it any more.
    public void Dispose()
    {
        RenderThread.Dispatcher.Dispatch(() =>
        {
            Renderer.Dispose();
            FrameCache.Dispose();
        });
        ComposeThread.Dispatcher.Dispatch(Composer.Dispose);
    }
}
