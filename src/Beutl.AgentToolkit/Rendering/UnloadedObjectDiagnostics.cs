﻿using Beutl.AgentToolkit.Common;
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
    private const string NotFoundExplanation =
        "a newer version of Beutl or an extension that is not installed";

    // Call on the thread that owns the scene: the incidents are read from the live scene before any snapshot is made,
    // since a snapshot does not keep SuppressedStorageSource. The element ranges, layer mute/solo permissions, and
    // enabled embedded scene references are captured with them so that a storyboard, whose shots are resolved from the
    // snapshot afterwards, still scopes to the live scene. Each unique Scene is captured once and shared across
    // references so branching graphs cannot grow exponentially during capture.
    internal static UnloadedObjectSceneCapture Capture(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        var capturedByScene = new Dictionary<Scene, UnloadedObjectSceneCapture>(ReferenceEqualityComparer.Instance);
        return Capture(scene, capturedByScene);
    }

    private static UnloadedObjectSceneCapture Capture(
        Scene scene,
        Dictionary<Scene, UnloadedObjectSceneCapture> capturedByScene)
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
            elements,
            sceneIncidents);
        capturedByScene[scene] = capture;

        SceneLayerSnapshot layers = SceneLayerSnapshot.Build(scene);
        foreach (Element element in scene.Children)
        {
            if (!element.IsEnabled.Value)
            {
                continue;
            }

            bool skipGraphics = layers.ShouldSkip(element.ZIndex.Value, CompositionTarget.Graphics);
            bool skipAudio = layers.ShouldSkip(element.ZIndex.Value, CompositionTarget.Audio);
            UnloadedIncidentTarget allowedTargets =
                (!skipGraphics ? UnloadedIncidentTarget.Graphics : UnloadedIncidentTarget.None)
                | (!skipAudio ? UnloadedIncidentTarget.Audio : UnloadedIncidentTarget.None);
            if (allowedTargets == UnloadedIncidentTarget.None)
            {
                continue;
            }

            var incidents = new List<UnloadedIncident>();
            CollectElementIncidents(scene, element, incidents);

            var embeddedScenes = new List<EmbeddedSceneReference>();
            CollectEmbeddedScenes(element, allowedTargets, capturedByScene, embeddedScenes);

            if (incidents.Count > 0 || embeddedScenes.Count > 0)
            {
                elements.Add(new UnloadedElement(
                    element.Range,
                    allowedTargets,
                    incidents.ToArray(),
                    embeddedScenes.ToArray()));
            }
        }

        foreach (SceneInput input in scene.Inputs)
        {
            CollectInputIncidents(scene, input, sceneIncidents);
        }

        return capture;
    }

    // The render_still scope: enabled, unmuted graphics elements active at the scene-relative sample time.
    internal static IReadOnlyList<string> CollectForTime(
        Scene scene,
        MediaTime relativeTime,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        return Capture(scene).ForTime(relativeTime, installedPackages);
    }

    // The render_storyboard scope: enabled, unmuted graphics elements active at any rendered shot time.
    internal static IReadOnlyList<string> CollectForTimes(
        Scene scene,
        IEnumerable<MediaTime> relativeTimes,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        return Capture(scene).ForTimes(relativeTimes, installedPackages);
    }

    // The export_video scope: enabled elements overlapping the scene's visible window [Start, Start + Duration).
    internal static IReadOnlyList<string> CollectForWindow(
        Scene scene,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        return Capture(scene).ForWindow(installedPackages);
    }

    internal static IReadOnlyList<string> Describe(
        IReadOnlyList<RecoveryIncident> incidents,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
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

        int typeNotFoundCount = incidents.Count(
            static incident => incident.Reason == nameof(FallbackReason.TypeNotFound));
        int unknownTypeNotFound = typeNotFoundCount - held.Sum(static entry => entry.Objects);
        if (unknownTypeNotFound > 0)
        {
            details.Add(
                $"{unknownTypeNotFound} object(s) with type not found "
                + $"(TypeNotFound: {NotFoundExplanation})");
        }

        foreach (IGrouping<string, RecoveryIncident> group in incidents
                     .Where(static incident => incident.Reason != nameof(FallbackReason.TypeNotFound))
                     .GroupBy(static incident => incident.Reason, StringComparer.Ordinal))
        {
            details.Add(
                group.Key == nameof(FallbackReason.DeserializationFailed)
                    ? $"{group.Count()} object(s) could not be deserialized ({nameof(FallbackReason.DeserializationFailed)})"
                    : $"{group.Count()} object(s) could not be loaded ({group.Key})");
        }

        return
        [
            $"The render left out {incidents.Count} object(s) Beutl could not load: {string.Join("; ", details)}."
        ];
    }

    private static void CollectElementIncidents(Scene scene, Element element, List<UnloadedIncident> incidents)
    {
        string elementFile = DescribeElementFile(scene, element);
        IFallback[] fallbacks = CollectOwnedFallbacks(element);
        AddFallbackIncidents(scene, elementFile, fallbacks, incidents);
        AddSuppressedRecoveryIncidents(scene, elementFile, element, incidents);
    }

    // A SceneInput is not an Element, so open_project does not report its fallback holder; a render still cannot use the
    // input's value, so it says it left the holder out whenever the scene has one.
    private static void CollectInputIncidents(Scene scene, SceneInput input, List<UnloadedIncident> incidents)
    {
        string inputName = string.IsNullOrWhiteSpace(input.Name.Value)
            ? input.Id.Value.ToString()
            : input.Name.Value;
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
            if (visit.Value is Scene && !ReferenceEquals(visit.Value, owner))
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
        List<EmbeddedSceneReference> embeddedScenes)
    {
        var visited = new HashSet<IHierarchical>(ReferenceEqualityComparer.Instance);
        MediaTime elementStart = element.Start.Value;
        foreach (EngineObject obj in element.Objects)
        {
            CollectEmbeddedScenesFromNode(obj, elementStart, allowedTargets, capturedByScene, visited, embeddedScenes);
        }
    }

    private static void CollectEmbeddedScenesFromNode(
        IHierarchical node,
        MediaTime elementStart,
        UnloadedIncidentTarget allowedTargets,
        Dictionary<Scene, UnloadedObjectSceneCapture> capturedByScene,
        HashSet<IHierarchical> visited,
        List<EmbeddedSceneReference> embeddedScenes)
    {
        if (!visited.Add(node))
        {
            return;
        }

        if (node is EngineObject { IsEnabled.Value: false })
        {
            return;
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
                embeddedScenes);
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
                embeddedScenes);
        }

        foreach (IHierarchical child in node.HierarchicalChildren)
        {
            CollectEmbeddedScenesFromNode(child, elementStart, allowedTargets, capturedByScene, visited, embeddedScenes);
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
        List<EmbeddedSceneReference> embeddedScenes)
    {
        Scene? referenced = ResolveReferencedScene(owner, referencedProperty, elementStart);
        if (referenced is null)
        {
            return;
        }

        MediaTime ownerStart = owner.TimeRange.Value.Duration > MediaTime.Zero ? owner.Start : elementStart;
        MediaTime offset = ResolveMediaTime(offsetProperty, ownerStart);
        double speedRatio = speedProperty is null ? 1.0 : ResolveSpeedRatio(speedProperty, ownerStart);
        if (speedRatio <= 0 || !double.IsFinite(speedRatio))
        {
            return;
        }

        UnloadedObjectSceneCapture childCapture = Capture(referenced, capturedByScene);
        embeddedScenes.Add(new EmbeddedSceneReference(
            target,
            ownerStart,
            offset,
            speedRatio,
            clampToDuration,
            childCapture));
    }

    private static Scene? ResolveReferencedScene(
        EngineObject owner,
        IExpressionProperty<Scene?> property,
        MediaTime evalTime)
    {
        if (property.Expression is null)
        {
            return property.Value;
        }

        if (property.Expression is IReferenceExpression { HasPropertyPath: false } reference)
        {
            if (owner.FindHierarchicalRoot() is ICoreObject lookupRoot
                && ReferenceScope.Find(owner, reference.ObjectId, lookupRoot) is Scene found)
            {
                return found;
            }

            return owner.FindHierarchicalParent<Project>()?.Items
                .FirstOrDefault(item => item.Id.Value == reference.ObjectId) as Scene;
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
            Drawable or FilterEffect or Transform or ClipTransition or Brush or Geometry or PathSegment
                => UnloadedIncidentTarget.Graphics,
            _ => UnloadedIncidentTarget.Both,
        };
    }

    private static string DescribeElementFile(Scene scene, Element element)
    {
        return element.Uri is { IsFile: true } uri
               && scene.Uri is { IsFile: true } sceneUri
            ? Path.GetRelativePath(
                Path.GetDirectoryName(sceneUri.LocalPath)!,
                uri.LocalPath).Replace('\\', '/')
            : element.Name.Value;
    }

    private static void AddFallbackIncidents(
        Scene scene,
        string elementFile,
        IFallback[] fallbacks,
        List<UnloadedIncident> incidents)
    {
        foreach (IFallback fallback in fallbacks)
        {
            fallback.TryGetTypeName(out string? typeName);
            if (string.Equals(
                    typeName,
                    IdentityHelper.WriteDiscriminator(fallback.GetType()),
                    StringComparison.Ordinal))
            {
                typeName = null;
            }

            incidents.Add(new UnloadedIncident(
                new RecoveryIncident(
                    scene.Id.Value.ToString(),
                    scene.Name.Value,
                    elementFile,
                    fallback.Reason.ToString(),
                    typeName,
                    fallback.ErrorMessage),
                fallback,
                ClassifyFallbackTarget(fallback)));
        }
    }

    private static void AddSuppressedRecoveryIncidents(
        Scene scene,
        string elementFile,
        CoreObject owner,
        List<UnloadedIncident> incidents)
    {
        if (owner.SuppressedStorageSource is { HasNonFallbackIncidents: true, RecoveryIncidents: { Length: > 0 } source })
        {
            foreach (SuppressedRecoveryIncident recoveryIncident in source)
            {
                incidents.Add(new UnloadedIncident(
                    new RecoveryIncident(
                        scene.Id.Value.ToString(),
                        scene.Name.Value,
                        elementFile,
                        recoveryIncident.Reason,
                        recoveryIncident.TypeName,
                        recoveryIncident.Message),
                    recoveryIncident,
                    UnloadedIncidentTarget.Both));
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

    private readonly MediaTime _sceneStart;
    private readonly MediaTime _sceneDuration;
    private readonly IReadOnlyList<UnloadedElement> _elements;
    private readonly IReadOnlyList<UnloadedIncident> _sceneIncidents;

    internal UnloadedObjectSceneCapture(
        MediaTime sceneStart,
        MediaTime sceneDuration,
        IReadOnlyList<UnloadedElement> elements,
        IReadOnlyList<UnloadedIncident> sceneIncidents)
    {
        _sceneStart = sceneStart;
        _sceneDuration = sceneDuration;
        _elements = elements;
        _sceneIncidents = sceneIncidents;
    }

    internal MediaTime SceneStart => _sceneStart;

    internal MediaTime SceneDuration => _sceneDuration;

    internal IReadOnlyList<string> ForTime(
        MediaTime relativeTime,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        var incidents = new List<UnloadedIncident>();
        var path = new List<UnloadedObjectSceneCapture> { this };
        var visited = new HashSet<(UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target, int PathCount)>();
        CollectForTimeInto(relativeTime, UnloadedIncidentTarget.Graphics, path, visited, incidents);
        return UnloadedObjectDiagnostics.Describe(SelectDistinct(incidents), installedPackages);
    }

    internal IReadOnlyList<string> ForTimes(
        IEnumerable<MediaTime> relativeTimes,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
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
            var visited = new HashSet<(UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target, int PathCount)>();
            foreach (MediaTime relativeTime in times)
            {
                CollectForTimeInto(relativeTime, UnloadedIncidentTarget.Graphics, path, visited, incidents);
            }
        }

        return UnloadedObjectDiagnostics.Describe(SelectDistinct(incidents), installedPackages);
    }

    internal IReadOnlyList<string> ForWindow(IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        var incidents = new List<UnloadedIncident>();
        var path = new List<UnloadedObjectSceneCapture> { this };
        var visitedWindows = new Dictionary<(UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target, int PathCount), List<(MediaTime Start, MediaTime End)>>();
        CollectForWindowInto(_sceneStart, _sceneStart + _sceneDuration, UnloadedIncidentTarget.Both, path, visitedWindows, incidents);
        return UnloadedObjectDiagnostics.Describe(SelectDistinct(incidents), installedPackages);
    }

    // Mirrors SceneEvaluationGuard: allow a scene at most twice on the active path (itself and one recursive copy),
    // and cap total nesting depth so deeply chained references cannot overflow the stack.
    private static bool CanEnter(
        UnloadedObjectSceneCapture candidate,
        List<UnloadedObjectSceneCapture> path,
        out int existingCount)
    {
        existingCount = 0;
        if (path.Count >= MaxSceneNestingDepth)
        {
            return false;
        }

        foreach (UnloadedObjectSceneCapture entry in path)
        {
            if (ReferenceEquals(entry, candidate))
            {
                existingCount++;
                if (existingCount == 2)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private void CollectForTimeInto(
        MediaTime relativeTime,
        UnloadedIncidentTarget requestedTargets,
        List<UnloadedObjectSceneCapture> path,
        HashSet<(UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target, int PathCount)> visited,
        List<UnloadedIncident> sink)
    {
        MediaTime renderTime = relativeTime + _sceneStart;
        foreach (UnloadedElement element in _elements)
        {
            UnloadedIncidentTarget activeTargets = element.AllowedTargets & requestedTargets;
            if (activeTargets == UnloadedIncidentTarget.None || !element.Range.Contains(renderTime))
            {
                continue;
            }

            AddMatchingIncidents(element.Incidents, activeTargets, sink);

            foreach (EmbeddedSceneReference embed in element.EmbeddedScenes)
            {
                if ((embed.Target & activeTargets) == UnloadedIncidentTarget.None)
                {
                    continue;
                }

                MediaTime childRelativeTime = renderTime - embed.OwnerStart + embed.OffsetPosition;
                if (!CanEnter(embed.Scene, path, out int pathCount))
                {
                    continue;
                }

                if (!visited.Add((embed.Scene, childRelativeTime, embed.Target, pathCount)))
                {
                    continue;
                }

                path.Add(embed.Scene);
                try
                {
                    embed.Scene.CollectForTimeInto(childRelativeTime, embed.Target, path, visited, sink);
                }
                finally
                {
                    path.RemoveAt(path.Count - 1);
                }
            }
        }

        sink.AddRange(_sceneIncidents);
    }

    private void CollectForWindowInto(
        MediaTime windowStart,
        MediaTime windowEnd,
        UnloadedIncidentTarget requestedTargets,
        List<UnloadedObjectSceneCapture> path,
        Dictionary<(UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target, int PathCount), List<(MediaTime Start, MediaTime End)>> visitedWindows,
        List<UnloadedIncident> sink)
    {
        if (windowEnd <= windowStart)
        {
            return;
        }

        foreach (UnloadedElement element in _elements)
        {
            UnloadedIncidentTarget activeTargets = element.AllowedTargets & requestedTargets;
            if (activeTargets == UnloadedIncidentTarget.None || element.Range.Duration <= MediaTime.Zero)
            {
                continue;
            }

            MediaTime activeStart = element.Range.Start > windowStart ? element.Range.Start : windowStart;
            MediaTime activeEnd = element.Range.End < windowEnd ? element.Range.End : windowEnd;
            if (activeEnd <= activeStart)
            {
                continue;
            }

            AddMatchingIncidents(element.Incidents, activeTargets, sink);

            foreach (EmbeddedSceneReference embed in element.EmbeddedScenes)
            {
                if ((embed.Target & activeTargets) == UnloadedIncidentTarget.None)
                {
                    continue;
                }

                MediaTime localStart = activeStart - embed.OwnerStart;
                MediaTime localEnd = activeEnd - embed.OwnerStart;
                MediaTime childStart;
                MediaTime childEnd;
                if (embed.SpeedRatio == 1.0)
                {
                    childStart = embed.Scene.SceneStart + localStart + embed.OffsetPosition;
                    childEnd = embed.Scene.SceneStart + localEnd + embed.OffsetPosition;
                }
                else
                {
                    childStart = embed.Scene.SceneStart
                        + MediaTime.FromSeconds(localStart.ToSeconds() * embed.SpeedRatio)
                        + embed.OffsetPosition;
                    childEnd = embed.Scene.SceneStart
                        + MediaTime.FromSeconds(localEnd.ToSeconds() * embed.SpeedRatio)
                        + embed.OffsetPosition;
                }

                if (embed.ClampToDuration)
                {
                    MediaTime childSceneStart = embed.Scene.SceneStart;
                    MediaTime childSceneEnd = childSceneStart + embed.Scene.SceneDuration;
                    if (childStart < childSceneStart)
                    {
                        childStart = childSceneStart;
                    }

                    if (childEnd > childSceneEnd)
                    {
                        childEnd = childSceneEnd;
                    }
                }

                if (childEnd <= childStart || !CanEnter(embed.Scene, path, out int pathCount))
                {
                    continue;
                }

                var key = (embed.Scene, embed.Target, pathCount);
                if (!visitedWindows.TryGetValue(key, out List<(MediaTime Start, MediaTime End)>? ranges))
                {
                    ranges = [];
                    visitedWindows[key] = ranges;
                }
                else if (ranges.Any(range => range.Start <= childStart && range.End >= childEnd))
                {
                    continue;
                }

                ranges.Add((childStart, childEnd));
                path.Add(embed.Scene);
                try
                {
                    embed.Scene.CollectForWindowInto(childStart, childEnd, embed.Target, path, visitedWindows, sink);
                }
                finally
                {
                    path.RemoveAt(path.Count - 1);
                }
            }
        }

        sink.AddRange(_sceneIncidents);
    }

    private static void AddMatchingIncidents(
        UnloadedIncident[] incidents,
        UnloadedIncidentTarget activeTargets,
        List<UnloadedIncident> sink)
    {
        foreach (UnloadedIncident incident in incidents)
        {
            if ((incident.Target & activeTargets) != UnloadedIncidentTarget.None)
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

internal sealed record UnloadedIncident(
    RecoveryIncident Incident,
    object Source,
    UnloadedIncidentTarget Target);

internal sealed record EmbeddedSceneReference(
    UnloadedIncidentTarget Target,
    MediaTime OwnerStart,
    MediaTime OffsetPosition,
    double SpeedRatio,
    bool ClampToDuration,
    UnloadedObjectSceneCapture Scene);

internal sealed record UnloadedElement(
    TimeRange Range,
    UnloadedIncidentTarget AllowedTargets,
    UnloadedIncident[] Incidents,
    EmbeddedSceneReference[] EmbeddedScenes);
