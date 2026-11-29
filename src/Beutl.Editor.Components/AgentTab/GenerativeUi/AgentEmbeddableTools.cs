using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Beutl.Agents;
using Beutl.Editor.Components.AudioVisualizerTab;
using Beutl.Editor.Components.AudioVisualizerTab.ViewModels;
using Beutl.Editor.Components.ColorGradingTab;
using Beutl.Editor.Components.ColorGradingTab.ViewModels;
using Beutl.Editor.Components.ColorScopesTab;
using Beutl.Editor.Components.ColorScopesTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Graphics.Effects;
using FluentIcons.Common;

namespace Beutl.Editor.Components.AgentTab.GenerativeUi;

// A tool tab that a tool node embeds in an Agent tab card: the tab's own view model and view, in a card-sized box. Entries
// are keyed by the AgentUiEmbeddableTools ids that present_ui accepts.
internal abstract class AgentEmbeddableTool(ToolTabExtension extension)
{
    private static readonly JsonElement s_emptyConfig = JsonDocument.Parse("{}").RootElement.Clone();

    public ToolTabExtension Extension { get; } = extension;

    public abstract string ToolId { get; }

    public string DisplayName => Extension.DisplayName;

    public abstract Icon Icon { get; }

    // A monitor computes on every rendered frame or audio block while it is live, so it counts against the Agent tab's cap
    // of live monitors and pauses while it is out of sight.
    public virtual bool IsMonitor => false;

    // A target-bound tool edits one object, pinned to the node's target or following the selection.
    public virtual bool IsTargetBound => false;

    public abstract double ViewHeight { get; }

    public virtual IToolContext? CreateContext(IEditorContext editor)
        => Extension.TryCreateContext(editor, out IToolContext? context) ? context : null;

    public Control? CreateView(IEditorContext editor)
        => Extension.TryCreateContent(editor, out Control? control) ? control : null;

    // The settings the tab saves, from a node's config: modes by name or number, and numbers. Keys the tab does not save,
    // and those naming objects or its pin, are dropped, so a config only decides how the tool looks. The tab reads the
    // result as it reads its saved layout.
    public JsonObject ToSettings(JsonElement? config)
    {
        var settings = new JsonObject();
        ReadConfig(config is { ValueKind: JsonValueKind.Object } values ? values : s_emptyConfig, settings);
        return Reparse(settings);
    }

    // The object this tool edits in or at obj, or null when it holds none. Only target-bound tools have one.
    public virtual CoreObject? FindTarget(CoreObject? obj) => null;

    public virtual void SetTarget(IToolContext context, CoreObject? target, bool pinned)
    {
    }

    // Opens the full tab in the dock with the embedded tool's settings, and its target where it has one. A tab that
    // already shows the same is brought forward instead of opening another.
    public bool OpenInTab(IEditorContext editor, IToolContext embedded)
    {
        var written = new JsonObject();
        embedded.WriteToJson(written);
        JsonObject settings = Reparse(written);
        if (FindOpenTab(editor, embedded, settings) is { } open)
        {
            open.ReadFromJson(Reparse(settings));
            return editor.OpenToolTab(open);
        }

        // The dock tab is made as the tab menu makes it, not with an embedded card's adjustments.
        if (!Extension.TryCreateContext(editor, out IToolContext? tab) || tab is null)
            return false;
        tab.ReadFromJson(settings);
        if (editor.OpenToolTab(tab))
            return true;
        tab.Dispose();
        return false;
    }

    protected abstract void ReadConfig(JsonElement config, JsonObject settings);

    protected virtual IToolContext? FindOpenTab(IEditorContext editor, IToolContext embedded, JsonObject settings)
        => editor.FindToolTab<IToolContext>(tab => !ReferenceEquals(tab, embedded) && tab.Extension == Extension
            && JsonNode.DeepEquals(Written(tab), settings));

    private static JsonObject Written(IToolContext tab)
    {
        var json = new JsonObject();
        tab.WriteToJson(json);
        return Reparse(json);
    }

    // Values the tab reads back as the type it wrote, as from a saved layout.
    private static JsonObject Reparse(JsonObject json) => JsonNode.Parse(json.ToJsonString())!.AsObject();

