using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Rendering;

[Flags]
internal enum UnloadedIncidentTarget
{
    None = 0,
    Graphics = 1,
    Audio = 2,
    Both = Graphics | Audio,
}

// What a render left out because this host could not load the objects: the fallbacks an Element (or a SceneInput) holds,
// and the recovery incidents an Element keeps when its saved file is not regenerated.
internal static class UnloadedObjectDiagnostics
{
    private const string NotFoundExplanation = "a newer version of Beutl or an extension that is not installed";

    // Call on the thread that owns the scene: the incidents are read from the live scene before any snapshot is made,
    // since a snapshot does not keep SuppressedStorageSource. The element ranges, layer mute/solo permissions, and
    // enabled embedded scene references are captured with them so that a storyboard, whose shots are resolved from the
    // snapshot afterwards, still scopes to the live scene. Each unique Scene is captured once and shared across
    // references so branching graphs cannot grow exponentially during capture.
    internal static UnloadedObjectSceneCapture Capture(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        var capturedByScene = new Dictionary<Scene, UnloadedObjectSceneCapture>(ReferenceEqualityComparer.Instance);
        var worklist =
            new Queue<(
                Scene Scene,
                UnloadedObjectSceneCapture Capture,
                List<UnloadedElement> Elements,
                List<UnloadedIncident> SceneIncidents
            )>();
        UnloadedObjectSceneCapture root = GetOrEnqueueCapture(scene, capturedByScene, worklist);

        while (worklist.TryDequeue(out var current))
        {
            SceneLayerSnapshot layers = SceneLayerSnapshot.Build(current.Scene);
            bool hasTrackMatte = HasAnyTrackMatteConsumer(current.Scene, layers);
            bool anyMatteSupplier = false;

            foreach (Element element in current.Scene.Children)
            {
                if (!element.IsEnabled.Value)
                {
                    continue;
                }

                int zIndex = element.ZIndex.Value;
                bool skippedGraphics = layers.ShouldSkip(zIndex, CompositionTarget.Graphics);
                bool normalGraphics = element.IsVisibleInOutput.Value && !skippedGraphics;
                bool canSupplyMatteGraphics =
                    !normalGraphics
                    && hasTrackMatte
                    && !layers.ShouldSkip(zIndex, CompositionTarget.Graphics, ignoreSolo: true);
                bool skipAudio = layers.ShouldSkip(zIndex, CompositionTarget.Audio);
                UnloadedIncidentTarget allowedTargets =
                    (normalGraphics ? UnloadedIncidentTarget.Graphics : UnloadedIncidentTarget.None)
                    | (!skipAudio ? UnloadedIncidentTarget.Audio : UnloadedIncidentTarget.None);

                TimeRange? hiddenStartTransitionRegion = null;
                TimeRange? hiddenEndTransitionRegion = null;
                if (current.Scene.HasTransitions && !normalGraphics && !skippedGraphics)
                {
                    if (
                        ElementTransitions.GetBoundaryAtStart(element) is { HasVisibleSide: true } startBoundary
                        && ReferenceEquals(startBoundary.Transition, element.EnterTransition.Value)
                    )
                    {
                        hiddenStartTransitionRegion = startBoundary.Region;
                    }

                    if (
                        ElementTransitions.GetBoundaryAtEnd(element) is { HasVisibleSide: true } endBoundary
                        && ReferenceEquals(endBoundary.Transition, element.ExitTransition.Value)
                    )
                    {
                        hiddenEndTransitionRegion = endBoundary.Region;
                    }
                }

                bool hiddenTransitionGraphics =
                    hiddenStartTransitionRegion is not null || hiddenEndTransitionRegion is not null;
                if (
                    allowedTargets == UnloadedIncidentTarget.None
                    && !canSupplyMatteGraphics
                    && !hiddenTransitionGraphics
                )
                {
                    continue;
                }

                var incidents = new List<UnloadedIncident>();
                CollectElementIncidents(current.Scene, element, incidents);
                MarkTransitionIncidents(element, incidents);

                UnloadedIncidentTarget captureTargets =
                    allowedTargets
                    | (canSupplyMatteGraphics ? UnloadedIncidentTarget.Graphics : UnloadedIncidentTarget.None);
                var embeddedScenes = new List<EmbeddedSceneReference>();
                CollectEmbeddedScenes(element, captureTargets, capturedByScene, worklist, embeddedScenes);

                if (incidents.Count > 0 || embeddedScenes.Count > 0)
                {
                    TimeRange? transitionStartRegion = null;
                    TimeRange? transitionEndRegion = null;
                    MediaTime lastFrameTime = default;
                    if (current.Scene.HasTransitions && (normalGraphics || canSupplyMatteGraphics))
                    {
                        CaptureTransitionRegions(
                            element,
                            out transitionStartRegion,
                            out transitionEndRegion,
                            out lastFrameTime
                        );
                    }

                    if (canSupplyMatteGraphics)
                    {
                        anyMatteSupplier = true;
                    }

                    current.Elements.Add(
                        new UnloadedElement(
                            element.Range,
                            allowedTargets,
                            incidents.ToArray(),
                            embeddedScenes.ToArray(),
                            transitionStartRegion,
                            transitionEndRegion,
                            lastFrameTime,
                            zIndex,
                            canSupplyMatteGraphics,
                            hiddenStartTransitionRegion,
                            hiddenEndTransitionRegion
                        )
                    );
                }
            }

            if (anyMatteSupplier)
            {
                current.Capture.MatteGraph = BuildMatteGraph(current.Scene, layers);
            }

            foreach (SceneInput input in current.Scene.Inputs)
            {
                CollectInputIncidents(current.Scene, input, current.SceneIncidents);
            }
        }

        foreach (UnloadedObjectSceneCapture capture in capturedByScene.Values)
        {
            capture.FreezeCapturedWindow();
        }

        return root;
    }

    private static void CaptureTransitionRegions(
        Element element,
        out TimeRange? transitionStartRegion,
        out TimeRange? transitionEndRegion,
        out MediaTime lastFrameTime
    )
    {
        transitionStartRegion = null;
        transitionEndRegion = null;
        lastFrameTime = default;

        TransitionBoundary? startBoundary = ElementTransitions.GetBoundaryAtStart(element);
        if (startBoundary is { Region: var sr } && sr.Start < element.Range.Start)
        {
            MediaTime trStartEnd = sr.End < element.Range.Start ? sr.End : element.Range.Start;
            transitionStartRegion = TimeRange.FromRange(sr.Start, trStartEnd);
        }

        TransitionBoundary? endBoundary = ElementTransitions.GetBoundaryAtEnd(element);
        if (endBoundary is { Region: var er })
        {
            MediaTime candidateLastFrame = ElementTransitions.GetLastFrameTime(element);
            MediaTime holdStart = er.Start > candidateLastFrame ? er.Start : candidateLastFrame;
            if (er.End > holdStart)
            {
                transitionEndRegion = TimeRange.FromRange(holdStart, er.End);
                lastFrameTime = candidateLastFrame;
            }
        }
    }

    private static bool HasAnyTrackMatteConsumer(Scene scene, SceneLayerSnapshot layers)
    {
        foreach (Element el in scene.Children)
        {
            if (
                el.IsEnabled.Value
                && el.HasTrackMatte
                && !layers.ShouldSkip(el.ZIndex.Value, CompositionTarget.Graphics, ignoreSolo: true)
            )
            {
                return true;
            }
        }

        return false;
    }

    private static CapturedMatteGraph? BuildMatteGraph(Scene scene, SceneLayerSnapshot layers)
    {
        var clips = new List<MatteClipInfo>();
        var consumers = new List<MatteConsumerInfo>();
        foreach (Element el in scene.Children)
        {
            int z = el.ZIndex.Value;
            TimeRange? trStart = null;
            TimeRange? trEnd = null;
            if (scene.HasTransitions && el.IsEnabled.Value)
            {
                CaptureTransitionRegions(el, out trStart, out trEnd, out _);
            }

            clips.Add(new MatteClipInfo(z, el.Range, trStart, trEnd));

            if (!el.IsEnabled.Value)
            {
                continue;
            }

            if (el.HasTrackMatte && !layers.ShouldSkip(z, CompositionTarget.Graphics, ignoreSolo: true))
            {
                consumers.Add(
                    new MatteConsumerInfo(
                        z,
                        el.Range,
                        trStart,
                        trEnd,
                        el.IsVisibleInOutput.Value,
                        layers.ShouldSkip(z, CompositionTarget.Graphics),
                        el.MatteSourceKind.Value,
                        el.MatteSourceZIndex.Value
                    )
                );
            }
        }

        return consumers.Count > 0 ? new CapturedMatteGraph(clips, consumers) : null;
    }

