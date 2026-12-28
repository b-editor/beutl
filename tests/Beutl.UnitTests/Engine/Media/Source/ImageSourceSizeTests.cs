using Beutl.Composition;
using Beutl.Media;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Media.Source;

// The size that is read without decoding an image is the one that the image has when it is opened.
[TestFixture]
public class ImageSourceSizeTests
{
    private DirectoryInfo _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Directory.CreateTempSubdirectory("beutl-image-size-");

    [TearDown]
    public void TearDown() => _folder.Delete(recursive: true);

    [TestCase(SKEncodedImageFormat.Png)]
    [TestCase(SKEncodedImageFormat.Jpeg)]
    [TestCase(SKEncodedImageFormat.Webp)]
    public void OfAnImage(SKEncodedImageFormat format) => AssertSize("picture." + format, Encode(format), new PixelSize(40, 20));

    // Phones store a picture as the sensor has it and say how it is to be turned.
    [Test]
    public void OfAPhotoThatIsMarkedAsTurned()
    {
        byte[] photo = Encode(SKEncodedImageFormat.Jpeg);
        byte[] turnedRight =
        [
            0xFF, 0xE1, 0, 34, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0, (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0,
            1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0,
        ];

        AssertSize("photo.jpg", [.. photo[..2], .. turnedRight, .. photo[2..]], expected: null);
    }

    [Test]
    public void OfADrawing()
        => AssertSize("drawing.svg", """<svg xmlns="http://www.w3.org/2000/svg" width="20" height="10"/>"""u8.ToArray(), new PixelSize(20, 10));

    [Test]
    public void IsUnknown_WhenTheFileIsMissingOrBroken()
    {
        string broken = Path.Combine(_folder.FullName, "broken.png");
        File.WriteAllText(broken, "This is no picture.");

        Assert.Multiple(() =>
        {
            Assert.That(ImageSource.Open(broken).ReadSize(), Is.Null);
            Assert.That(ImageSource.Open(Path.Combine(_folder.FullName, "missing.png")).ReadSize(), Is.Null);
            Assert.That(new ImageSource().ReadSize(), Is.Null);
        });
    }

    private void AssertSize(string name, byte[] content, PixelSize? expected)
    {
        string path = Path.Combine(_folder.FullName, name);
        File.WriteAllBytes(path, content);
        ImageSource source = ImageSource.Open(path);
        using ImageSource.Resource opened = source.ToResource(new CompositionContext(MediaTime.Zero));

        Assert.Multiple(() =>
        {
            Assert.That(opened.IsOffline, Is.False);
            Assert.That(source.ReadSize(), Is.EqualTo(opened.FrameSize));
            if (expected is { } size) Assert.That(opened.FrameSize, Is.EqualTo(size));
        });
    }

    private static byte[] Encode(SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(40, 20);
        using SKData data = bitmap.Encode(format, 90);
        return data.ToArray();
    }
}
