using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Says what a click on a row does while a property is picked, with Done for a picking that goes on until the person ends it.
internal sealed class PropertyLinkSelectionPrompt : Border
{
    private readonly TextBlock _text;
    private readonly Button _doneButton;
    private IPropertyLinkSelection? _selection;

    public PropertyLinkSelectionPrompt()
    {
        _text = new TextBlock
        {
            Name = "promptText",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _doneButton = new Button
        {
            Name = "doneButton",
            Content = Strings.Done,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _doneButton.Click += (_, _) => _selection?.FinishLinkSelection();
        Grid.SetColumn(_doneButton, 1);

        Padding = new Thickness(12, 6);
        BorderThickness = new Thickness(0, 0, 0, 1);
        this[!BackgroundProperty] = new DynamicResourceExtension("SolidBackgroundFillColorBaseBrush");
        this[!BorderBrushProperty] = new DynamicResourceExtension("ControlStrokeColorDefaultBrush");
        Child = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { _text, _doneButton } };
    }

    // It keeps what it shows when the picking ends, as it closes in view.
    public void Show(IPropertyLinkSelection selection)
    {
        _selection = selection;
        _text.Text = selection.Picker?.Prompt ?? Strings.LinkToAnotherProperty_Prompt;
        _doneButton.IsVisible = selection.Picker is not null;
    }
}
