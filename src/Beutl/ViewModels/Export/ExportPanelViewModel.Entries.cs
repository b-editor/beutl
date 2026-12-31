using System.Text.Json.Nodes;
using Beutl.Editor.Components.OutputTab;
using Beutl.Models;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels.Tools;

namespace Beutl.ViewModels.Export;

// What the panel is set to as an entry of the queue, and back again.
internal sealed partial class ExportPanelViewModel
{
    private OutputProfileItem? CreateSceneItem()
    {
        var json = new JsonObject();
        Draft.Value.WriteToJson(json);
        json[nameof(OutputViewModel.Name)] = Path.GetFileName(Draft.Value.DestinationFile.Value);
        json[nameof(OutputViewModel.PanelState)] = SaveState();
        // The entry gets one of its own.
        (json[nameof(OutputViewModel.Computer)] as JsonObject)?.Remove(nameof(OutputViewModel.Id));
        return _service.Create(SceneOutputExtension.Instance, json);
    }

    // What the panel was set to, so that the entry can be opened in it again.
    private JsonObject SaveState()
    {
        var options = new JsonObject();
        foreach (string id in _standards.Keys) options[id] = Option(id);
        return new JsonObject
        {
            [nameof(Purpose)] = Purpose.Value.ToString(),
            ["Preset"] = _preset?.Name.Value,
            ["Options"] = options,
            [nameof(CustomWidth)] = CustomWidth,
            [nameof(CustomHeight)] = CustomHeight,
            [nameof(CustomLimit)] = CustomLimit,
            [nameof(CustomLoudness)] = CustomLoudness,
        };
    }

    private void LoadState(OutputViewModel output)
    {
        JsonObject? state = output.PanelState;
        string? file = output.DestinationFile.Value;
        ExportPurpose purpose = Read("Purpose", "") is { } name && Enum.TryParse(name, out ExportPurpose saved) && saved != ExportPurpose.Extension
            ? saved
            : FindPurpose(file);
        foreach ((string id, JsonNode? value) in state?["Options"] as JsonObject ?? [])
            if (value is JsonValue option && option.TryGetValue(out int index) && index >= 0) _options[(purpose, id)] = index;
        // The panel remembers a loudness, which an entry that an earlier version made has not asked for.
        if ((state?["Options"] as JsonObject)?.ContainsKey(LoudnessChoice) != true) _options[(purpose, LoudnessChoice)] = 0;
        // Nor for chapters.
        if ((state?["Options"] as JsonObject)?.ContainsKey(ChaptersChoice) != true) _options[(purpose, ChaptersChoice)] = 0;
        if (output.ChapterMarkers.Value is { } markers) _chapterMarkers = new Dictionary<Guid, bool>(markers);
        _customLoudness[purpose] = Read(nameof(CustomLoudness), StandardCustomLoudness);
        CustomWidth = Read(nameof(CustomWidth), CustomWidth);
        CustomHeight = Read(nameof(CustomHeight), CustomHeight);
        CustomLimit = Read(nameof(CustomLimit), CustomLimit);
        _preset = Read("Preset", "") is { Length: > 0 } preset ? OwnPresets().FirstOrDefault(item => item.Name.Value == preset) : null;
        // Without its preset, it goes on with the purpose that fits the picture the same way.
        if (purpose == ExportPurpose.Preset && _preset is null && output.FrameFit.Value != FrameFitMode.Letterbox)
        {
            purpose = ExportPurpose.Vertical;
            _options[(purpose, FitChoice)] = output.FrameFit.Value == FrameFitMode.Crop ? 0 : 1;
        }

        if (Path.GetDirectoryName(file) is { Length: > 0 } folder)
        {
            _hasOwnName = true;
            Quietly(() => FileName.Value = Path.GetFileName(file)!);
            SetFolder(folder);
        }

        // Another computer that has left the account cannot be chosen any more.
        UseComputer(output.Computer is { } computer ? FindComputer(computer.Key) : null);
        _range = output.Range.Value;
        SelectPurpose(purpose);
        ShowRange();
        // It can have another ending than those of its purpose.
        if (Path.GetFileName(file) is { Length: > 0 } fileName) FileName.Value = fileName;

        // Then what was changed on the page of details, the encoder first, as another one starts with settings of its own.
        if (output.SelectedEncoder.Value is { } encoder) Draft.Value.SelectedEncoder.Value = encoder;
        var json = new JsonObject();
        output.WriteToJson(json);
        Quietly(() => Draft.Value.ReadFromJson(json));
        Draft.Value.Computer = ExportsOn;
        ApplyChoices();

        T Read<T>(string key, T standard) => state?[key] is JsonValue value && value.TryGetValue(out T? found) ? found : standard;
    }

    // For an entry that an earlier version made.
    private ExportPurpose FindPurpose(string? file)
    {
        string ending = Path.GetExtension(file)?.ToLowerInvariant() ?? "";
        int audioType = Array.IndexOf(s_audioTypes, ending);
        if (audioType < 0) return ending == ".gif" ? ExportPurpose.Gif : ExportPurpose.Mp4;

        _options[(ExportPurpose.Audio, TypeChoice)] = audioType;
        return ExportPurpose.Audio;
    }
}