    private static UnloadedObjectSceneCapture GetOrEnqueueCapture(
        Scene scene,
        Dictionary<Scene, UnloadedObjectSceneCapture> capturedByScene,
        Queue<(
            Scene Scene,
            UnloadedObjectSceneCapture Capture,
            List<UnloadedElement> Elements,
            List<UnloadedIncident> SceneIncidents
        )> worklist
    )
    {
        if (capturedByScene.TryGetValue(scene, out UnloadedObjectSceneCapture? existing))
        {
            return existing;
        }

        var elements = new List<UnloadedElement>();
        var sceneIncidents = new List<UnloadedIncident>();
        var capture = new UnloadedObjectSceneCapture(
            scene.Start.Value,
            scene.Duration.Value,
            ExportRange.From(scene),
            elements,
            sceneIncidents
        );
        capturedByScene[scene] = capture;
        worklist.Enqueue((scene, capture, elements, sceneIncidents));
        return capture;
    }

    // The render_still scope: enabled, unmuted graphics elements active at the scene-relative sample time.
    internal static IReadOnlyList<string> CollectForTime(
        Scene scene,
        MediaTime relativeTime,
        IReadOnlyList<InstalledExtensionPackage> installedPackages
    )
    {
        return Capture(scene).ForTime(relativeTime, installedPackages);
    }

    // The render_storyboard scope: enabled, unmuted graphics elements active at any rendered shot time.
    internal static IReadOnlyList<string> CollectForTimes(
        Scene scene,
        IEnumerable<MediaTime> relativeTimes,
        IReadOnlyList<InstalledExtensionPackage> installedPackages
    )
    {
        return Capture(scene).ForTimes(relativeTimes, installedPackages);
    }

    // The export_video scope: enabled elements overlapping the range an export of the scene renders.
    internal static IReadOnlyList<string> CollectForWindow(
        Scene scene,
        IReadOnlyList<InstalledExtensionPackage> installedPackages
    )
    {
        return Capture(scene).ForWindow(installedPackages);
    }

    internal static IReadOnlyList<string> Describe(
        IReadOnlyList<RecoveryIncident> incidents,
        IReadOnlyList<InstalledExtensionPackage> installedPackages
    )
    {
        if (incidents.Count == 0)
        {
            return [];
        }

        IReadOnlyList<(InstalledExtensionPackage Package, int Objects)> held =
            InstalledExtensionPackageNotes.FindUnresolved(installedPackages, incidents);
        var details = new List<string>();
        if (held.Count > 0)
        {
            details.Add(InstalledExtensionPackageNotes.Describe(held));
        }

        int typeNotFoundCount = incidents.Count(static incident =>
            incident.Reason == nameof(FallbackReason.TypeNotFound)
        );
        int unknownTypeNotFound = typeNotFoundCount - held.Sum(static entry => entry.Objects);
        if (unknownTypeNotFound > 0)
        {
            details.Add(
                $"{unknownTypeNotFound} object(s) with type not found " + $"(TypeNotFound: {NotFoundExplanation})"
            );
        }

        foreach (
            IGrouping<string, RecoveryIncident> group in incidents
                .Where(static incident => incident.Reason != nameof(FallbackReason.TypeNotFound))
                .GroupBy(static incident => incident.Reason, StringComparer.Ordinal)
        )
        {
            details.Add(
                group.Key == nameof(FallbackReason.DeserializationFailed)
                    ? $"{group.Count()} object(s) could not be deserialized ({nameof(FallbackReason.DeserializationFailed)})"
                    : $"{group.Count()} object(s) could not be loaded ({group.Key})"
            );
        }

        return [$"The render left out {incidents.Count} object(s) Beutl could not load: {string.Join("; ", details)}."];
    }

    private static void CollectElementIncidents(Scene scene, Element element, List<UnloadedIncident> incidents)
    {
        string elementFile = DescribeElementFile(scene, element);
        IFallback[] fallbacks = CollectOwnedFallbacks(element);
        AddFallbackIncidents(scene, elementFile, fallbacks, incidents);
        AddSuppressedRecoveryIncidents(scene, elementFile, element, incidents);
    }

    private static void MarkTransitionIncidents(Element element, List<UnloadedIncident> incidents)
    {
        ClipTransition? enter = element.EnterTransition.Value;
        ClipTransition? exit = element.ExitTransition.Value;
        for (int i = 0; i < incidents.Count; i++)
        {
            UnloadedIncident incident = incidents[i];
            if (enter is not null && ReferenceEquals(incident.Source, enter))
            {
                incidents[i] = incident with { Transition = UnloadedTransitionIncident.Start };
            }
            else if (exit is not null && ReferenceEquals(incident.Source, exit))
            {
                incidents[i] = incident with { Transition = UnloadedTransitionIncident.End };
            }
        }
    }

    // A SceneInput is not an Element, so open_project does not report its fallback holder; a render still cannot use the
    // input's value, so it says it left the holder out whenever the scene has one.
    private static void CollectInputIncidents(Scene scene, SceneInput input, List<UnloadedIncident> incidents)
    {
        string inputName = string.IsNullOrWhiteSpace(input.Name.Value) ? input.Id.Value.ToString() : input.Name.Value;
        IFallback[] fallbacks = CollectOwnedFallbacks(input);
        AddFallbackIncidents(scene, inputName, fallbacks, incidents);
        AddSuppressedRecoveryIncidents(scene, inputName, input, incidents);
    }

    // Stop at nested Scene values so a direct SceneDrawable/SceneSound.ReferencedScene.Value is scoped through
    // CollectEmbeddedScenes instead of being attributed unconditionally to the referencing element.
    private static IFallback[] CollectOwnedFallbacks(CoreObject owner)
    {
        var seen = new HashSet<IFallback>(ReferenceEqualityComparer.Instance);
        var fallbacks = new List<IFallback>();
        CoreSerializer.Visit(owner, visit =>
        {
            if (
                (visit.Value is Scene || visit.Value is EngineObject { IsEnabled.Value: false })
                && !ReferenceEquals(visit.Value, owner)
            )
            {
                return CoreSerializationVisitAction.SkipChildren;
            }

            if (visit.Value is IFallback fallback && seen.Add(fallback))
            {
                fallbacks.Add(fallback);
            }

            return CoreSerializationVisitAction.Continue;
        });
        return fallbacks.ToArray();
    }

