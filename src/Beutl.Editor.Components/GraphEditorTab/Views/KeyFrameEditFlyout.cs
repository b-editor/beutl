using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Controls.PropertyEditors;
using FluentAvalonia.UI.Controls.Primitives;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

// Edits numbers of the selected keyframes in two columns, and tells of each change while it is open.
internal abstract class KeyFrameEditFlyout<TValues> : FAPickerFlyoutBase
{
    private readonly string _title;
    private readonly StackPanel _content = new() { Spacing = 8 };

    protected KeyFrameEditFlyout(string title)
    {
        _title = title;
        Placement = PlacementMode.Top;
    }

    public event EventHandler<TValues>? ValuesChanged;

    public bool IsConfirmed { get; private set; }

    public abstract TValues Values { get; }

    protected void RaiseValuesChanged() => ValuesChanged?.Invoke(this, Values);

    protected void SetColumns(StackPanel left, StackPanel right)
    {
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 12 };
        columns.Children.Add(left);
        Grid.SetColumn(right, 1);
        columns.Children.Add(right);
        _content.Children.Add(columns);
    }

    protected override Control CreatePresenter()
    {
        var presenter = new DraggablePickerFlyoutPresenter
        {
            Width = 320,
            Padding = new Thickness(8, 40, 8, 4),
            ShowHideButtons = true,
            Content = _content
        };
        presenter.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<Panel>("DragArea") is { } header)
                header.Children.Add(new TextBlock
                {
                    Text = _title,
                    FontWeight = FontWeight.SemiBold,
                    Margin = new Thickness(8, 0, 40, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false
                });
            if (e.NameScope.Find<Button>("CloseButton") is { } close) close.IsVisible = true;
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(presenter, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        presenter.Confirmed += (_, _) => OnConfirmed();
        presenter.Dismissed += (_, _) => Hide();
        presenter.CloseClicked += (_, _) => Hide();
        presenter.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Hide();
        };
        return presenter;
    }

    protected override void OnConfirmed()
    {
        if (!IsOpen) return;
        IsConfirmed = true;
        Hide();
    }

    // Takes decimals, as a float and a double of the same value become different ones.
    protected static NumericUpDown CreateNumber(
        string name, string label, decimal value, decimal min, decimal max, decimal increment)
    {
        var number = new NumericUpDown
        {
            Name = name,
            Value = value,
            Minimum = min,
            Maximum = max,
            Increment = increment,
            FormatString = "0.###",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(number, label);
        return number;
    }
}
