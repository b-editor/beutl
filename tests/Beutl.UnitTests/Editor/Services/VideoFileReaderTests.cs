using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.UnitTests.Engine.Graphics.Rendering;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class VideoFileReaderTests
{
    private DecoderRegistry _decoders = null!;
    private CutTestDecoderInfo _decoder = null!;

    [SetUp]
    public void SetUp()
    {
        _decoders = TestMediaHelper.CreateRegistry();
        _decoder = new CutTestDecoderInfo();
        _decoders.Register(_decoder);
    }

    [TearDown]
    public void TearDown() => _decoders.Unregister(_decoder);

    [Test]
    public void Open_WithADeclaredLengthPastTheLastFrame_CountsOnlyReadableFrames()
    {
        _decoder.ReaderFactory = () => new CutTestReader(frameCount: 150, readableFrames: 90);
        string path = WriteVideoFile();

        using VideoFileReader reader = VideoFileReader.Open(path, _decoders, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(reader.FrameCount, Is.EqualTo(90));
            Assert.That(reader.Duration, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(reader.FrameRate, Is.EqualTo(new Rational(30, 1)));
            Assert.That(reader.FrameSize, Is.EqualTo(new PixelSize(16, 9)));
        });
    }

    [Test]
    public void GetFrameIndex_SelectsTheNearestFrameAndClampsToTheFile()
    {
        _decoder.ReaderFactory = () => new CutTestReader(frameCount: 90);
        string path = WriteVideoFile();
        using VideoFileReader reader = VideoFileReader.Open(path, _decoders, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(reader.GetFrameIndex(MediaTime.Zero), Is.EqualTo(0));
            Assert.That(reader.GetFrameIndex(MediaTime.FromSeconds(1.02)), Is.EqualTo(31));
            Assert.That(reader.GetFrameIndex(MediaTime.FromFrames(89, reader.FrameRate)), Is.EqualTo(89));
            Assert.That(reader.GetFrameIndex(MediaTime.FromSeconds(100)), Is.EqualTo(89));
        });
    }

    [Test]
    public void Open_WithAnUnreadableFirstFrame_ThrowsInvalidDataException()
    {
        _decoder.ReaderFactory = () => new CutTestReader(frameCount: 90, failAtFrame: 0);
        string path = WriteVideoFile();

        Assert.Throws<InvalidDataException>(() => VideoFileReader.Open(path, _decoders, CancellationToken.None));
    }

    private string WriteVideoFile()
    {
        string directory = Path.Combine(Path.GetTempPath(), "beutl-video-file-reader-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "video.testcuts");
        File.WriteAllBytes(path, []);
        return path;
    }
}
