using System.ComponentModel;
using Avalonia.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.HtmlClipProperties.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.HtmlClipProperties.Views;

internal sealed partial class HtmlVariableItemView : UserControl
{
    private HtmlVariableItemViewModel? _viewModel;

    public HtmlVariableItemView()
    {
        InitializeComponent();
        AddHandler(DoubleTappedEvent, NamedValueRename.OnDoubleTapped);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = DataContext as HtmlVariableItemViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        RebuildEditor();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or nameof(HtmlVariableItemViewModel.Editor))
        {
            RebuildEditor();
        }
    }

    private void RebuildEditor()
    {
        editorHost.Children.Clear();
        if (_viewModel?.Editor is not { } editor)
        {
            return;
        }

        if (!PropertyEditorHost.TryCreateControl(editor, PropertiesEditorViewModel.SurfaceOf(editor), out Control? control))
        {
            return;
        }

        control.DataContext = editor;
        if (editor.GetService<IPropertyEditorControlHost>() is { } host)
        {
            control = host.WrapEditor(editor, control);
        }

        editorHost.Children.Add(control);
        PropertyFieldsPanel.SetSharedRow(this, PropertyFieldsPanel.GetSharedRow(control));
    }
}
