using Beutl.Collections.Pooled;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal static partial class SlippableMedia
{
    /// <summary>What the portals of a scene bring in at one time, in the order that playback takes the layers.</summary>
    internal sealed class PortalInputs
    {
        private readonly Dictionary<PortalObject, IReadOnlyList<Node>> _inputs = new(ReferenceEqualityComparer.Instance);
        private readonly SceneLayerSnapshot _layers;
        private readonly EvaluationContext _context;
        private readonly Scene _scene;

        public PortalInputs(Scene scene, MediaTime time)
        {
            _scene = scene;
            _layers = SceneLayerSnapshot.Build(scene);
            _context = new EvaluationContext(time);
            using var elements = new PooledList<Element>();
            SceneCompositor.CollectFrameElements(scene, time, elements, CompositionTarget.Graphics, null, _layers);
            while (elements.Count > 0)
            {
                Element element = elements[0];
                elements.RemoveAt(0);
                Evaluate(element, elements);
            }
        }

        private PortalInputs(PortalInputs inputs, Element from, Element to)
        {
            (_scene, _layers, _context) = (inputs._scene, inputs._layers, inputs._context);
            foreach ((PortalObject source, PortalObject copy) in from.Objects.OfType<PortalObject>().Zip(to.Objects.OfType<PortalObject>()))
                if (inputs._inputs.TryGetValue(source, out IReadOnlyList<Node>? nodes)) _inputs[copy] = nodes;
        }

        // The same for a copy of an element.
        public PortalInputs For(Element element, Element copy) => new(this, element, copy);

        // Null for one that is not shown at that time.
        public IReadOnlyList<Node>? Get(PortalObject portal) => _inputs.GetValueOrDefault(portal);

        // Whether the portals of element bring in another drawable in the range where played is not shown, or from a layer before it.
        public bool BringsOthers(Element element, Element played, TimeRange range)
        {
            (int First, int Last)[] spans = [.. element.Objects.OfType<PortalObject>().Where(static portal => portal.IsEnabled.Value)
                .Select(portal => portal.GetInputLayerSpan(portal.Count.Evaluate(_context)))];
            return _scene.Children.Any(other => other != played && other != element && other.IsEnabled.Value && other.IsVisibleInOutput.Value
                && spans.Any(span => other.ZIndex.Value >= span.First && other.ZIndex.Value <= span.Last)
                && other.Range.Intersect(range) is { IsEmpty: false } shown
                && (other.ZIndex.Value < played.ZIndex.Value || shown.Start < played.Range.Start || shown.End > played.Range.End)
                && other.Objects.Any(obj => obj is Drawable { IsEnabled.Value: true }
                    && !_layers.ShouldSkip(other.ZIndex.Value, obj.GetCompositionTarget())));
        }

        private List<Node> Evaluate(Element element, IList<Element> elements)
        {
            var flow = new List<Node>();
            if (!element.IsVisibleInOutput.Value) return flow;
            foreach (EngineObject obj in element.Objects)
            {
                if (!obj.IsEnabled.Value) continue;
                if (obj is PortalObject portal)
                {
                    if (portal.Clear.Evaluate(_context)) flow.Clear();
                    var taken = new List<Node>();
                    var span = portal.GetInputLayerSpan(portal.Count.Evaluate(_context));
                    int index = 0;
                    while (PortalObject.TakeNextInput(elements, span, ref index) is { } input)
                        taken.AddRange(Evaluate(input, elements));
                    _inputs[portal] = taken;
                    flow.AddRange(taken);
                    continue;
                }

                if (_layers.ShouldSkip(element.ZIndex.Value, obj.GetCompositionTarget())) continue;
                IReadOnlyList<Node> inputs = [];
                if (obj is DrawableTimeController)
                {
                    int first = flow.FindIndex(static node => node.Object is Drawable);
                    if (first >= 0)
                    {
                        inputs = [flow[first]];
                        flow.RemoveAt(first);
                    }
                }
                else if (obj is DrawableGroup or DrawableDecorator)
                {
                    inputs = flow.FindAll(static node => node.Object is Drawable);
                    flow.RemoveAll(static node => node.Object is Drawable);
                }

                flow.Add(new Node(obj, inputs, PortalInput: true));
            }

            return flow;
        }
    }
}