    private static void CollectEmbeddedScenes(
        Element element,
        UnloadedIncidentTarget allowedTargets,
        Dictionary<Scene, UnloadedObjectSceneCapture> capturedByScene,
        Queue<(
            Scene Scene,
            UnloadedObjectSceneCapture Capture,
            List<UnloadedElement> Elements,
            List<UnloadedIncident> SceneIncidents
        )> worklist,
        List<EmbeddedSceneReference> embeddedScenes
    )
    {
        var visited = new HashSet<IHierarchical>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<IHierarchical>();
        MediaTime elementStart = element.Start.Value;
        for (int i = element.Objects.Count - 1; i >= 0; i--)
        {
            stack.Push(element.Objects[i]);
        }

        while (stack.TryPop(out IHierarchical? node))
        {
            if (!visited.Add(node))
            {
                continue;
            }

            if (node is EngineObject { IsEnabled.Value: false })
            {
                continue;
            }

            if (node is SceneDrawable sceneDrawable && (allowedTargets & UnloadedIncidentTarget.Graphics) != 0)
            {
                CaptureEmbeddedScene(
                    sceneDrawable,
                    sceneDrawable.ReferencedScene,
                    sceneDrawable.OffsetPosition,
                    speedProperty: null,
                    elementStart,
                    UnloadedIncidentTarget.Graphics,
                    clampToDuration: false,
                    capturedByScene,
                    worklist,
                    embeddedScenes
                );
            }
            else if (node is SceneSound sceneSound && (allowedTargets & UnloadedIncidentTarget.Audio) != 0)
            {
                CaptureEmbeddedScene(
                    sceneSound,
                    sceneSound.ReferencedScene,
                    sceneSound.OffsetPosition,
                    sceneSound.Speed,
                    elementStart,
                    UnloadedIncidentTarget.Audio,
                    clampToDuration: true,
                    capturedByScene,
                    worklist,
                    embeddedScenes
                );
            }

            IReadOnlyList<IHierarchical> children = node.HierarchicalChildren;
            for (int i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }
    }

    private static void CaptureEmbeddedScene(
        EngineObject owner,
        IExpressionProperty<Scene?> referencedProperty,
        IExpressionProperty<MediaTime> offsetProperty,
        IExpressionProperty<float>? speedProperty,
        MediaTime elementStart,
        UnloadedIncidentTarget target,
        bool clampToDuration,
        Dictionary<Scene, UnloadedObjectSceneCapture> capturedByScene,
        Queue<(
            Scene Scene,
            UnloadedObjectSceneCapture Capture,
            List<UnloadedElement> Elements,
            List<UnloadedIncident> SceneIncidents
        )> worklist,
        List<EmbeddedSceneReference> embeddedScenes
    )
    {
        Scene? referenced = ResolveReferencedScene(owner, referencedProperty, elementStart);
        if (referenced is null)
        {
            return;
        }

        MediaTime ownerStart = owner.TimeRange.Value.Duration > MediaTime.Zero ? owner.Start : elementStart;
        MediaTime offset = ResolveMediaTime(offsetProperty, ownerStart);
        double speedRatio = speedProperty is null ? 1.0 : ResolveSpeedRatio(speedProperty, ownerStart);
        bool dynamicSpeed = speedProperty?.Expression is not null;
        if (!dynamicSpeed && (speedRatio <= 0 || !double.IsFinite(speedRatio)))
        {
            return;
        }

        UnloadedObjectSceneCapture childCapture = GetOrEnqueueCapture(referenced, capturedByScene, worklist);
        embeddedScenes.Add(
            new EmbeddedSceneReference(
                target,
                ownerStart,
                offset,
                speedRatio,
                clampToDuration,
                offsetProperty.Expression is not null || dynamicSpeed,
                childCapture
            )
        );
    }

    private static Scene? ResolveReferencedScene(
        EngineObject owner,
        IExpressionProperty<Scene?> property,
        MediaTime evalTime
    )
    {
        if (property.Expression is null)
        {
            return property.Value;
        }

        if (property.Expression is IReferenceExpression { HasPropertyPath: false } reference)
        {
            if (
                owner.FindHierarchicalRoot() is ICoreObject lookupRoot
                && ReferenceScope.Find(owner, reference.ObjectId, lookupRoot) is Scene found
            )
            {
                return found;
            }

            return owner
                    .FindHierarchicalParent<Project>()
                    ?.Items.FirstOrDefault(item => item.Id.Value == reference.ObjectId) as Scene;
        }

        try
        {
            return new CompositionContext(evalTime).Get(property);
        }
        catch
        {
            return null;
        }
    }

    private static MediaTime ResolveMediaTime(IExpressionProperty<MediaTime> property, MediaTime evalTime)
    {
        if (property.Expression is null)
        {
            return property.Value;
        }

        try
        {
            return new CompositionContext(evalTime).Get(property);
        }
        catch
        {
            return property.Value;
        }
    }

    private static double ResolveSpeedRatio(IExpressionProperty<float> property, MediaTime evalTime)
    {
        float percent = property.Value;
        if (property.Expression is not null)
        {
            try
            {
                percent = new CompositionContext(evalTime).Get(property);
            }
            catch
            {
                percent = property.Value;
            }
        }

        return percent / 100.0;
    }

    private static UnloadedIncidentTarget ClassifyFallbackTarget(IFallback fallback)
    {
        return fallback switch
        {
            Sound or AudioEffect => UnloadedIncidentTarget.Audio,
            Drawable or FilterEffect or Transform or ClipTransition or Brush or Geometry or PathSegment =>
                UnloadedIncidentTarget.Graphics,
            _ => UnloadedIncidentTarget.Both,
        };
    }

    private static string DescribeElementFile(Scene scene, Element element)
    {
        return element.Uri is { IsFile: true } uri && scene.Uri is { IsFile: true } sceneUri
            ? Path.GetRelativePath(Path.GetDirectoryName(sceneUri.LocalPath)!, uri.LocalPath).Replace('\\', '/')
            : element.Name.Value;
    }

    private static void AddFallbackIncidents(
        Scene scene,
        string elementFile,
        IFallback[] fallbacks,
        List<UnloadedIncident> incidents
    )
    {
        foreach (IFallback fallback in fallbacks)
        {
            fallback.TryGetTypeName(out string? typeName);
            if (
                string.Equals(typeName, IdentityHelper.WriteDiscriminator(fallback.GetType()), StringComparison.Ordinal)
            )
            {
                typeName = null;
            }

            incidents.Add(
                new UnloadedIncident(
                    new RecoveryIncident(
                        scene.Id.Value.ToString(),
                        scene.Name.Value,
                        elementFile,
                        fallback.Reason.ToString(),
                        typeName,
                        fallback.ErrorMessage
                    ),
                    fallback,
                    ClassifyFallbackTarget(fallback)
                )
            );
        }
    }

    private static void AddSuppressedRecoveryIncidents(
        Scene scene,
        string elementFile,
        CoreObject owner,
        List<UnloadedIncident> incidents
    )
    {
        if (
            owner.SuppressedStorageSource is
            { HasNonFallbackIncidents: true, RecoveryIncidents: { Length: > 0 } source }
        )
        {
            foreach (SuppressedRecoveryIncident recoveryIncident in source)
            {
                incidents.Add(
                    new UnloadedIncident(
                        new RecoveryIncident(
                            scene.Id.Value.ToString(),
                            scene.Name.Value,
                            elementFile,
                            recoveryIncident.Reason,
                            recoveryIncident.TypeName,
                            recoveryIncident.Message
                        ),
                        recoveryIncident,
                        UnloadedIncidentTarget.Both
                    )
                );
            }
        }
    }
}

// A lightweight snapshot of the unloaded objects of a live scene: the element ranges, layer mute/solo permissions,
// embedded scene captures, and recovery incidents, so each render tool can scope its warning after resolving the times
// it renders.
internal sealed class UnloadedObjectSceneCapture
{
    private const int MaxSceneNestingDepth = 32;

    private readonly record struct BlockedSceneConstraint(UnloadedObjectSceneCapture Scene, int MinCount);

    private sealed record VisitedTimeEntry(int Depth, BlockedSceneConstraint[]? BlockedBy);

    private sealed record VisitedWindowEntry(
        MediaTime Start,
        MediaTime End,
        int Depth,
        BlockedSceneConstraint[]? BlockedBy
    );

    private readonly MediaTime _sceneStart;
    private readonly MediaTime _sceneDuration;
    private readonly TimeRange _exportRange;
    private readonly IReadOnlyList<UnloadedElement> _elements;
    private readonly IReadOnlyList<UnloadedIncident> _sceneIncidents;
    private MediaTime _capturedWindowStart;
    private MediaTime _capturedWindowEnd;

    internal UnloadedObjectSceneCapture(
        MediaTime sceneStart,
        MediaTime sceneDuration,
        TimeRange exportRange,
        IReadOnlyList<UnloadedElement> elements,
        IReadOnlyList<UnloadedIncident> sceneIncidents
    )
    {
        _sceneStart = sceneStart;
        _sceneDuration = sceneDuration;
        _exportRange = exportRange;
        _elements = elements;
        _sceneIncidents = sceneIncidents;
    }

    internal MediaTime SceneStart => _sceneStart;

    internal MediaTime SceneDuration => _sceneDuration;

    internal CapturedMatteGraph? MatteGraph { get; set; }

    // The time span of every captured element and its transition regions. Dynamic embedded references
    // evaluate the child beyond its declared scene duration, so they scan this span instead.
    internal void FreezeCapturedWindow()
    {
        (_capturedWindowStart, _capturedWindowEnd) = ComputeCapturedWindow();
    }

    internal (MediaTime Start, MediaTime End) CapturedWindow() => (_capturedWindowStart, _capturedWindowEnd);

    private (MediaTime Start, MediaTime End) ComputeCapturedWindow()
    {
        bool hasRange = false;
        MediaTime start = default;
        MediaTime end = default;
        foreach (UnloadedElement element in _elements)
        {
            Include(element.Range);
            Include(element.TransitionStartRegion);
            Include(element.TransitionEndRegion);
            Include(element.HiddenStartTransitionRegion);
            Include(element.HiddenEndTransitionRegion);
        }

        if (hasRange && end > start)
        {
            return (start, end);
        }

        MediaTime fallbackEnd =
            _sceneDuration > MediaTime.Zero ? _sceneStart + _sceneDuration : _sceneStart + new MediaTime(1);
        return (_sceneStart, fallbackEnd > _sceneStart ? fallbackEnd : _sceneStart + new MediaTime(1));

        void Include(TimeRange? range)
        {
            if (range is not { } value)
            {
                return;
            }

            if (!hasRange)
            {
                start = value.Start;
                end = value.End;
                hasRange = true;
                return;
            }

            if (value.Start < start)
            {
                start = value.Start;
            }

            if (value.End > end)
            {
                end = value.End;
            }
        }
    }

