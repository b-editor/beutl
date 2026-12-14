using Beutl.ProjectSystem;

namespace Beutl.Editor.Components.TimelineTab;

internal static class MarkerSearch
{
    internal sealed record Result(Marker Marker, Element? Owner, MediaTime SceneTime)
    {
        public bool TryGetCurrentTime(Scene scene, out MediaTime time)
        {
            time = default;
            if (Owner is { } owner)
            {
                if (Marker is not ElementMarker marker
                    || !scene.Children.Contains(owner)
                    || !owner.Markers.Contains(marker)
                    || !IsInClip(marker, owner))
                {
                    return false;
                }

                time = owner.Start.Value + marker.Time.Value;
                return true;
            }

            if (Marker is not SceneMarker sceneMarker || !scene.Markers.Contains(sceneMarker))
                return false;

            time = sceneMarker.Time.Value;
            return true;
        }
    }

    public static Result[] Find(Scene scene, string? query)
    {
        string term = query?.Trim() ?? string.Empty;
        var results = new List<Result>();
        foreach (SceneMarker marker in scene.Markers)
        {
            if (Matches(marker, term))
                results.Add(new Result(marker, null, marker.Time.Value));
        }

        foreach (Element element in scene.Children)
        {
            foreach (ElementMarker marker in element.Markers)
            {
                if (IsInClip(marker, element) && Matches(marker, term))
                    results.Add(new Result(marker, element, element.Start.Value + marker.Time.Value));
            }
        }

        // OrderBy is stable: scene markers go first on ties, then the order in the scene and clips.
        return results.OrderBy(result => result.SceneTime).ToArray();
    }

    private static bool IsInClip(ElementMarker marker, Element element)
        => marker.Time.Value >= MediaTime.Zero && marker.Time.Value <= element.Length.Value;

    private static bool Matches(Marker marker, string term)
        => term.Length == 0
           || marker.Name.Value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true
           || marker.Note.Value.Contains(term, StringComparison.OrdinalIgnoreCase);
}
