using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using SkiaSharp;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// The switch for how the frame sizes a picture.
public sealed partial class ElementPanelTests
{
    [AvaloniaTest]
    public async Task A_picture_has_its_fit_before_its_position_and_in_the_list_of_all_properties()
    {
        foreach (Func<EngineObject> create in (Func<EngineObject>[])[() => new SourceImage(), () => new SourceVideo(), () => new SceneDrawable()])
        {
            using Panel_ panel = await Panel_.OpenAsync(create);
            Assert.That(panel.Placement.Fields, Has.Count.EqualTo(4));
            Assert.That(panel.Placement.Fields[0], Is.InstanceOf<FrameFitEditorViewModel>());

            IPropertyEditorContext? revealed = null;
            using IDisposable subscription = panel.Tab.RevealRequested.Subscribe(request => revealed = request.Property);
            Assert.That(panel.Tab.Reveal(panel.Object, nameof(Drawable.Transform)), Is.True);
            Assert.That(revealed, Is.SameAs(panel.Placement.Fields[1]), "The fit is no part of the transform.");

            panel.Tab.ShowsAllProperties.Value = true;
            HeadlessTestHelpers.Render(4);
            FrameFitEditor inList = panel.View.GetVisualDescendants().OfType<FrameFitEditor>()
                .Single(editor => editor.FindAncestorOfType<PlacementSection>() is null);
            Assert.That(Taken(inList), Is.EqualTo(FrameFit.None));
        }
    }

