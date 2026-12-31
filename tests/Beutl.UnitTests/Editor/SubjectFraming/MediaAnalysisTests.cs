using Beutl.Editor.Components.SubjectFraming;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.UnitTests.Editor.Services;

namespace Beutl.UnitTests.Editor.SubjectFraming;

// Which pictures of a video are looked at.
[TestFixture]
public sealed class MediaAnalysisTests
{
    // The share of white is how bright the picture is.
    [TestCase(0.02, 0.14, 2, TestName = "A cut between two shots that look alike")]
    [TestCase(0.13, 0, 1, TestName = "A picture that changes all the time")]
    public async Task A_small_change_is_a_cut_only_where_little_else_changes(double movement, double change, int shots)
    {
        var decoders = new DecoderRegistry(new Beutl.Configuration.ExtensionConfig());
        decoders.Register(new CutTestDecoderInfo
        {
            ReaderFactory = () => new CutTestReader(whiteShare: frame => 0.3 + (frame % 2 * movement) + (frame >= 45 ? change : 0)),
        });
        string file = Path.Combine(Directory.CreateTempSubdirectory("beutl_framing_").FullName, "a.testcuts");
        File.WriteAllText(file, "a");
        var video = new VideoCapture(
            file, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(3)), MediaTime.Zero, 1, false, default, new Rational(30, 1));

        (IReadOnlyList<double> starts, _) = MediaAnalysis.Plan(video, await new CutAnalyzer(decoders).AnalyzeClipAsync(video, CancellationToken.None));

        Assert.That(starts, Has.Count.EqualTo(shots));
        Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
    }

    [TestCase(100, 0, 1, TestName = "All of it")]
    [TestCase(100, 0.45, 1, TestName = "From the middle of a shot")]
    [TestCase(200, 0, 0.5, TestName = "Twice as fast")]
    public async Task No_picture_is_taken_for_one_of_another_shot(int speed, double offset, double lengthShare)
    {
        // Three shots of a second at 30 frames a second.
        var decoders = new DecoderRegistry(new Beutl.Configuration.ExtensionConfig());
        decoders.Register(new CutTestDecoderInfo());
        string file = Path.Combine(Directory.CreateTempSubdirectory("beutl_framing_").FullName, "a.testcuts");
        File.WriteAllText(file, "a");
        var video = new VideoCapture(
            file, new TimeRange(MediaTime.Zero, MediaTime.FromSeconds((3 - offset) * lengthShare)), MediaTime.FromSeconds(offset), speed / 100d, false,
            default, new Rational(25, 1));

        (IReadOnlyList<double> starts, IReadOnlyList<(int Frame, double Time)> pictures) = MediaAnalysis.Plan(
            video, await new CutAnalyzer(decoders).AnalyzeClipAsync(video, CancellationToken.None));
        var analysis = new MediaAnalysis(new MediaPart(video.Path, video), starts, []);

        Assert.Multiple(() =>
        {
            Assert.That(starts, Has.Count.EqualTo(3));
            Assert.That(pictures.Select(picture => analysis.FindShot(picture.Time)), Is.EqualTo(pictures.Select(picture => picture.Frame / 30)));
            Assert.That(pictures.Select(static picture => picture.Frame), Is.SupersetOf(new[] { 30, 60 }), "the first one of each shot");
            Assert.That(pictures, Has.Count.EqualTo(15 * lengthShare).Within(4), "five a second of what is shown");
        });
        Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
    }
}