    internal IReadOnlyList<string> ForTime(
        MediaTime relativeTime,
        IReadOnlyList<InstalledExtensionPackage> installedPackages
    )
    {
        var incidents = new List<UnloadedIncident>();
        var path = new List<UnloadedObjectSceneCapture> { this };
        var visited =
            new Dictionary<
                (UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target),
                List<VisitedTimeEntry>
            >();
        var visitedWindows =
            new Dictionary<
                (UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target),
                List<VisitedWindowEntry>
            >();
        CollectForTimeInto(relativeTime, UnloadedIncidentTarget.Graphics, path, visited, visitedWindows, incidents);
        return UnloadedObjectDiagnostics.Describe(SelectDistinct(incidents), installedPackages);
    }

    internal IReadOnlyList<string> ForTimes(
        IEnumerable<MediaTime> relativeTimes,
        IReadOnlyList<InstalledExtensionPackage> installedPackages
    )
    {
        MediaTime[] times = relativeTimes as MediaTime[] ?? relativeTimes.ToArray();
        var incidents = new List<UnloadedIncident>();
        if (times.Length == 0)
        {
            incidents.AddRange(_sceneIncidents);
        }
        else
        {
            var path = new List<UnloadedObjectSceneCapture> { this };
            var visited =
                new Dictionary<
                    (UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target),
                    List<VisitedTimeEntry>
                >();
            var visitedWindows =
                new Dictionary<
                    (UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target),
                    List<VisitedWindowEntry>
                >();
            foreach (MediaTime relativeTime in times)
            {
                CollectForTimeInto(
                    relativeTime,
                    UnloadedIncidentTarget.Graphics,
                    path,
                    visited,
                    visitedWindows,
                    incidents
                );
            }
        }

        return UnloadedObjectDiagnostics.Describe(SelectDistinct(incidents), installedPackages);
    }

    internal IReadOnlyList<string> ForWindow(IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        var incidents = new List<UnloadedIncident>();
        var path = new List<UnloadedObjectSceneCapture> { this };
        var visitedWindows =
            new Dictionary<
                (UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target),
                List<VisitedWindowEntry>
            >();
        var visitedTimes =
            new Dictionary<
                (UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target),
                List<VisitedTimeEntry>
            >();
        CollectForWindowInto(
            _exportRange.Start,
            _exportRange.End,
            UnloadedIncidentTarget.Both,
            path,
            visitedWindows,
            visitedTimes,
            incidents
        );
        return UnloadedObjectDiagnostics.Describe(SelectDistinct(incidents), installedPackages);
    }

    // Mirrors SceneEvaluationGuard: allow a scene at most twice on the active path (itself and one recursive copy),
    // and cap total nesting depth so deeply chained references cannot overflow the stack.
    private static bool CanEnter(
        UnloadedObjectSceneCapture candidate,
        List<UnloadedObjectSceneCapture> path,
        out bool blockedByCycle
    )
    {
        blockedByCycle = false;
        if (path.Count >= MaxSceneNestingDepth)
        {
            return false;
        }

        int existingCount = 0;
        foreach (UnloadedObjectSceneCapture entry in path)
        {
            if (ReferenceEquals(entry, candidate))
            {
                existingCount++;
                if (existingCount == 2)
                {
                    blockedByCycle = true;
                    return false;
                }
            }
        }

        return true;
    }

    private static int CountOnPath(UnloadedObjectSceneCapture candidate, List<UnloadedObjectSceneCapture> path)
    {
        int count = 0;
        foreach (UnloadedObjectSceneCapture entry in path)
        {
            if (ReferenceEquals(entry, candidate))
            {
                count++;
            }
        }

        return count;
    }

    private static bool IsBlockedByCovered(BlockedSceneConstraint[]? blockedBy, List<UnloadedObjectSceneCapture> path)
    {
        if (blockedBy is null)
        {
            return true;
        }

        foreach (BlockedSceneConstraint constraint in blockedBy)
        {
            if (CountOnPath(constraint.Scene, path) < constraint.MinCount)
            {
                return false;
            }
        }

        return true;
    }

    private static BlockedSceneConstraint[]? BuildBlockedConstraints(
        HashSet<UnloadedObjectSceneCapture>? childBlocked,
        List<UnloadedObjectSceneCapture> path
    )
    {
        if (childBlocked is null || childBlocked.Count == 0)
        {
            return null;
        }

        List<BlockedSceneConstraint>? constraints = null;
        foreach (UnloadedObjectSceneCapture scene in childBlocked)
        {
            int count = CountOnPath(scene, path);
            if (count > 0)
            {
                constraints ??= [];
                constraints.Add(new BlockedSceneConstraint(scene, count));
            }
        }

        return constraints?.ToArray();
    }

    private static void AddBlockedScene(
        ref HashSet<UnloadedObjectSceneCapture>? blockedScenes,
        UnloadedObjectSceneCapture scene
    )
    {
        blockedScenes ??= new HashSet<UnloadedObjectSceneCapture>(ReferenceEqualityComparer.Instance);
        blockedScenes.Add(scene);
    }

    private static void MergeBlockedConstraints(
        ref HashSet<UnloadedObjectSceneCapture>? blockedScenes,
        BlockedSceneConstraint[]? constraints
    )
    {
        if (constraints is null)
        {
            return;
        }

        blockedScenes ??= new HashSet<UnloadedObjectSceneCapture>(ReferenceEqualityComparer.Instance);
        foreach (BlockedSceneConstraint constraint in constraints)
        {
            blockedScenes.Add(constraint.Scene);
        }
    }

    private HashSet<UnloadedObjectSceneCapture>? CollectForTimeInto(
        MediaTime relativeTime,
        UnloadedIncidentTarget requestedTargets,
        List<UnloadedObjectSceneCapture> path,
        Dictionary<
            (UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target),
            List<VisitedTimeEntry>
        > visited,
        Dictionary<
            (UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target),
            List<VisitedWindowEntry>
        > visitedWindows,
        List<UnloadedIncident> sink
    )
    {
        MediaTime renderTime = relativeTime + _sceneStart;
        HashSet<int>? activeMatteLayers =
            (requestedTargets & UnloadedIncidentTarget.Graphics) != 0
                ? MatteGraph?.ResolveActiveMatteLayersAt(renderTime)
                : null;
        HashSet<UnloadedObjectSceneCapture>? blockedScenes = null;
        foreach (UnloadedElement element in _elements)
        {
            UnloadedIncidentTarget activeTargets = element.AllowedTargets & requestedTargets;
            if (
                (requestedTargets & UnloadedIncidentTarget.Graphics) != 0
                && element.CanSupplyMatteGraphics
                && activeMatteLayers?.Contains(element.ZIndex) == true
            )
            {
                activeTargets |= UnloadedIncidentTarget.Graphics;
            }

            bool hiddenStartTransition =
                (requestedTargets & UnloadedIncidentTarget.Graphics) != 0
                && element.HiddenStartTransitionRegion?.Contains(renderTime) == true;
            bool hiddenEndTransition =
                (requestedTargets & UnloadedIncidentTarget.Graphics) != 0
                && element.HiddenEndTransitionRegion?.Contains(renderTime) == true;

            if (activeTargets == UnloadedIncidentTarget.None && !hiddenStartTransition && !hiddenEndTransition)
            {
                continue;
            }

            if (activeTargets != UnloadedIncidentTarget.None)
            {
                UnloadedIncidentTarget effectiveTargets;
                MediaTime evalTime;
                bool activeAtTime;
                if (element.Range.Contains(renderTime))
                {
                    effectiveTargets = activeTargets;
                    evalTime =
                        (activeTargets & UnloadedIncidentTarget.Graphics) != 0
                        && element.TransitionEndRegion is { } activeEnd
                        && activeEnd.Contains(renderTime)
                        && renderTime > element.LastFrameTime
                            ? element.LastFrameTime
                            : renderTime;
                    activeAtTime = true;
                }
                else if (
                    (activeTargets & UnloadedIncidentTarget.Graphics) != 0
                    && element.TransitionStartRegion is { } trStart
                    && trStart.Contains(renderTime)
                )
                {
                    effectiveTargets = UnloadedIncidentTarget.Graphics;
                    evalTime = element.Range.Start;
                    activeAtTime = true;
                }
                else if (
                    (activeTargets & UnloadedIncidentTarget.Graphics) != 0
                    && element.TransitionEndRegion is { } trEnd
                    && trEnd.Contains(renderTime)
                )
                {
                    effectiveTargets = UnloadedIncidentTarget.Graphics;
                    evalTime = element.LastFrameTime;
                    activeAtTime = true;
                }
                else
                {
                    effectiveTargets = UnloadedIncidentTarget.None;
                    evalTime = renderTime;
                    activeAtTime = false;
                }

                if (activeAtTime)
                {
                    AddMatchingIncidents(element.Incidents, effectiveTargets, sink);

                    foreach (EmbeddedSceneReference embed in element.EmbeddedScenes)
                    {
                        if ((embed.Target & effectiveTargets) == UnloadedIncidentTarget.None)
                        {
                            continue;
                        }

                        if (embed.DynamicTiming)
                        {
                            (MediaTime childStart, MediaTime childEnd) = embed.Scene.CapturedWindow();
                            if (childEnd > childStart)
                            {
                                EnterEmbeddedWindow(
                                    embed,
                                    childStart,
                                    childEnd,
                                    path,
                                    visitedWindows,
                                    visited,
                                    sink,
                                    ref blockedScenes
                                );
                            }
                            continue;
                        }

                        if (
                            !TryMapRelativeTime(
                                evalTime,
                                embed.OwnerStart,
                                embed.OffsetPosition,
                                out MediaTime childRelativeTime
                            )
                        )
                        {
                            continue;
                        }

                        EnterEmbeddedAtTime(
                            embed,
                            childRelativeTime,
                            path,
                            visited,
                            visitedWindows,
                            sink,
                            ref blockedScenes
                        );
                    }
                }
            }

            if (hiddenStartTransition)
            {
                AddTransitionIncidents(element.Incidents, UnloadedTransitionIncident.Start, sink);
            }

            if (hiddenEndTransition)
            {
                AddTransitionIncidents(element.Incidents, UnloadedTransitionIncident.End, sink);
            }
        }

        sink.AddRange(_sceneIncidents);
        return blockedScenes;
    }

