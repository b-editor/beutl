using System.Collections.Specialized;
using System.Text.Json.Nodes;
using Beutl.Editor.Components.OutputTab;
using Beutl.Media.Encoding;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels.Tools;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels.Export;

// The presets that the user saved from the page of details. One is chosen in place of a purpose.
internal sealed partial class ExportPanelViewModel
{
    // Stands for none in the list.
    private static readonly object s_noPreset = new();

    private readonly IOutputPresetStore _presetStore;
    private OutputPresetItem? _preset;

    public ExportListFieldViewModel Presets => field ??= new ExportListFieldViewModel(
        ExportStrings.Preset, null, () => (object?)_preset ?? s_noPreset, SelectPreset,
        _ =>
        [
            new ExportFieldOption(ExportStrings.NoPreset, null, s_noPreset),
            .. OwnPresets().Select(item => new ExportFieldOption(item.Name.Value, null, item)),
        ]);

    public ReactivePropertySlim<bool> HasPresets { get; } = new();

    public ReactivePropertySlim<bool> UsesPreset { get; } = new();

    // The name of the preset that is in use, for saving it again.
    public string PresetName => _preset?.Name.Value ?? "";

    private IEnumerable<OutputPresetItem> OwnPresets()
        => _presetStore.Items.Where(item => item.Extension is SceneOutputExtension && !OutputPresetService.IsBuiltIn(item));

    // Another window and the sync of the settings change them too.
    private void InitializePresets()
    {
        _presetStore.Items.CollectionChanged += OnPresetsChanged;
        Disposable.Create(() => _presetStore.Items.CollectionChanged -= OnPresetsChanged).DisposeWith(_disposables);

        void OnPresetsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdatePresets();
    }

    private void UpdatePresets()
    {
        // One that is gone takes its purpose along.
        if (_preset is not null && !_presetStore.Items.Contains(_preset))
        {
            SelectPurpose(ExportPurpose.Mp4);
            return;
        }

        HasPresets.Value = OwnPresets().Any();
        UsesPreset.Value = _preset is not null;
        Presets.Refresh();
    }

    private void SelectPreset(object value)
    {
        if (value is not OutputPresetItem item)
        {
            if (_preset is not null) SelectPurpose(ExportPurpose.Mp4);
            return;
        }

        _preset = item;
        // Its own frame size and loudness decide which options show.
        _options.Remove((ExportPurpose.Preset, SizeChoice));
        _options.Remove((ExportPurpose.Preset, LoudnessChoice));
        _customLoudness.Remove(ExportPurpose.Preset);
        SelectPurpose(ExportPurpose.Preset);
    }

    // Under a name that is taken, the preset takes the place of the one that has it.
    public void SavePreset(string name)
    {
        name = name.Trim();
        if (name.Length == 0 || Draft.Value.Controller.Value is not { } controller) return;

        OutputPresetItem item = OutputPresetItem.CreateFromContext(Draft.Value, name);
        JsonObject json = item.Json;
        json.Remove(nameof(OutputViewModel.DestinationFile));
        json[OutputPresetService.FileExtensionKey] = Path.GetExtension(controller.OutputFile);
        VideoEncoderSettings video = controller.VideoSettings;
        if (video.DestinationSize.Value != Scene.FrameSize.Value || video.FrameRate.Value != Scene.GetFrameRate())
            json[OutputViewModel.AppliesFrameSizeAndRatesKey] = true;
        // It goes by the scene otherwise.
        if (controller.AudioSettings.SampleRate.Value != UsualSampleRate) json[OutputViewModel.AppliesSampleRateKey] = true;
        if (controller.AudioSettings.Channels.Value != Scene.GetChannelLayout().ChannelCount) json[OutputViewModel.AppliesChannelsKey] = true;

        OutputPresetItem? same = OwnPresets().FirstOrDefault(other => other.Name.Value == name);
        _preset = item;
        if (same is not null) _presetStore.Items[_presetStore.Items.IndexOf(same)] = item;
        else _presetStore.Items.Add(item);
        _presetStore.SaveItems();
        SelectPreset(item);
    }

    public void DeletePreset()
    {
        if (_preset is not { } item) return;

        _presetStore.Items.Remove(item);
        _presetStore.SaveItems();
    }
}
