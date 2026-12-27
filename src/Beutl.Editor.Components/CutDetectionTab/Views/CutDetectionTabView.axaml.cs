using Avalonia.Controls;
using Avalonia.Input;
using Beutl.Editor.Components.AnalysisTab;
using Beutl.Editor.Components.AnalysisTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;

namespace Beutl.Editor.Components.CutDetectionTab.Views;

public partial class CutDetectionTabView : AnalysisTabView
{
    public CutDetectionTabView() : this(NativeScrollInput.UsesGestureAxes) { }

    internal CutDetectionTabView(Func<PointerWheelEventArgs, bool> usesGestureAxes) : base(usesGestureAxes)
    {
        InitializeComponent();
        InitializeCommon();
    }

    protected override Control PreviewControl => Preview;

    protected override void UpdatePreview(IAnalysisPreview? analysis)
    {
        if (analysis is not CutDetectionViewModel model)
        {
            Preview.SetData([], default, default, [], 0.3);
            return;
        }

        Preview.SetData(model.Frames, model.ClipRange, model.PreviewRange, model.Candidates,
            (double)(model.Threshold.Value ?? 0.3m));
    }
}
