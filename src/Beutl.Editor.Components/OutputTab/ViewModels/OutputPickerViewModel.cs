using System.Collections.Specialized;
using System.Reactive.Linq;
using System.Text.Json;
using Beutl.Collections;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.OutputTab.ViewModels;

public sealed class OutputPickerViewModel : IDisposable
{
    private const string PinnedProfilesKey = OutputPickerOrder.PinnedProfilesKey;
    private const string PinnedPresetsKey = "OutputPicker.PinnedPresets";

    // The tab the picker showed last, kept for the whole app like the pins.
    internal const string ShowPresetsKey = "OutputPicker.ShowPresets";

    private readonly ICoreList<OutputProfileItem> _profileSource;
    private readonly ICoreList<OutputPresetItem> _presetSource;
    private readonly HashSet<string> _pinnedProfiles;
    private readonly HashSet<string> _pinnedPresets;
    private readonly IDisposable _searchSubscription;
    private readonly IDisposable _showPresetsSubscription;
    private readonly IDisposable _selectedProfileSubscription;
    private readonly IDisposable _selectedPresetSubscription;
    private object? _rememberedProfile;
    private object? _rememberedPreset;

    public OutputPickerViewModel(
        ICoreList<OutputProfileItem> profileSource,
        ICoreList<OutputPresetItem> presetSource)
    {
        _profileSource = profileSource;
        _presetSource = presetSource;

        _pinnedProfiles = OutputPickerOrder.LoadPinnedNames(PinnedProfilesKey);
        _pinnedPresets = OutputPickerOrder.LoadPinnedNames(PinnedPresetsKey);

        _profileSource.CollectionChanged += OnProfileSourceChanged;
        _presetSource.CollectionChanged += OnPresetSourceChanged;

        _searchSubscription = SearchText
            .Skip(1)
            .Throttle(TimeSpan.FromMilliseconds(100))
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                RebuildProfiles();
                RebuildPresets();
            });

        // The picker opens on the tab it showed last, which is the presets until another one is shown.
        ShowPresets.Value = Preferences.Default.Get(ShowPresetsKey, true);
        _showPresetsSubscription = ShowPresets
            .Skip(1)
            .Subscribe(value => Preferences.Default.Set(ShowPresetsKey, value));

        _selectedProfileSubscription = SelectedProfile.Subscribe(item =>
        {
            if (item?.UserData is { } data) _rememberedProfile = data;
        });
        _selectedPresetSubscription = SelectedPreset.Subscribe(item =>
        {
            if (item?.UserData is { } data) _rememberedPreset = data;
        });

        RebuildProfiles();
        RebuildPresets();
    }

    public ReactiveCollection<PinnableLibraryItem> ProfileItems { get; } = [];

    public ReactiveCollection<PinnableLibraryItem> PresetItems { get; } = [];

    public ReactiveProperty<PinnableLibraryItem?> SelectedProfile { get; } = new();

    public ReactiveProperty<PinnableLibraryItem?> SelectedPreset { get; } = new();

    public ReactiveProperty<bool> ShowPresets { get; } = new(true);

    public ReactiveProperty<string?> SearchText { get; } = new();

    public void SetInitialSelection(OutputProfileItem? currentProfile)
    {
        if (currentProfile == null) return;
        _rememberedProfile = currentProfile;
        SelectedProfile.Value = ProfileItems.FirstOrDefault(i => ReferenceEquals(i.UserData, currentProfile));
    }

    public void Pin(PinnableLibraryItem item) => SetPinned(item, true);

    public void Unpin(PinnableLibraryItem item) => SetPinned(item, false);

    private void SetPinned(PinnableLibraryItem item, bool pinned)
    {
        switch (item.UserData)
        {
            case OutputProfileItem profile:
                if (pinned)
                    _pinnedProfiles.Add(profile.Context.Name.Value);
                else
                    _pinnedProfiles.Remove(profile.Context.Name.Value);
                Save(PinnedProfilesKey, _pinnedProfiles);
                OutputPickerOrder.NotifyPinnedProfilesChanged();
                RebuildProfiles();
                break;
            case OutputPresetItem preset:
                if (pinned)
                    _pinnedPresets.Add(preset.Name.Value);
                else
                    _pinnedPresets.Remove(preset.Name.Value);
                Save(PinnedPresetsKey, _pinnedPresets);
                RebuildPresets();
                break;
        }
    }

    public void Dispose()
    {
        _profileSource.CollectionChanged -= OnProfileSourceChanged;
        _presetSource.CollectionChanged -= OnPresetSourceChanged;
        _searchSubscription.Dispose();
        _showPresetsSubscription.Dispose();
        _selectedProfileSubscription.Dispose();
        _selectedPresetSubscription.Dispose();
    }

    private void OnProfileSourceChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildProfiles();

    private void OnPresetSourceChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildPresets();

    private void RebuildProfiles()
        => Rebuild(
            ProfileItems,
            SelectedProfile,
            ref _rememberedProfile,
            _profileSource
                .Select(p => new PinnableLibraryItem(
                    p.Context.Name.Value,
                    _pinnedProfiles.Contains(p.Context.Name.Value),
                    p)
                {
                    IsChecked = p.IsChecked
                }));

    private void RebuildPresets()
        => Rebuild(
            PresetItems,
            SelectedPreset,
            ref _rememberedPreset,
            _presetSource
                .Select(p => new PinnableLibraryItem(
                    p.Name.Value,
                    _pinnedPresets.Contains(p.Name.Value),
                    p)));

    // Refills target, filtered and sorted, keeping the selection on the item it held. The items
    // are only enumerated after the selection has been read and target cleared.
    private void Rebuild(
        ReactiveCollection<PinnableLibraryItem> target,
        ReactiveProperty<PinnableLibraryItem?> selection,
        ref object? remembered,
        IEnumerable<PinnableLibraryItem> items)
    {
        var selected = selection.Value?.UserData ?? remembered;
        if (selected != null) remembered = selected;
        target.ClearOnScheduler();

        items = ApplyFilterAndSort(items);

        foreach (var item in items)
        {
            target.Add(item);
            if (selected != null && ReferenceEquals(item.UserData, selected))
            {
                selection.Value = item;
            }
        }
    }

    private IEnumerable<PinnableLibraryItem> ApplyFilterAndSort(IEnumerable<PinnableLibraryItem> items)
    {
        if (!string.IsNullOrWhiteSpace(SearchText.Value))
        {
            string[] segments = SearchText.Value.Split(' ')
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToArray();

            items = items.Where(item =>
                segments.All(s => item.DisplayName.Contains(s, StringComparison.OrdinalIgnoreCase)));
        }

        return OutputPickerOrder.Sort(items, i => i.IsPinned, i => i.DisplayName);
    }

    private static void Save(string key, HashSet<string> set)
    {
        string json = JsonSerializer.Serialize(set.ToArray());
        Preferences.Default.Set(key, json);
    }
}
