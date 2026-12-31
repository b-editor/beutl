using Beutl.Graphics;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Mattes;

namespace Beutl.UnitTests.Matting;

// What is painted over the mattes. The matte model gives one value for the whole of a frame, and the tracker a square around what was
// painted.
public sealed partial class BackgroundMatteSubjectTests
{
    [Test]
    public void A_stroke_holds_as_painted_on_its_frame_and_is_followed_as_far_as_it_reaches()
    {
        using var models = CreateModels();
        using BackgroundMatteService service = Create(models);
        var strokes = new BackgroundRemovalStrokes([Dot(5, keeps: false, 0.25f, reach: 2), Dot(5, keeps: true, 0.75f, reach: 0)]);
        using IBackgroundMatteAnalysis analysis = service.Open(Painted(strokes));

        analysis.Want(MatteFrameSet.Range(0, 10));
        WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(models.Tracker.Followed, Is.EquivalentTo(new[] { 3, 4, 6, 7 }), "only the stroke that reaches further");
            Assert.That(models.Found, Has.Count.EqualTo(10), "the matte model has nothing more to do");
            for (int i = 0; i < 10; i++)
            {
                BackgroundMatte matte = service.FindForFile(new MediaFrame(VideoPath, i), Asked(strokes))!;
                bool isReached = i is >= 3 and <= 7;
                Assert.That(At(matte, 0.25f, 0.5f), Is.EqualTo(isReached ? 0 : Shade(i)), $"removed on frame {i}");
                Assert.That(At(matte, 0.75f, 0.5f), Is.EqualTo(i == 5 ? 255 : Shade(i)), $"kept on frame {i}");
                Assert.That(At(matte, 0.5f, 0.1f), Is.EqualTo(Shade(i)), "elsewhere nothing changes");
            }
        });
    }

    [Test]
    public void Strokes_that_touch_are_one_place_and_what_was_followed_is_not_followed_again()
    {
        using (var models = CreateModels())
        {
            using BackgroundMatteService service = Create(models);
            var two = new BackgroundRemovalStrokes([Dot(0, true, 0.5f, 3), Dot(0, true, 0.55f, 3)]);
            using IBackgroundMatteAnalysis analysis = service.Open(Painted(two));
            analysis.Want(MatteFrameSet.Range(0, 10));
            WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);
            Assert.That(models.Tracker.Followed, Is.EqualTo(new[] { 1, 2, 3 }));
        }

        using var later = CreateModels();
        using BackgroundMatteService again = Create(later);
        // A longer reach of the same strokes goes on where the shorter one ended.
        var further = new BackgroundRemovalStrokes([Dot(0, true, 0.5f, 5), Dot(0, true, 0.55f, 5)]);
        using IBackgroundMatteAnalysis reopened = again.Open(Painted(further));
        reopened.Want(MatteFrameSet.Range(0, 10));
        WaitFor(again, () => reopened.Status.State == BackgroundMatteAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(later.Tracker.Followed, Is.EqualTo(new[] { 4, 5 }));
            Assert.That(later.Found, Is.Empty);
        });
    }

    [Test]
    public void Painting_the_opposite_over_what_was_followed_corrects_it_from_there_on()
    {
        using var models = CreateModels();
        using BackgroundMatteService service = Create(models);
        // What was kept from frame 0 on is followed as a square of 32 cells, whose left part is taken away on frame 3 and all of it on 6.
        BackgroundRemovalStroke kept = Dot(0, true, 0.5f, 9);
        var strokes = new BackgroundRemovalStrokes([kept, Dot(3, false, 0.42f, 0), Dot(6, false, 0.5f, 0, radius: 0.3f)]);
        using IBackgroundMatteAnalysis analysis = service.Open(Painted(strokes));

        analysis.Want(MatteFrameSet.Range(0, 10));
        WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);

        byte[] left = [.. Enumerable.Range(0, 10).Select(i => At(service.FindForFile(new MediaFrame(VideoPath, i), Asked(strokes))!, 0.46f, 0.5f))];
        byte[] right = [.. Enumerable.Range(0, 10).Select(i => At(service.FindForFile(new MediaFrame(VideoPath, i), Asked(strokes))!, 0.53f, 0.5f))];
        Assert.Multiple(() =>
        {
            Assert.That(left[1..3], Is.All.EqualTo(255));
            Assert.That(right[1..3], Is.All.EqualTo(255));
            Assert.That(left[3], Is.Zero, "removed by the stroke itself");
            Assert.That(left[4], Is.EqualTo(Shade(4)), "no longer followed");
            Assert.That(right[4..6], Is.All.EqualTo(255), "what is left is");
            Assert.That(right[6], Is.Zero);
            Assert.That(right[7..], Is.EqualTo(new[] { Shade(7), Shade(8), Shade(9) }), "nothing is left to follow");
        });
    }

    [Test]
    public void A_preview_shows_what_was_painted_at_once_and_is_told_when_it_was_followed()
    {
        using var models = CreateModels();
        using BackgroundMatteService service = Create(models);
        var strokes = new BackgroundRemovalStrokes([Dot(2, false, 0.5f, 25)]);
        // The mattes are there before anything is painted.
        using IBackgroundMatteAnalysis before = service.Open(Painted(null));
        before.Want(MatteFrameSet.Range(0, 5));
        WaitFor(service, () => before.Status.State == BackgroundMatteAnalysisState.Done);
        using var added = new ManualResetEventSlim();
        service.MatteAdded += (_, _) => added.Set();

        byte own = At(service.FindForFile(new MediaFrame(VideoPath, 2), Asked(strokes))!, 0.5f, 0.5f);
        byte ahead = At(service.FindForFile(new MediaFrame(VideoPath, 4), Asked(strokes))!, 0.5f, 0.5f);
        using IBackgroundMatteAnalysis analysis = service.Open(Painted(strokes));
        analysis.Want(MatteFrameSet.Range(0, 5));
        Assert.That(added.Wait(s_limit), Is.True);
        WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(own, Is.Zero);
            Assert.That(ahead, Is.EqualTo(Shade(4)));
            Assert.That(At(service.FindForFile(new MediaFrame(VideoPath, 4), Asked(strokes))!, 0.5f, 0.5f), Is.Zero);
            Assert.That(analysis.Status.MadeFrames, Is.EqualTo(5));
        });
    }

    [Test]
    public async Task A_render_has_what_was_painted_whether_or_not_it_was_prepared([Values] bool isPrepared)
    {
        using var models = CreateModels();
        using BackgroundMatteService service = Create(models);
        var strokes = new BackgroundRemovalStrokes([Dot(1, false, 0.5f, 25)]);
        using IDisposable? prepared = isPrepared
            ? await service.PrepareAsync([new BackgroundMatteWanted(Painted(strokes), MatteFrameSet.Range(0, 5))], null, CancellationToken.None)
                .WaitAsync(s_limit)
            : null;
        int followed = models.Tracker.Followed.Count;

        BackgroundMatte matte = service.FindForFile(new MediaFrame(VideoPath, 4), Asked(strokes, waits: true))!;

        Assert.Multiple(() =>
        {
            Assert.That(At(matte, 0.5f, 0.5f), Is.Zero);
            Assert.That(followed, Is.EqualTo(isPrepared ? 4 : 0));
            Assert.That(models.Tracker.Followed, Has.Count.EqualTo(isPrepared ? 4 : 3), "2, 3 and 4 where nothing was prepared");
        });
    }

    [Test]
    public void Without_the_tracker_a_stroke_holds_on_its_own_frame_and_nothing_waits_for_the_rest()
    {
        using var models = CreateModels(hasTracker: false);
        using BackgroundMatteService service = Create(models);
        var strokes = new BackgroundRemovalStrokes([Dot(1, false, 0.5f, 25)]);
        using IBackgroundMatteAnalysis analysis = service.Open(Painted(strokes));

        analysis.Want(MatteFrameSet.Range(0, 3));
        WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(At(service.FindForFile(new MediaFrame(VideoPath, 1), Asked(strokes))!, 0.5f, 0.5f), Is.Zero);
            Assert.That(
                At(service.FindForFile(new MediaFrame(VideoPath, 2), Asked(strokes, waits: true))!, 0.5f, 0.5f), Is.EqualTo(Shade(2)));
        });
    }

    [Test]
    public void Where_the_model_finds_no_subject_what_is_painted_is_the_subject([Values] bool keeps, [Values(0, 1)] int reach)
    {
        using var models = new Models { Making = static _ => Even(0) };
        using BackgroundMatteService service = Create(models);
        var strokes = new BackgroundRemovalStrokes([Dot(1, keeps, 0.5f, reach)]);
        using IBackgroundMatteAnalysis analysis = service.Open(Painted(strokes));

        analysis.Want(MatteFrameSet.Range(0, 3));
        WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);
        BackgroundMatte matte = service.FindForFile(new MediaFrame(VideoPath, 1), Asked(strokes))!;

        Assert.Multiple(() =>
        {
            // Without a stroke that keeps something, the picture stays but for what is removed.
            Assert.That((At(matte, 0.5f, 0.5f), At(matte, 0.1f, 0.1f)), Is.EqualTo(keeps ? (255, 0) : (0, 255)));
            Assert.That(
                service.FindForFile(new MediaFrame(VideoPath, 2), Asked(strokes)) == null, Is.EqualTo(reach == 0),
                "a frame that no stroke reaches stays as it is");
        });
    }

    // Tells the number of a frame, and is something that is kept.
    private static byte Shade(int number) => (byte)(140 + number);

    private static BackgroundMatte Even(byte value) => new(128, 128, [.. Enumerable.Repeat(value, 128 * 128)]);

    private static Models CreateModels(bool hasTracker = true)
        => new() { HasTracker = hasTracker, Making = static number => Even(Shade(number)) };

    // On a picture that is 16 cells wide for each 9 rows, a dot is as wide as it is high.
    private static BackgroundRemovalStroke Dot(int frame, bool keeps, float x, int reach, float radius = 0.05f)
        => new(frame, keeps, radius, radius * 16 / 9, reach, [new Point(x, 0.5f)]);

    private BackgroundMatteSubject Painted(BackgroundRemovalStrokes? strokes)
        => new(VideoPath, default, false, ProjectFolder, BackgroundRemovalAccuracy.Standard, null, strokes);

    private BackgroundMatteRequest Asked(BackgroundRemovalStrokes strokes, bool waits = false)
        => new(ProjectFolder, BackgroundRemovalAccuracy.Standard, false, waits, CancellationToken.None, null, strokes);
}
