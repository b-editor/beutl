using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Layout;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class PropertyEditorGroup : UserControl
{
    private bool _pressed;
    private Panel? _summary;

    public PropertyEditorGroup()
    {
        InitializeComponent();

        separator.PointerPressed += OnSeparatorPointerPressed;
        separator.PointerReleased += OnSeparatorPointerReleased;
    }

    private void OnSeparatorPointerReleased(object? sender, Avalonia.Input.PointerReleasedEventArgs e)
    {
        if (_pressed)
        {
            if (properties.IsVisible)
                Hide();
            else
                Show();

            _pressed = false;
        }
    }

    private void OnSeparatorPointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(separator).Properties.IsLeftButtonPressed
            && e.ClickCount == 2)
        {
            _pressed = true;
        }
    }

    private void ShowClick(object? sender, RoutedEventArgs e)
    {
        Show();
    }

    private Panel EnsureSummary()
    {
        if (_summary is not null)
            return _summary;

        var label = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            [!TextBlock.TextProperty] = new ReflectionBinding("GroupName")
        };

        var button = new Button
        {
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new FluentIcon { Icon = Icon.ChevronUpDown }
        };
        button.Classes.Add("size-24x24");
        button.Click += ShowClick;
        button.Bind(ThemeProperty, this.GetResourceObservable("TransparentButton"));

        var summary = new Panel
        {
            Margin = new Thickness(8, 4),
            IsVisible = false,
            Children = { label, button }
        };
        Grid.SetRow(summary, 1);
        rootGrid.Children.Insert(1, summary);
        _summary = summary;
        return summary;
    }

    private void Hide()
    {
        properties.IsVisible = false;
        EnsureSummary().IsVisible = true;
    }

    private void Show()
    {
        properties.IsVisible = true;
        if (_summary is not null)
            _summary.IsVisible = false;
    }

    internal Control? Reveal(IPropertyEditorContext property)
    {
        Show();
        return properties.ContainerFromItem(property);
    }
}
