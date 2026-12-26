using Beutl.Audio;
using Beutl.Collections.Pooled;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Lighting;
using Beutl.Media;

namespace Beutl.ProjectSystem;

internal readonly record struct Scene3DContentItem(Element? Element, EngineObject Object, bool IsHidden);

internal sealed class Scene3DContent
{
    public Scene3DContent(
        Element element,
        Scene3D scene,
        bool isHidden,
        List<Scene3DContentItem> lights,
        List<Scene3DContentItem> objects
    )
    {
        Element = element;
        Scene = scene;
        IsHidden = isHidden;
        Lights = lights;
        Objects = objects;
    }

    public Element Element { get; }
    public Scene3D Scene { get; }
    public bool IsHidden { get; }
    public List<Scene3DContentItem> Lights { get; }
    public List<Scene3DContentItem> Objects { get; }
}

// Resolves the contents of the 3D scenes at a scene time from the timeline elements, following the flow the
// compositor builds. Unlike the compositor, disabled Object3D and Light3D items stay in the result as hidden.
internal static class Scene3DContents
{
    private readonly record struct FlowItem(Element? Element, EngineObject Object, FlowInputKind Kind, bool Hidden);

    public static IReadOnlyList<Scene3DContent> Resolve(Scene scene, MediaTime time)
    {
        var results = new List<Scene3DContent>();
        SceneElementIndex index = scene.ElementIndex;
        SceneLayerSnapshot layers = SceneLayerSnapshot.Build(scene);
        MediaTime tolerance = ElementTransitions.AdjacencyTolerance;
        using var candidates = new PooledList<Element>();
        index.Query(time - tolerance, time + tolerance, candidates);
        using var remaining = new PooledList<Element>(candidates.Count);
        foreach (Element item in candidates)
        {
            if (!item.IsEnabled.Value || !item.CoversGraphicsTime(time))
                continue;
            if (layers.ShouldSkip(item.ZIndex.Value, CompositionTarget.Graphics))
                continue;
            remaining.Add(item);
        }

        if (!IsSortedByLayer(remaining, index))
            index.Sort(remaining);
        var context = new CompositionContext(time);

        for (int i = 0; i < remaining.Count; i++)
        {
            Element element = remaining[i];
            var flow = new List<FlowItem>();
            ProcessElement(element, context, remaining, flow, results);
        }

        DropItemsTakenByEnabledScenes(results);
        return results;
    }

    // A disabled scene takes nothing from the flow, so an item it lists may also reach an enabled scene.
    private static void DropItemsTakenByEnabledScenes(List<Scene3DContent> contents)
    {
        if (!contents.Exists(content => content.IsHidden))
            return;

        var listed = new HashSet<EngineObject>(ReferenceEqualityComparer.Instance);
        foreach (Scene3DContent content in contents.OrderBy(content => content.IsHidden))
        {
            content.Lights.RemoveAll(item => !listed.Add(item.Object));
            content.Objects.RemoveAll(item => !listed.Add(item.Object));
        }
    }

    private static bool IsSortedByLayer(IReadOnlyList<Element> elements, SceneElementIndex index)
    {
        for (int i = 1; i < elements.Count; i++)
        {
            Element previous = elements[i - 1];
            Element current = elements[i];
            int previousLayer = previous.ZIndex.Value;
            int currentLayer = current.ZIndex.Value;
            if (previousLayer > currentLayer)
                return false;
            if (previousLayer == currentLayer && index.CompareSceneOrder(previous, current) < 0)
                return false;
        }

        return true;
    }

    private static void ProcessElement(
        Element element,
        CompositionContext context,
        IList<Element> remaining,
        List<FlowItem> flow,
        List<Scene3DContent> results
    )
    {
        if (!element.IsVisibleInOutput.Value)
            return;

        foreach (EngineObject obj in element.Objects)
        {
            if (!obj.IsEnabled.Value)
            {
                if (obj is Object3D or Light3D)
                    flow.Add(new FlowItem(element, obj, KindOf(obj), Hidden: true));
                else if (obj is Scene3D disabledScene)
                    ProcessScene3D(element, disabledScene, flow, results, isHidden: true);
                continue;
            }

            CompositionTarget target = obj.GetCompositionTarget();
            if (target != CompositionTarget.Unknown && target != CompositionTarget.Graphics)
                continue;

            switch (obj)
            {
                case PortalObject portal:
                    if (context.Get(portal.Clear))
                        flow.Clear();

                    (int First, int Last) span = portal.GetInputLayerSpan(context.Get(portal.Count));
                    int index = 0;
                    while (PortalObject.TakeNextInput(remaining, span, ref index) is { } input)
                    {
                        // As in the compositor, an input neither clears nor takes what came before it.
                        var inputFlow = new List<FlowItem>();
                        ProcessElement(input, context, remaining, inputFlow, results);
                        flow.AddRange(inputFlow);
                    }

                    break;

                case Scene3D scene3D:
                    ProcessScene3D(element, scene3D, flow, results, isHidden: false);
                    break;

                default:
                    if (obj is IFlowInputOperator flowOperator)
                    {
                        FlowInputKind consumed = flowOperator.ConsumedInputs;
                        if (consumed != FlowInputKind.None)
                            flow.RemoveAll(item => (item.Kind & consumed) != 0);
                    }

                    FlowInputKind kind = KindOf(obj);
                    if (kind != FlowInputKind.None)
                        flow.Add(new FlowItem(element, obj, kind, Hidden: false));
                    break;
            }
        }
    }

    private static void ProcessScene3D(
        Element element,
        Scene3D scene3D,
        List<FlowItem> flow,
        List<Scene3DContent> results,
        bool isHidden
    )
    {
        var lights = new List<Scene3DContentItem>();
        var objects = new List<Scene3DContentItem>();
        foreach (FlowItem item in flow)
        {
            if (item.Kind == FlowInputKind.Light3D)
                lights.Add(new Scene3DContentItem(item.Element, item.Object, item.Hidden));
            else if (item.Kind == FlowInputKind.Object3D)
                objects.Add(new Scene3DContentItem(item.Element, item.Object, item.Hidden));
        }

        if (!isHidden)
            flow.RemoveAll(item => item.Kind is FlowInputKind.Light3D or FlowInputKind.Object3D);

        foreach (Light3D light in scene3D.Lights)
            lights.Add(new Scene3DContentItem(null, light, !light.IsEnabled.Value));
        foreach (Object3D obj in scene3D.Objects)
            objects.Add(new Scene3DContentItem(null, obj, !obj.IsEnabled.Value));

        results.Add(new Scene3DContent(element, scene3D, isHidden, lights, objects));
        if (!isHidden)
            flow.Add(new FlowItem(element, scene3D, FlowInputKind.Drawable, Hidden: false));
    }

    private static FlowInputKind KindOf(EngineObject obj) =>
        obj switch
        {
            Object3D => FlowInputKind.Object3D,
            Light3D => FlowInputKind.Light3D,
            Drawable => FlowInputKind.Drawable,
            Sound => FlowInputKind.Sound,
            IFlowOperator => FlowInputKind.Any,
            _ => FlowInputKind.None,
        };
}
