using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Language;
using Beutl.Media;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Export;
using Beutl.Views;
using Beutl.Views.Export;

namespace Beutl.HeadlessUITests;

// The export panel (#6191) with the mouse and the keys, in the main window.
[TestFixture, NonParallelizable]
[SetUICulture("en-US")]
public sealed class ExportPanelViewTests
{
    [AvaloniaTest]
    public async Task The_button_opens_the_panel_and_Escape_goes_back_from_the_details_and_closes_it()
    {
        using Setup setup = await Setup.StartAsync("view-open");
        Assert.That((setup.Panel.IsOpen.Value, setup.View.IsVisible), Is.EqualTo((false, false)));

        setup.Click(setup.Button);
        await HeadlessTestHelpers.WaitUntilAsync(() => setup.View.IsVisible);
        await setup.RenderAsync();
        Rect button = setup.BoundsOf(setup.Button), view = setup.BoundsOf(setup.View);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Panel.IsOpen.Value, Is.True);
            Assert.That(view.Y, Is.GreaterThanOrEqualTo(button.Bottom), "It hangs under the title bar.");
            Assert.That(view.Right, Is.LessThan(setup.Window.Width));
        }

        setup.Click(setup.FindButton(ExportStrings.Details));
        Assert.That(setup.Panel.Page.Value, Is.EqualTo(ExportPage.Details));
        // The key goes to what has the focus.
        setup.View.GetVisualDescendants().OfType<TextBox>().First(box => box.IsEffectivelyVisible).Focus();
        setup.Press(PhysicalKey.Escape);
        Assert.That((setup.Panel.Page.Value, setup.Panel.IsOpen.Value), Is.EqualTo((ExportPage.Export, true)));

        setup.Window.Focus();
        setup.Press(PhysicalKey.Escape);
        Assert.That(setup.Panel.IsOpen.Value, Is.False);
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return !setup.View.IsVisible;
        }, message: "The panel did not go.");
    }

    [AvaloniaTest]
    public async Task The_close_button_is_as_far_from_the_side_as_from_the_top_and_the_summary_starts_with_the_names()
    {
        using Setup setup = await Setup.StartAsync("view-lines");
        await setup.OpenAsync();

        Rect view = setup.BoundsOf(setup.View);
        Rect close = setup.BoundsOf(setup.View.GetVisualDescendants().OfType<Button>().Single(button => AutomationProperties.GetName(button) == ExportStrings.Close));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.Right - close.Right, Is.EqualTo(close.Top - view.Top).Within(0.5));
            Assert.That(StartOf(setup.Panel.Summary.Value), Is.EqualTo(StartOf(ExportStrings.Folder)).Within(0.5));
        }

        double StartOf(string text)
            => setup.BoundsOf(setup.View.GetVisualDescendants().OfType<TextBlock>().First(block => block.IsEffectivelyVisible && block.Text == text)).X;
    }

    [AvaloniaTest]
    public async Task The_ends_of_the_bar_are_dragged()
    {
        using Setup setup = await Setup.StartAsync("view-drag");
        await setup.OpenAsync();
        ExportRangeBar bar = setup.View.GetVisualDescendants().OfType<ExportRangeBar>().Single();
        double track = bar.Bounds.Width - 20;

        setup.Drag(bar, new Point(5, 15), new Point(5 + (track * 0.2), 15), () => Assert.That(setup.Panel.IsEndDragged.Value, Is.False));
        setup.Drag(bar, new Point(bar.Bounds.Width - 5, 15), new Point(bar.Bounds.Width - 5 - (track * 0.3), 15),
            () => Assert.That(setup.Panel.IsEndDragged.Value, Is.True, "The picture shows the end meanwhile."));

        TimeRange range = setup.Panel.Draft.Value.Range.Value!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((setup.Panel.RangeStart.Value, setup.Panel.RangeEnd.Value, setup.Panel.IsEndDragged.Value), Is.EqualTo((0.2, 0.7, false)).Using(Close));
            Assert.That((range.Start.ToSeconds(), range.End.ToSeconds()), Is.EqualTo((2d, 7d)));
            Assert.That(setup.FindText(setup.Panel.RangeText.Value), Is.Not.Null);
        }

        // One end cannot go past the other.
        setup.Drag(bar, new Point(5 + (track * 0.2), 15), new Point(bar.Bounds.Width, 15));
        Assert.That(setup.Panel.RangeStart.Value, Is.LessThan(setup.Panel.RangeEnd.Value));
        setup.Click(setup.FindButton(ExportStrings.Reset));
        Assert.That(setup.Panel.HasRange.Value, Is.False);
    }

    [AvaloniaTest]
    public async Task Values_are_typed_into_the_fields()
    {
        using Setup setup = await Setup.StartAsync("view-type");
        await setup.OpenAsync();
        TextBox name = setup.View.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "fileName");
        setup.Type(name, "Trailer");
        setup.Click(CustomOf(ExportStrings.FrameSize));
        // The ending comes with leaving the field.
        Assert.That((name.Text, Path.GetFileName(setup.Panel.Draft.Value.DestinationFile.Value)), Is.EqualTo(("Trailer.mp4", "Trailer.mp4")));

        TextBox size = setup.View.GetVisualDescendants().OfType<TextBox>().Last(box => box.IsEffectivelyVisible);
        setup.Type(size, "1440x1080");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Harness.Video.DestinationSize.Value, Is.EqualTo(new Media.PixelSize(1440, 1080)));
            Assert.That(size.Text, Is.EqualTo("1440 × 1080"));
        }

        // The sign can be left out, and what is no loudness goes away again.
        setup.Click(CustomOf(ExportStrings.Loudness));
        TextBox loudness = setup.View.GetVisualDescendants().OfType<TextBox>().Last(box => box.IsEffectivelyVisible);
        setup.Type(loudness, "18");
        Assert.That((loudness.Text, setup.Panel.Draft.Value.Loudness.Value), Is.EqualTo(("-18", -18)));
        setup.Type(loudness, "loud");
        Assert.That((loudness.Text, setup.Panel.Draft.Value.Loudness.Value), Is.EqualTo(("-18", -18)));

        Button CustomOf(string row) => setup.View.GetVisualDescendants().OfType<Button>().Single(button => button.IsEffectivelyVisible
            && button.DataContext is ExportOptionViewModel option && option == setup.Panel.Choices.Single(choice => choice.Name == row).Options[^1]);
    }

    // Clicked, as a call of the method would not show which one the command is bound to.
    [AvaloniaTest]
    public async Task The_export_button_exports_what_the_panel_is_set_to()
    {
        using Setup setup = await Setup.StartAsync("view-export");
        await setup.OpenAsync();
        await setup.Harness.NameSoundAsync("song.mp3");
        await setup.RenderAsync();

        setup.Click(setup.FindButton(ExportStrings.Export, footer: true));
        await setup.Harness.WaitUntilIdleAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Harness.Encoder.Encoded.Select(encoded => encoded.File), Is.EqualTo(new[] { "song.mp3" }));
            Assert.That(setup.Panel.IsOpen.Value, Is.False);
        }
    }

    // The rest of the page scrolls, and exporting is always in sight.
    [AvaloniaTest]
    [TestCase(1300, 480)]
    [TestCase(460, 900)]
    public async Task The_panel_stays_within_a_small_window(double width, double height)
    {
        using Setup setup = await Setup.StartAsync("view-small", width, height);
        await setup.OpenAsync();

        Rect panel = setup.BoundsOf(setup.View), export = setup.BoundsOf(setup.FindButton(ExportStrings.Export, footer: true));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(panel.Bottom, Is.LessThanOrEqualTo(height));
            Assert.That(panel.X, Is.GreaterThanOrEqualTo(0));
            Assert.That(export.Bottom, Is.LessThanOrEqualTo(panel.Bottom));
        }
    }

    [AvaloniaTest]
    public async Task An_entry_has_the_actions_of_its_state_in_its_menu()
    {
        using Setup setup = await Setup.StartAsync("view-menu");
        await setup.OpenAsync();
        await setup.Harness.AddSoundAsync("a.mp3");
        await setup.RenderAsync();
        string[] added = setup.MenuOfEntry();
        setup.Panel.ExportAll();
        await setup.Harness.WaitUntilIdleAsync();
        await setup.RenderAsync();
        string[] done = setup.MenuOfEntry();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(added, Is.EqualTo(new[] { ExportStrings.Export, ExportStrings.EditSettings, ExportStrings.RemoveFromQueue }));
            Assert.That(done, Is.EqualTo(new[] { ExportStrings.ExportAgain, ExportStrings.EditSettings, ExportStrings.OpenFolder, ExportStrings.RemoveFromQueue }));
        }
    }

    // The codec first, and none that the encoder takes no notice of.
    [AvaloniaTest]
    [TestCase("en-US")]
    [TestCase("ja-JP")]
    public async Task The_details_name_the_settings_of_FFmpeg_in_the_language_of_the_user(string culture)
    {
        System.Globalization.CultureInfo before = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
        try
        {
            using Setup setup = await Setup.StartAsync("view-details");
            await setup.OpenAsync();
            setup.Panel.Draft.Value.SelectedEncoder.Value = setup.Panel.Draft.Value.Encoders.OfType<FFmpegControlledEncodingExtension>().Single();
            ((FFmpegVideoEncoderSettings)setup.Harness.Video).Options.Value.Add(new AdditionalOption("crf", "18"));
            setup.Panel.ShowDetails();
            await setup.RenderAsync();

            string[] names = setup.FieldNames();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(names.Take(3), Is.EqualTo(new[] { Strings.Codec, ExportStrings.FrameRate, ExportStrings.Color }));
                Assert.That(names, Does.Contain(Strings.SampleFormat).And.Contains(ExportStrings.SampleRate));
                Assert.That(names.Count(name => name == ExportStrings.Bitrate), Is.EqualTo(1), "The sound has one, and crf takes the place of the picture's.");
                Assert.That(names.Count(name => name.Length == 0), Is.EqualTo(2), "The lists of options have headings of their own.");
            }
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = before;
        }
    }

    [AvaloniaTest]
    public async Task Sound_has_no_supersampling()
    {
        using Setup setup = await Setup.StartAsync("view-sound");
        await setup.OpenAsync();
        setup.Panel.ShowDetails();
        await setup.RenderAsync();
        bool hasPicture = ShowsSupersampling();

        await setup.Harness.SelectAsync(ExportPurpose.Audio);
        await setup.RenderAsync();

        Assert.That((hasPicture, ShowsSupersampling()), Is.EqualTo((true, false)));

        bool ShowsSupersampling() => setup.View.GetVisualDescendants().OfType<ComboBox>()
            .Any(box => box.IsEffectivelyVisible && Equals(box.Tag, ExportStrings.Supersampling));
    }

    [AvaloniaTest]
    public async Task A_preset_is_named_where_its_menu_was()
    {
        using Setup setup = await Setup.StartAsync("view-preset");
        await setup.OpenAsync();
        setup.Panel.ShowDetails();
        await setup.RenderAsync();
        Button more = setup.View.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "more");
        try
        {
            setup.Click(more);
            await setup.RenderAsync();
            HeadlessTestHelpers.Click((MenuItem)((MenuFlyout)more.Flyout!).Items[0]!);
            await setup.RenderAsync();
            setup.Window.KeyTextInput("Broadcast");
            setup.Press(PhysicalKey.Enter);
            await setup.RenderAsync();

            Assert.That((setup.Panel.PresetName, setup.Panel.HasPresets.Value), Is.EqualTo(("Broadcast", true)));
        }
        finally
        {
            setup.Panel.DeletePreset();
        }
    }

    [AvaloniaTest]
    public async Task The_File_menu_opens_and_closes_the_panel_of_the_scene_that_shows()
    {
        using Setup setup = await Setup.StartAsync("view-command");
        MainMenuItem item = TestShell.MainViewModel.Commands.MenuItems.Single(menu => menu.Header == Strings.File).Items!
            .Single(entry => entry.Header == ExportStrings.Command);

        await MenuBarViewModel.ExecuteCommandAsync(item.Command!);
        bool opened = setup.Panel.IsOpen.Value;
        await MenuBarViewModel.ExecuteCommandAsync(item.Command!);

        Assert.That((opened, setup.Panel.IsOpen.Value), Is.EqualTo((true, false)));
    }

    private static readonly IEqualityComparer<(double, double, bool)> Close = EqualityComparer<(double, double, bool)>.Create(
        (a, b) => Math.Abs(a.Item1 - b.Item1) < 0.005 && Math.Abs(a.Item2 - b.Item2) < 0.005 && a.Item3 == b.Item3);

    private sealed class Setup(ExportPanelHarness harness, Window window) : IDisposable
    {
        public ExportPanelHarness Harness => harness;

        public ExportPanelViewModel Panel => harness.Panel;

        public Window Window => window;

        public ExportButton Button { get; } = window.GetVisualDescendants().OfType<ExportButton>().Single();

        public ExportPanelView View { get; } = window.GetVisualDescendants().OfType<ExportPanelView>().Single();

        public static async Task<Setup> StartAsync(string name, double width = 1300, double height = 900)
        {
            ExportPanelHarness harness = await ExportPanelHarness.OpenAsync(name);
            harness.Panel.Close();
            var window = new Window { Content = new MainView { DataContext = TestShell.MainViewModel }, Width = width, Height = height };
            window.Show();
            HeadlessTestHelpers.Render(2);
            return new Setup(harness, window);
        }

        public async Task OpenAsync()
        {
            Panel.Toggle();
            await RenderAsync();
        }

        // Until what moves has come to rest.
        public async Task RenderAsync()
        {
            await harness.SettleAsync();
            for (int i = 0; i < 12; i++)
            {
                HeadlessTestHelpers.Render();
                await Task.Delay(50);
            }

            HeadlessTestHelpers.Render();
        }

        public Rect BoundsOf(Visual visual) => new(visual.TranslatePoint(default, window)!.Value, visual.Bounds.Size);

        public void Click(Control control) => HeadlessTestHelpers.Click(control, move: true, ticks: 2);

        public void Press(PhysicalKey key)
        {
            window.KeyPressQwerty(key, RawInputModifiers.None);
            HeadlessTestHelpers.Render(2);
        }

        public void Type(TextBox box, string text)
        {
            Click(box);
            box.SelectAll();
            window.KeyTextInput(text);
            Press(PhysicalKey.Enter);
        }

        public void Drag(Visual visual, Point from, Point to, Action? meanwhile = null)
        {
            Point start = visual.TranslatePoint(from, window)!.Value, end = visual.TranslatePoint(to, window)!.Value;
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            for (int i = 1; i <= 4; i++) window.MouseMove(start + ((end - start) * i / 4), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render();
            meanwhile?.Invoke();
            window.MouseUp(end, MouseButton.Left);
            HeadlessTestHelpers.Render();
        }

        public TextBlock? FindText(string text)
            => View.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(block => block.IsEffectivelyVisible && block.Text == text);

        // footer is for one whose text stands elsewhere too.
        public Button FindButton(string text, bool footer = false)
            => View.GetVisualDescendants().OfType<Button>().Last(button => button.IsEffectivelyVisible
                && (!footer || button.Name == "exportButton")
                && (button.Content as string == text || button.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Text == text)));

        // What the menu of the only entry has to click.
        public string[] MenuOfEntry()
        {
            Border row = View.GetVisualDescendants().OfType<Border>().Single(border => border.IsEffectivelyVisible && border.ContextFlyout is not null);
            var menu = (MenuFlyout)row.ContextFlyout!;
            menu.ShowAt(row);
            HeadlessTestHelpers.Render(2);
            string[] items = [.. menu.Items.OfType<MenuItem>().Where(item => item.IsVisible).Select(item => (string)item.Header!)];
            menu.Hide();
            HeadlessTestHelpers.Render(2);
            return items;
        }

        // From top to bottom, as they show.
        public string[] FieldNames()
        {
            var page = View.GetVisualDescendants().OfType<StackPanel>().Single(panel => panel.Name == "detailsPage");
            return [.. page.GetVisualDescendants().OfType<ItemsControl>().Where(items => items.Classes.Contains("fields"))
                .SelectMany(items => items.GetRealizedContainers())
                .Where(container => container.IsEffectivelyVisible)
                .Select(NameOf)];
        }

        private static string NameOf(Control container) => ((ContentPresenterOf(container)?.Content ?? container.DataContext) as ExportFieldViewModel)?.Name is { Length: > 0 } name
            ? name
            : container.GetVisualDescendants().OfType<Beutl.Controls.PropertyEditors.PropertyEditor>().FirstOrDefault()?.Header ?? "";

        private static Avalonia.Controls.Presenters.ContentPresenter? ContentPresenterOf(Control container) => container as Avalonia.Controls.Presenters.ContentPresenter;

        public void Dispose()
        {
            ((MainView)window.Content!).DataContext = null;
            window.Close();
            harness.Dispose();
        }
    }
}
