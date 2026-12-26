using Avalonia.Controls;
using Beutl.Editor.Components.AnalysisTab;
using Beutl.Editor.Components.SilenceSplitTab.ViewModels;
using Beutl.Editor.Components.SilenceSplitTab.Views;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.SilenceSplitTab;

public sealed class SilenceSplitTabExtension : AnalysisTabExtension
{
    public static readonly SilenceSplitTabExtension Instance = new();

    public override string Name => "Auto Split by Silence";
    public override string DisplayName => Strings.AutoSplitBySilence;

    protected override Control CreateView() => new SilenceSplitTabView();

    protected override IToolContext CreateContext(IEditorContext editorContext) =>
        new SilenceSplitTabViewModel(editorContext);

    protected override bool HasRequiredServices(IEditorContext editorContext) =>
        editorContext.GetService(typeof(IPreviewPlayer)) is IPreviewPlayer;
}
