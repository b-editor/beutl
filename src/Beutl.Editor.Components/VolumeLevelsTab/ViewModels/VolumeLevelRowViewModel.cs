using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.Editor.Components.VolumeLevelsTab.ViewModels;

// The cuts of one recording, or one element, with what they get.
internal sealed class VolumeLevelRowViewModel(VolumeGroup group)
{
    public VolumeGroup Group => group;

    // A recording has the name of its file. Its cuts can each have a name of their own.
    public ReactivePropertySlim<string> Name { get; } = new("");

    public ReactivePropertySlim<string> Detail { get; } = new("");

    public ReactivePropertySlim<bool> IsIncluded { get; } = new(true);

    public ReactivePropertySlim<string> Loudness { get; } = new("");

    public ReactivePropertySlim<string> Change { get; } = new("");

    public ReactivePropertySlim<bool> IsChanged { get; } = new();

    public void Show(double? lufs, VolumeChange? change)
    {
        Element first = group.Elements[0];
        TimeSpan start = first.Start.Value.ToTimeSpan();
        Name.Value = group is { Source: { } source, Elements.Count: > 1 }
            ? Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(source.LocalPath))
            : ElementKind.GetLabel(first);
        Detail.Value = group.Elements.Count > 1
            ? string.Format(CultureInfo.CurrentCulture, Strings.LevelVolume_ElementCount, group.Elements.Count)
            : start.ToString(start.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);
        Loudness.Value = VolumeLevelText.Loudness(lufs);
        Change.Value = change is { Lufs: not null } known ? VolumeLevelText.Change(known.IsNeeded ? known.GainDb : 0) : "—";
        IsChanged.Value = change is { Lufs: not null, IsNeeded: true };
    }
}
