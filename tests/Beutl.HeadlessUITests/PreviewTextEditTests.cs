using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Point = Avalonia.Point;
using Rect = Avalonia.Rect;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;
using Vector = Avalonia.Vector;

namespace Beutl.HeadlessUITests;

// The editing of a text in the preview, with keys and the pointer.
[TestFixture, NonParallelizable]
public sealed class PreviewTextEditTests
{
    private static Task<PreviewEditingHost> OpenAsync(TextBlock text)
    {
        TestGpu.RequireAnyDevice();
        return PreviewEditingHost.OpenAsync(() => PreviewEditingHost.Rect(300, 100, -400, 250), () => text);
    }

    private static TextEditViewModel? Edit(PreviewEditingHost host) => host.View.TextEdit;

    private static TextEditOverlay.Content Shown(PreviewEditingHost host) => host.View.textEditOverlay.Shown!;

    // The middle of the caret before a letter, in the frame.
    private static Point CaretOf(PreviewEditingHost host, int index)
    {
        TextEditOverlay.Content shown = Shown(host);
        Point caret = shown.ToImage.Transform(shown.Map.GetCaret(index).Center).ToAvaPoint();
        return caret / host.View.transformHandlesOverlay.FrameScaleOf(host);
    }

    [AvaloniaTest]
    public async Task A_double_click_puts_the_caret_between_the_letters_and_the_picture_has_what_is_typed()
    {
        TextBlock text = PreviewEditingHost.Text(size: 160);
        using PreviewEditingHost host = await OpenAsync(text);
        await host.PressAsync(PreviewEditingHost.Middle);
        int steps = host.History.UndoCount;
        await host.PressAsync(PreviewEditingHost.Middle, twice: true);
        Assert.Multiple(() =>
        {
            Assert.That(Edit(host), Is.Not.Null);
            Assert.That(host.View.textInput.IsFocused, Is.True);
            Assert.That(Shown(host).Caret, Is.InRange(2, 3));
            Assert.That(host.View.transformHandlesOverlay.HidesHandles, Is.True);
            Assert.That(host.ShowsBar, Is.False);
            Assert.That(host.View.textStyleBar.IsEffectivelyVisible, Is.True);
            Assert.That(host.History.UndoCount, Is.EqualTo(steps), "Nothing changed yet.");
        });
        await host.CaptureAsync("text-caret");

        Edit(host)!.Select(5, 5);
        await host.TypeAsync(" 3.0");
        Assert.That(text.Text.Value, Is.EqualTo("AVIVA 3.0"));
        Assert.That(Shown(host).Caret, Is.EqualTo(9));
        await host.PressKeyAsync(Key.Back);
        await host.PressKeyAsync(Key.Back);
        Assert.That(text.Text.Value, Is.EqualTo("AVIVA 3"));
        await host.CaptureAsync("text-typed");

        await host.PressKeyAsync(Key.Escape);
        Assert.Multiple(() =>
        {
            Assert.That(Edit(host), Is.Null);
            Assert.That(host.View.textEditOverlay.Shown, Is.Null);
            Assert.That(host.View.transformHandlesOverlay.HidesHandles, Is.False);
            Assert.That(host.ShowsBar, Is.True);
            Assert.That(host.View.framePanel.IsKeyboardFocusWithin, Is.True);
            Assert.That(host.History.UndoCount, Is.EqualTo(steps + 1), "The whole editing is one step.");
        });
        host.History.Undo();
        Assert.That(text.Text.Value, Is.EqualTo("AVIVA"));
    }

