using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The weight of a text in the element panel: a number with a list of names where the font is variable, and else the choice of a
// name alone. Another font can change which of them it is.
internal sealed class FontWeightField : Decorator
{
    private readonly FontWeightEditorViewModel _viewModel;
    private bool _editsNumber;
    private IDisposable? _subscription;

    public FontWeightField(FontWeightEditorViewModel viewModel)
    {
        _viewModel = viewModel;
        _editsNumber = viewModel.Axis.Value is not null;
        Child = CreateEditor();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_viewModel.IsDisposed)
            _subscription = _viewModel.Axis.Select(axis => axis is not null).DistinctUntilChanged().Subscribe(ShowEditor);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _subscription?.Dispose();
        _subscription = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void ShowEditor(bool editsNumber)
    {
        if (_editsNumber == editsNumber) return;

        _editsNumber = editsNumber;
        Child = CreateEditor();
        PropertyEditorControls.RefitField(_viewModel, this);
    }

    private PropertyEditor CreateEditor()
    {
        PropertyEditor editor = _editsNumber
            ? new NumberSliderEditor<int>
            {
                [!ThemeProperty] = new DynamicResourceExtension("NumberSliderFieldEditorTheme"),
                ValueListContent = new ValueListButton<int>(_viewModel, () => _viewModel.NamesOnAxis.Select(name => (name.Item.DisplayName, name.Weight)), showsNumbers: true),
            }
            : new EnumEditor();
        PropertyEditorControls.Attach(_viewModel, editor);
        return editor;
    }
}
