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
    // Whether a time controller of an element beside this one can play it through a portal, or through several ones after another.
    public static bool IsPlayedByOther(Scene scene, Element element)
    {
        var seen = new HashSet<Element>();
        return IsPlayed(element);

        bool IsPlayed(Element played)
        {
            using var beside = new PooledList<Element>();
            scene.ElementIndex.Query(played.Start.Value, played.Range.End, beside);
            return beside.Any(other => other.Objects.OfType<PortalObject>().Any(portal => BringsIn(portal, played.ZIndex.Value)) && seen.Add(other)
                && (other.Objects.OfType<DrawableTimeController>().Any() || IsPlayed(other)));
        }

        static bool BringsIn(PortalObject portal, int layer)
        {
            (int first, int last) = portal.GetInputLayerSpan(portal.Count.Value);
            return layer >= first && (layer <= last || portal.Count.HasExpression);
        }
    }

    /// <summary>What the portals of a scene bring in at one time, in the order that playback takes the layers.</summary>
    internal sealed class PortalInputs
    {
        private readonly Dictionary<PortalObject, IReadOnlyList<Node>> _inputs = new(ReferenceEqualityComparer.Instance);
        private readonly SceneLayerSnapshot _layers;
        private readonly EvaluationContext _context;

        public PortalInputs(Scene scene, MediaTime time)
        {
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
            (_layers, _context) = (inputs._layers, inputs._context);
            foreach ((PortalObject source, PortalObject copy) in from.Objects.OfType<PortalObject>().Zip(to.Objects.OfType<PortalObject>()))
                if (inputs._inputs.TryGetValue(source, out IReadOnlyList<Node>? nodes)) _inputs[copy] = nodes;
        }

        // The same for a copy of an element.
        public PortalInputs For(Element element, Element copy) => new(this, element, copy);

        // Null for one that is not shown at that time.
        public IReadOnlyList<Node>? Get(PortalObject portal) => _inputs.GetValueOrDefault(portal);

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
