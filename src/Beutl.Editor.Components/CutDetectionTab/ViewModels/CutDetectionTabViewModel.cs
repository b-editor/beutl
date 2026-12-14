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

namespace Beutl.Editor.Components.CutDetectionTab.ViewModels;

public sealed class CutDetectionTabViewModel : AnalysisTabViewModel
{
    public CutDetectionTabViewModel(IEditorContext editor)
        : base(editor, CutDetectionTabExtension.Instance, Strings.DetectCuts)
    {
        Disposables.Add(Analysis);
    }

    // Stays the concrete type so the XAML and the tests keep their bindings.
    public ReactivePropertySlim<CutDetectionViewModel?> Analysis { get; } = new();

    public static void Open(IEditorContext editor, Element element)
        => AnalysisTabViewModel.Open<CutDetectionTabViewModel>(editor, element, static e => new CutDetectionTabViewModel(e),
            static (scene, el) => CutDetectionViewModel.CanAnalyze(scene, el));

    protected override bool CanAnalyze(Scene scene, Element element) => CutDetectionViewModel.CanAnalyze(scene, element);

    protected override string FormatFailure(Exception error) => string.Format(Strings.CutDetection_Failed, error.Message);

    protected override IAnalysisPreview CreateAnalysis(Element element, HistoryManager history)
        => new CutDetectionViewModel(Editor.GetRequiredService<Scene>(), element, history,
            Editor.GetRequiredService<GlobalConfiguration>().EditorConfig,
            Editor.GetService<IPreviewPlayer>(), ExtensionGuard.FindService<DecoderRegistry>(Editor));

    protected override void CopySettings(IAnalysisPreview previous, IAnalysisPreview next)
    {
        var from = (CutDetectionViewModel)previous;
        var to = (CutDetectionViewModel)next;
        to.Threshold.Value = from.Threshold.Value;
        to.MinimumMilliseconds.Value = from.MinimumMilliseconds.Value;
        to.ModeIndex.Value = from.ModeIndex.Value;
        to.IncludeLinked.Value = from.IncludeLinked.Value;
    }

    protected override void OnAnalysisChanged(IAnalysisPreview? analysis)
        => Analysis.Value = (CutDetectionViewModel?)analysis;

    protected override void ReadSettings(JsonObject json, IAnalysisPreview analysis)
    {
        var model = (CutDetectionViewModel)analysis;
        if (json.TryGetPropertyValueAsJsonValue("threshold", out decimal threshold)) model.Threshold.Value = threshold;
        if (json.TryGetPropertyValueAsJsonValue("minimum", out decimal minimum)) model.MinimumMilliseconds.Value = minimum;
        if (json.TryGetPropertyValueAsJsonValue("mode", out int mode)) model.ModeIndex.Value = Math.Clamp(mode, 0, 1);
        if (json.TryGetPropertyValueAsJsonValue("linked", out bool linked)) model.IncludeLinked.Value = linked;
    }

    protected override void WriteSettings(JsonObject json, IAnalysisPreview analysis)
    {
        var model = (CutDetectionViewModel)analysis;
        json["threshold"] = model.Threshold.Value;
        json["minimum"] = model.MinimumMilliseconds.Value;
        json["mode"] = model.ModeIndex.Value;
        json["linked"] = model.IncludeLinked.Value;
    }
}