    private static void EnterEmbeddedAtTime(
        EmbeddedSceneReference embed,
        MediaTime childRelativeTime,
        List<UnloadedObjectSceneCapture> path,
        Dictionary<
            (UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target),
            List<VisitedTimeEntry>
        > visitedTimes,
        Dictionary<
            (UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target),
            List<VisitedWindowEntry>
        > visitedWindows,
        List<UnloadedIncident> sink,
        ref HashSet<UnloadedObjectSceneCapture>? blockedScenes
    )
    {
        if (!CanEnter(embed.Scene, path, out bool blockedByCycle))
        {
            if (blockedByCycle)
            {
                AddBlockedScene(ref blockedScenes, embed.Scene);
            }

            return;
        }

        int entryDepth = path.Count;
        var key = (embed.Scene, childRelativeTime, embed.Target);
        if (visitedTimes.TryGetValue(key, out List<VisitedTimeEntry>? entries))
        {
            foreach (VisitedTimeEntry entry in entries)
            {
                if (entry.Depth <= entryDepth && IsBlockedByCovered(entry.BlockedBy, path))
                {
                    MergeBlockedConstraints(ref blockedScenes, entry.BlockedBy);
                    return;
                }
            }
        }

        HashSet<UnloadedObjectSceneCapture>? childBlocked;
        path.Add(embed.Scene);
        try
        {
            childBlocked = embed.Scene.CollectForTimeInto(
                childRelativeTime,
                embed.Target,
                path,
                visitedTimes,
                visitedWindows,
                sink
            );
        }
        finally
        {
            path.RemoveAt(path.Count - 1);
        }

        BlockedSceneConstraint[]? entryBlockedBy = BuildBlockedConstraints(childBlocked, path);
        MergeBlockedConstraints(ref blockedScenes, entryBlockedBy);
        if (entries is null)
        {
            entries = [];
            visitedTimes[key] = entries;
        }
        else if (entryBlockedBy is null)
        {
            entries.RemoveAll(e => e.Depth >= entryDepth);
        }

        entries.Add(new VisitedTimeEntry(entryDepth, entryBlockedBy));
    }

    private HashSet<UnloadedObjectSceneCapture>? CollectForWindowInto(
        MediaTime windowStart,
        MediaTime windowEnd,
        UnloadedIncidentTarget requestedTargets,
        List<UnloadedObjectSceneCapture> path,
        Dictionary<
            (UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target),
            List<VisitedWindowEntry>
        > visitedWindows,
        Dictionary<
            (UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target),
            List<VisitedTimeEntry>
        > visitedTimes,
        List<UnloadedIncident> sink
    )
    {
        if (windowEnd <= windowStart)
        {
            return null;
        }

        HashSet<UnloadedObjectSceneCapture>? blockedScenes = null;
        Dictionary<int, List<TimeRange>>? activeMatteWindows =
            (requestedTargets & UnloadedIncidentTarget.Graphics) != 0
                ? MatteGraph?.ResolveActiveMatteWindows(windowStart, windowEnd)
                : null;
        foreach (UnloadedElement element in _elements)
        {
            UnloadedIncidentTarget activeTargets = element.AllowedTargets & requestedTargets;
            if (activeTargets != UnloadedIncidentTarget.None)
            {
                CollectElementOverWindow(
                    element,
                    windowStart,
                    windowEnd,
                    activeTargets,
                    path,
                    visitedWindows,
                    visitedTimes,
                    sink,
                    ref blockedScenes
                );
            }

            if ((requestedTargets & UnloadedIncidentTarget.Graphics) != 0)
            {
                if (
                    element.HiddenStartTransitionRegion is { } hiddenStart
                    && hiddenStart.End > windowStart
                    && hiddenStart.Start < windowEnd
                )
                {
                    AddTransitionIncidents(element.Incidents, UnloadedTransitionIncident.Start, sink);
                }

                if (
                    element.HiddenEndTransitionRegion is { } hiddenEnd
                    && hiddenEnd.End > windowStart
                    && hiddenEnd.Start < windowEnd
                )
                {
                    AddTransitionIncidents(element.Incidents, UnloadedTransitionIncident.End, sink);
                }
            }

            if (
                (requestedTargets & UnloadedIncidentTarget.Graphics) != 0
                && element.CanSupplyMatteGraphics
                && activeMatteWindows?.TryGetValue(element.ZIndex, out List<TimeRange>? layerWindows) == true
            )
            {
                foreach (TimeRange matteWindow in layerWindows)
                {
                    CollectElementOverWindow(
                        element,
                        matteWindow.Start,
                        matteWindow.End,
                        UnloadedIncidentTarget.Graphics,
                        path,
                        visitedWindows,
                        visitedTimes,
                        sink,
                        ref blockedScenes
                    );
                }
            }
        }

        sink.AddRange(_sceneIncidents);
        return blockedScenes;
    }

