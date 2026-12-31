using Beutl.Composition;
using Beutl.Media;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Media.Source;

[TestFixture, NonParallelizable]
public class OfflineMediaPlaceholderTests
{
    // The mark is for a file that cannot be opened, and this one is only on its way.
    [Test]
    public void A_file_that_is_still_to_come_shows_nothing()
    {
        string file = Path.Combine(TestContext.CurrentContext.WorkDirectory, "still-to-come.png");
        Func<string, bool>? before = OfflineMediaPlaceholder.IsExpected;
        bool isExpected = true;
        OfflineMediaPlaceholder.IsExpected = path => isExpected && path == file;
        try
        {
            Assert.That(Show(file).Alpha, Is.Zero);
            Assert.That(Show(file + ".other").Alpha, Is.EqualTo(255));
            isExpected = false;
            Assert.That(Show(file).Alpha, Is.EqualTo(255));
        }
        finally
        {
            OfflineMediaPlaceholder.IsExpected = before;
        }
    }

    // The color in the middle of the picture.
    private static SKColor Show(string file)
    {
        using ImageSource.Resource resource = ImageSource.Open(file).ToResource(CompositionContext.Default);
        Assert.That(resource.IsOffline, Is.True);
        using Bitmap bitmap = resource.Bitmap!.Clone();
        return bitmap.SKBitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
    }
}
