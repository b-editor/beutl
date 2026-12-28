using Avalonia.Headless.NUnit;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

// An image that is added to the scene is fitted to the frame when it is larger, and keeps its size otherwise.
[TestFixture]
public class PictureFitOnImportTests
{
    [AvaloniaTest]
    [TestCase(800, 100, FrameFit.Fit)]
    [TestCase(100, 600, FrameFit.Fit)]
    [TestCase(640, 480, FrameFit.None)]
    [TestCase(64, 64, FrameFit.None)]
    public async Task An_image_is_fitted_only_when_it_is_larger_than_the_frame(int width, int height, FrameFit expected)
    {
        SourceImage image = await AddAsync("picture.png", Png(width, height), position: null);

        Assert.That(image.FrameFit.Value, Is.EqualTo(expected));
    }

    [AvaloniaTest]
    [TestCase(1000, FrameFit.Fit)]
    [TestCase(20, FrameFit.None)]
    public async Task A_drawing_is_fitted_like_an_image(int width, FrameFit expected)
    {
        SourceImage image = await AddAsync("drawing.svg",
            System.Text.Encoding.UTF8.GetBytes($"""<svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="10"/>"""), position: null);

        Assert.That(image.FrameFit.Value, Is.EqualTo(expected));
    }

    [AvaloniaTest]
    public async Task A_file_that_cannot_be_read_keeps_its_size()
    {
        SourceImage image = await AddAsync("broken.png", [1, 2, 3, 4], position: null);

        Assert.That(image.FrameFit.Value, Is.EqualTo(FrameFit.None));
    }

    // A picture that has the size of the frame would be cut where it was dropped beside its middle.
    [AvaloniaTest]
    [TestCase(800, 0, 0)]
    [TestCase(64, 30, -20)]
    public async Task A_fitted_image_is_in_the_middle_wherever_it_is_dropped(int width, float x, float y)
    {
        SourceImage image = await AddAsync("picture.png", Png(width, 64), new Point(30, -20));

        TranslateTransform place = ((TransformGroup)image.Transform.Value!).Children.OfType<TranslateTransform>().Single();
        Assert.That((place.X.Value, place.Y.Value), Is.EqualTo((x, y)));
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static async Task<SourceImage> AddAsync(string name, byte[] content, Point? position)
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("picture-fit", 640, 480);
        string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, name);
        File.WriteAllBytes(path, content);

        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        ElementAddResult result = await adder.AddAsync(
            [new ElementDescription(MediaTime.Zero, MediaTime.FromSeconds(1), 0, new ElementSource.File(path), Position: position)],
            CancellationToken.None);
        HeadlessTestHelpers.Settle();
        Assert.That(result.IsSuccess, Is.True, result.Failure?.ToString());
        return (SourceImage)result.Elements.Single().Objects.Single();
    }
}