    private static void CollectElementOverWindow(
        UnloadedElement element,
        MediaTime windowStart,
        MediaTime windowEnd,
        UnloadedIncidentTarget activeTargets,
        List<UnloadedObjectSceneCapture> path,
        Dictionary<
            (UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target),
            List<VisitedWindowEntry>
        > visitedWindows,
        Dictionary<
            (UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target),
            List<VisitedTimeEntry>
        > visitedTimes,
        List<UnloadedIncident> sink,
        ref HashSet<UnloadedObjectSceneCapture>? blockedScenes
    )
    {
        if (element.Range.Duration <= MediaTime.Zero)
        {
            return;
        }

        MediaTime activeStart = element.Range.Start > windowStart ? element.Range.Start : windowStart;
        MediaTime activeEnd = element.Range.End < windowEnd ? element.Range.End : windowEnd;
        if (activeEnd > activeStart)
        {
            AddMatchingIncidents(element.Incidents, activeTargets, sink);

            UnloadedIncidentTarget audioTargets = activeTargets & UnloadedIncidentTarget.Audio;
            if (audioTargets != UnloadedIncidentTarget.None)
            {
                CollectEmbeddedWindow(
                    element.EmbeddedScenes,
                    activeStart,
                    activeEnd,
                    audioTargets,
                    path,
                    visitedWindows,
                    visitedTimes,
                    sink,
                    ref blockedScenes
                );
            }

            UnloadedIncidentTarget graphicsTargets = activeTargets & UnloadedIncidentTarget.Graphics;
            if (graphicsTargets != UnloadedIncidentTarget.None)
            {
                if (element.TransitionEndRegion is { } hold)
                {
                    MediaTime beforeEnd = activeEnd < hold.Start ? activeEnd : hold.Start;
                    if (beforeEnd > activeStart)
                    {
                        CollectEmbeddedWindow(
                            element.EmbeddedScenes,
                            activeStart,
                            beforeEnd,
                            graphicsTargets,
                            path,
                            visitedWindows,
                            visitedTimes,
                            sink,
                            ref blockedScenes
                        );
                    }

                    MediaTime afterStart = activeStart > hold.End ? activeStart : hold.End;
                    if (activeEnd > afterStart)
                    {
                        CollectEmbeddedWindow(
                            element.EmbeddedScenes,
                            afterStart,
                            activeEnd,
                            graphicsTargets,
                            path,
                            visitedWindows,
                            visitedTimes,
                            sink,
                            ref blockedScenes
                        );
                    }
                }
                else
                {
                    CollectEmbeddedWindow(
                        element.EmbeddedScenes,
                        activeStart,
                        activeEnd,
                        graphicsTargets,
                        path,
                        visitedWindows,
                        visitedTimes,
                        sink,
                        ref blockedScenes
                    );
                }
            }
        }

        if ((activeTargets & UnloadedIncidentTarget.Graphics) != 0)
        {
            if (element.TransitionStartRegion is { } trStart && trStart.End > windowStart && trStart.Start < windowEnd)
            {
                AddMatchingIncidents(element.Incidents, UnloadedIncidentTarget.Graphics, sink);
                CollectEmbeddedAtTime(
                    element.EmbeddedScenes,
                    element.Range.Start,
                    UnloadedIncidentTarget.Graphics,
                    path,
                    visitedWindows,
                    visitedTimes,
                    sink,
                    ref blockedScenes
                );
            }

            if (element.TransitionEndRegion is { } trEnd && trEnd.End > windowStart && trEnd.Start < windowEnd)
            {
                AddMatchingIncidents(element.Incidents, UnloadedIncidentTarget.Graphics, sink);
                CollectEmbeddedAtTime(
                    element.EmbeddedScenes,
                    element.LastFrameTime,
                    UnloadedIncidentTarget.Graphics,
                    path,
                    visitedWindows,
                    visitedTimes,
                    sink,
                    ref blockedScenes
                );
            }
        }
    }

    private static void CollectEmbeddedAtTime(
        EmbeddedSceneReference[] embeddedScenes,
        MediaTime evalTime,
        UnloadedIncidentTarget activeTargets,
        List<UnloadedObjectSceneCapture> path,
        Dictionary<
            (UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target),
            List<VisitedWindowEntry>
        > visitedWindows,
        Dictionary<
            (UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target),
            List<VisitedTimeEntry>
        > visitedTimes,
        List<UnloadedIncident> sink,
        ref HashSet<UnloadedObjectSceneCapture>? blockedScenes
    )
    {
        foreach (EmbeddedSceneReference embed in embeddedScenes)
        {
            if ((embed.Target & activeTargets) == UnloadedIncidentTarget.None)
            {
                continue;
            }

            if (embed.DynamicTiming)
            {
                (MediaTime dynamicStart, MediaTime dynamicEnd) = embed.Scene.CapturedWindow();
                if (dynamicEnd > dynamicStart)
                {
                    EnterEmbeddedWindow(
                        embed,
                        dynamicStart,
                        dynamicEnd,
                        path,
                        visitedWindows,
                        visitedTimes,
                        sink,
                        ref blockedScenes
                    );
                }
                continue;
            }

            if (!TryMapRelativeTime(evalTime, embed.OwnerStart, embed.OffsetPosition, out MediaTime childRelativeTime))
            {
                continue;
            }

            EnterEmbeddedAtTime(embed, childRelativeTime, path, visitedTimes, visitedWindows, sink, ref blockedScenes);
        }
    }

    private static void CollectEmbeddedWindow(
        EmbeddedSceneReference[] embeddedScenes,
        MediaTime activeStart,
        MediaTime activeEnd,
        UnloadedIncidentTarget activeTargets,
        List<UnloadedObjectSceneCapture> path,
        Dictionary<
            (UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target),
            List<VisitedWindowEntry>
        > visitedWindows,
        Dictionary<
            (UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target),
            List<VisitedTimeEntry>
        > visitedTimes,
        List<UnloadedIncident> sink,
        ref HashSet<UnloadedObjectSceneCapture>? blockedScenes
    )
    {
        foreach (EmbeddedSceneReference embed in embeddedScenes)
        {
            if ((embed.Target & activeTargets) == UnloadedIncidentTarget.None)
            {
                continue;
            }

            if (embed.DynamicTiming)
            {
                (MediaTime dynamicStart, MediaTime dynamicEnd) = embed.Scene.CapturedWindow();
                if (dynamicEnd > dynamicStart)
                {
                    EnterEmbeddedWindow(
                        embed,
                        dynamicStart,
                        dynamicEnd,
                        path,
                        visitedWindows,
                        visitedTimes,
                        sink,
                        ref blockedScenes
                    );
                }
                continue;
            }

            if (!TryMapWindow(embed, activeStart, activeEnd, out MediaTime childStart, out MediaTime childEnd))
            {
                continue;
            }

            EnterEmbeddedWindow(
                embed,
                childStart,
                childEnd,
                path,
                visitedWindows,
                visitedTimes,
                sink,
                ref blockedScenes
            );
        }
    }

    private static void EnterEmbeddedWindow(
        EmbeddedSceneReference embed,
        MediaTime childStart,
        MediaTime childEnd,
        List<UnloadedObjectSceneCapture> path,
        Dictionary<
            (UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target),
            List<VisitedWindowEntry>
        > visitedWindows,
        Dictionary<
            (UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target),
            List<VisitedTimeEntry>
        > visitedTimes,
        List<UnloadedIncident> sink,
        ref HashSet<UnloadedObjectSceneCapture>? blockedScenes
    )
    {
        if (!CanEnter(embed.Scene, path, out bool blockedByCycle))
        {
            if (blockedByCycle)
            {
                AddBlockedScene(ref blockedScenes, embed.Scene);
            }

            return;
        }

        int entryDepth = path.Count;
        var key = (embed.Scene, embed.Target);
        if (visitedWindows.TryGetValue(key, out List<VisitedWindowEntry>? ranges))
        {
            foreach (VisitedWindowEntry range in ranges)
            {
                if (
                    range.Start <= childStart
                    && range.End >= childEnd
                    && range.Depth <= entryDepth
                    && IsBlockedByCovered(range.BlockedBy, path)
                )
                {
                    MergeBlockedConstraints(ref blockedScenes, range.BlockedBy);
                    return;
                }
            }
        }

        HashSet<UnloadedObjectSceneCapture>? childBlocked;
        path.Add(embed.Scene);
        try
        {
            childBlocked = embed.Scene.CollectForWindowInto(
                childStart,
                childEnd,
                embed.Target,
                path,
                visitedWindows,
                visitedTimes,
                sink
            );
        }
        finally
        {
            path.RemoveAt(path.Count - 1);
        }

        BlockedSceneConstraint[]? entryBlockedBy = BuildBlockedConstraints(childBlocked, path);
        MergeBlockedConstraints(ref blockedScenes, entryBlockedBy);
        if (ranges is null)
        {
            ranges = [];
            visitedWindows[key] = ranges;
        }
        else if (entryBlockedBy is null)
        {
            ranges.RemoveAll(r => r.Start >= childStart && r.End <= childEnd && r.Depth >= entryDepth);
        }

        ranges.Add(new VisitedWindowEntry(childStart, childEnd, entryDepth, entryBlockedBy));
    }

    private static bool TryFromSeconds(double seconds, out MediaTime result)
    {
        if (!double.IsFinite(seconds))
        {
            result = default;
            return false;
        }

        double flicks = Math.Round(seconds * MediaTime.FlicksPerSecond, MidpointRounding.AwayFromZero);
        if (flicks < long.MinValue || flicks >= 9_223_372_036_854_775_808d)
        {
            result = default;
            return false;
        }

        result = new MediaTime((long)flicks);
        return true;
    }

    private static bool TryMapRelativeTime(
        MediaTime evalTime,
        MediaTime ownerStart,
        MediaTime offset,
        out MediaTime result
    )
    {
        Int128 flicks = (Int128)evalTime.Flicks - ownerStart.Flicks + offset.Flicks;
        if (flicks < long.MinValue || flicks > long.MaxValue)
        {
            result = default;
            return false;
        }

        result = new MediaTime((long)flicks);
        return true;
    }

