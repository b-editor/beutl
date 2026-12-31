using Beutl.Animation;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal static partial class SlippableMedia
{
    private sealed class TargetCollector
    {
        private readonly Element _element;
        private readonly DecoderRegistry _decoders;
        private readonly Scene? _scene;
        private readonly IReadOnlySet<Element>? _timingPeers;
        private readonly bool _ignoreLoops;
        private readonly bool _forResize;
        private readonly bool _forSplit;
        private readonly IReadOnlyDictionary<Element, MediaTimeMapping.TrimRole>? _timingRoles;
        private readonly IReadOnlySet<DrawableTimeController>? _reenabledControllers;
        private readonly Dictionary<ITimeMappedSource, MediaTime?> _sourceDurations;
        private readonly SplitBatch? _batch;
        private readonly List<Target> _targets = new();
        private readonly List<Target> _paintTargets = new();
        private readonly List<Target>? _followers;
        private readonly PortalInputs? _portals;
        private readonly List<Content>? _contents;
        private readonly MediaTime _contentTime;
        private readonly List<DrawableTimeController> _disabledFlowControllers = new();
        private readonly HashSet<object> _path = new();
        private readonly List<MediaTimeMapping.ControllerLink> _controllers = new();
        private readonly SceneLayerSnapshot? _layers;
        private readonly int _sampleRate;
        private readonly HashSet<Element> _consumedPortalElements = new();
        private bool _opaqueConsumption;
        private int _paintDepth;
        private int _followerDepth;

        public TargetCollector(Element element, DecoderRegistry decoders, IReadOnlySet<Element>? timingPeers, bool ignoreLoops,
            IReadOnlyDictionary<Element, MediaTimeMapping.TrimRole>? timingRoles,
            IReadOnlySet<DrawableTimeController>? reenabledControllers = null, Dictionary<ITimeMappedSource, MediaTime?>? sourceDurations = null,
            bool forResize = false, SplitBatch? batch = null, bool forSplit = false, List<Target>? followers = null,
            PortalInputs? portals = null, List<Content>? contents = null, MediaTime contentTime = default)
        {
            _portals = portals;
            _contents = contents;
            _contentTime = contentTime;
            _element = element;
            _decoders = decoders;
            _scene = element.HierarchicalParent as Scene ?? batch?.Scene;
            _timingPeers = timingPeers;
            _ignoreLoops = ignoreLoops;
            _forResize = forResize;
            _forSplit = forSplit;
            _followers = followers;
            _timingRoles = timingRoles;
            _reenabledControllers = reenabledControllers;
            // Split copies hold the length of the source they were copied from. Reuse it only
            // within this batch, rather than reopening a decoder for every generated fragment.
            _sourceDurations = sourceDurations ?? batch?.SourceDurations ?? new(ReferenceEqualityComparer.Instance);
            _batch = batch;
            _layers = _scene is { } layerScene ? SceneLayerSnapshot.Build(layerScene) : null;
            _sampleRate = _scene.GetSampleRate();
        }

        public List<Target> Collect()
        {
            foreach (Node node in BuildFlow()) CollectNode(node);
            _targets.AddRange(_paintTargets);
            // Geometry does not write source offsets. An unknown duration is not
            // zero, and a disabled controller does not constrain the current clip.
            if (_forResize) return _targets.Where(t => t.IsSupported).ToList();
            if (_reenabledControllers != null || _disabledFlowControllers.Count == 0 || _targets.Any(t => !t.IsSupported)) return _targets;
            // A disabled controller contributes bounds only. Its future clock
            // must never replace the clock used to write the current source offset.
            // Rebuild the complete Flow: consuming its first entry moves a
            // controller to the end and can change a later controller's target.
            // Bound the state space on the editing thread; reject an unproven
            // graph atomically instead of omitting possible re-enabling states.
            const int maximumReenabledControllers = 7;
            if (_disabledFlowControllers.Count > maximumReenabledControllers)
            {
                CollectNode(new Node(new PortalObject(), [], Opaque: true));
                return _targets;
            }
            var targetsByOffset = _targets.ToLookup(t => t.Offset);
            for (int state = 1; state < 1 << _disabledFlowControllers.Count; state++)
            {
                var enabled = new HashSet<DrawableTimeController>();
                for (int i = 0; i < _disabledFlowControllers.Count; i++)
                    if ((state & (1 << i)) != 0) enabled.Add(_disabledFlowControllers[i]);
                var collector = new TargetCollector(_element, _decoders, _timingPeers, _ignoreLoops, _timingRoles, enabled, _sourceDurations,
                    batch: _batch, forSplit: _forSplit);
                foreach (Target reenabled in collector.Collect())
                {
                    Target[] owners = targetsByOffset[reenabled.Offset].ToArray();
                    if (owners.Length == 0)
                    {
                        // A newly opaque or previously absent input has no
                        // established offset clock. Preserve atomic rejection.
                        CollectNode(new Node(new PortalObject(), [], Opaque: true));
                        return _targets;
                    }
                    foreach (Target target in owners) target.SampleMappings.Add(reenabled.Mapping);
                }
            }
            return _targets;
        }

        private bool IsEnabled(EngineObject obj)
            => obj.IsEnabled.Value || obj is DrawableTimeController controller && _reenabledControllers?.Contains(controller) == true;

        private MediaTime? GetSourceDuration(ITimeMappedSource source)
        {
            // It limits nothing, so its file stays closed.
            if (_followerDepth > 0) return null;
            if (_sourceDurations.TryGetValue(source, out MediaTime? duration)) return duration;
            // All re-enabling states use the same pre-edit media. Keep only its
            // duration in this operation's cache so each reader is opened once
            // and its temporary resource is still disposed immediately.
            duration = source.GetSourceDuration(_decoders);
            _sourceDurations.Add(source, duration);
            return duration;
        }

        private List<Node> BuildFlow()
        {
            var flow = new List<Node>();
            bool portalFlow = false;
            foreach (EngineObject obj in _element.Objects)
            {
                if (obj is PortalObject { IsEnabled.Value: true } portal)
                {
                    portalFlow = true;
                    if (portal.Clear.Value || portal.Clear.HasExpression) flow.Clear();
                    // Imported media belongs to another element. For resize, keep
                    // only its place in Flow; neither its length nor its offsets
                    // belong to the consumer's editable media window.
                    IReadOnlyList<Node>? imported = _portals?.Get(portal) is { } atCut
                        ? atCut
                        : _forResize
                        ? portal.Count.HasExpression || portal.Count.Value > 0 ? null : []
                        : portal.Clear.HasExpression ? null : ResolvePortal(portal);
                    if (imported == null)
                    {
                        flow.Add(new Node(portal, [], Opaque: true));
                        _opaqueConsumption = true;
                    }
                    else flow.AddRange(imported);
                    flow.Add(new Node(portal, []));
                    continue;
                }
                IReadOnlyList<Node> inputs = [];
                if (obj is DrawableTimeController controller)
                {
                    int index = flow.FindIndex(node => node.Opaque || node.Object is Drawable && IsEnabled(node.Object));
                    if (index >= 0)
                    {
                        Node input = flow[index];
                        if (_forResize && input.Opaque && IsEnabled(controller))
                        {
                            // With no imported drawable, only the first local
                            // drawable can become this controller's input. Later
                            // drawables keep their bounds. Retain the portal's place
                            // in Flow for subsequent controllers.
                            int localIndex = flow.FindIndex(node => node.Object is Drawable && IsEnabled(node.Object));
                            if (localIndex >= 0) flow.RemoveAt(localIndex);
                            flow.Add(new Node(controller, [], Opaque: true));
                            continue;
                        }
                        if (IsEnabled(controller))
                        {
                            inputs = [input];
                            flow.RemoveAt(index);
                        }
                        else
                        {
                            _disabledFlowControllers.Add(controller);
                        }
                    }
                }
                else if (obj.IsEnabled.Value && obj is SoundGroup or DrawableGroup or DrawableDecorator)
                {
                    // A sound group leaves possible imported drawables in Flow.
                    bool Consumes(Node node) => obj is SoundGroup
                        ? IsEnabled(node.Object) && node.Object is Sound
                        : node.Opaque || IsEnabled(node.Object) && node.Object is Drawable;
                    inputs = flow.FindAll(Consumes);
                    flow.RemoveAll(Consumes);
                }
                flow.Add(new Node(obj, inputs, FlowResolved: portalFlow));
            }
            return flow;
        }

        private List<Node>? ResolvePortal(PortalObject portal)
        {
            if (portal.Count.HasExpression) return null;
            if (portal.Count.Value <= 0) return [];
            if (_opaqueConsumption || _element.HierarchicalParent is not Scene scene) return null;
            int firstLayer = portal.ZIndex.Value + 1;
            int lastLayer = portal.ZIndex.Value + portal.Count.Value;
            Element[] candidates = scene.Children.Where(candidate => candidate.IsEnabled.Value && candidate.ZIndex.Value >= firstLayer && candidate.ZIndex.Value <= lastLayer
                && IsPortalCandidate(candidate)
                && !_consumedPortalElements.Contains(candidate)
                && candidate.Objects.Any(obj => obj.IsEnabled.Value && LayerVisible(candidate, obj.GetCompositionTarget()))).ToArray();
            if (candidates.Length == 0) return [];
            // A single plain provider has one stable input order whenever it is
            // active. Switching, nested, or competing portals need a richer flow
            // model; never substitute the controller's stored target for them.
            if (candidates.Length != 1) return null;
            Element owner = candidates[0];
            if (HasCompetingFlowConsumer()) return null;
            EngineObject[] objects = owner.Objects.Where(obj => obj.IsEnabled.Value && LayerVisible(owner, obj.GetCompositionTarget())).ToArray();
            if (HasNonPlainProviderObject(objects)) return null;
            if (IsClaimedByEarlierPortal(scene, owner, objects)) return null;
            _consumedPortalElements.Add(owner);
            return objects.Select(obj => new Node(obj, [], PortalInput: true)).ToList();
        }

        private bool HasCompetingFlowConsumer()
            => _element.Objects.Count(obj => IsEnabled(obj) && obj is DrawableTimeController) > 1
                || _element.Objects.Any(obj => IsEnabled(obj) && (obj is IPresenter<Drawable> && obj is not DrawableTimeController
                    || obj is IFlowOperator && obj is not DrawableTimeController));

        private static bool HasNonPlainProviderObject(EngineObject[] objects)
            => objects.Any(obj => obj is IFlowOperator or IPresenter<Drawable> || obj is not Drawable and not Sound);

        private bool IsClaimedByEarlierPortal(Scene scene, Element owner, EngineObject[] objects)
            => scene.Children.Any(other => other.IsEnabled.Value && other != _element && other.ZIndex.Value <= _element.ZIndex.Value && IsPortalCandidate(other)
                && objects.Any(obj => LayerVisible(other, obj.GetCompositionTarget()))
                && other.Objects.OfType<PortalObject>().Any(prior => prior.IsEnabled.Value
                    && (prior.Count.HasExpression || prior.ZIndex.Value < owner.ZIndex.Value && prior.ZIndex.Value + prior.Count.Value >= owner.ZIndex.Value)));

        private bool IsPortalCandidate(Element candidate)
            => candidate.Start.Value < _element.Range.End && _element.Start.Value < candidate.Range.End;

        private bool LayerVisible(Element candidate, CompositionTarget target)
            => _layers?.ShouldSkip(candidate.ZIndex.Value, target) != true;

        private void AddTarget(Target target)
        {
            if (_followerDepth > 0) _followers!.Add(target);
            else if (_paintDepth > 0) _paintTargets.Add(target);
            else _targets.Add(target);
        }

        private void CollectNode(Node node, bool referenced = false)
        {
            // A cut moves nothing that another element holds.
            if (_contents != null && node.PortalInput) return;
            if (node.Opaque)
            {
                if (_forResize) return;
                // These unattached properties only carry a rejected constraint;
                // IsSupported prevents them from ever becoming an offset write.
                AddTarget(new Target(Property.CreateExpression<MediaTime>(), null,
                    new MediaTimeMapping(_element, node.Object, Property.CreateExpression(100f), [], 60), _element.Length.Value));
                return;
            }
            CollectFrom(node.Object, node.Inputs, node.FlowResolved, referenced, portalInput: node.PortalInput);
        }

        // Keep disabled streams in sync too. Detect cycles per path, rather than
        // discarding a second path whose time controller can impose tighter bounds.
        private void CollectFrom(EngineObject obj, IReadOnlyList<Node>? inputs = null, bool flowResolved = false, bool referenced = false, bool portalInput = false)
        {
            if (_forResize && !referenced && !obj.IsEnabled.Value) return;
            if (!_path.Add(obj)) return;
            if (inputs != null && obj is SoundGroup or DrawableGroup or DrawableDecorator)
            {
                foreach (Node child in inputs) CollectNode(child);
            }

            switch (obj)
            {
                case ITimeMappedSource source:
                    {
                        MediaTime? duration = GetSourceDuration(source);
                        // Audio integrates its speed per sample; drawables integrate theirs at 60 Hz.
                        int sampleRate = obj is Sound ? _sampleRate : 60;
                        AddTarget(new Target(source.OffsetPosition, duration,
                            new MediaTimeMapping(_element, obj, source.Speed ?? Property.CreateValue(100f), _controllers, sampleRate,
                                duration, _timingPeers, _ignoreLoops, _timingRoles, portalInput), _element.Length.Value));
                    }
                    break;
                case AudioVisualizerDrawable visualizer when ElementStructureService.OwnedSound(visualizer) is { } sound:
                    CollectFollower(sound, referenced: false, portalInput);
                    break;
                case INestedInputs container:
                    foreach (EngineObject child in container.NestedInputs) CollectFrom(child);
                    break;
                case DrawableTimeController controller:
                    // A controller inside paint has no flow input; never follow its
                    // target or treat it as an unknown edit blocker.
                    if (_paintDepth > 0) break;
                    Node? input = inputs?.FirstOrDefault();
                    if (input?.Opaque == true)
                    {
                        CollectNode(input);
                        break;
                    }
                    if (input == null && flowResolved) break;
                    if (input == null && controller.Target.HasExpression)
                    {
                        if (_contents != null && controller.Target.Evaluate(new EvaluationContext(_contentTime)) is { } shown)
                        {
                            AddContent(controller, shown, null);
                            _controllers.RemoveAt(_controllers.Count - 1);
                        }
                        // Represent an unknown target as an unsupported mapping, even
                        // when its stored target is null, so linked edits remain atomic.
                        // A consumed Flow input overrides Target and needs no such guard.
                        AddTarget(new Target(controller.OffsetPosition, null,
                            new MediaTimeMapping(_element, controller, controller.Speed, _controllers, 60,
                                timingPeers: _timingPeers, timingRoles: _timingRoles), _element.Length.Value));
                        break;
                    }
                    if ((input?.Object ?? controller.Target.Value) is Drawable target)
                    {
                        bool applyMapping = IsEnabled(controller) || referenced || input == null;
                        if (applyMapping) AddContent(controller, target, input);
                        if (input != null) CollectNode(input, referenced: true);
                        else CollectFrom(target, referenced: true);
                        if (applyMapping) _controllers.RemoveAt(_controllers.Count - 1);
                    }
                    break;
                case IPresenter<Drawable> presenter when _paintDepth == 0:
                    if (presenter.Target.HasExpression)
                        CollectNode(new Node(obj, [], Opaque: true));
                    else if (presenter.Target.Value is { } presented)
                        CollectFrom(presented, referenced: true);
                    break;
            }

            // Collect paint after the object itself; paint targets are appended after
            // all direct media so a painted shape never leads the readout.
            if (!_forResize)
            {
                _paintDepth++;
                try
                {
                    foreach (var child in PaintInputs.Children(obj))
                        CollectFrom(child, referenced: referenced, portalInput: portalInput);
                    if (obj is IScenePlacement placement)
                    {
                        foreach (EngineObject child in placement.GetOwnedInputs())
                            CollectFollower(child, referenced, portalInput);
                    }
                }
                finally
                {
                    _paintDepth--;
                }
            }
            _path.Remove(obj);
        }

        // Puts the controller on the path to what it plays.
        private void AddContent(DrawableTimeController controller, Drawable target, Node? input)
        {
            if (_contents == null)
            {
                _controllers.Add(new MediaTimeMapping.ControllerLink(controller, target));
                return;
            }

            var own = new List<EngineObject>();
            var others = new List<Drawable>();
            bool keepsSceneTime = false;
            bool isFixed = false;
            foreach (EngineObject root in input == null ? [target] : Objects(input))
            {
                if (IsOwn(root))
                {
                    own.Add(root);
                }
                else
                {
                    keepsSceneTime = true;
                    if (root is Drawable other && !ReferenceEquals(root, target)) others.Add(other);
                }

                foreach (object obj in ChildObjects.Walk(root, static obj => obj is ProjectItem))
                {
                    keepsSceneTime |= obj is IKeyFrameAnimation { UseGlobalClock.Value: true, KeyFrames.Count: > 0 }
                        || (obj is EngineObject { IsTimeAnchor.Value: true } anchored && anchored.FindHierarchicalParent<EngineObject>() != null);
                    isFixed |= obj is ITimeMappedSource { OffsetPosition.HasExpression: true };
                }
            }

            _controllers.Add(new MediaTimeMapping.ControllerLink(controller, target, !IsOwn(target), others, keepsSceneTime, isFixed));
            _contents.Add(new Content(_element, [.. _controllers], own));
            return;

            bool IsOwn(EngineObject obj) => ReferenceEquals(FlowNode.GetClipOwner(obj), _element);

            static IEnumerable<EngineObject> Objects(Node node) => [node.Object, .. node.Inputs.SelectMany(Objects)];
        }

        // The sound of a visualizer and what a placement gives the inputs of its scene. A split continues them as any media. A slip or
        // a trim takes them along, but they do not limit it.
        private void CollectFollower(EngineObject obj, bool referenced, bool portalInput)
        {
            if (_forSplit)
            {
                CollectFrom(obj, referenced: referenced, portalInput: portalInput);
            }
            else if (_followers != null)
            {
                _followerDepth++;
                CollectFrom(obj, referenced: referenced, portalInput: portalInput);
                _followerDepth--;
            }
        }
    }
}
