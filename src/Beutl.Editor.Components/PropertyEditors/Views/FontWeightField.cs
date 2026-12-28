using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Styling;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using FluentIcons.Avalonia.Fluent;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The weight of a text in the element panel: a number with a list of names where the font is variable, and else the choice of a
// name alone. Another font can change which of them it is.
internal sealed class FontWeightField : Decorator
{
    private readonly FontWeightEditorViewModel _viewModel;
    private bool _editsNumber;
    private IDisposable? _subscription;
    private Flyout? _names;

    public FontWeightField(FontWeightEditorViewModel viewModel)
    {
        _viewModel = viewModel;
        _editsNumber = viewModel.Axis.Value is not null;
        Child = CreateEditor();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_viewModel.IsDisposed)
            _subscription = _viewModel.Axis.Select(axis => axis is not null).DistinctUntilChanged().Subscribe(ShowEditor);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _subscription?.Dispose();
        _subscription = null;
        _names?.Hide();
        base.OnDetachedFromVisualTree(e);
    }

    private void ShowEditor(bool editsNumber)
    {
        if (_editsNumber == editsNumber) return;

        _editsNumber = editsNumber;
        _names?.Hide();
        Child = CreateEditor();
        PropertyEditorControls.RefitField(_viewModel, this);
    }

    private PropertyEditor CreateEditor()
    {
        PropertyEditor editor = _editsNumber
            ? new NumberSliderEditor<int>
            {
                [!ThemeProperty] = new DynamicResourceExtension("NumberSliderFieldEditorTheme"),
                ValueListContent = CreateNamesButton(),
            }
            : new EnumEditor();
        PropertyEditorControls.Attach(_viewModel, editor);
        return editor;
    }

    private Button CreateNamesButton()
    {
        var button = new Button
        {
            // The arrow stands where another field has the first of two buttons.
            Margin = new Thickness(-7, 0, 11, 0),
            Padding = default,
            Classes = { "size-24x24" },
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            // Tab goes from value to value.
            IsTabStop = false,
            Content = new FluentIcon
            {
                Icon = Icon.ChevronDown,
                FontSize = 12,
                [!ForegroundProperty()] = new DynamicResourceExtension("TextFillColorSecondaryBrush"),
            },
            [!ThemeProperty] = new DynamicResourceExtension("TransparentButton"),
            [!IsEnabledProperty] = _viewModel.CanEdit.ToBinding(),
        };
        AutomationProperties.SetName(button, _viewModel.HeaderWithoutUnit);
        button.Click += (_, _) => OpenNames();
        return button;

        static AvaloniaProperty ForegroundProperty() => TemplatedControl.ForegroundProperty;
    }

    private void OpenNames()
    {
        if (_viewModel.IsDisposed) return;

        var list = new StackPanel();
        int shown = (int)_viewModel.PropertyAdapter.GetValue();
        _viewModel.EditValue.Take(1).Subscribe(weight => shown = weight);
        foreach ((EnumItem item, int weight) in _viewModel.NamesOnAxis)
        {
            var row = new ToggleButton
            {
                Content = item.DisplayName,
                Tag = weight,
                IsChecked = weight == shown,
                [!ThemeProperty] = new DynamicResourceExtension("PropertyListToggleButton"),
            };
            row.Click += (_, _) =>
            {
                _names?.Hide();
                if (!_viewModel.IsDisposed) _viewModel.ConfirmEdit(shown, weight);
            };
            list.Children.Add(row);
        }

        _names = new Flyout
        {
            Content = list,
            Placement = PlacementMode.BottomEdgeAlignedRight,
            FlyoutPresenterTheme = this.FindResource("CompactFlyoutPresenterTheme") as ControlTheme,
        };
        _names.Closed += (_, _) => _names = null;
        _names.ShowAt(this);
    }
}
