using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.CaptionTemplates;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Captions;
using Beutl.Language;
using Beutl.Testing.Headless;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class CaptionTemplatePickerTests
{
    private readonly List<ObjectTemplateItem> _saved = [];

    // Before a test too, as a test that fails is not cleaned up after.
    [SetUp]
    [TearDown]
    public void ForgetPinsAndTemplates()
    {
        Preferences.Default.Set(CaptionTemplatePickerViewModel.PinnedItemsKey, "[]");
        Preferences.Default.Set(SelectLibraryItemDialogViewModel.ShowTilesKey, true);
        _saved.ForEach(static item => File.Delete(item.FilePath!));
        _saved.Clear();
        TestShell.Templates.RefreshFromFileSystem();
    }

    [AvaloniaTest]
    public async Task TheFirstTemplate_ComesBeforeThePinnedOnes_AndIsWhatEnterTakes()
    {
        IReadOnlyList<CaptionTemplate> templates = await SaveAsync("Blue subtitle", "Red subtitle", "Title");
        CaptionTemplate red = templates.Single(static item => item.Descriptor.Name == "Red subtitle");
        using (CaptionTemplatePickerViewModel picker = Create(templates, red))
        {
            Assert.That(Names(picker), Is.EqualTo(new[] { "Red subtitle", Strings.Subtitle_DefaultTemplate, "Blue subtitle", "Title" }));
            Assert.That(picker.SelectedItem.Value?.UserData, Is.SameAs(red));

            picker.Pin(picker.Items.Single(static item => item.DisplayName == "Title"));
            Assert.That(Names(picker), Is.EqualTo(new[] { "Red subtitle", "Title", Strings.Subtitle_DefaultTemplate, "Blue subtitle" }));
            Assert.That(picker.SelectedItem.Value?.UserData, Is.SameAs(red));
        }

        using CaptionTemplatePickerViewModel next = Create(templates, templates[0]);
        Assert.That(Names(next), Is.EqualTo(new[] { Strings.Subtitle_DefaultTemplate, "Title", "Blue subtitle", "Red subtitle" }));

        next.SearchText.Value = "subtitle bl";
        Assert.That(Names(next), Is.EqualTo(new[] { "Blue subtitle" }));
    }

    [AvaloniaTest]
    public async Task EveryTemplate_HasAPicture_AlsoOneThatNoneWasSavedWith_UntilThePickerCloses()
    {
        IReadOnlyList<CaptionTemplate> templates = await SaveAsync("Title");
        Assert.That(templates.Select(static item => item.Preview != null), Is.EqualTo(new[] { false, true }));
        using CaptionTemplatePickerViewModel picker = Create(templates, templates[0]);

        IAnimatedThumbnailSource[] pictures = [.. picker.Items.Select(static item => item.Thumbnail!)];
        foreach (IAnimatedThumbnailSource picture in pictures)
            picture.RequestStill().Dispose();
        await HeadlessTestHelpers.WaitUntilAsync(() => pictures.All(static picture => picture.Still != null));

        Assert.That(pictures.Select(static picture => picture.Still!.Size), Is.All.EqualTo(new Size(320, 180)));

        Bitmap[] bitmaps = [.. pictures.Select(static picture => (DrawingGroup)((DrawingImage)picture.Still!).Drawing!)
            .Select(static drawing => (Bitmap)drawing.Children.OfType<ImageDrawing>().Single().ImageSource!)];
        picker.Dispose();
        Assert.That(pictures.Select(static picture => picture.Still), Is.All.Null);
        foreach (Bitmap bitmap in bitmaps)
            Assert.That(() => bitmap.PixelSize, Throws.InstanceOf<ObjectDisposedException>());
    }

    [AvaloniaTest]
    public async Task APicker_BelowAButton_TakesATemplate_AndClosesWithAClickElsewhere()
    {
        IReadOnlyList<CaptionTemplate> templates = await SaveAsync("Blue subtitle", "Red subtitle");
        var button = new Button { Content = "Choose" };
        var window = new Window { Width = 700, Height = 640, Content = new Panel { Children = { button } } };
        button.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        button.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
        window.Show();
        HeadlessTestHelpers.Render(3);
        try
        {
            var chooser = new CaptionTemplateChooser();
            Task<CaptionTemplate?> choice = chooser.ChooseBelowAsync(button, templates, current: null);
            await ShownAsync(window);
            window.MouseDown(new Point(20, 600), MouseButton.Left);
            window.MouseUp(new Point(20, 600), MouseButton.Left);
            Assert.That(await choice.WaitAsync(TestLimits.Hang), Is.Null);

            choice = chooser.ChooseBelowAsync(button, templates, current: null);
            await ShownAsync(window);
            window.KeyTextInput("red");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.That((await choice.WaitAsync(TestLimits.Hang))?.Descriptor.Name, Is.EqualTo("Red subtitle"));

            // The one that was taken last is first now, unless there is a current one.
            choice = chooser.ChooseBelowAsync(button, templates, current: null);
            await ShownAsync(window);
            HeadlessCapture.SaveIfRequested(window, nameof(CaptionTemplatePickerTests), "picker");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.That((await choice.WaitAsync(TestLimits.Hang))?.Descriptor.Name, Is.EqualTo("Red subtitle"));

            choice = chooser.ChooseBelowAsync(button, templates, templates[1].Descriptor.Id.Value);
            await ShownAsync(window);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.That(await choice.WaitAsync(TestLimits.Hang), Is.SameAs(templates[1]));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The window is 640 high, and the picker 470 where there is room for it.
    [AvaloniaTest]
    [TestCase(100, true)]
    [TestCase(400, true)]
    [TestCase(600, false)]
    public async Task APicker_AtThePointer_HasTheFirstTemplateThere_WhileThereIsRoomBelow(double y, bool isBelow)
    {
        IReadOnlyList<CaptionTemplate> templates = await SaveAsync("Blue subtitle", "Red subtitle");
        var panel = new Panel { Background = Brushes.Black };
        var window = new Window { Width = 700, Height = 640, Content = panel };
        window.Show();
        HeadlessTestHelpers.Render(3);
        try
        {
            var pointer = new Point(300, y);
            window.MouseMove(pointer);
            Task<CaptionTemplate?> choice = new CaptionTemplateChooser().ChooseAsync(panel, templates);
            LibraryItemPickerFlyoutPresenter picker = await ShownAsync(window);
            Rect bounds = BoundsOf(picker);
            Rect first = BoundsOf(picker.GetVisualDescendants().OfType<ListBoxItem>().First());

            Assert.That(new Rect(window.ClientSize).Contains(bounds), Is.True, $"{bounds}");
            Assert.That(first.Contains(pointer), Is.EqualTo(isBelow), $"{first}");
            if (!isBelow) Assert.That(bounds.Bottom, Is.EqualTo(y).Within(1));

            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.That(await choice.WaitAsync(TestLimits.Hang), Is.SameAs(templates[0]));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        Rect BoundsOf(Visual visual) => new(visual.TranslatePoint(default, window)!.Value, visual.Bounds.Size);
    }

    private static async Task<LibraryItemPickerFlyoutPresenter> ShownAsync(Window window)
    {
        await HeadlessTestHelpers.WaitUntilAsync(() => window.GetVisualDescendants().OfType<LibraryItemPickerFlyoutPresenter>().Any());
        HeadlessTestHelpers.Render(3);
        await HeadlessTestHelpers.WaitUntilAsync(() => window.FocusManager!.GetFocusedElement() is TextBox);
        return window.GetVisualDescendants().OfType<LibraryItemPickerFlyoutPresenter>().Single();
    }

    private static CaptionTemplatePickerViewModel Create(IReadOnlyList<CaptionTemplate> templates, CaptionTemplate first)
        => new(templates, first, TestShell.CreateRenderServices());

    private static string[] Names(CaptionTemplatePickerViewModel picker) => [.. picker.Items.Select(static item => item.DisplayName)];

    // The default template, and one saved under each name.
    private async Task<IReadOnlyList<CaptionTemplate>> SaveAsync(params string[] names)
    {
        foreach (string name in names)
            _saved.Add((await TestShell.Templates.AddFromInstanceAsync(new TextBlock { Text = { Value = name } }, name))!);
        return CaptionFileImport.GetTemplates(TestShell.Templates);
    }
}
