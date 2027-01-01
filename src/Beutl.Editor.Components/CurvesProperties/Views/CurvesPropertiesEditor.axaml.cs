using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.CurvesProperties.ViewModels;
using Beutl.Editor.Components.CurvesTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.CurvesProperties.Views;

// Opens the tab where the curves are drawn, and names the ones that are not straight.
public sealed partial class CurvesPropertiesEditor : UserControl
{
    public CurvesPropertiesEditor()
        : this(PropertyEditorSurface.Panel)
    {
    }

    internal CurvesPropertiesEditor(PropertyEditorSurface surface)
    {
        InitializeComponent();
        adjustedCurves.ItemTemplate = PropertyEditorContextToViewConverter.For(surface);
        if (!surface.ShowsFields()) return;

        rows.Margin = default;
        FieldLayout.Space(rows);
        openButton.IsVisible = false;
        openField.IsVisible = true;
        adjustedCurves.ItemsPanel = PropertyFieldsPanel.Template;
    }

    private void OpenTabClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is CurvesPropertiesViewModel context
            && context.GetService<IEditorContext>() is { } editorContext
            && context.TryGetCurves() is { } curves)
        {
            CurvesTabViewModel.Open(editorContext, curves);
        }
    }
}
