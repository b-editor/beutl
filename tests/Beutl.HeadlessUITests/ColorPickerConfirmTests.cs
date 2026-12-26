using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Media;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;
using Brush = Beutl.Media.Brush;
using Color = Avalonia.Media.Color;
using Colors = Beutl.Media.Colors;
using SolidColorBrush = Beutl.Media.SolidColorBrush;

namespace Beutl.HeadlessUITests;

// SimpleColorPicker confirms each edit once, at its end, with the color the edit started from.
[TestFixture]
public sealed class ColorPickerConfirmTests
{
    private static readonly Color s_initial = Color.FromArgb(128, 0x12, 0x34, 0x56);

    [AvaloniaTest]
    [TestCase(SimpleColorPickerInputType.Hex, "HexBox", "#00FF00")]
    [TestCase(SimpleColorPickerInputType.Rgb, "PART_InnerFirstTextBox", "200")]
    [TestCase(SimpleColorPickerInputType.Hex, "OpacityBox", "25%")]
    public void A_typed_color_and_the_slider_press_after_it_are_confirmed_from_their_own_starts(
        SimpleColorPickerInputType inputType,
        string name,
        string text
    )
    {
        using var scope = new PickerScope(inputType);
        TextBox box = scope.Box(name);
        Assert.That(box.Focus(), Is.True);
        box.SelectAll();
        scope.Window.KeyTextInput(text);
        HeadlessTestHelpers.Render();
        Color typed = scope.Color;

        ColorSlider slider = scope.Part<ColorSlider>("ThirdComponentSlider");
        HeadlessTestHelpers.Click(slider, new Point(slider.Bounds.Width * 0.2, slider.Bounds.Height / 2), move: true);

        Assert.That(scope.Confirmed, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(scope.Confirmed[0], Is.EqualTo((s_initial, typed)));
            Assert.That(scope.Confirmed[1], Is.EqualTo((typed, scope.Color)));
        });
    }

    [AvaloniaTest]
    public void A_hex_box_left_unfinished_confirms_the_color_it_last_showed()
    {
        using var scope = new PickerScope();
        TextBox hex = scope.Box("HexBox");
        Assert.That(hex.Focus(), Is.True);
        hex.SelectAll();
        scope.Window.KeyTextInput("#00FF00");
        hex.Text = "#00FF0";
        hex.Text = "#00FF0G";
        HeadlessTestHelpers.Render();
        Color shown = scope.Color;

        Assert.That(scope.Box("OpacityBox").Focus(), Is.True);
        HeadlessTestHelpers.Render();

        Assert.That(scope.Confirmed, Is.EqualTo(new[] { (s_initial, shown) }));
    }

    // A component box raises no confirmation for an invalid value, nor for one typed back to what it was.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void A_component_box_left_without_confirming_still_ends_the_edit(bool typedBack)
    {
        using var scope = new PickerScope(SimpleColorPickerInputType.Rgb);
        TextBox red = scope.Box("PART_InnerFirstTextBox");
        Assert.That(red.Focus(), Is.True);
        red.SelectAll();
        scope.Window.KeyTextInput("200");
        if (typedBack)
        {
            red.SelectAll();
            scope.Window.KeyTextInput(s_initial.R.ToString());
        }
        else
        {
            scope.Window.KeyTextInput("x");
        }

        HeadlessTestHelpers.Render();
        Color shown = scope.Color;

        Assert.That(scope.Box("OpacityBox").Focus(), Is.True);
        HeadlessTestHelpers.Render();

        Assert.That(scope.Confirmed, Is.EqualTo(new[] { (s_initial, shown) }));
    }

    [AvaloniaTest]
    public void A_component_box_dragged_back_to_its_start_still_ends_the_edit()
    {
        using var pointerLock = PointerLockScope.Off(TestShell.Configuration.EditorConfig);
        using var scope = new PickerScope(SimpleColorPickerInputType.Rgb);
        ControlConfiguration.SetConfiguration(scope.Window, TestShell.Configuration);
        TextBox red = scope.Box("PART_InnerFirstTextBox");
        Point start = HeadlessTestHelpers.Center(red, scope.Window);
        scope.Window.MouseMove(start);
        scope.Window.MouseDown(start, MouseButton.Left);

        // The drag starts with the first move past its threshold, which is where it comes back to.
        foreach (int dx in new[] { 10, 30 })
            scope.Window.MouseMove(start + new Vector(dx, 0), RawInputModifiers.LeftMouseButton);
        Assert.That(scope.Color, Is.Not.EqualTo(s_initial));
        scope.Window.MouseMove(start + new Vector(10, 0), RawInputModifiers.LeftMouseButton);
        scope.Window.MouseUp(start + new Vector(10, 0), MouseButton.Left);
        HeadlessTestHelpers.Render();

        Assert.That(scope.Confirmed, Is.EqualTo(new[] { (s_initial, s_initial) }));
    }

    // The boxes' integers round the color: rebuilding the old one from them would give #123457.
    [AvaloniaTest]
    public void An_hsv_box_edit_is_confirmed_from_the_color_it_started_from()
    {
        using var scope = new PickerScope(SimpleColorPickerInputType.Hsv);
        TextBox hue = scope.Box("PART_InnerFirstTextBox");
        Assert.That(hue.Focus(), Is.True);
        hue.SelectAll();
        scope.Window.KeyTextInput("100");
        HeadlessTestHelpers.Render();

        Assert.That(scope.Box("OpacityBox").Focus(), Is.True);
        HeadlessTestHelpers.Render();

        Assert.That(scope.Confirmed, Is.EqualTo(new[] { (s_initial, scope.Color) }));
    }

    [AvaloniaTest]
    [TestCase("Spectrum")]
    [TestCase("ThirdComponentSlider")]
    [TestCase("SpectrumAlphaSlider")]
    public void A_key_on_a_spectrum_or_slider_is_confirmed_when_it_is_released(string name)
    {
        using var scope = new PickerScope();
        Control part = scope.Part<Control>(name);
        Assert.That(part.Focus(), Is.True);

        scope.Window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
        HeadlessTestHelpers.Render();
        Color moved = scope.Color;
        Assert.That(moved, Is.Not.EqualTo(s_initial));
        Assert.That(scope.Confirmed, Is.Empty);
        scope.Window.KeyRelease(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
        HeadlessTestHelpers.Render();

        Assert.That(scope.Confirmed, Is.EqualTo(new[] { (s_initial, moved) }));
    }

    [AvaloniaTest]
    public void A_key_released_while_the_slider_is_dragged_belongs_to_the_drag()
    {
        using var scope = new PickerScope();
        ColorSlider slider = scope.Part<ColorSlider>("ThirdComponentSlider");
        Point point = slider
            .TranslatePoint(new Point(slider.Bounds.Width * 0.2, slider.Bounds.Height / 2), scope.Window)!
            .Value;
        scope.Window.MouseMove(point);
        scope.Window.MouseDown(point, MouseButton.Left);
        HeadlessTestHelpers.Render();
        Assert.That(slider.Focus(), Is.True);
        Color pressed = scope.Color;

        scope.Window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
        scope.Window.KeyRelease(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
        HeadlessTestHelpers.Render();

        Assert.That(scope.Color, Is.Not.EqualTo(pressed));
        Assert.That(scope.Confirmed, Is.Empty);
        scope.Window.MouseUp(point, MouseButton.Left);
        HeadlessTestHelpers.Render();

        Assert.That(scope.Confirmed, Is.EqualTo(new[] { (s_initial, scope.Color) }));
    }

    // Only the opacity inputs change the opacity; a color taken from the screen is opaque.
    [AvaloniaTest]
    public void A_screen_color_keeps_the_opacity()
    {
        using var scope = new PickerScope();

        scope.Picker.SetScreenColor(Color2.FromARGB(255, 0, 255, 0));

        Assert.That(scope.Confirmed, Is.EqualTo(new[] { (s_initial, Color.FromArgb(128, 0, 255, 0)) }));
    }

    [AvaloniaTest]
    public void An_arrow_key_in_the_brush_flyout_makes_one_history_entry()
    {
        var shape = new RectShape { Fill = { Value = new SolidColorBrush(Colors.Red) } };
        using var history = new HistoryScope(shape);
        using var viewModel = new BrushEditorViewModel(
            new SimplePropertyAdapter<Brush?>((SimpleProperty<Brush?>)shape.Fill, shape)
        );
        viewModel.Accept(ServiceVisitor.For(history.History));
        var editor = new BrushEditor { DataContext = viewModel };
        var window = new Window
        {
            Content = editor,
            Width = 480,
            Height = 600,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            editor.BrushPreviewButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render(3);
            SimpleColorPicker picker = window.GetVisualDescendants().OfType<SimpleColorPicker>().Single();
            ColorSlider alpha = picker
                .GetVisualDescendants()
                .OfType<ColorSlider>()
                .Single(s => s.Name == "SpectrumAlphaSlider");
            Assert.That(alpha.Focus(), Is.True);

            window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
            window.KeyRelease(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(((SolidColorBrush)shape.Fill.Value!).Color.Value, Is.Not.EqualTo(Colors.Red));
                Assert.That(history.History.UndoCount, Is.EqualTo(1));
                Assert.That(history.History.HasPendingOperations, Is.False);
            });
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class PickerScope : IDisposable
    {
        public PickerScope(SimpleColorPickerInputType inputType = SimpleColorPickerInputType.Hex)
        {
            Picker = new SimpleColorPicker { Color = s_initial, InputType = inputType };
            Picker.ColorConfirmed += (_, e) => Confirmed.Add(((Color)e.OldValue, (Color)e.NewValue));
            Window = new Window
            {
                Content = Picker,
                Width = 280,
                Height = 700,
            };
            Window.Show();
            HeadlessTestHelpers.Render(3);
        }

        public SimpleColorPicker Picker { get; }

        public Window Window { get; }

        public Color Color => Picker.Color;

        public List<(Color Old, Color New)> Confirmed { get; } = [];

        public T Part<T>(string name)
            where T : Control => Picker.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

        public TextBox Box(string name) => Part<TextBox>(name);

        public void Dispose() => Window.Close();
    }
}
