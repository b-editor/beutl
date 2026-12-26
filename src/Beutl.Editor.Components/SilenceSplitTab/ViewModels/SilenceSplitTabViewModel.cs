using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Editor.Components.AnalysisTab;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.SilenceSplitTab.ViewModels;

public sealed class SilenceSplitTabViewModel : AnalysisTabViewModel
{
    public SilenceSplitTabViewModel(IEditorContext editor)
        : base(editor, SilenceSplitTabExtension.Instance, Strings.AutoSplitBySilence)
    {
        Disposables.Add(Analysis);
    }

    // Stays the concrete type so the XAML and the tests keep their bindings.
    public ReactivePropertySlim<SilenceSplitViewModel?> Analysis { get; } = new();

    protected override bool TracksSaveProgress => true;

    public static void Open(IEditorContext editor, Element element) =>
        AnalysisTabViewModel.Open<SilenceSplitTabViewModel>(
            editor,
            element,
            static e => new SilenceSplitTabViewModel(e),
            static (scene, el) => SilenceSplitViewModel.CanAnalyze(scene, el)
        );

    protected override bool CanAnalyze(Scene scene, Element element) =>
        SilenceSplitViewModel.CanAnalyze(scene, element);

    protected override IAnalysisPreview CreateAnalysis(Element element, HistoryManager history) =>
        new SilenceSplitViewModel(
            Editor.GetRequiredService<Beutl.Media.FontManager>(),
            Editor.GetRequiredService<Scene>(),
            element,
            history,
            Editor.GetRequiredService<GlobalConfiguration>().EditorConfig,
            ExtensionGuard.RequireService<DecoderRegistry>(Editor),
            Editor.GetRequiredService<IPreviewPlayer>()
        );

    protected override void CopySettings(IAnalysisPreview previous, IAnalysisPreview next)
    {
        var from = (SilenceSplitViewModel)previous;
        var to = (SilenceSplitViewModel)next;
        to.ThresholdDb.Value = from.ThresholdDb.Value;
        to.MinimumMilliseconds.Value = from.MinimumMilliseconds.Value;
        to.PaddingMilliseconds.Value = from.PaddingMilliseconds.Value;
        to.ModeIndex.Value = from.ModeIndex.Value;
        to.IncludeLinked.Value = from.IncludeLinked.Value;
    }

    protected override void OnAnalysisChanged(IAnalysisPreview? analysis) =>
        Analysis.Value = (SilenceSplitViewModel?)analysis;

    protected override void ReadSettings(JsonObject json, IAnalysisPreview analysis)
    {
        var model = (SilenceSplitViewModel)analysis;
        if (json.TryGetPropertyValueAsJsonValue("threshold", out decimal threshold))
            model.ThresholdDb.Value = threshold;
        if (json.TryGetPropertyValueAsJsonValue("minimum", out decimal minimum))
            model.MinimumMilliseconds.Value = minimum;
        if (json.TryGetPropertyValueAsJsonValue("padding", out decimal padding))
            model.PaddingMilliseconds.Value = padding;
        if (json.TryGetPropertyValueAsJsonValue("mode", out int mode) && Enum.IsDefined(typeof(SilenceSplitMode), mode))
            model.ModeIndex.Value = mode;
        if (json.TryGetPropertyValueAsJsonValue("linked", out bool linked))
            model.IncludeLinked.Value = linked;
    }

    protected override void WriteSettings(JsonObject json, IAnalysisPreview analysis)
    {
        var model = (SilenceSplitViewModel)analysis;
        json["threshold"] = model.ThresholdDb.Value;
        json["minimum"] = model.MinimumMilliseconds.Value;
        json["padding"] = model.PaddingMilliseconds.Value;
        json["mode"] = model.ModeIndex.Value;
        json["linked"] = model.IncludeLinked.Value;
    }
}
