using Avalonia;
using Avalonia.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// What a slow video shows between its frames, in the element panel: the list, and below it how the analysis is doing. It is not there while
// the choice would change nothing.
internal sealed class FrameInterpolationField : StackPanel
{
    private readonly FrameInterpolationEditorViewModel _viewModel;
    private readonly EffectStatusRow _status = new();
    private CompositeDisposable? _subscriptions;

    public FrameInterpolationField(FrameInterpolationEditorViewModel viewModel)
    {
        _viewModel = viewModel;
        // The row belongs to the list above it, and not to the fields below.
        _status.Margin = new Thickness(_status.Margin.Left, 4, 0, 0);
        _status.ActionClick += viewModel.Act;
        var editor = new ListEditor();
        PropertyEditorControls.Attach(viewModel, editor);
        Children.Add(editor);
        Children.Add(_status);
        IsVisible = viewModel.HasEffect.Value;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_viewModel.IsDisposed)
            return;

        _subscriptions = [];
        _subscriptions.Add(_viewModel.HasEffect.Subscribe(hasEffect => IsVisible = hasEffect));
        _subscriptions.Add(_viewModel.Status.Subscribe(_status.Show));
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _subscriptions?.Dispose();
        _subscriptions = null;
        base.OnDetachedFromVisualTree(e);
    }

    // The row about the analysis is as wide as the panel, and so is the list that it belongs to.
    private sealed class ListEditor : EnumEditor
    {
        protected override Type StyleKeyOverride => typeof(EnumEditor);

        internal override double? SharedValueWidth => null;
    }
}
