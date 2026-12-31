using System.Text.RegularExpressions;
using Beutl.Language;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>The names that markers get by themselves.</summary>
internal static partial class MarkerNames
{
    [GeneratedRegex(@"^Marker \d+$")]
    private static partial Regex DefaultPattern();

    /// <summary>The name of a new marker, numbered after the markers that are in its list already.</summary>
    public static string GetDefault(int count) => $"Marker {count + 1}";

    /// <summary>
    /// Whether somebody named the marker, and what it marks is a time. One that Beutl named marks a place to work on, and so does one
    /// that is pinned to the picture.
    /// </summary>
    public static bool IsNamedTime(SceneMarker marker)
        => !marker.IsPinned && !DefaultPattern().IsMatch(marker.Name.Value) && marker.Name.Value != Strings.CutDetection_MarkerName;
}
