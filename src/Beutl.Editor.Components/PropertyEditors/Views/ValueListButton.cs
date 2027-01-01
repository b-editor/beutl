using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.PropertyEditors;
using FluentIcons.Avalonia.Fluent;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The arrow in the field of a number that opens a list of values for it. Any other number is typed.
internal sealed class ValueListButton<T> : Button
    where T : struct
{
    private readonly PropertyEditorViewModel _viewModel;
    private readonly Func<IEnumerable<(string Text, T Value)>> _getValues;
    private readonly bool _showsNumbers;
    private Flyout? _list;

    // viewModel edits the number as a T. showsNumbers puts the number behind each text, for texts that do not say it.
    public ValueListButton(
        PropertyEditorViewModel viewModel, Func<IEnumerable<(string Text, T Value)>> getValues, bool showsNumbers = false)
    {
        _showsNumbers = showsNumbers;
        _viewModel = viewModel;
        _getValues = getValues;
        // The arrow stands where another field has the first of two buttons.
        Margin = new Thickness(-7, 0, 11, 0);
        Padding = default;
        Classes.Add("size-24x24");
        HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center;
        // Tab goes from value to value.
        IsTabStop = false;
        Content = new FluentIcon
        {
            Icon = Icon.ChevronDown,
            FontSize = 12,
            [!ForegroundProperty] = new DynamicResourceExtension("TextSecondaryBrush"),
        };
        this[!ThemeProperty] = new DynamicResourceExtension("TransparentButton");
        this[!IsEnabledProperty] = viewModel.CanEdit.ToBinding();
        AutomationProperties.SetName(this, viewModel.HeaderWithoutUnit);
    }

    protected override Type StyleKeyOverride => typeof(Button);

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _list?.Hide();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnClick()
    {
        base.OnClick();
        if (_viewModel.IsDisposed || _viewModel is not IValueEditorContext<T> editor) return;

        var rows = new StackPanel();
        T shown = default;
        editor.EditValue.Take(1).Subscribe(value => shown = value);
        foreach ((string text, T value) in _getValues())
        {
            var row = new ToggleButton
            {
                Content = text,
                Tag = _showsNumbers ? value : null,
                IsChecked = value.Equals(shown),
                [!ThemeProperty] = new DynamicResourceExtension("PropertyListToggleButton"),
            };
            row.Click += (_, _) =>
            {
                _list?.Hide();
                if (!_viewModel.IsDisposed) editor.ConfirmEdit(shown, value);
            };
            rows.Children.Add(row);
        }

        _list = new Flyout
        {
            Content = rows,
            Placement = PlacementMode.BottomEdgeAlignedRight,
            FlyoutPresenterTheme = this.FindResource("CompactFlyoutPresenterTheme") as ControlTheme,
        };
        _list.Closed += (_, _) => _list = null;
        _list.ShowAt(this.FindAncestorOfType<PropertyEditor>() ?? (Control)this);
    }
}