    // The property panel writes the line breaks of the system, which are two characters on Windows. A line break at the end of a
    // text that is wrapped starts a line too.
    [AvaloniaTest]
    public async Task A_text_can_have_the_line_breaks_of_any_system_also_while_it_is_wrapped(
        [Values("\n", "\r\n")] string lineBreak, [Values] bool isWrapped)
    {
        TextBlock text = PreviewEditingHost.Text($"AV{lineBreak}IV", 160);
        if (isWrapped) (text.Wrapping.Value, text.BoxWidth.Value) = (TextWrapping.Wrap, 900);
        using PreviewEditingHost host = await OpenAsync(text);
        host.View.BeginTextEdit(host.Player, host.Elements[1], text);
        Edit(host)!.Select(3, 5);
        await host.RenderAsync();
        Assert.That((Shown(host).Caret, Shown(host).Map.Length, Shown(host).Map.FindLine(3)), Is.EqualTo((5, 5, 1)));

        Edit(host)!.Select(5, 5);
        await host.PressKeyAsync(Key.Enter);
        await host.TypeAsync("A");
        await host.RenderAsync();
        Assert.That(text.Text.Value, Is.EqualTo("AV\nIV\nA"));
        Assert.That((Shown(host).Caret, Shown(host).Map.FindLine(7)), Is.EqualTo((7, 2)));

        await host.PressKeyAsync(Key.Back);
        await host.RenderAsync();
        Assert.That((Shown(host).Caret, Shown(host).Map.FindLine(6)), Is.EqualTo((6, 2)), "a line without letters");

        Edit(host)!.Select(0, 0);
        await host.PressAsync(CaretOf(host, 6));
        Assert.That(Edit(host)?.Caret, Is.EqualTo(6), "It can be pressed as well.");
    }

    [AvaloniaTest]
    public async Task The_cursor_for_the_text_goes_with_the_editing()
    {
        TextBlock text = PreviewEditingHost.Text(size: 160);
        using PreviewEditingHost host = await OpenAsync(text);
        host.View.BeginTextEdit(host.Player, host.Elements[1], text);
        await host.RenderAsync();
        host.Window.MouseMove(host.ToWindow(PreviewEditingHost.Middle));
        Assert.That(host.View.framePanel.Cursor, Is.Not.Null);
        await host.PressKeyAsync(Key.Escape);
        Assert.That(host.View.framePanel.Cursor, Is.Null);
    }

    // Its second text is the one that is pressed.
    [AvaloniaTest]
    public async Task The_text_that_was_edited_keeps_the_handles_and_not_the_one_beside_it_in_the_element()
    {
        TextBlock second = PreviewEditingHost.Text(size: 120, y: 200);
        using PreviewEditingHost host = await OpenAsync(PreviewEditingHost.Text(size: 120, y: -200));
        host.Elements[1].AddObject(second);
        await host.RenderAsync();
        Point pressed = PreviewEditingHost.Middle + new Vector(0, 200);
        await host.PressAsync(pressed);
        await host.PressAsync(pressed, twice: true);
        Assert.That(Edit(host)?.Target, Is.SameAs(second));
        await host.PressKeyAsync(Key.Escape);
        await host.RenderAsync();
        Assert.That(host.View.transformHandlesOverlay.Drawable, Is.SameAs(second));
    }

    [AvaloniaTest]
    public async Task The_bar_and_Enter_select_everything_and_a_press_beside_the_text_ends_the_editing()
    {
        TextBlock text = PreviewEditingHost.Text(size: 160);
        using PreviewEditingHost host = await OpenAsync(text);
        await host.PressAsync(PreviewEditingHost.Middle);
        await host.PressBarAsync(PreviewAction.EditText);
        Assert.That((Edit(host)!.SelectionStart, Edit(host)!.SelectionLength), Is.EqualTo((0, 5)));
        await host.CaptureAsync("text-all");
        await host.TypeAsync("旅");
        Assert.That(text.Text.Value, Is.EqualTo("旅"));

        // The press is for what is there.
        await host.PressAsync(new Point(240, 610));
        Assert.Multiple(() =>
        {
            Assert.That(Edit(host), Is.Null);
            Assert.That(host.Selection.SelectedElements.Single(), Is.SameAs(host.Elements[0]));
            Assert.That(host.ShowsBar, Is.True);
        });

        host.Selection.Select(host.Elements[1]);
        await host.PressAsync(PreviewEditingHost.Middle);
        int steps = host.History.UndoCount;
        await host.PressKeyAsync(Key.Enter);
        Assert.That(Edit(host)!.SelectionLength, Is.EqualTo(1));
        await host.PressKeyAsync(Key.Enter, (RawInputModifiers)Application.Current!.PlatformSettings!.HotkeyConfiguration.CommandModifiers);
        Assert.That((Edit(host), host.History.UndoCount), Is.EqualTo(((TextEditViewModel?)null, steps)), "Nothing changed.");
    }

