using Beutl.Collections.Pooled;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor;

// Finds what an analysis has to look at in the files that the elements of a scene show, as shots of one kind. It evaluates elements as a
// frame does, so that speed, offsets, loops and time controllers map to the frames that are drawn.
//
// It evaluates on the render thread, and belongs to it.
internal abstract class ElementShotFinder<TShot>(Scene scene, SceneRenderServices services, Rational? frameRate = null) : IDisposable
{
    private SceneCompositor? _compositor;

    protected SceneCompositor Compositor => _compositor ??= new SceneCompositor(scene, services) { ForceOriginalSource = true };

    public void Dispose() => _compositor?.Dispose();

    public TimeRange GetDrawnRange(Element element) => Compositor.GetDrawnRange(element);

    public void GetDrawnElements(MediaTime time, ICollection<Element> elements) => Compositor.GetDrawnElements(time, elements);

    // What element shows in the frame at time.
    public void Find(Element element, MediaTime time, List<TShot> shots, CancellationToken cancellationToken = default)
        => Visit(element, time, media => Find(media, shots), cancellationToken);

    // Adds what a video or an image that is drawn needs.
    protected abstract void Find(Drawable.Resource media, List<TShot> shots);

    // Gives the videos and images that element draws at time, also in what it shows.
    protected void Visit(Element element, MediaTime time, Action<Drawable.Resource> visit, CancellationToken cancellationToken)
    {
        using var resources = new PooledList<EngineObject.Resource>();
        Compositor.EvaluateElement(element, Compositor.GetElementTime(element, time), resources, frameRate, cancellationToken);
        foreach (EngineObject.Resource resource in resources)
            Visit(resource, visit);
    }

    private static void Visit(EngineObject.Resource? resource, Action<Drawable.Resource> visit)
    {
        if (resource is not { IsEnabled: true })
            return;

        switch (resource)
        {
            case SourceVideo.Resource or SourceImage.Resource:
                visit((Drawable.Resource)resource);
                break;

            case DrawableGroup.Resource group:
                foreach (Drawable.Resource child in group.Children)
                    Visit(child, visit);
                break;

            case DrawableDecorator.Resource decorator:
                foreach (Drawable.Resource child in decorator.Children)
                    Visit(child, visit);
                break;

            case DrawablePresenter.Resource presenter:
                Visit(presenter.Target, visit);
                break;

            case DrawableTimeController.Resource controller:
                Visit(controller.Target, visit);
                break;

            // A scene that is shown draws its transitions and track mattes with these.
            case ClipTransitionPresenter.Resource transition:
                foreach (Drawable.Resource child in transition.From.Concat(transition.To))
                    Visit(child, visit);
                break;

            case TrackMattePresenter.Resource masked:
                foreach (Drawable.Resource child in masked.Content.Drawables.Concat(masked.Matte?.Drawables ?? []))
                    Visit(child, visit);
                break;

            case SceneDrawable.Resource { Frame: { } frame }:
                foreach (EngineObject.Resource child in frame.Objects)
                    Visit(child, visit);
                break;
        }
    }
}

internal static class ElementContents
{
    // Whether element, or a scene that it shows, may have something that isWanted, which only looking at what it shows can tell for sure.
    // This is asked for at every edit, so nothing is searched for in the project. With scenes, they are given every scene that element
    // shows, also through another one.
    public static bool MayHave(Element element, Func<IHierarchical, bool> isWanted, ISet<Scene>? scenes = null)
    {
        bool mayHave = false;
        var visited = new HashSet<IHierarchical>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<IHierarchical>();
        pending.Push(element);
        while (pending.TryPop(out IHierarchical? current))
        {
            if (!visited.Add(current))
                continue;
            if (isWanted(current))
            {
                if (scenes == null)
                    return true;
                mayHave = true;
            }

            foreach (IHierarchical child in current.HierarchicalChildren)
                pending.Push(child);
            if (current is not EngineObject owner)
                continue;

            // What is shown by its name is no child.
            foreach (IProperty property in owner.Properties)
            {
                if (property is IExpressionProperty<Scene?> shown)
                {
                    mayHave |= SceneReference.IsDynamic(shown);
                    if (SceneReference.Find(owner, shown) is { } scene)
                    {
                        scenes?.Add(scene);
                        pending.Push(scene);
                    }
                }
                // A presenter names any drawable of the project, which only looking at what it shows finds.
                else if (property is IExpressionProperty<Drawable?> { Expression: { } target }
                         && (target as IReferenceExpression)?.ObjectId != Guid.Empty)
                {
                    mayHave = true;
                }
            }

            if (mayHave && scenes == null)
                return true;
        }

        return mayHave;
    }
}