    private static bool TryMapWindow(
        EmbeddedSceneReference embed,
        MediaTime activeStart,
        MediaTime activeEnd,
        out MediaTime childStart,
        out MediaTime childEnd
    )
    {
        if (embed.SpeedRatio == 1.0)
        {
            Int128 sceneStartFlicks = embed.Scene.SceneStart.Flicks;
            Int128 startFlicks =
                sceneStartFlicks + ((Int128)activeStart.Flicks - embed.OwnerStart.Flicks) + embed.OffsetPosition.Flicks;
            Int128 endFlicks =
                sceneStartFlicks + ((Int128)activeEnd.Flicks - embed.OwnerStart.Flicks) + embed.OffsetPosition.Flicks;
            if (embed.ClampToDuration)
            {
                Int128 sceneEndFlicks = sceneStartFlicks + embed.Scene.SceneDuration.Flicks;
                if (startFlicks < sceneStartFlicks)
                {
                    startFlicks = sceneStartFlicks;
                }

                if (endFlicks > sceneEndFlicks)
                {
                    endFlicks = sceneEndFlicks;
                }
            }

            if (endFlicks <= startFlicks || startFlicks < long.MinValue || endFlicks > long.MaxValue)
            {
                childStart = default;
                childEnd = default;
                return false;
            }

            childStart = new MediaTime((long)startFlicks);
            childEnd = new MediaTime((long)endFlicks);
            return true;
        }

        double sceneStartSec = embed.Scene.SceneStart.ToSeconds();
        double localStartSec =
            ((double)((Int128)activeStart.Flicks - embed.OwnerStart.Flicks)) / MediaTime.FlicksPerSecond;
        double localEndSec = ((double)((Int128)activeEnd.Flicks - embed.OwnerStart.Flicks)) / MediaTime.FlicksPerSecond;
        double offsetSec = embed.OffsetPosition.ToSeconds();
        double childStartSec = sceneStartSec + localStartSec * embed.SpeedRatio + offsetSec;
        double childEndSec = sceneStartSec + localEndSec * embed.SpeedRatio + offsetSec;
        if (embed.ClampToDuration)
        {
            double sceneEndSec = sceneStartSec + embed.Scene.SceneDuration.ToSeconds();
            if (childStartSec < sceneStartSec)
            {
                childStartSec = sceneStartSec;
            }

            if (childEndSec > sceneEndSec)
            {
                childEndSec = sceneEndSec;
            }
        }

        if (
            !double.IsFinite(childStartSec)
            || !double.IsFinite(childEndSec)
            || childEndSec <= childStartSec
            || !TryFromSeconds(childStartSec, out childStart)
            || !TryFromSeconds(childEndSec, out childEnd)
            || childEnd <= childStart
        )
        {
            childStart = default;
            childEnd = default;
            return false;
        }

        return true;
    }

    private static void AddMatchingIncidents(
        UnloadedIncident[] incidents,
        UnloadedIncidentTarget activeTargets,
        List<UnloadedIncident> sink
    )
    {
        foreach (UnloadedIncident incident in incidents)
        {
            if ((incident.Target & activeTargets) != UnloadedIncidentTarget.None)
            {
                sink.Add(incident);
            }
        }
    }

    private static void AddTransitionIncidents(
        UnloadedIncident[] incidents,
        UnloadedTransitionIncident side,
        List<UnloadedIncident> sink
    )
    {
        foreach (UnloadedIncident incident in incidents)
        {
            if (
                (incident.Transition & side) != UnloadedTransitionIncident.None
                && (incident.Target & UnloadedIncidentTarget.Graphics) != UnloadedIncidentTarget.None
            )
            {
                sink.Add(incident);
            }
        }
    }

    private static IReadOnlyList<RecoveryIncident> SelectDistinct(List<UnloadedIncident> incidents)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var result = new List<RecoveryIncident>(incidents.Count);
        foreach (UnloadedIncident incident in incidents)
        {
            if (seen.Add(incident.Source))
            {
                result.Add(incident.Incident);
            }
        }

        return result;
    }
}

internal sealed record UnloadedIncident(RecoveryIncident Incident, object Source, UnloadedIncidentTarget Target)
{
    public UnloadedTransitionIncident Transition { get; init; }
}

[Flags]
internal enum UnloadedTransitionIncident
{
    None = 0,
    Start = 1,
    End = 2,
    Both = Start | End,
}

internal sealed record EmbeddedSceneReference(
    UnloadedIncidentTarget Target,
    MediaTime OwnerStart,
    MediaTime OffsetPosition,
    double SpeedRatio,
    bool ClampToDuration,
    bool DynamicTiming,
    UnloadedObjectSceneCapture Scene
);

internal sealed record MatteClipInfo(
    int ZIndex,
    TimeRange Range,
    TimeRange? TransitionStartRegion,
    TimeRange? TransitionEndRegion
)
{
    public bool CoversTime(MediaTime time) =>
        Range.Contains(time)
        || TransitionStartRegion?.Contains(time) == true
        || TransitionEndRegion?.Contains(time) == true;
}

internal sealed record MatteConsumerInfo(
    int ZIndex,
    TimeRange Range,
    TimeRange? TransitionStartRegion,
    TimeRange? TransitionEndRegion,
    bool VisibleInOutput,
    bool SkippedBySolo,
    MatteSourceKind SourceKind,
    int? SourceZIndex
)
{
    public bool IsActiveAt(MediaTime time) =>
        Range.Contains(time)
        || TransitionStartRegion?.Contains(time) == true
        || TransitionEndRegion?.Contains(time) == true;
}

internal sealed class CapturedMatteGraph(IReadOnlyList<MatteClipInfo> clips, IReadOnlyList<MatteConsumerInfo> consumers)
{
    public HashSet<int>? ResolveActiveMatteLayersAt(MediaTime time)
    {
        Queue<MatteConsumerInfo>? queue = null;
        foreach (MatteConsumerInfo consumer in consumers)
        {
            if (consumer.VisibleInOutput && !consumer.SkippedBySolo && consumer.IsActiveAt(time))
            {
                queue ??= new Queue<MatteConsumerInfo>();
                queue.Enqueue(consumer);
            }
        }

        if (queue is null)
        {
            return null;
        }

        var activeLayers = new HashSet<int>();
        var visitedConsumers = new HashSet<MatteConsumerInfo>(ReferenceEqualityComparer.Instance);
        while (queue.TryDequeue(out MatteConsumerInfo? consumer))
        {
            if (!visitedConsumers.Add(consumer))
            {
                continue;
            }

            int? targetZ = consumer.SourceKind switch
            {
                MatteSourceKind.Layer => consumer.SourceZIndex,
                MatteSourceKind.Above => FindNearestLayer(consumer.ZIndex, time, above: true),
                MatteSourceKind.Below => FindNearestLayer(consumer.ZIndex, time, above: false),
                _ => null,
            };
            if (targetZ is { } z && activeLayers.Add(z))
            {
                foreach (MatteConsumerInfo chained in consumers)
                {
                    if (chained.ZIndex == z && chained.IsActiveAt(time))
                    {
                        queue.Enqueue(chained);
                    }
                }
            }
        }

        return activeLayers.Count > 0 ? activeLayers : null;
    }

    private readonly record struct MatteSweepEvent(
        MediaTime Time,
        bool IsStart,
        int? ClipZIndex,
        MatteConsumerInfo? Consumer
    );

