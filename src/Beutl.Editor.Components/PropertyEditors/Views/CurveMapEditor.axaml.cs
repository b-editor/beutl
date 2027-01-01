using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Editor.Components.CurvesTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class CurveMapEditor : UserControl
{
    public CurveMapEditor()
    {
        InitializeComponent();
    }

    private void OpenCurvesTab_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is CurveMapEditorViewModel { IsDisposed: false } viewModel
            && viewModel.GetService<IEditorContext>() is { } editorContext
            && viewModel.TryGetCurves() is { } curves)
        {
            CurvesTabViewModel.Open(editorContext, curves, viewModel.PropertyAdapter.GetEngineProperty()?.Name);
        }
    }
}
