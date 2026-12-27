using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// How a displacement map moves what is below it, as a field of the element panel: the kind of movement is a choice, and the
// fields of that kind follow it.
internal sealed partial class DisplacementMapTransformField : UserControl
{
    private IDisposable? _shownKind;
    private bool _isShowing;

    public DisplacementMapTransformField()
    {
        InitializeComponent();
        EditorMenuHelper.AttachCopyPasteAndTemplateMenus(this, (FAMenuFlyout)field.ContextFlyout!);
    }

    private DisplacementMapTransformEditorViewModel? ViewModel
        => DataContext is DisplacementMapTransformEditorViewModel { IsDisposed: false } viewModel ? viewModel : null;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _shownKind?.Dispose();
        _shownKind = null;
        if (ViewModel is not { } viewModel) return;

        // Its editors are made once it is open.
        viewModel.IsExpanded.Value = true;
        _shownKind = viewModel.TransformType.CombineLatest(viewModel.ValueDifference).Subscribe(shown => Show(shown.First, shown.Second is not null));
        viewModel.Own(_shownKind);
    }

    // While the elements that are edited together have different kinds none is chosen, so that each of them can be.
    private void Show(DispMapTransformType kind, bool isMixed)
    {
        _isShowing = true;
        kinds.SelectedIndex = isMixed ? -1 : (int)kind - 1;
        _isShowing = false;

        string? mixed = isMixed ? Strings.PropertyPanel_Mixed : null;
        PropertyFieldPanel.SetMixedText(field, mixed);
        // The box shows its own text once it has the focus.
        kinds.PlaceholderText = mixed ?? StatusStrings.None;
    }

    private void KindChosen(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isShowing && kinds.SelectedIndex >= 0)
            ViewModel?.ChooseType((DispMapTransformType)(kinds.SelectedIndex + 1));
    }

    private void ClearClick(object? sender, RoutedEventArgs e) => ViewModel?.ChooseType(DispMapTransformType.Null);
}