    [AvaloniaTest]
    public async Task The_selected_letters_take_the_style_and_without_a_selection_the_whole_text_does()
    {
        TextBlock text = PreviewEditingHost.Text("夏の旅", 160);
        using PreviewEditingHost host = await OpenAsync(text);
        host.View.BeginTextEdit(host.Player, host.Elements[1], text);
        await host.RenderAsync();
        TextEditViewModel edit = Edit(host)!;

        // Over the last letter.
        Point from = host.ToWindow(CaretOf(host, 2) + new Vector(4, 0)), to = host.ToWindow(CaretOf(host, 3) + new Vector(-4, 0));
        host.Window.MouseDown(from, MouseButton.Left);
        host.Window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(to, MouseButton.Left);
        await host.RenderAsync();
        Assert.That((edit.SelectionStart, edit.SelectionLength), Is.EqualTo((2, 1)));

        TextStyleBar bar = host.View.textStyleBar;
        HeadlessTestHelpers.Click(bar.colorButton, ticks: 3);
        await host.CaptureAsync("text-colors");
        Assert.That((bar.styleButtons.IsVisible, bar.colorButtons.IsVisible), Is.EqualTo((false, true)));
        HeadlessTestHelpers.Click((Button)bar.colorButtons.Children[1], ticks: 3);
        await host.RenderAsync();
        Assert.That(text.Text.Value, Is.EqualTo("夏の<#ffd166>旅</#>"));
        HeadlessTestHelpers.Click(bar.boldButton, ticks: 3);
        HeadlessTestHelpers.Click(bar.largerButton, ticks: 3);
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(text.Text.Value, Is.EqualTo("夏の<size=176><#ffd166><b>旅</b></#></size>"));
            Assert.That((bar.boldButton.IsChecked, bar.sizeText.Text), Is.EqualTo((true, "176")));
            Assert.That(host.View.textInput.IsFocused, Is.True, "The keys still go to the text.");
        });
        await host.CaptureAsync("text-styled");

        HeadlessTestHelpers.Click(bar.boldButton, ticks: 3);
        Assert.That(text.Text.Value, Is.EqualTo("夏の<size=176><#ffd166>旅</#></size>"));

        edit.Select(1, 1);
        HeadlessTestHelpers.Click(bar.italicButton, ticks: 3);
        HeadlessTestHelpers.Click(bar.smallerButton, ticks: 3);
        HeadlessTestHelpers.Click(bar.colorButton, ticks: 3);
        HeadlessTestHelpers.Click((Button)bar.colorButtons.Children[3], ticks: 3);
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(text.Text.Value, Is.EqualTo("夏の<size=160>旅</size>"));
            Assert.That((text.FontStyle.Value, text.Size.Value), Is.EqualTo((FontStyle.Italic, 145f)));
            Assert.That(((SolidColorBrush)text.Fill.Value!).Color.Value, Is.EqualTo(Color.Parse("#ef476f")));
        });

        // Everything is taken back in the editing, and brought back.
        for (int i = 0; i < 7; i++) await host.PressKeysAsync(keys => keys.Undo);
        Assert.That((text.Text.Value, text.FontStyle.Value, text.Size.Value), Is.EqualTo(("夏の旅", FontStyle.Normal, 160f)));
        for (int i = 0; i < 7; i++) await host.PressKeysAsync(keys => keys.Redo);
        Assert.That((text.Text.Value, text.FontStyle.Value, text.Size.Value), Is.EqualTo(("夏の<size=160>旅</size>", FontStyle.Italic, 145f)));
        for (int i = 0; i < 7; i++) await host.PressKeysAsync(keys => keys.Undo);
        Assert.That(((SolidColorBrush)text.Fill.Value!).Color.Value, Is.EqualTo(Colors.White));
        int steps = host.History.UndoCount;
        edit.End();
        Assert.That(host.History.UndoCount, Is.EqualTo(steps));
    }

    [AvaloniaTest]
    public async Task The_selection_is_behind_the_letters_which_keep_their_colors()
    {
        using PreviewEditingHost host = await OpenSelectedBoxAsync();
        await host.CaptureAsync("text-selected");
        using WriteableBitmap window = host.Window.CaptureRenderedFrame()!;
        Assert.Multiple(() =>
        {
            Assert.That(ColorAt(s_letter), Is.EqualTo((0xFF, 0xD1, 0x66)).Within(3));
            Assert.That(ColorAt(s_stroke), Is.EqualTo((0xFF, 0xFF, 0xFF)).Within(3));
            Assert.That(ColorAt(s_beside), Is.EqualTo((0x16, 0x3B, 0x8D)).Within(3));
            Assert.That(ColorAt(s_next), Is.EqualTo((0, 0, 0)).Within(3), "beside the next letter");
        });

        (int, int, int) ColorAt(Point point)
        {
            Point at = host.ToWindow(point);
            return HeadlessTestHelpers.ReadPixel(window, new Avalonia.PixelPoint((int)at.X, (int)at.Y));
        }
    }

    // An HDR preview draws a copy of what is over the frame itself.
    [AvaloniaTest]
    public async Task The_copy_for_an_HDR_preview_has_the_selection_too()
    {
        Beutl.Configuration.EditorConfig config = TestShell.Configuration.EditorConfig;
        bool usedHdr = config.UseHdrPreview.Value;
        config.UseHdrPreview.Value = true;
        try
        {
            using PreviewEditingHost host = await OpenSelectedBoxAsync();
            HdrBitmapView view = host.View.hdrView!;
            using SKPicture picture = view.Overlay!.Record(view.Bounds.Size, view.FrameRegion, 1);
            using var copy = new SKBitmap((int)view.Bounds.Width, (int)view.Bounds.Height);
            using (var canvas = new SKCanvas(copy))
            {
                canvas.Clear(SKColors.Empty);
                canvas.DrawPicture(picture);
            }

            Assert.Multiple(() =>
            {
                Assert.That(ColorAt(s_letter).Alpha, Is.Zero);
                Assert.That(ColorAt(s_stroke).Alpha, Is.Zero);
                SKColor beside = ColorAt(s_beside);
                Assert.That((beside.Red, beside.Green, beside.Blue, beside.Alpha), Is.EqualTo((0x25, 0x63, 0xEB, 0x99)).Within(3));
            });

            SKColor ColorAt(Point point)
            {
                Point at = host.Window.TranslatePoint(host.ToWindow(point), view)!.Value;
                return copy.GetPixel((int)at.X, (int)at.Y);
            }
        }
        finally
        {
            config.UseHdrPreview.Value = usedHdr;
        }
    }

    // Three letters that are boxes of 80 by 112, with a stroke, of which the one in the middle is selected. It ends 38 beside its box.
    private static async Task<PreviewEditingHost> OpenSelectedBoxAsync()
    {
        TextBlock text = PreviewEditingHost.Text("000", 160);
        text.FontFamily.Value = new FontFamily(PreviewEditingHost.BoxFont);
        text.Fill.Value = new SolidColorBrush(Color.Parse("#ffd166"));
        text.Pen.Value = new Pen { Brush = { Value = new SolidColorBrush(Colors.White) }, Thickness = { Value = 12 }, StrokeAlignment = { Value = StrokeAlignment.Outside } };
        text.LetterSpacing.Value = 37.5f;
        PreviewEditingHost host = await OpenAsync(text);
        await host.AddBoxFontAsync();
        host.View.BeginTextEdit(host.Player, host.Elements[1], text);
        Edit(host)!.Select(1, 2);
        await host.RenderAsync();
        return host;
    }

    private static readonly Point s_letter = PreviewEditingHost.Middle, s_stroke = s_letter + new Vector(46, 0),
        s_beside = s_letter + new Vector(62, 0), s_next = s_letter + new Vector(98, 0);

    [AvaloniaTest]
    public async Task Any_color_can_be_picked_while_the_text_stays_in_editing()
    {
        TextBlock text = PreviewEditingHost.Text("夏の旅", 160);
        using PreviewEditingHost host = await OpenAsync(text);
        host.View.BeginTextEdit(host.Player, host.Elements[1], text);
        Edit(host)!.Select(2, 3);
        await host.RenderAsync();
        TextStyleBar bar = host.View.textStyleBar;
        HeadlessTestHelpers.Click(bar.colorButton, ticks: 3);
        HeadlessTestHelpers.Click((Button)bar.colorButtons.Children[^1], ticks: 3);
        // The name of a color is in a popup of its own.
        (Popup popup, SimpleColorPicker picker) = host.Window.OpenedPopups
            .SelectMany(popup => popup.Child!.GetVisualDescendants().OfType<SimpleColorPicker>().Select(picker => (popup, picker))).Single();
        popup.Child!.Focus();
        HeadlessTestHelpers.Render(3);
        Assert.That((Edit(host) is not null, bar.IsPickerOpen), Is.EqualTo((true, true)));
        Rect window = BoundsOf(popup.Child), letters = bar.TextBounds.TransformToAABB(bar.GetVisualParent()!.TransformToVisual(host.Window)!.Value);
        Assert.That((window.Intersects(letters), window.Intersects(BoundsOf(bar))), Is.EqualTo((false, false)), "The letters stay in sight.");

        // As the pointer goes over the colors.
        foreach (string color in (string[])["#336699", "#3366aa", "#3366bb"])
        {
            picker.Color = Avalonia.Media.Color.Parse(color);
            await host.RenderAsync();
        }

        Assert.That(text.Text.Value, Is.EqualTo("夏の<#3366bb>旅</#>"));
        await host.CaptureAsync("text-picker");
        popup.Close();
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(host.View.textInput.IsFocused, Is.True);
            Assert.That((bar.styleButtons.IsVisible, bar.colorButtons.IsVisible), Is.EqualTo((true, false)));
        });
        await host.PressKeysAsync(keys => keys.Undo);
        Assert.That(text.Text.Value, Is.EqualTo("夏の旅"), "All of it is one step.");

        Rect BoundsOf(Control control) => new Rect(control.Bounds.Size).TransformToAABB(control.TransformToVisual(host.Window)!.Value);
    }

    [AvaloniaTest]
    public async Task The_text_has_its_own_menu_with_the_clipboard()
    {
        TextBlock text = PreviewEditingHost.Text(size: 160);
        using PreviewEditingHost host = await OpenAsync(text);
        host.View.BeginTextEdit(host.Player, host.Elements[1], text);
        Edit(host)!.Select(0, 2);
        await host.RenderAsync();
        await ChooseAsync(Strings.Copy);
        Assert.That(await host.Window.Clipboard!.TryGetTextAsync(), Is.EqualTo("AV"));
        Assert.That((Edit(host)?.SelectionLength, host.View.textInput.IsFocused), Is.EqualTo(((int?)2, true)), "The press is not for the letters.");

        Edit(host)!.Select(5, 5);
        await ChooseAsync(Strings.Paste);
        Assert.That(text.Text.Value, Is.EqualTo("AVIVAAV"));
        await ChooseAsync(Strings.SelectAll);
        await ChooseAsync(Strings.Cut);
        Assert.That(text.Text.Value, Is.Empty);
        Assert.That(await host.Window.Clipboard!.TryGetTextAsync(), Is.EqualTo("AVIVAAV"));

        async Task ChooseAsync(string name)
        {
            await host.PressAsync(PreviewEditingHost.Middle, button: MouseButton.Right);
            Popup menu = host.Window.OpenedPopups.Single();
            FAMenuFlyoutItem[] items = [.. menu.Child!.GetVisualDescendants().OfType<FAMenuFlyoutItem>()];
            Assert.That(items.Select(item => item.Text), Is.EqualTo(new[] { Strings.Cut, Strings.Copy, Strings.Paste, Strings.SelectAll }));
            Assert.That(items[1].IsEnabled, Is.EqualTo(Edit(host)!.SelectionLength > 0));
            await host.CaptureAsync("text-menu");
            items.Single(item => item.Text == name).RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            menu.Close();
            await host.RenderAsync();
        }
    }

    // The carets are around the letters, whatever is done to the object.
    [AvaloniaTest]
    [TestCase("plain")]
    [TestCase("turned")]
    [TestCase("vertical")]
    [TestCase("wrapped")]
    [TestCase("mirrored")]
    [TestCase("reading")]
    public async Task The_carets_are_around_the_letters(string name)
    {
        // The stem of the letter is in the middle of what it takes in any font.
        TextBlock text = PreviewEditingHost.Text("I  I\nII", 120);
        text.TextAlignment.Value = TextAlignment.Center;
        TransformGroup transform = (TransformGroup)text.Transform.Value!;
        switch (name)
        {
            case "turned":
                transform.Children.Add(new TranslateTransform(120, -60));
                transform.Children.Add(new RotationTransform(25));
                transform.Children.Add(new ScaleTransform(130, 80));
                break;
            case "vertical":
                text.WritingMode.Value = WritingMode.VerticalRl;
                break;
            case "wrapped":
                text.Wrapping.Value = TextWrapping.Wrap;
                text.BoxWidth.Value = 600;
                text.TextAlignment.Value = TextAlignment.End;
                break;
            case "mirrored":
                transform.Children.Add(new ScaleTransform(-100, 100));
                break;
            case "reading":
                text.Text.Value = "I  <ruby=reading>I</ruby>\nII";
                text.LineSpacing.Value = 120;
                break;
        }

        using PreviewEditingHost host = await OpenAsync(text);
        host.View.BeginTextEdit(host.Player, host.Elements[1], text);
        Edit(host)!.Select(3, 3);
        await host.RenderAsync();
        await host.CaptureAsync($"text-{name}");
        using SKBitmap frame = await DrawAsync(host);
        Assert.Multiple(() =>
        {
            foreach ((int before, bool isLetter) in (IEnumerable<(int, bool)>)[(0, true), (1, false), (2, false), (3, true), (5, true), (6, true)])
            {
                Point at = (CaretOf(host, before) + CaretOf(host, before + 1)) / 2;
                Assert.That(frame.GetPixel((int)at.X, (int)at.Y).Red, isLetter ? Is.GreaterThan(200) : Is.LessThan(60), $"{before} at {at}");
            }
        });
    }

    [AvaloniaTest]
    public async Task The_arrows_go_by_the_lines_of_the_picture()
    {
        TextBlock text = PreviewEditingHost.Text("日本語日本語日本", 100);
        text.Wrapping.Value = TextWrapping.Wrap;
        text.BoxWidth.Value = 330;
        using PreviewEditingHost host = await OpenAsync(text);
        host.View.BeginTextEdit(host.Player, host.Elements[1], text);
        await host.RenderAsync();
        TextEditViewModel edit = Edit(host)!;
        edit.Select(1, 1);
        await host.PressKeyAsync(Key.Down);
        Assert.That(edit.Caret, Is.EqualTo(4));
        await host.PressKeyAsync(Key.Down, RawInputModifiers.Shift);
        Assert.That((edit.Anchor, edit.Caret), Is.EqualTo((4, 7)));
        await host.PressKeyAsync(Key.Up);
        await host.PressKeyAsync(Key.End);
        Assert.That((edit.Caret, edit.IsAtLineEnd), Is.EqualTo((6, true)));
        await host.CaptureAsync("text-line-end");
        await host.PressKeyAsync(Key.Home);
        Assert.That((edit.Caret, edit.IsAtLineEnd), Is.EqualTo((3, false)));
        await host.PressKeyAsync(Key.Right);
        Assert.That(edit.Caret, Is.EqualTo(4), "the text box moves by letters");

        // Up and down go on from where the pointer has put the caret.
        edit.Select(1, 1);
        await host.PressKeyAsync(Key.Down);
        await host.PressAsync(CaretOf(host, 5));
        await host.PressKeyAsync(Key.Up);
        Assert.That(edit.Caret, Is.EqualTo(2));

        text.WritingMode.Value = WritingMode.VerticalRl;
        text.BoxHeight.Value = 330;
        await host.RenderAsync();
        if (Edit(host) is null) host.View.BeginTextEdit(host.Player, host.Elements[1], text);
        await host.RenderAsync();
        edit = Edit(host)!;
        edit.Select(1, 1);
        await host.PressKeyAsync(Key.Down);
        Assert.That(edit.Caret, Is.EqualTo(2), "down the column");
        await host.PressKeyAsync(Key.Left);
        Assert.That(edit.Caret, Is.EqualTo(5), "the next column is to the left");
        await host.PressKeyAsync(Key.Up, RawInputModifiers.Shift);
        Assert.That((edit.Anchor, edit.Caret), Is.EqualTo((5, 4)));
        await host.PressKeyAsync(Key.Right);
        Assert.That(edit.Caret, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task What_an_input_method_composes_is_in_the_picture_until_it_is_decided()
    {
        TextBlock text = PreviewEditingHost.Text("夏の", 160);
        using PreviewEditingHost host = await OpenAsync(text);
        host.View.BeginTextEdit(host.Player, host.Elements[1], text);
        Edit(host)!.Select(2, 2);
        await host.RenderAsync();
        int steps = host.History.UndoCount;
        TextPresenter presenter = host.View.textInput.GetVisualDescendants().OfType<TextPresenter>().Single();
        presenter.PreeditText = "たび";
        await host.RenderAsync();
        Assert.Multiple(() =>
        {
            Assert.That(text.Text.Value, Is.EqualTo("夏のたび"));
            Assert.That((Shown(host).ComposedStart, Shown(host).ComposedEnd, Shown(host).Caret), Is.EqualTo((2, 4, 4)));
        });
        await host.CaptureAsync("text-composition");

        presenter.PreeditText = null;
        await host.TypeAsync("旅");
        Assert.That((text.Text.Value, Edit(host)!.Content.Text), Is.EqualTo(("夏の旅", "夏の旅")));

        // One that is given up leaves nothing.
        presenter.PreeditText = "x";
        host.View.EndTextEdit();
        Assert.That((text.Text.Value, host.History.UndoCount), Is.EqualTo(("夏の旅", steps + 1)));
    }

    [AvaloniaTest]
    public async Task A_text_in_a_group_is_edited_where_it_is()
    {
        TextBlock text = PreviewEditingHost.Text(size: 160);
        using PreviewEditingHost host = await OpenAsync(text);
        await host.PressAsync(PreviewEditingHost.Middle);
        await host.PressAsync(new Point(240, 610), RawInputModifiers.Shift);
        await host.PressBarAsync(PreviewAction.Group);
        await host.RenderAsync();
        Element group = host.Selection.SelectedElements.Single();
        var transform = (TransformGroup)group.Objects.OfType<Drawable>().Single().Transform.Value!;
        transform.Children.Add(new TranslateTransform(100, -50));
        await host.RenderAsync();

        await host.PressAsync(PreviewEditingHost.Middle + new Vector(100, -50), twice: true);
        Assert.That(Edit(host)?.Target, Is.SameAs(text));
        Assert.That(host.Selection.SelectedElements.Single(), Is.SameAs(host.Elements[1]));
        Edit(host)!.Select(5, 5);
        await host.TypeAsync("!");
        await host.CaptureAsync("text-in-group");
        Assert.That(text.Text.Value, Is.EqualTo("AVIVA!"));
        Assert.That(CaretOf(host, 0).Y, Is.EqualTo(310).Within(45), "The caret is where the group has the text.");
    }

    [AvaloniaTest]
    public async Task A_new_text_has_letters_that_what_is_typed_takes_the_place_of()
    {
        TestGpu.RequireAnyDevice();
        using PreviewEditingHost host = await PreviewEditingHost.OpenAsync();
        host.Selection.Select(null);
        await host.RenderAsync();
        await host.Editor.FindToolTab<ElementPropertyTabViewModel>()!.ScenePanel.Value!.AddTextAsync();
        await host.RenderAsync();
        var text = (TextBlock)host.Editor.Scene.Children.Single().Objects.Single();
        Assert.Multiple(() =>
        {
            Assert.That(text.Text.Value, Is.EqualTo(GraphicsStrings.TextBlock));
            Assert.That(Edit(host)?.Target, Is.SameAs(text));
            Assert.That(Edit(host)?.SelectionLength, Is.EqualTo(GraphicsStrings.TextBlock.Length));
            Assert.That(host.View.textInput.IsFocused, Is.True);
        });
        await host.CaptureAsync("text-new");

        await host.TypeAsync("Hi");
        await host.PressKeyAsync(Key.Escape);
        Assert.That(text.Text.Value, Is.EqualTo("Hi"));
        host.History.Undo();
        host.History.Undo();
        Assert.That(host.Editor.Scene.Children, Is.Empty, "adding it and editing it are a step each");
    }

    [AvaloniaTest]
    public async Task A_text_that_cannot_be_edited_says_why()
    {
        TextBlock text = PreviewEditingHost.Text(size: 160);
        using PreviewEditingHost host = await OpenAsync(text);
        host.Elements[1].IsLocked.Value = true;
        await host.PressAsync(PreviewEditingHost.Middle);
        await host.PressAsync(PreviewEditingHost.Middle, twice: true);
        Assert.That(Edit(host), Is.Null);

        host.Elements[1].IsLocked.Value = false;
        text.Text.Expression = new StringExpression<string?>("\"3\"");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        host.View.BeginTextEdit(host.Player, host.Elements[1], text);
        Assert.That(Edit(host), Is.Null);
        Assert.That(notifications.All.Single().Message, Is.EqualTo(MessageStrings.TextGivenByExpression));
    }

    [AvaloniaTest]
    public async Task A_text_that_is_left_empty_gets_its_letters_back_and_an_empty_one_has_a_caret()
    {
        TextBlock text = PreviewEditingHost.Text(size: 160);
        using PreviewEditingHost host = await OpenAsync(text);
        host.View.BeginTextEdit(host.Player, host.Elements[1], text);
        int steps = host.History.UndoCount;
        await host.PressKeyAsync(Key.Back);
        Assert.That(text.Text.Value, Is.Empty);
        Assert.That(Shown(host).Map.Length, Is.Zero);
        Point caret = CaretOf(host, 0);
        Assert.That((caret.X, caret.Y), Is.EqualTo((640, 360)).Within(3), "in the middle, where the letters will be");
        await host.CaptureAsync("text-empty");

        await host.PressKeyAsync(Key.Escape);
        Assert.That((text.Text.Value, host.History.UndoCount), Is.EqualTo(("AVIVA", steps)));

        // What an agent writes at that moment is not taken back.
        host.View.BeginTextEdit(host.Player, host.Elements[1], text);
        await host.PressKeyAsync(Key.Back);
        text.Text.Value = "other";
        await host.RenderAsync();
        Assert.That((Edit(host), text.Text.Value), Is.EqualTo(((object?)null, "other")));
    }

    // #6399: the preview shows the first frame of the text while the playhead is right before that.
    [AvaloniaTest]
    public async Task A_text_that_shows_before_its_element_begins_can_be_edited()
    {
        TextBlock text = PreviewEditingHost.Text(size: 160);
        using PreviewEditingHost host = await OpenAsync(text);
        MediaTime frame = MediaTime.FromFrames(1, host.Editor.Scene.FrameRate.Value);
        host.Elements[1].Start.Value = frame;
        host.History.Commit("Setup");
        host.Editor.GetRequiredService<IEditorClock>().Seek(new MediaTime(frame.Flicks * 7 / 10));
        await host.RenderAsync();

        host.View.BeginTextEdit(host.Player, host.Elements[1], text);
        await host.RenderAsync();
        int steps = host.History.UndoCount;
        await host.TypeAsync("new");
        host.View.framePanel.Focus();
        HeadlessTestHelpers.Render(2);

        Assert.That((Edit(host), text.Text.Value, host.History.UndoCount), Is.EqualTo(((TextEditViewModel?)null, "new", steps + 1)));
    }

    [AvaloniaTest]
    public async Task The_editing_ends_when_something_else_takes_the_focus_or_the_text_or_the_time()
    {
        TextBlock text = PreviewEditingHost.Text(size: 160);
        using PreviewEditingHost host = await OpenAsync(text);
        foreach (Action act in (Action[])
                 [
                     () => host.View.framePanel.Focus(),
                     () => host.Editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(5)),
                     () => text.Text.Value = "other",
                     () => host.Player.SelectPreviewTool(PreviewTool.Hand),
                     () => host.Selection.SelectOnly([host.Elements[0]]),
                 ])
        {
            host.Player.SelectPreviewTool(PreviewTool.Move);
            host.Editor.GetRequiredService<IEditorClock>().Seek(MediaTime.Zero);
            await host.RenderAsync();
            host.View.BeginTextEdit(host.Player, host.Elements[1], text);
            await host.RenderAsync();
            Assert.That(Edit(host), Is.Not.Null);
            act();
            HeadlessTestHelpers.Render(2);
            Assert.That(Edit(host), Is.Null);
        }

        Assert.That(text.Text.Value, Is.EqualTo("other"));
    }

    private static async Task<SKBitmap> DrawAsync(PreviewEditingHost host)
    {
        using Beutl.Media.Bitmap frame = await host.Player.DrawFrameAtFullScale();
        string path = Path.Combine(TestShell.NewWorkspace("pictures"), $"{Guid.NewGuid():N}.png");
        frame.Save(path, EncodedImageFormat.Png);
        return SKBitmap.Decode(path);
    }
}

file static class Extensions
{
    // The overlay has no viewport of its own while the handles are hidden.
    public static double FrameScaleOf(this TransformHandlesOverlay _, PreviewEditingHost host)
        => host.View.image.Bounds.Width / PreviewEditingHost.FrameWidth;
}
