using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Editor.Services;
using Reactive.Bindings;

namespace Beutl.Editor.Components.AutoSplitTab.ViewModels;

// What is set for all elements whose silences are looked for together.
public sealed class SilenceSplitSettings(EditorConfig configuration)
{
    public ReactivePropertySlim<float> ThresholdDb { get; } = new(-40);

    public ReactivePropertySlim<int> MinimumMilliseconds { get; } = new(300);

    // What stays of a silence on each side. The transcript leaves as much.
    public IProperty<int> PaddingMilliseconds => configuration.SilencePaddingMilliseconds;

    public ReactivePropertySlim<int> ModeIndex { get; } = new((int)SilenceSplitMode.SplitOnly);

    public ReactivePropertySlim<bool> IncludeLinked { get; } = new(true);

    public void Read(JsonObject json)
    {
        if (json.TryGetPropertyValueAsJsonValue("threshold", out decimal threshold)) ThresholdDb.Value = (float)Math.Clamp(threshold, -120, 0);
        if (json.TryGetPropertyValueAsJsonValue("minimum", out decimal minimum)) MinimumMilliseconds.Value = (int)Math.Clamp(minimum, 20, 3_600_000);
        if (json.TryGetPropertyValueAsJsonValue("mode", out int mode) && Enum.IsDefined((SilenceSplitMode)mode)) ModeIndex.Value = mode;
        if (json.TryGetPropertyValueAsJsonValue("linked", out bool linked)) IncludeLinked.Value = linked;
    }

    public JsonObject Write() => new()
    {
        ["threshold"] = Math.Round((decimal)ThresholdDb.Value, 4),
        ["minimum"] = (decimal)MinimumMilliseconds.Value,
        ["mode"] = ModeIndex.Value,
        ["linked"] = IncludeLinked.Value,
    };
}

// What is set for all elements whose cuts are looked for together.
public sealed class CutDetectionSettings
{
    public ReactivePropertySlim<float> Threshold { get; } = new(0.3f);

    public ReactivePropertySlim<int> MinimumMilliseconds { get; } = new(500);

    // Splits, or adds markers.
    public ReactivePropertySlim<int> ModeIndex { get; } = new(0);

    public ReactivePropertySlim<bool> IncludeLinked { get; } = new(true);

    public void Read(JsonObject json)
    {
        if (json.TryGetPropertyValueAsJsonValue("threshold", out decimal threshold)) Threshold.Value = (float)Math.Clamp(threshold, 0.01m, 1);
        if (json.TryGetPropertyValueAsJsonValue("minimum", out decimal minimum)) MinimumMilliseconds.Value = (int)Math.Clamp(minimum, 20, 3_600_000);
        if (json.TryGetPropertyValueAsJsonValue("mode", out int mode)) ModeIndex.Value = Math.Clamp(mode, 0, 1);
        if (json.TryGetPropertyValueAsJsonValue("linked", out bool linked)) IncludeLinked.Value = linked;
    }

    public JsonObject Write() => new()
    {
        ["threshold"] = Math.Round((decimal)Threshold.Value, 4),
        ["minimum"] = (decimal)MinimumMilliseconds.Value,
        ["mode"] = ModeIndex.Value,
        ["linked"] = IncludeLinked.Value,
    };
}