    [AvaloniaTest]
    public async Task A_fit_puts_the_picture_back_in_its_place_as_one_step()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new SourceImage());
        var image = (SourceImage)panel.Object;
        TranslateTransform place = panel.Transforms.OfType<TranslateTransform>().Single();
        ScaleTransform scale = panel.Transforms.OfType<ScaleTransform>().Single();
        place.X.Value = 30;
        place.Y.Value = -20;
        scale.Scale.Value = 80;
        panel.History.Commit("test setup");

        Choose(panel, FrameFit.Fill);
        Assert.Multiple(() =>
        {
            Assert.That((image.FrameFit.Value, place.X.Value, place.Y.Value, scale.Scale.Value), Is.EqualTo((FrameFit.Fill, 0f, 0f, 80f)));
            Assert.That(Taken(panel.Field(image.FrameFit)), Is.EqualTo(FrameFit.Fill));
            Assert.That(panel.History.HasPendingOperations, Is.False);
        });

        panel.History.Undo();
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That((image.FrameFit.Value, place.X.Value, place.Y.Value), Is.EqualTo((FrameFit.None, 30f, -20f)));
            Assert.That(Taken(panel.Field(image.FrameFit)), Is.EqualTo(FrameFit.None));
        });
    }

    [AvaloniaTest]
    public async Task A_second_click_on_a_fit_puts_a_moved_picture_back_and_is_no_step_otherwise()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new SourceImage { FrameFit = { Value = FrameFit.Fit } });
        TranslateTransform place = panel.Transforms.OfType<TranslateTransform>().Single();
        place.X.Value = 50;
        panel.History.Commit("test setup");

        Choose(panel, FrameFit.Fit);
        Assert.That(place.X.Value, Is.Zero);

        Choose(panel, FrameFit.Fit);
        panel.History.Undo();
        Assert.That(place.X.Value, Is.EqualTo(50), "The click that changed nothing left no step.");
    }

    [AvaloniaTest]
    public async Task A_position_that_moves_stays_as_it_is()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new SourceImage());
        TranslateTransform place = panel.Transforms.OfType<TranslateTransform>().Single();
        KeyFrameAnimation<float> movement = Animate(place.X, (0, 10), (1, 60));
        place.Y.Value = 5;
        panel.History.Commit("test setup");

        Choose(panel, FrameFit.Fit);
        Assert.Multiple(() =>
        {
            Assert.That(Values(movement), Is.EqualTo(new[] { 10f, 60f }));
            Assert.That(place.Y.Value, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task Several_pictures_with_different_fits_show_none_until_one_is_chosen_for_all()
    {
        using Panel_ panel = await Panel_.OpenAsync(
            () => new SourceImage { FrameFit = { Value = FrameFit.Fit } },
            () => new SourceImage { FrameFit = { Value = FrameFit.Fill } });
        SourceImage[] images = [.. panel.Elements.Select(element => (SourceImage)element.Objects[0])];
        TranslateTransform[] places =
            [.. images.Select(image => ((TransformGroup)image.Transform.Value!).Children.OfType<TranslateTransform>().Single())];
        places[1].X.Value = 40;
        panel.History.Commit("test setup");
        IProperty<FrameFit> fit = ((SourceImage)panel.Object).FrameFit;
        Assert.That(Taken(panel.Field(fit)), Is.Null);

        // The one that the first of them has.
        Choose(panel, FrameFit.Fit);
        Assert.Multiple(() =>
        {
            Assert.That(images.Select(image => image.FrameFit.Value), Is.All.EqualTo(FrameFit.Fit));
            Assert.That(places[1].X.Value, Is.Zero);
            Assert.That(Taken(panel.Field(fit)), Is.EqualTo(FrameFit.Fit));
        });

        panel.History.Undo();
        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(images.Select(image => image.FrameFit.Value), Is.EqualTo(new[] { FrameFit.Fit, FrameFit.Fill }));
            Assert.That(places[1].X.Value, Is.EqualTo(40));
        });
    }

    [AvaloniaTest]
    public async Task The_first_file_of_a_picture_fits_the_frame_and_a_later_one_leaves_the_fit()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("beutl-panel-");
        try
        {
            string large = Picture(folder, "large.png", 4000, 100);
            using Panel_ panel = await Panel_.OpenAsync(() => new SourceImage());
            var image = (SourceImage)panel.Object;

            PickFile(panel, image.Source, large);
            Assert.That((image.FrameFit.Value, image.Source.Value?.Uri.LocalPath), Is.EqualTo((FrameFit.Fit, large)));

            panel.History.Undo();
            Assert.That((image.FrameFit.Value, image.Source.Value), Is.EqualTo((FrameFit.None, (ImageSource?)null)), "Both are one step.");

            PickFile(panel, image.Source, Picture(folder, "small.png", 20, 20));
            PickFile(panel, image.Source, large);
            Assert.That((image.FrameFit.Value, image.Source.Value?.Uri.LocalPath), Is.EqualTo((FrameFit.None, large)));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task Of_several_pictures_only_those_without_a_file_get_the_fit_of_a_first_one()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("beutl-panel-");
        try
        {
            string small = Picture(folder, "small.png", 20, 20);
            string large = Picture(folder, "large.png", 4000, 100);
            using Panel_ panel = await Panel_.OpenAsync(
                () => new SourceImage(),
                () => new SourceImage { Source = { Value = Read<ImageSource>(small) } });

            PickFile(panel, ((SourceImage)panel.Object).Source, large);
            SourceImage[] images = [.. panel.Elements.Select(element => (SourceImage)element.Objects[0])];
            Assert.Multiple(() =>
            {
                Assert.That(images.Select(image => image.Source.Value?.Uri.LocalPath), Is.All.EqualTo(large));
                Assert.That(images.Select(image => image.FrameFit.Value), Is.EqualTo(new[] { FrameFit.Fit, FrameFit.None }));
            });
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task The_first_file_of_a_video_fits_the_frame()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("beutl-panel-");
        try
        {
            string path = Path.Combine(folder.FullName, "clip.mp4");
            File.WriteAllText(path, "This is no video.");
            using Panel_ panel = await Panel_.OpenAsync(() => new SourceVideo());
            var video = (SourceVideo)panel.Object;

            PickFile(panel, video.Source, path);
            Assert.That((video.FrameFit.Value, video.Source.Value?.Uri.LocalPath), Is.EqualTo((FrameFit.Fit, path)));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task The_words_of_the_fit_are_whole_in_a_narrow_panel_too()
    {
        using Panel_ panel = await Panel_.OpenAsync(() => new SourceImage());
        PropertyEditor field = panel.Field(((SourceImage)panel.Object).FrameFit);
        Assert.That(field.Bounds.Height, Is.EqualTo(32), "The name is beside the words.");

        TabStripItem[] words = Choices(field);
        double needed = words.Sum(word => word.DesiredSize.Width);
        panel.Window.Width -= field.Bounds.Width - (needed + 6);
        HeadlessTestHelpers.Render(4);
        var box = field.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "FieldBorder");
        var name = field.GetVisualDescendants().OfType<TextBlock>().First(text => text.Name == "PART_HeaderTextBlock");
        Assert.Multiple(() =>
        {
            Assert.That(field.Bounds.Width, Is.EqualTo(needed + 6).Within(1));
            Assert.That(field.Bounds.Height, Is.EqualTo(60), "The words are below the name, in the same box.");
            Assert.That(name.Bounds.Bottom, Is.LessThanOrEqualTo(words[0].TranslatePoint(default, field)!.Value.Y));
            Assert.That(words.Select(word => word.Bounds.Width), Is.All.GreaterThan(0));
            Assert.That(words.Where(word => word.Presenter!.Child!.DesiredSize.Width > word.Presenter.Child.Bounds.Width + 0.5), Is.Empty);
            Assert.That(words[0].TranslatePoint(default, box)!.Value.X, Is.EqualTo(1).Within(1), "They share the width of the box.");
            Assert.That(words[^1].TranslatePoint(new Point(words[^1].Bounds.Width, 0), box)!.Value.X, Is.EqualTo(box.Bounds.Width - 1).Within(1));
        });
    }

    private static string Picture(DirectoryInfo folder, string name, int width, int height)
    {
        string path = Path.Combine(folder.FullName, name);
        using var bitmap = new SKBitmap(width, height);
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private static void PickFile(Panel_ panel, IProperty source, string path)
    {
        PropertyEditor field = panel.Field(source);
        field.RaiseEvent(new PropertyEditorValueChangedEventArgs<FileInfo?>(new FileInfo(path), null, PropertyEditor.ValueConfirmedEvent));
        HeadlessTestHelpers.Render(2);
    }

    private static void Choose(Panel_ panel, FrameFit fit)
    {
        IProperty<FrameFit> property = panel.Object.GetDisplayProperties().OfType<IProperty<FrameFit>>().Single();
        HeadlessTestHelpers.Click(Choices(panel.Field(property)).Single(choice => Equals(choice.Tag, fit)));
        HeadlessTestHelpers.Render(2);
    }

    private static FrameFit? Taken(PropertyEditor field)
        => (field.GetVisualDescendants().OfType<TabStrip>().Single().SelectedItem as TabStripItem)?.Tag as FrameFit?;

    private static TabStripItem[] Choices(PropertyEditor field) => [.. field.GetVisualDescendants().OfType<TabStripItem>()];
}
