using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Tools;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Rendering;

// What a render left out because this host could not load the objects: the fallbacks an Element (or a SceneInput) holds,
// and the recovery incidents an Element keeps when its saved file is not regenerated.
internal static class UnloadedObjectDiagnostics
{
    private const string NotFoundExplanation =
        "a newer version of Beutl or an extension that is not installed";

    // Call on the thread that owns the scene: the incidents are read from the live scene before any snapshot is made,
    // since a snapshot does not keep SuppressedStorageSource. The element ranges and enabled state are captured with them
    // so that a storyboard, whose shots are resolved from the snapshot afterwards, still scopes to the live scene.
    internal static UnloadedObjectSceneCapture Capture(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        var elements = new List<UnloadedElement>();
        foreach (Element element in scene.Children)
        {
            if (!element.IsEnabled.Value)
            {
                continue;
            }

            var incidents = new List<UnloadedIncident>();
            CollectElementIncidents(scene, element, incidents);
            if (incidents.Count > 0)
            {
                elements.Add(new UnloadedElement(element.Range, incidents.ToArray()));
            }
        }

        var sceneIncidents = new List<UnloadedIncident>();
        foreach (SceneInput input in scene.Inputs)
        {
            CollectInputIncidents(scene, input, sceneIncidents);
        }

        return new UnloadedObjectSceneCapture(
            scene.Start.Value,
            scene.Duration.Value,
            elements.ToArray(),
            sceneIncidents.ToArray());
    }

    // The render_still scope: enabled elements active at the scene-relative sample time.
    internal static IReadOnlyList<string> CollectForTime(
        Scene scene,
        MediaTime relativeTime,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        return Capture(scene).ForTime(relativeTime, installedPackages);
    }

    // The render_storyboard scope: enabled elements active at any of the scene-relative rendered shot times.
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
        IFallback[] fallbacks = SerializedGraphTraversal.Enumerate(element)
            .OfType<IFallback>()
            .ToArray();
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
        IFallback[] fallbacks = SerializedGraphTraversal.Enumerate(input)
            .OfType<IFallback>()
            .ToArray();
        AddFallbackIncidents(scene, inputName, fallbacks, incidents);
        AddSuppressedRecoveryIncidents(scene, inputName, input, incidents);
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
                fallback));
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
                    recoveryIncident));
            }
        }
    }

}

// A lightweight snapshot of the unloaded objects of a live scene: the element ranges and enabled state plus the recovery
// incidents, so each render tool can scope its warning after resolving the times it renders.
internal sealed class UnloadedObjectSceneCapture
{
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

    internal IReadOnlyList<string> ForTime(
        MediaTime relativeTime,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        MediaTime renderTime = relativeTime + _sceneStart;
        var incidents = new List<UnloadedIncident>();
        foreach (UnloadedElement element in _elements)
        {
            if (element.Range.Contains(renderTime))
            {
                incidents.AddRange(element.Incidents);
            }
        }

        incidents.AddRange(_sceneIncidents);
        return UnloadedObjectDiagnostics.Describe(SelectDistinct(incidents), installedPackages);
    }

    internal IReadOnlyList<string> ForTimes(
        IEnumerable<MediaTime> relativeTimes,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        MediaTime[] times = relativeTimes as MediaTime[] ?? relativeTimes.ToArray();
        var incidents = new List<UnloadedIncident>();
        foreach (UnloadedElement element in _elements)
        {
            if (times.Any(time => element.Range.Contains(time + _sceneStart)))
            {
                incidents.AddRange(element.Incidents);
            }
        }

        incidents.AddRange(_sceneIncidents);
        return UnloadedObjectDiagnostics.Describe(SelectDistinct(incidents), installedPackages);
    }

    internal IReadOnlyList<string> ForWindow(IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        MediaTime windowStart = _sceneStart;
        MediaTime windowEnd = _sceneStart + _sceneDuration;
        var incidents = new List<UnloadedIncident>();
        foreach (UnloadedElement element in _elements)
        {
            if (element.Range.Duration > MediaTime.Zero
                && element.Range.Start < windowEnd
                && element.Range.End > windowStart)
            {
                incidents.AddRange(element.Incidents);
            }
        }

        incidents.AddRange(_sceneIncidents);
        return UnloadedObjectDiagnostics.Describe(SelectDistinct(incidents), installedPackages);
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

internal sealed record UnloadedIncident(RecoveryIncident Incident, object Source);

internal sealed record UnloadedElement(TimeRange Range, UnloadedIncident[] Incidents);
