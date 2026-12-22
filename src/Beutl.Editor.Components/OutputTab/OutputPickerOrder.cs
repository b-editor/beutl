using System.Text.Json;
using Beutl.Configuration;

namespace Beutl.Editor.Components.OutputTab;

// The order the output picker lists its rows in: pinned first, then by name. Export Checked Profiles runs the profiles
// in this order too, so the run never disagrees with what the picker shows.
internal static class OutputPickerOrder
{
    internal const string PinnedProfilesKey = "OutputPicker.PinnedProfiles";

    internal static event EventHandler? PinnedProfilesChanged;

    internal static void NotifyPinnedProfilesChanged()
        => PinnedProfilesChanged?.Invoke(null, EventArgs.Empty);

    // OrderBy is stable, so rows with the same name keep the order they came in.
    internal static IOrderedEnumerable<T> Sort<T>(IEnumerable<T> items, Func<T, bool> isPinned, Func<T, string> name)
    {
        return items
            .OrderByDescending(isPinned)
            .ThenBy(name, StringComparer.CurrentCultureIgnoreCase);
    }

    internal static OutputProfileItem[] SortProfiles(IEnumerable<OutputProfileItem> profiles)
    {
        HashSet<string> pinned = LoadPinnedNames(PinnedProfilesKey);
        return Sort(profiles, p => pinned.Contains(p.Context.Name.Value), p => p.Context.Name.Value).ToArray();
    }

    internal static HashSet<string> LoadPinnedNames(string key)
    {
        try
        {
            string json = Preferences.Default.Get(key, "[]");
            string[]? names = JsonSerializer.Deserialize<string[]>(json);
            return names == null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(names, StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }
}
