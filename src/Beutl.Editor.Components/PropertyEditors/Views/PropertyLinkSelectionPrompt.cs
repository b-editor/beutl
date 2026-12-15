using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Beutl.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The banner at the top of a tab while a property row is picked: says what a click does, and has Done for the picking
// that goes on until the person ends it.
internal sealed class PropertyLinkSelectionPrompt : RevealHost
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
            VerticalAlignment = VerticalAlignment.Center
        };
        _doneButton = new Button
        {
            Name = "doneButton",
            Content = Strings.Done,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false
        };
        _doneButton.Click += OnDoneClick;
        var content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { _text, _doneButton }
        };
        Grid.SetColumn(_doneButton, 1);
        Child = new Border
        {
            Padding = new Thickness(12, 6),
            BorderThickness = new Thickness(0, 0, 0, 1),
            [!Border.BackgroundProperty] = new DynamicResourceExtension("SolidBackgroundFillColorBaseBrush"),
            [!Border.BorderBrushProperty] = new DynamicResourceExtension("ControlStrokeColorDefaultBrush"),
            Child = content
        };
    }

    internal void ShowFor(IPropertyLinkSelection selection)
    {
        _selection = selection;
        _text.Text = selection.Picker?.Prompt ?? Strings.LinkToAnotherProperty_Prompt;
        _doneButton.IsVisible = selection.Picker is not null;
        IsOpen = true;
    }

    internal void ClosePrompt() => IsOpen = false;

    private void OnDoneClick(object? sender, RoutedEventArgs e) => _selection?.FinishLinkSelection();
}
