using Avalonia.Controls;
using Beutl.Editor.Components.AnalysisTab;
using Beutl.Editor.Components.CutDetectionTab.ViewModels;
using Beutl.Editor.Components.CutDetectionTab.Views;

namespace Beutl.Editor.Components.CutDetectionTab;

public sealed class CutDetectionTabExtension : AnalysisTabExtension
{
    public static readonly CutDetectionTabExtension Instance = new();

    public override string Name => "Detect Cuts";
    public override string DisplayName => Strings.DetectCuts;

    protected override Control CreateView() => new CutDetectionTabView();

    protected override IToolContext CreateContext(IEditorContext editorContext) =>
        new CutDetectionTabViewModel(editorContext);
}