    protected static void ReadEnum<TEnum>(JsonElement config, string key, JsonObject settings, string? settingKey = null)
        where TEnum : struct, Enum
    {
        if (!config.TryGetProperty(key, out JsonElement value))
            return;

        if (value.ValueKind == JsonValueKind.String
            && value.GetString() is { } name && !int.TryParse(name, out _)
            && Enum.TryParse(name, ignoreCase: true, out TEnum parsed) && Enum.IsDefined(parsed))
        {
            settings[settingKey ?? key] = Convert.ToInt32(parsed, CultureInfo.InvariantCulture);
        }
        else if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number))
        {
            settings[settingKey ?? key] = number;
        }
    }

    protected static void ReadNumber(JsonElement config, string key, JsonObject settings, bool integer = false)
    {
        if (!config.TryGetProperty(key, out JsonElement value) || value.ValueKind != JsonValueKind.Number)
            return;

        if (integer)
        {
            if (value.TryGetInt32(out int number))
                settings[key] = number;
        }
        // The tabs keep these settings as float, where a larger number becomes infinity and cannot be saved again.
        else if (value.TryGetDouble(out double number) && double.IsFinite(number) && Math.Abs(number) <= float.MaxValue)
        {
            settings[key] = number;
        }
    }

    protected static void ReadBoolean(JsonElement config, string key, JsonObject settings, string? settingKey = null)
    {
        if (config.TryGetProperty(key, out JsonElement value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            settings[settingKey ?? key] = value.GetBoolean();
    }
}

internal static class AgentEmbeddableToolRegistry
{
    private static readonly Dictionary<string, AgentEmbeddableTool> s_tools = new AgentEmbeddableTool[]
    {
        new ColorScopesEmbeddableTool(),
        new AudioVisualizerEmbeddableTool(),
        new ColorGradingEmbeddableTool(),
    }.ToDictionary(tool => tool.ToolId, StringComparer.Ordinal);

    public static IReadOnlyCollection<AgentEmbeddableTool> Tools => s_tools.Values;

    public static AgentEmbeddableTool? Find(string? toolId)
        => toolId is not null && s_tools.TryGetValue(toolId, out AgentEmbeddableTool? tool) ? tool : null;
}

internal sealed class ColorScopesEmbeddableTool() : AgentEmbeddableTool(ColorScopesTabExtension.Instance)
{
    public override string ToolId => AgentUiEmbeddableTools.ColorScopes;

    public override Icon Icon => Icon.Microscope;

    public override bool IsMonitor => true;

    public override double ViewHeight => 240;

    protected override void ReadConfig(JsonElement config, JsonObject settings)
    {
        ReadEnum<ColorScopeType>(config, "scopeType", settings);
        ReadEnum<WaveformMode>(config, "waveformMode", settings);
        ReadEnum<HistogramMode>(config, "histogramMode", settings);
        ReadEnum<ScopeColorSpace>(config, "colorSpace", settings);
        ReadNumber(config, "waveformHdrRange", settings);
        ReadNumber(config, "histogramHdrRange", settings);
        ReadNumber(config, "falseColorHdrRange", settings);
        ReadNumber(config, "zebraHighThreshold", settings);
        ReadNumber(config, "zebraLowThreshold", settings);
        ReadNumber(config, "zebraHdrRange", settings);
    }
}

internal sealed class AudioVisualizerEmbeddableTool() : AgentEmbeddableTool(AudioVisualizerTabExtension.Instance)
{
    public override string ToolId => AgentUiEmbeddableTools.AudioVisualizer;

    // A paused card must not keep copying every audio block; the dock tab's behaviour stays as it is.
    public override IToolContext? CreateContext(IEditorContext editor)
    {
        IToolContext? context = base.CreateContext(editor);
        if (context is AudioVisualizerTabViewModel visualizer)
            visualizer.DropFramesWhileUnselected = true;
        return context;
    }

    public override Icon Icon => Icon.MusicNote2;

    public override bool IsMonitor => true;

    public override double ViewHeight => 200;

    protected override void ReadConfig(JsonElement config, JsonObject settings)
    {
        ReadEnum<AudioVisualizerMode>(config, "mode", settings);
        ReadEnum<SpectrumDisplayShape>(config, "spectrumShape", settings);
        ReadNumber(config, "fftSize", settings, integer: true);
        ReadNumber(config, "minDecibels", settings);
        ReadNumber(config, "smoothing", settings);
    }
}

// Edits one ColorGrading effect: the node's target is the effect, or an element or drawable whose effects hold one.
internal sealed class ColorGradingEmbeddableTool() : AgentEmbeddableTool(ColorGradingTabExtension.Instance)
{
    private enum WheelMode
    {
        ShadowsMidtonesHighlights = 0,
        LiftGammaGainOffset = 1,
    }

    public override string ToolId => AgentUiEmbeddableTools.ColorGrading;

    public override Icon Icon => Icon.ColorBackground;

    public override bool IsTargetBound => true;

    // Tall enough for four wheels in two rows at a narrow dock's width.
    public override double ViewHeight => 470;

    public override CoreObject? FindTarget(CoreObject? obj) => obj switch
    {
        ColorGrading grading => grading,
        IHierarchical hierarchical => hierarchical.EnumerateAllChildren<ColorGrading>().FirstOrDefault(),
        _ => null,
    };

    public override void SetTarget(IToolContext context, CoreObject? target, bool pinned)
    {
        if (context is not ColorGradingTabViewModel grading)
            return;
        grading.Effect.Value = target as ColorGrading;
        grading.IsPinned.Value = pinned && grading.HasTarget.Value;
    }

    protected override void ReadConfig(JsonElement config, JsonObject settings)
    {
        ReadEnum<WheelMode>(config, "wheelMode", settings);
        // The wheels fill a narrow card; the sliders show when the config or the user asks for them.
        settings["isNumberEditorsVisible"] = false;
        ReadBoolean(config, "showAdjustments", settings, "isNumberEditorsVisible");
    }

    // The tab on the same effect, else an idle one; a tab the user pinned elsewhere or uses for another effect is left alone.
    protected override IToolContext? FindOpenTab(IEditorContext editor, IToolContext embedded, JsonObject settings)
    {
        ColorGrading? effect = (embedded as ColorGradingTabViewModel)?.Effect.Value;
        return effect is null
            ? null
            : ToolTabReuse.Find<ColorGradingTabViewModel>(
                editor, tab => !ReferenceEquals(tab, embedded) && tab.Effect.Value == effect,
                tab => !ReferenceEquals(tab, embedded) && tab.Effect.Value is null, retargetAnyOpen: false);
    }
}