    public Dictionary<int, List<TimeRange>>? ResolveActiveMatteWindows(MediaTime windowStart, MediaTime windowEnd)
    {
        if (windowEnd <= windowStart)
        {
            return null;
        }

        var events = new List<MatteSweepEvent>((clips.Count + consumers.Count) * 2);
        foreach (MatteClipInfo clip in clips)
        {
            AddClipEvents(events, clip.ZIndex, clip.Range, windowStart, windowEnd);
            AddClipEvents(events, clip.ZIndex, clip.TransitionStartRegion, windowStart, windowEnd);
            AddClipEvents(events, clip.ZIndex, clip.TransitionEndRegion, windowStart, windowEnd);
        }

        foreach (MatteConsumerInfo consumer in consumers)
        {
            AddConsumerEvents(events, consumer, consumer.Range, windowStart, windowEnd);
            AddConsumerEvents(events, consumer, consumer.TransitionStartRegion, windowStart, windowEnd);
            AddConsumerEvents(events, consumer, consumer.TransitionEndRegion, windowStart, windowEnd);
        }

        if (events.Count == 0)
        {
            return null;
        }

        events.Sort(static (a, b) => a.Time.CompareTo(b.Time));

        var layerRefCounts = new Dictionary<int, int>();
        var activeClipLayers = new SortedSet<int>();
        var consumerRefCounts = new Dictionary<MatteConsumerInfo, int>(ReferenceEqualityComparer.Instance);
        var activeRootConsumers = new HashSet<MatteConsumerInfo>(ReferenceEqualityComparer.Instance);
        var activeConsumersByLayer = new Dictionary<int, HashSet<MatteConsumerInfo>>();
        var queue = new Queue<MatteConsumerInfo>();
        var activeMatteLayers = new HashSet<int>();
        var visitedConsumers = new HashSet<MatteConsumerInfo>(ReferenceEqualityComparer.Instance);

        Dictionary<int, List<TimeRange>>? windows = null;
        int i = 0;
        while (i < events.Count)
        {
            MediaTime t = events[i].Time;
            if (t >= windowEnd)
            {
                break;
            }

            while (i < events.Count && events[i].Time == t)
            {
                MatteSweepEvent ev = events[i++];
                if (ev.ClipZIndex is { } clipZ)
                {
                    if (ev.IsStart)
                    {
                        int count = layerRefCounts.GetValueOrDefault(clipZ) + 1;
                        layerRefCounts[clipZ] = count;
                        if (count == 1)
                        {
                            activeClipLayers.Add(clipZ);
                        }
                    }
                    else
                    {
                        int count = layerRefCounts[clipZ] - 1;
                        if (count == 0)
                        {
                            layerRefCounts.Remove(clipZ);
                            activeClipLayers.Remove(clipZ);
                        }
                        else
                        {
                            layerRefCounts[clipZ] = count;
                        }
                    }
                }
                else if (ev.Consumer is { } consumer)
                {
                    if (ev.IsStart)
                    {
                        int count = consumerRefCounts.GetValueOrDefault(consumer) + 1;
                        consumerRefCounts[consumer] = count;
                        if (count == 1)
                        {
                            if (
                                !activeConsumersByLayer.TryGetValue(
                                    consumer.ZIndex,
                                    out HashSet<MatteConsumerInfo>? byLayer
                                )
                            )
                            {
                                byLayer = new HashSet<MatteConsumerInfo>(ReferenceEqualityComparer.Instance);
                                activeConsumersByLayer[consumer.ZIndex] = byLayer;
                            }

                            byLayer.Add(consumer);
                            if (consumer.VisibleInOutput && !consumer.SkippedBySolo)
                            {
                                activeRootConsumers.Add(consumer);
                            }
                        }
                    }
                    else
                    {
                        int count = consumerRefCounts[consumer] - 1;
                        if (count == 0)
                        {
                            consumerRefCounts.Remove(consumer);
                            activeRootConsumers.Remove(consumer);
                            if (
                                activeConsumersByLayer.TryGetValue(
                                    consumer.ZIndex,
                                    out HashSet<MatteConsumerInfo>? byLayer
                                )
                            )
                            {
                                byLayer.Remove(consumer);
                                if (byLayer.Count == 0)
                                {
                                    activeConsumersByLayer.Remove(consumer.ZIndex);
                                }
                            }
                        }
                        else
                        {
                            consumerRefCounts[consumer] = count;
                        }
                    }
                }
            }

            MediaTime nextT = i < events.Count && events[i].Time < windowEnd ? events[i].Time : windowEnd;
            if (nextT <= t || activeRootConsumers.Count == 0)
            {
                continue;
            }

            queue.Clear();
            activeMatteLayers.Clear();
            visitedConsumers.Clear();
            foreach (MatteConsumerInfo root in activeRootConsumers)
            {
                queue.Enqueue(root);
            }

            while (queue.TryDequeue(out MatteConsumerInfo? consumer))
            {
                if (!visitedConsumers.Add(consumer))
                {
                    continue;
                }

                int? targetZ = consumer.SourceKind switch
                {
                    MatteSourceKind.Layer => consumer.SourceZIndex,
                    MatteSourceKind.Above => FindNearestActiveLayer(activeClipLayers, consumer.ZIndex, above: true),
                    MatteSourceKind.Below => FindNearestActiveLayer(activeClipLayers, consumer.ZIndex, above: false),
                    _ => null,
                };
                if (
                    targetZ is { } z
                    && activeMatteLayers.Add(z)
                    && activeConsumersByLayer.TryGetValue(z, out HashSet<MatteConsumerInfo>? chainedSet)
                )
                {
                    foreach (MatteConsumerInfo chained in chainedSet)
                    {
                        queue.Enqueue(chained);
                    }
                }
            }

            if (activeMatteLayers.Count == 0)
            {
                continue;
            }

            windows ??= [];
            foreach (int z in activeMatteLayers)
            {
                if (!windows.TryGetValue(z, out List<TimeRange>? list))
                {
                    list = [];
                    windows[z] = list;
                }

                if (list.Count > 0 && list[^1].End == t)
                {
                    list[^1] = TimeRange.FromRange(list[^1].Start, nextT);
                }
                else
                {
                    list.Add(TimeRange.FromRange(t, nextT));
                }
            }
        }

        return windows;
    }

    private int? FindNearestLayer(int consumerZ, MediaTime time, bool above)
    {
        int? nearest = null;
        foreach (MatteClipInfo clip in clips)
        {
            bool closer = above
                ? clip.ZIndex < consumerZ && (nearest is null || clip.ZIndex > nearest)
                : clip.ZIndex > consumerZ && (nearest is null || clip.ZIndex < nearest);
            if (closer && clip.CoversTime(time))
            {
                nearest = clip.ZIndex;
            }
        }

        return nearest;
    }

    private static int? FindNearestActiveLayer(SortedSet<int> activeClipLayers, int consumerZ, bool above)
    {
        if (activeClipLayers.Count == 0)
        {
            return null;
        }

        if (above)
        {
            if (consumerZ == int.MinValue)
            {
                return null;
            }

            foreach (int z in activeClipLayers.GetViewBetween(int.MinValue, consumerZ - 1).Reverse())
            {
                return z;
            }

            return null;
        }

        if (consumerZ == int.MaxValue)
        {
            return null;
        }

        foreach (int z in activeClipLayers.GetViewBetween(consumerZ + 1, int.MaxValue))
        {
            return z;
        }

        return null;
    }

    private static void AddClipEvents(
        List<MatteSweepEvent> events,
        int zIndex,
        TimeRange? range,
        MediaTime windowStart,
        MediaTime windowEnd
    )
    {
        if (range is not { } r)
        {
            return;
        }

        MediaTime clampedStart = r.Start > windowStart ? r.Start : windowStart;
        MediaTime clampedEnd = r.End < windowEnd ? r.End : windowEnd;
        if (clampedEnd <= clampedStart)
        {
            return;
        }

        events.Add(new MatteSweepEvent(clampedStart, IsStart: true, zIndex, Consumer: null));
        events.Add(new MatteSweepEvent(clampedEnd, IsStart: false, zIndex, Consumer: null));
    }

    private static void AddConsumerEvents(
        List<MatteSweepEvent> events,
        MatteConsumerInfo consumer,
        TimeRange? range,
        MediaTime windowStart,
        MediaTime windowEnd
    )
    {
        if (range is not { } r)
        {
            return;
        }

        MediaTime clampedStart = r.Start > windowStart ? r.Start : windowStart;
        MediaTime clampedEnd = r.End < windowEnd ? r.End : windowEnd;
        if (clampedEnd <= clampedStart)
        {
            return;
        }

        events.Add(new MatteSweepEvent(clampedStart, IsStart: true, ClipZIndex: null, consumer));
        events.Add(new MatteSweepEvent(clampedEnd, IsStart: false, ClipZIndex: null, consumer));
    }
}

internal sealed record UnloadedElement(
    TimeRange Range,
    UnloadedIncidentTarget AllowedTargets,
    UnloadedIncident[] Incidents,
    EmbeddedSceneReference[] EmbeddedScenes,
    TimeRange? TransitionStartRegion = null,
    TimeRange? TransitionEndRegion = null,
    MediaTime LastFrameTime = default,
    int ZIndex = 0,
    bool CanSupplyMatteGraphics = false,
    TimeRange? HiddenStartTransitionRegion = null,
    TimeRange? HiddenEndTransitionRegion = null
);
