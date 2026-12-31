using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Models;

/// <summary>A chapter of an exported file. <paramref name="Start"/> is in seconds from the beginning of the file.</summary>
internal sealed record ExportChapter(double Start, string Name)
{
    /// <summary>
    /// The chapters that the markers of a scene make in an export of <paramref name="range"/>.
    /// </summary>
    public static ExportChapter[] FromMarkers(Scene scene, TimeRange range, IReadOnlyDictionary<Guid, bool> choices)
        => [.. FindMarkers(scene, range)
            .Where(marker => IsChosen(marker, choices))
            .Select(marker => new ExportChapter((marker.Time.Value - range.Start).ToSeconds(), marker.Name.Value.Trim()))
            // Two chapters cannot begin at the same time.
            .DistinctBy(chapter => chapter.Start)];

    /// <summary>
    /// Whether a marker is to be a chapter: what the user chose for the ID, or else whether they gave the marker a name.
    /// </summary>
    public static bool IsChosen(SceneMarker marker, IReadOnlyDictionary<Guid, bool> choices)
        => choices.TryGetValue(marker.Id.Value, out bool isChosen) ? isChosen : MarkerNames.IsNamedTime(marker);

    /// <summary>The markers in <paramref name="range"/> that have any name, by their times.</summary>
    public static IEnumerable<SceneMarker> FindMarkers(Scene scene, TimeRange range) => scene.Markers
        .Where(marker => !string.IsNullOrWhiteSpace(marker.Name.Value) && marker.Time.Value >= range.Start && marker.Time.Value < range.End)
        .OrderBy(marker => marker.Time.Value);

    /// <summary>
    /// The list that video sites read from a description: a line for each chapter, with its time and its name.
    /// </summary>
    public static string ToList(IReadOnlyList<ExportChapter> chapters)
    {
        bool hasHours = chapters.Count > 0 && chapters[^1].Start >= 3600;
        return string.Join('\n', chapters.Select(chapter =>
        {
            var time = TimeSpan.FromSeconds(Math.Floor(chapter.Start));
            return $"{(hasHours ? $"{(int)time.TotalHours}:" : "")}{time.Minutes:00}:{time.Seconds:00} {chapter.Name}";
        }));
    }
}
