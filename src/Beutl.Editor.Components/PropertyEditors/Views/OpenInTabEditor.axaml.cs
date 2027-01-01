using Avalonia.Controls;
using Avalonia.Interactivity;
using FluentIcons.Common;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// A property row whose button opens the property's own tool tab.
public partial class OpenInTabEditor : UserControl, IFieldView
{
    public static readonly RoutedEvent<RoutedEventArgs> ClickEvent =
        RoutedEvent.Register<OpenInTabEditor, RoutedEventArgs>(nameof(Click), RoutingStrategies.Bubble);

    public OpenInTabEditor()
    {
        InitializeComponent();
    }

    public event EventHandler<RoutedEventArgs>? Click
    {
        add => AddHandler(ClickEvent, value);
        remove => RemoveHandler(ClickEvent, value);
    }

    public Icon Icon
    {
        get => IconElement.Icon;
        set => IconElement.Icon = value;
    }

    public string? Text
    {
        get => TextElement.Text;
        set => TextElement.Text = value;
    }

    // Whether a field of the element panel has the text after its name.
    public bool ShowsTextInField
    {
        get => FieldTextElement.IsVisible;
        set => FieldTextElement.IsVisible = value;
    }

    // Shows the row as a field of the element panel, whose menu opens with a right click.
    void IFieldView.ShowAsField()
    {
        row.IsVisible = false;
        field.IsVisible = true;
        Margin = default;
        var menu = new PropertyEditorMenu { IsField = true };
        menuHost.Content = menu;
        menu.OpenFrom(this);
    }

    private void OnButtonClick(object? sender, RoutedEventArgs e)
    {
        RaiseEvent(new RoutedEventArgs(ClickEvent, this));
    }
}
