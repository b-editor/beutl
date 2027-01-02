using Beutl.FFmpegWorker.Decoding;
using Beutl.Media.Decoding;

namespace Beutl.FFmpegWorker.Tests;

[TestFixture]
public sealed class FFmpegReaderVideoEndTests
{
    [TestCase("deinterlace-tff.mp4", false)]
    [TestCase("deinterlace-offset-tff.mp4", false)]
    [TestCase("deinterlace-tff.mp4", true)]
    [TestCase("deinterlace-mixed.mkv", true)]
    [TestCase("edit-list-trim.mp4", false)]
    [TestCase("vfr-30-60-30.mp4", false)]
    [TestCase("vfr-screen.mp4", false)]
    [TestCase("late-video.mp4", false)]
    [TestCase("mf-unsupported.flv", false)]
    public void FindVideoEnd_MatchesTheEndOfSequentialReads(string name, bool deinterlace)
    {
        FFmpegTestHelpers.RequireFFmpeg();
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        var options = new MediaOptions(MediaMode.Video)
        {
            Deinterlace = deinterlace
                ? new VideoDeinterlaceOptions(DeinterlaceMode.On, DeinterlaceFieldOrder.Auto,
                    DeinterlaceMethod.Bwdif, DeinterlaceFrameRateMode.Field)
                : default,
        };

        int expected = 0;
        using (var sequential = new FFmpegReader(path, options, new FFmpegDecodingSettings()))
        {
            while (sequential.ReadVideo(expected, out var image))
            {
                image.Dispose();
                expected++;
            }
        }

        Assert.That(expected, Is.GreaterThan(0));

        using var reader = new FFmpegReader(path, options, new FFmpegDecodingSettings());
        Assert.That(reader.FindVideoEnd(expected - 1, expected + 1000, out bool pending), Is.EqualTo(expected));
        Assert.That(pending, Is.False);

        // A search that runs out of time goes on from where it paused.
        reader.VideoEndSearchBudget = TimeSpan.Zero;
        int from = 0;
        long? end = reader.FindVideoEnd(from, expected + 1000, out pending);
        while (pending)
        {
            Assert.That(end, Is.GreaterThan(from));
            from = (int)end!.Value;
            end = reader.FindVideoEnd(from, expected + 1000, out pending);
        }

        Assert.That(end, Is.EqualTo(expected));
    }
}
