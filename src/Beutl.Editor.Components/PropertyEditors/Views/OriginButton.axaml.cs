using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using RelativePoint = Beutl.Graphics.RelativePoint;
using RelativeUnit = Beutl.Graphics.RelativeUnit;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Shows the point an object turns about and grows from, and opens the nine common ones to choose from.
public sealed partial class OriginButton : UserControl
{
    private static readonly Func<string>[] s_names =
    [
        () => Strings.TopLeft,
        () => Strings.Top,
        () => Strings.TopRight,
        () => Strings.Left,
        () => Strings.Center,
        () => Strings.Right,
        () => Strings.BottomLeft,
        () => Strings.Bottom,
        () => Strings.BottomRight,
    ];

    private IDisposable? _subscription;

    public OriginButton()
    {
        InitializeComponent();
    }

    // The choices are made for the first opening, and follow the value only while they are open.
    private void FlyoutOpened(object? sender, EventArgs e)
    {
        if (DataContext is not RelativePointEditorViewModel { IsDisposed: false } viewModel)
            return;

        if (places.Children.Count == 0)
            AddPlaces();
        if (
            field.Content is null
            && PropertyEditorHost.TryCreateControl(viewModel, PropertyEditorSurface.Field, out Control? control)
        )
        {
            control.DataContext = viewModel;
            // The button that opened this says what the point is.
            if (
                ((control as PropertyLinkRow)?.Editor ?? (control as ComponentEditors)?.Combined ?? control)
                is PropertyEditor editor
            )
                editor.Header = "";
            field.Content = control;
        }

        _subscription?.Dispose();
        _subscription = viewModel.EditValue.Subscribe(origin =>
        {
            (int Column, int Row)? place = OriginGlyph.FindPlace(origin);
            for (int i = 0; i < places.Children.Count; i++)
                ((RadioButton)places.Children[i]).IsChecked = place == (i % 3, i / 3);
        });
        viewModel.Own(_subscription);
    }

    private void AddPlaces()
    {
        for (int i = 0; i < s_names.Length; i++)
        {
            var origin = new RelativePoint(i % 3 / 2f, i / 3 / 2f, RelativeUnit.Relative);
            var place = new RadioButton
            {
                [!ThemeProperty] = new DynamicResourceExtension("PropertyFieldIconRadioButton"),
                Content = new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    [!Shape.FillProperty] = new Avalonia.Data.Binding(nameof(Foreground))
                    {
                        RelativeSource = new Avalonia.Data.RelativeSource(Avalonia.Data.RelativeSourceMode.FindAncestor)
                        {
                            AncestorType = typeof(RadioButton),
                        },
                    },
                },
            };
            string name = s_names[i]();
            ToolTip.SetTip(place, name);
            AutomationProperties.SetName(place, name);
            place.Click += (_, _) =>
            {
                if (DataContext is RelativePointEditorViewModel { IsDisposed: false } viewModel)
                    viewModel.SetValue(viewModel.GetEditingValue(), origin);
            };
            places.Children.Add(place);
        }
    }
}
