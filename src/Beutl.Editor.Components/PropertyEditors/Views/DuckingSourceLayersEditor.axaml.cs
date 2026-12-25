using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace Beutl.Editor.Components.PropertyEditors.Views;

internal partial class DuckingSourceLayersEditor : UserControl, IFieldView
{
    public DuckingSourceLayersEditor()
    {
        InitializeComponent();
    }

    // A field with a choice in each of its rows.
    void IFieldView.ShowAsField()
    {
        headerText.Margin = emptyMessage.Margin = default;
        headerText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("PropertyFieldNameForeground");
        layers[!ThemeProperty] = new DynamicResourceExtension("PropertyFieldBorder");
        layers.ClearValue(Border.BorderBrushProperty);
        layers.ClearValue(Border.CornerRadiusProperty);
        layers.Padding = new Thickness(FieldLayout.TextInset - 1, 2, 4, 2);
    }
}
