using System.Collections.Concurrent;
using Beutl.Graphics;
using Beutl.Matting;
using Beutl.Matting.Interpolation;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Interpolation;
using Beutl.Media.Mattes;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.RuntimeComponents;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.Extensions.Time.Testing;

namespace Beutl.UnitTests.Matting.Interpolation;

// What follows the motion in slow videos ahead of the preview, and what makes frames while they are drawn.
[TestFixture]
public sealed class FrameInterpolationServiceTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(30);
    // Half way between the frames 0 and 1, 1 and 2, and so on.
    private static readonly int[] s_halves = [.. Enumerable.Range(0, 6).Select(frame => new FrameMoment(frame, 32).Key)];
    private string _folder = null!;
    private MovingSquareVideo _videos = null!;
    private string _path = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("beutl_motion_").FullName;
        _videos = new MovingSquareVideo();
        _path = MovingSquareVideo.CreateFile(_folder);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    private string ProjectFolder => Path.Combine(_folder, "project");

    private InterpolatedVideo Video => new(_path, default, ProjectFolder);

    [Test]
    public void The_moments_are_looked_at_from_the_playhead_to_the_end_and_then_from_the_start()
    {
        var models = new Models();
        using FrameInterpolationService service = Create(models);
        using IFrameInterpolationAnalysis analysis = service.Open(Video);

        analysis.SetPlayhead(s_halves[4]);
        analysis.Want(MatteFrameSet.Of(s_halves));
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(models.Seen, Is.EqualTo(new[] { 4.5f, 5.5f, 0.5f, 1.5f, 2.5f, 3.5f }));
            Assert.That((analysis.Status.Made, analysis.Status.Wanted), Is.EqualTo((6, 6)));
            // Beside the project, by the content of the video and the model.
            Assert.That(
                Directory.GetFiles(Path.Combine(ProjectFolder, ".beutl", "motion")).Select(Path.GetFileName).Single(),
                Does.Match("^[0-9a-f]{32}-test[.]motion$"));
        });
    }

    [Test]
    public void What_is_known_already_is_not_looked_at_again()
    {
        var first = new Models();
        using (FrameInterpolationService service = Create(first))
            Analyze(service, s_halves[..3]);

        var second = new Models();
        using FrameInterpolationService again = Create(second);
        Analyze(again, s_halves);

        Assert.That(second.Seen, Is.EqualTo(new[] { 3.5f, 4.5f, 5.5f }));
    }

    [Test]
    public void Frames_that_show_the_same_or_another_scene_need_no_model()
    {
        _path = MovingSquareVideo.CreateFile(_folder, "cut 2");
        string repeated = MovingSquareVideo.CreateFile(_folder, "repeat 4", "repeated");
        var models = new Models();
        using FrameInterpolationService service = Create(models);

        Analyze(service, s_halves[1..2]);
        Analyze(service, s_halves[3..4], Video with { Path = repeated });

        Assert.Multiple(() =>
        {
            Assert.That(models.Seen, Is.Empty);
            Assert.That(Find(service, new FrameMoment(1, 32)), Is.Null);
        });
    }

    [Test]
    public void Stopping_keeps_what_was_found_and_going_on_looks_at_the_rest_once()
    {
        var models = new Models();
        using FrameInterpolationService service = Create(models);
        using IFrameInterpolationAnalysis analysis = service.Open(Video);
        models.Entered = () =>
        {
            if (models.Seen.Count == 2)
                analysis.Stop();
        };

        analysis.Want(MatteFrameSet.Of(s_halves));
        WaitFor(service, () => analysis.Status is { State: MediaAnalysisState.Stopped, Made: 2 });
        analysis.Resume();
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        Assert.That(models.Seen, Is.EqualTo(new[] { 0.5f, 1.5f, 2.5f, 3.5f, 4.5f, 5.5f }));
    }

    [Test]
    public void The_model_is_downloaded_first_and_stopping_stops_that()
    {
        var models = new Models { State = ModelState.Missing, AfterStart = ModelState.Downloading };
        using FrameInterpolationService service = Create(models);
        using IFrameInterpolationAnalysis analysis = service.Open(Video);

        analysis.Want(MatteFrameSet.Of(s_halves[..1]));
        WaitFor(service, () => analysis.Status is { State: MediaAnalysisState.Installing, DownloadSize: 100, DownloadedBytes: 40 });
        analysis.Stop();
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Stopped);
        ModelState afterStop = models.State;
        analysis.Resume();
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Installing);
        models.State = ModelState.Ready;
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(afterStop, Is.EqualTo(ModelState.Missing));
            Assert.That(models.Seen, Is.EqualTo(new[] { 0.5f }));
        });
    }

    [Test]
    public void A_download_that_fails_is_told_and_tried_again_when_asked()
    {
        var models = new Models { State = ModelState.Missing, AfterStart = ModelState.Failed };
        using FrameInterpolationService service = Create(models);
        using IFrameInterpolationAnalysis analysis = service.Open(Video);

        analysis.Want(MatteFrameSet.Of(s_halves[..1]));
        WaitFor(service, () => analysis.Status is { State: MediaAnalysisState.Failed, Failure.Download: not null });
        models.AfterStart = ModelState.Ready;
        analysis.Resume();
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        Assert.That(models.Seen, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_model_that_fails_is_told_and_tried_again_when_asked()
    {
        var models = new Models { Fails = true };
        using FrameInterpolationService service = Create(models);
        using IFrameInterpolationAnalysis analysis = service.Open(Video);

        analysis.Want(MatteFrameSet.Of(s_halves[..1]));
        WaitFor(service, () => analysis.Status is { State: MediaAnalysisState.Failed, Failure: { Download: null } });
        models.Fails = false;
        analysis.Resume();
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);
    }

    [Test]
    public void Frames_that_cannot_be_read_are_left_out()
    {
        _videos.Broken.Add(3);
        var models = new Models();
        using FrameInterpolationService service = Create(models);
        using IFrameInterpolationAnalysis analysis = service.Open(Video);

        analysis.Want(MatteFrameSet.Of(s_halves));
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        Assert.That(models.Seen, Is.EqualTo(new[] { 0.5f, 1.5f, 4.5f, 5.5f }));
    }

    [Test]
    public void A_preview_that_drew_without_the_motion_is_told_when_it_has_come()
    {
        var models = new Models();
        models.Close();
        using FrameInterpolationService service = Create(models);
        using IFrameInterpolationAnalysis analysis = service.Open(Video);
        var added = new ManualResetEventSlim();
        service.FrameAdded += (_, _) => added.Set();

        analysis.Want(MatteFrameSet.Of(s_halves[..1]));
        IReadOnlyList<InterpolatedFrame>? early = Find(service, new FrameMoment(0, 32));
        models.Open();
        bool isTold = added.Wait(s_limit);
        IReadOnlyList<InterpolatedFrame>? late = Find(service, new FrameMoment(0, 32));

        Assert.Multiple(() =>
        {
            Assert.That(early, Is.Null);
            Assert.That(isTold, Is.True);
            Assert.That(LeftOf(late), Is.EqualTo(MovingSquareVideo.LeftOf(0) + (MovingSquareVideo.Speed / 2)));
        });
    }

    [Test]
    public void A_render_that_waits_gets_what_nobody_has_looked_at_before()
    {
        var models = new Models { State = ModelState.Missing, AfterStart = ModelState.Ready };
        using FrameInterpolationService service = Create(models);

        IReadOnlyList<InterpolatedFrame>? made = Find(service, new FrameMoment(2, 32), waits: true);

        Assert.That(LeftOf(made), Is.EqualTo(MovingSquareVideo.LeftOf(2) + (MovingSquareVideo.Speed / 2)));
    }

    [Test]
    public void A_render_that_waits_fails_where_the_motion_cannot_be_followed()
    {
        using FrameInterpolationService service = Create(new Models { Fails = true });

        Assert.Throws<FrameInterpolationException>(() => Find(service, new FrameMoment(2, 32), waits: true));
    }

    [Test]
    public async Task An_export_has_everything_made_first_also_where_the_user_stopped_the_analysis()
    {
        var models = new Models();
        using FrameInterpolationService service = Create(models);
        using IFrameInterpolationAnalysis analysis = service.Open(Video);
        analysis.Stop();
        analysis.Want(MatteFrameSet.Of(s_halves));
        var reports = new ConcurrentQueue<BackgroundMattePreparationProgress>();

        using IDisposable wanted = await ((IFrameInterpolationPreparer)service).PrepareAsync(
            [new InterpolatedMoments(Video, MatteFrameSet.Of(s_halves[..4]))], new Reports(reports), CancellationToken.None).WaitAsync(s_limit);

        Assert.Multiple(() =>
        {
            Assert.That(models.Seen, Is.EqualTo(new[] { 0.5f, 1.5f, 2.5f, 3.5f }));
            Assert.That(reports.Last(), Has.Property(nameof(BackgroundMattePreparationProgress.MadeFrames)).EqualTo(4));
            Assert.That(reports.Last().WantedFrames, Is.EqualTo(4));
            // What the export did not need stays stopped.
            Assert.That(analysis.Status.State, Is.EqualTo(MediaAnalysisState.Stopped));
        });
    }

    [Test]
    public async Task An_export_fails_where_the_model_cannot_be_downloaded()
    {
        using FrameInterpolationService service = Create(new Models { State = ModelState.Missing, AfterStart = ModelState.Failed });

        await Assert.ThrowsAsync<FrameInterpolationException>(() => ((IFrameInterpolationPreparer)service).PrepareAsync(
            [new InterpolatedMoments(Video, MatteFrameSet.Of(s_halves))], null, CancellationToken.None).WaitAsync(s_limit));
    }

    [Test]
    public async Task How_long_it_takes_is_told_once_it_was_measured()
    {
        var models = new Models();
        using FrameInterpolationService service = Create(models);
        var wanted = new InterpolatedMoments(Video, MatteFrameSet.Of(s_halves));

        FrameInterpolationEstimate before = await service.EstimateAsync(wanted, CancellationToken.None);
        Analyze(service, s_halves[..1]);
        FrameInterpolationEstimate first = await service.EstimateAsync(wanted, CancellationToken.None);
        Analyze(service, s_halves[..3]);
        FrameInterpolationEstimate after = await service.EstimateAsync(wanted, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(new FrameInterpolationEstimate(6, null)));
            Assert.That(first, Is.EqualTo(new FrameInterpolationEstimate(5, null)), "The first one loads the model as well.");
            Assert.That(after.Missing, Is.EqualTo(3));
            Assert.That(after.Time, Is.Not.Null);
        });
    }

    [Test]
    public void Another_file_in_the_place_of_one_that_was_analyzed_is_looked_at_anew()
    {
        var models = new Models();
        using FrameInterpolationService service = Create(models);
        using IFrameInterpolationAnalysis analysis = service.Open(Video);
        analysis.Want(MatteFrameSet.Of(s_halves[..2]));
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        File.WriteAllText(_path, "another video");
        // The preview that draws it sees that.
        Find(service, new FrameMoment(0, 32));
        WaitFor(service, () => models.Seen.Count == 4 && analysis.Status.State == MediaAnalysisState.Done);

        Assert.That(models.Seen, Is.EqualTo(new[] { 0.5f, 1.5f, 0.5f, 1.5f }));
    }

    [Test]
    public void Without_a_model_the_nearest_frame_stays()
    {
        using FrameInterpolationService service = Create(new Models { Name = null });

        Assert.Multiple(() =>
        {
            Assert.That(service.IsAvailable, Is.False);
            Assert.That(service.NeedsAnalysis, Is.False);
            Assert.That(Find(service, new FrameMoment(2, 32), waits: true), Is.Null);
        });
    }

    [Test]
    public void Where_the_system_can_do_it_the_frames_are_made_while_they_are_drawn()
    {
        var start = new ManualResetEventSlim();
        using FrameInterpolationService service = CreateLive(start);
        var added = new ManualResetEventSlim();
        service.FrameAdded += (_, _) => added.Set();

        IReadOnlyList<InterpolatedFrame>? early = Find(service, new FrameMoment(1, 16), step: 16);
        MediaAnalysisState starting = service.LiveState;
        start.Set();
        bool isTold = added.Wait(s_limit);
        IReadOnlyList<InterpolatedFrame>? late = Find(service, new FrameMoment(1, 16), step: 16);

        Assert.Multiple(() =>
        {
            Assert.That((service.IsAvailable, service.NeedsAnalysis), Is.EqualTo((true, false)));
            Assert.That(early, Is.Null, "A preview does not wait for the system to get ready.");
            Assert.That(starting, Is.EqualTo(MediaAnalysisState.Running));
            Assert.That(isTold, Is.True);
            // Those that come next are made at once.
            Assert.That(late!.Select(frame => frame.Phase), Is.EqualTo(new[] { 16, 32, 48 }));
            Assert.That(service.LiveState, Is.EqualTo(MediaAnalysisState.Done));
        });
    }

    [Test]
    public async Task A_render_that_waits_gets_ready_again_where_other_sizes_took_its_place()
    {
        var ready = new ManualResetEventSlim();
        var asked = new ManualResetEventSlim();
        int first = 0;
        using var service = new FrameInterpolationService(
            new Models { Name = null },
            size =>
            {
                if (size.Width == 16 && Interlocked.Increment(ref first) == 1)
                {
                    asked.Set();
                    if (!ready.Wait(s_limit))
                        throw new TimeoutException();
                }

                return new Live();
            },
            () => MovingSquareVideo.CreateDecoders(_videos), Path.Combine(_folder, "cache"));

        // The size that came first is the one that stays.
        FindOfWidth(96, waits: true);
        FindOfWidth(32, waits: true);
        FindOfWidth(48, waits: true);
        Task<IReadOnlyList<InterpolatedFrame>?> render = Task.Run(() => FindOfWidth(16, waits: true));
        Assert.That(asked.Wait(s_limit), Is.True);
        FindOfWidth(64, waits: true);
        ready.Set();
        IReadOnlyList<InterpolatedFrame>? made = await render.WaitAsync(s_limit);

        Assert.Multiple(() =>
        {
            Assert.That(made, Has.Count.EqualTo(1));
            Assert.That(first, Is.EqualTo(2), "The one that was let go of is not used.");
        });

        IReadOnlyList<InterpolatedFrame>? FindOfWidth(int width, bool waits)
        {
            using var pair = new VideoFramePair(frame => Ref<Bitmap>.Create(DrawTransparent(frame, width)));
            return Find(service, new FrameMoment(1, 32), waits, pair: pair);
        }
    }

    [Test]
    public void A_preview_of_three_sizes_keeps_two_until_one_of_them_rests()
    {
        var time = new FakeTimeProvider();
        var created = new ConcurrentQueue<int>();
        var late = new ManualResetEventSlim();
        using var changes = new SemaphoreSlim(0);
        using var live = new LiveInterpolation(size =>
        {
            created.Enqueue(size.Width);
            if (size.Width == 48)
                late.Set();
            return new Live();
        }, time);
        live.Changed += () => changes.Release();
        foreach (int width in new[] { 16, 32 })
            Assert.That(FindOfWidth(live, width, waits: true), Is.Not.Null);
        // Each size tells when it starts and when it is ready.
        for (int i = 0; i < 4; i++)
            Assert.That(changes.Wait(s_limit), Is.True);

        for (int i = 0; i < 5; i++)
        {
            Assert.That(FindOfWidth(live, 16), Is.Not.Null);
            Assert.That(FindOfWidth(live, 32), Is.Not.Null);
            Assert.That(FindOfWidth(live, 48), Is.Null);
            time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.That(created, Is.EqualTo(new[] { 16, 32 }));
        Assert.That(live.State, Is.EqualTo(MediaAnalysisState.Done));

        // Drawn together with the others, it would only take the place of one of them.
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.That(late.Wait(100), Is.False);

        // Once it is drawn without them, it gets ready.
        Assert.That(FindOfWidth(live, 48), Is.Null);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.That(late.Wait(s_limit), Is.True);
        Assert.That(live.PrepareAsync(new PixelSize(48, 16), CancellationToken.None).Wait(s_limit), Is.True);
        Assert.That(FindOfWidth(live, 48), Is.Not.Null);
    }

    [TestCase(16, 32, 48, 1)]
    [TestCase(48, 32, 16, 1)]
    [TestCase(32, 48, 16, 1)]
    [TestCase(16, 32, 48, 100)]
    public void A_still_preview_of_three_sizes_does_not_take_turns_with_them(int first, int second, int third, int moments)
    {
        var time = new FakeTimeProvider();
        int created = 0;
        using var changes = new SemaphoreSlim(0);
        using var live = new LiveInterpolation(_ =>
        {
            Interlocked.Increment(ref created);
            return new Live();
        }, time);
        live.Changed += () => changes.Release();
        foreach (int width in new[] { 16, 32 })
            Assert.That(FindOfWidth(live, width, waits: true), Is.Not.Null);
        WaitForChanges(4);
        Draw();

        for (int i = 0; i < 5; i++)
        {
            time.Advance(TimeSpan.FromSeconds(10));
            Draw();
        }

        time.Advance(TimeSpan.FromSeconds(10));
        Assert.That(changes.Wait(100), Is.False);
        Assert.That(created, Is.EqualTo(2));

        // With one of the others gone, and its frames drawn from what was made before, there is room.
        Assert.That(FindOfWidth(live, 48), Is.Null);
        live.Reused(new PixelSize(32, 16));
        time.Advance(TimeSpan.FromSeconds(10));
        WaitForChanges(2);
        Assert.That(FindOfWidth(live, 48), Is.Not.Null);
        Assert.That(FindOfWidth(live, 32), Is.Not.Null);
        Assert.That(created, Is.EqualTo(3));

        void Draw()
        {
            foreach (int width in new[] { first, second, third })
            {
                for (int i = 0; i < moments; i++)
                    FindOfWidth(live, width, frame: 1 + (i / 20), phase: 32 + (i % 20));
            }
        }

        void WaitForChanges(int count)
        {
            for (int i = 0; i < count; i++)
                Assert.That(changes.Wait(s_limit), Is.True);
        }
    }

    [Test]
    public void A_still_preview_that_is_asked_to_draw_again_keeps_its_sizes()
    {
        var time = new FakeTimeProvider();
        int created = 0, asked = 0;
        using var changes = new SemaphoreSlim(0);
        using var live = new LiveInterpolation(_ =>
        {
            Interlocked.Increment(ref created);
            return new Live();
        }, time);
        live.Changed += () => changes.Release();
        live.AsksToDrawAgain += () =>
        {
            asked++;
            Draw();
        };
        foreach (int width in new[] { 16, 32 })
            Assert.That(FindOfWidth(live, width, waits: true), Is.Not.Null);
        Draw();
        for (int i = 0; i < 10; i++)
            time.Advance(TimeSpan.FromSeconds(5));
        Assert.That((asked, created), Is.EqualTo((1, 2)));

        // Playing on with the three asks for nothing more.
        for (int i = 0; i < 30; i++)
        {
            Draw();
            time.Advance(TimeSpan.FromMilliseconds(500));
        }

        Assert.That(created, Is.EqualTo(2));
        Assert.That(asked, Is.LessThanOrEqualTo(2));

        // Playing on with the third alone gets it ready without a pause.
        for (int i = 0; i < 40; i++)
        {
            FindOfWidth(live, 48);
            time.Advance(TimeSpan.FromMilliseconds(500));
        }

        for (int i = 0; i < 6; i++)
            Assert.That(changes.Wait(s_limit), Is.True);
        Assert.That(FindOfWidth(live, 48), Is.Not.Null);

        void Draw()
        {
            foreach (int width in new[] { 48, 16, 32 })
                FindOfWidth(live, width);
        }
    }

    [Test]
    public void Another_size_asked_for_while_the_preview_is_to_draw_again_gets_ready()
    {
        var time = new FakeTimeProvider();
        using var changes = new SemaphoreSlim(0);
        using var live = new LiveInterpolation(_ => new Live(), time);
        live.Changed += () => changes.Release();
        // The user has moved on before the preview was drawn again.
        live.AsksToDrawAgain += () => FindOfWidth(live, 64);
        foreach (int width in new[] { 16, 32 })
            Assert.That(FindOfWidth(live, width, waits: true), Is.Not.Null);
        Assert.That(FindOfWidth(live, 48), Is.Null);

        for (int i = 0; i < 15; i++)
            time.Advance(TimeSpan.FromSeconds(2));
        for (int i = 0; i < 6; i++)
            Assert.That(changes.Wait(s_limit), Is.True);
        Assert.That(FindOfWidth(live, 64), Is.Not.Null);
    }

    [TestCase(1)]
    [TestCase(5)]
    public void A_size_left_out_after_moving_on_gets_ready_once_the_others_rest(int seconds)
    {
        var time = new FakeTimeProvider();
        using var changes = new SemaphoreSlim(0);
        using var live = new LiveInterpolation(_ => new Live(), time);
        live.Changed += () => changes.Release();
        live.AsksToDrawAgain += () => FindOfWidth(live, 48);
        foreach (int width in new[] { 16, 32 })
            Assert.That(FindOfWidth(live, width, waits: true), Is.Not.Null);
        time.Advance(TimeSpan.FromSeconds(seconds));
        Assert.That(FindOfWidth(live, 48), Is.Null);

        for (int i = 0; i < 8; i++)
            time.Advance(TimeSpan.FromSeconds(2));
        for (int i = 0; i < 6; i++)
            Assert.That(changes.Wait(s_limit), Is.True);
        Assert.That(FindOfWidth(live, 48), Is.Not.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_size_that_took_long_to_get_ready_counts_as_used_as_soon_as_it_is(bool fails)
    {
        var time = new HookedTime();
        var go = new ManualResetEventSlim();
        var hold = new ManualResetEventSlim();
        using var changes = new SemaphoreSlim(0);
        LiveInterpolation? live = null;
        bool admitted = false;
        live = new LiveInterpolation(size =>
        {
            if (size.Width == 32)
            {
                if (!go.Wait(s_limit))
                    throw new TimeoutException();
                time.Advance(TimeSpan.FromSeconds(20));
                // The other size stays in use meanwhile.
                _ = live!.PrepareAsync(new PixelSize(16, 16), CancellationToken.None);
                // Asks for a third size where the clock is read only after this one can be seen as ready.
                time.BeforeReading = () =>
                {
                    if (live.State == MediaAnalysisState.Running)
                        return;
                    time.BeforeReading = null;
                    AskForThird();
                };
                if (fails)
                    throw new InvalidOperationException("No.");
            }
            else if (size.Width == 48)
            {
                hold.Wait(s_limit);
            }

            return new Live();
        }, time);
        try
        {
            live.Changed += () => changes.Release();
            Assert.That(live.PrepareAsync(new PixelSize(16, 16), CancellationToken.None).Wait(s_limit), Is.True);
            Assert.That(FindOfWidth(live, 32), Is.Null);
            go.Set();
            for (int i = 0; i < 4; i++)
                Assert.That(changes.Wait(s_limit), Is.True);
            time.BeforeReading = null;
            AskForThird();

            Assert.That(admitted, Is.False);
        }
        finally
        {
            go.Set();
            hold.Set();
            live.Dispose();
        }

        void AskForThird()
        {
            FindOfWidth(live!, 48);
            admitted |= live!.State == MediaAnalysisState.Running;
        }
    }

    [Test]
    public void A_render_that_waits_keeps_three_sizes_that_it_draws_together()
    {
        int created = 0;
        using var live = new LiveInterpolation(_ =>
        {
            Interlocked.Increment(ref created);
            return new Live();
        }, new FakeTimeProvider());

        for (int i = 0; i < 4; i++)
        {
            foreach (int width in new[] { 16, 32, 48 })
                Assert.That(FindOfWidth(live, width, waits: true), Is.Not.Null);
        }

        Assert.That(created, Is.EqualTo(3));
    }

    [Test]
    public void Sizes_beyond_two_are_let_go_of_once_they_rest_without_another_request()
    {
        var time = new FakeTimeProvider();
        using var released = new SemaphoreSlim(0);
        using var changes = new SemaphoreSlim(0);
        int created = 0;
        using var live = new LiveInterpolation(_ =>
        {
            Interlocked.Increment(ref created);
            return new Live(() => released.Release());
        }, time);
        live.Changed += () => changes.Release();
        foreach (int width in new[] { 16, 32, 48, 64 })
            Assert.That(FindOfWidth(live, width, waits: true), Is.Not.Null);
        // Each size tells when it starts and when it is ready.
        for (int i = 0; i < 8; i++)
            Assert.That(changes.Wait(s_limit), Is.True);

        // They are still in use when it first looks.
        time.Advance(TimeSpan.FromSeconds(6));
        foreach (int width in new[] { 16, 32, 48, 64 })
            Assert.That(FindOfWidth(live, width, waits: true), Is.Not.Null);
        time.Advance(TimeSpan.FromSeconds(6));
        Assert.That(released.CurrentCount, Is.Zero);
        // Those that were let go of may not have been disposed yet, but would be made anew.
        foreach (int width in new[] { 16, 32, 48, 64 })
            Assert.That(FindOfWidth(live, width, waits: true), Is.Not.Null);
        Assert.That(created, Is.EqualTo(4));

        time.Advance(TimeSpan.FromSeconds(10));
        Assert.That(released.Wait(s_limit), Is.True);
        Assert.That(released.Wait(s_limit), Is.True);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.That(released.Wait(100), Is.False);
        // The two that were used last stay.
        foreach (int width in new[] { 48, 64 })
            Assert.That(FindOfWidth(live, width, waits: true), Is.Not.Null);
        Assert.That(created, Is.EqualTo(4));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Letting_go_of_a_size_that_failed_tells_that_the_state_changed(bool asksAgain)
    {
        var time = new FakeTimeProvider();
        using var changes = new SemaphoreSlim(0);
        using var live = new LiveInterpolation(
            size => size.Width == 16 ? throw new InvalidOperationException("No.") : new Live(), time);
        live.Changed += () => changes.Release();
        Assert.That(FindOfWidth(live, 16), Is.Null);
        foreach (int width in new[] { 32, 48 })
            Assert.That(FindOfWidth(live, width, waits: true), Is.Not.Null);
        for (int i = 0; i < 6; i++)
            Assert.That(changes.Wait(s_limit), Is.True);
        Assert.That(live.State, Is.EqualTo(MediaAnalysisState.Failed));

        if (asksAgain)
        {
            time.Advance(TimeSpan.FromSeconds(6));
            Assert.That(FindOfWidth(live, 48, waits: true), Is.Not.Null);
            // The timer comes after the next request.
            time.Advance(TimeSpan.FromSeconds(3));
            Assert.That(FindOfWidth(live, 64, waits: true), Is.Not.Null);
            for (int i = 0; i < 2; i++)
                Assert.That(changes.Wait(s_limit), Is.True);
            time.Advance(TimeSpan.FromSeconds(2));
        }

        if (asksAgain)
            Assert.That(FindOfWidth(live, 48, waits: true), Is.Not.Null);
        else
            time.Advance(TimeSpan.FromSeconds(10));

        Assert.That(live.State, Is.EqualTo(MediaAnalysisState.Done));
        Assert.That(changes.Wait(s_limit), Is.True);
    }

    [Test]
    public void Only_the_colors_go_through_the_system_so_the_transparency_is_made_apart()
    {
        using FrameInterpolationService service = CreateLive();
        using var pair = new VideoFramePair(frame => Ref<Bitmap>.Create(DrawTransparent(frame)));

        IReadOnlyList<InterpolatedFrame> made = Find(service, new FrameMoment(1, 32), waits: true, pair: pair)!;

        // The test's system lays the two over each other: a half of 40 and a half of 80, with colors that are not above it.
        Bgra8888 pixel = made[0].Picture.Value.GetPixelSpan<Bgra8888>()[0];
        Assert.That((pixel.A, pixel.G), Is.EqualTo((60, 60)));
    }

    [Test]
    public void A_matte_is_made_between_two_as_well()
    {
        using FrameInterpolationService service = CreateLive();
        using VideoFramePair pair = CreatePair();
        pair.MoveTo(1);

        BackgroundMatte? made = ((IFrameInterpolationProvider)service).FindMatte(
            Request(new FrameMoment(1, 32), waits: true), pair, new BackgroundMatte(8, 8, Enumerable.Repeat((byte)100, 64).ToArray()),
            new BackgroundMatte(8, 8, Enumerable.Repeat((byte)200, 64).ToArray()));

        Assert.Multiple(() =>
        {
            Assert.That((made!.Width, made.Height), Is.EqualTo((8, 8)));
            Assert.That(made.Values.ToArray(), Is.All.EqualTo(150).Within(1));
        });
    }

    [Test]
    public void A_system_that_cannot_get_ready_is_told_and_tried_again_when_asked()
    {
        int tries = 0;
        using var service = new FrameInterpolationService(
            new Models { Name = null }, size => ++tries == 1 ? throw new InvalidOperationException("No.") : new Live(),
            () => MovingSquareVideo.CreateDecoders(_videos), Path.Combine(_folder, "cache"));

        Find(service, new FrameMoment(1, 32));
        WaitFor(service, () => service.LiveState == MediaAnalysisState.Failed);
        service.RetryLive();
        Find(service, new FrameMoment(1, 32));
        WaitFor(service, () => service.LiveState == MediaAnalysisState.Done);

        Assert.That(Find(service, new FrameMoment(1, 32)), Is.Not.Null);
    }

    [TestCase(1920, 1080, 1280, 720)]
    [TestCase(1080, 1920, 720, 1280)]
    [TestCase(640, 360, 640, 360)]
    [TestCase(7680, 2, 1280, 1)]
    public void The_model_looks_at_pictures_that_are_small_enough(int width, int height, int lookedWidth, int lookedHeight)
        => Assert.That(RifeModel.GetLookedAtSize(width, height), Is.EqualTo(new PixelSize(lookedWidth, lookedHeight)));

    private FrameInterpolationService Create(Models models)
        => new(models, null, () => MovingSquareVideo.CreateDecoders(_videos), Path.Combine(_folder, "cache"));

    private FrameInterpolationService CreateLive(ManualResetEventSlim? start = null)
        => new(
            new Models { Name = null },
            _ =>
            {
                if (start?.Wait(s_limit) == false)
                    throw new TimeoutException();
                return new Live();
            },
            () => MovingSquareVideo.CreateDecoders(_videos), Path.Combine(_folder, "cache"));

    private void Analyze(FrameInterpolationService service, int[] moments, InterpolatedVideo? video = null)
    {
        using IFrameInterpolationAnalysis analysis = service.Open(video ?? Video);
        analysis.Want(MatteFrameSet.Of(moments));
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);
    }

    private FrameInterpolationRequest Request(FrameMoment moment, bool waits = false, int step = 0)
        => new(new MediaFrame(_path, moment.Frame), moment.Phase, step, ProjectFolder, waits, CancellationToken.None);

    private IReadOnlyList<InterpolatedFrame>? Find(
        FrameInterpolationService service, FrameMoment moment, bool waits = false, int step = 0, VideoFramePair? pair = null)
    {
        pair ??= CreatePair();
        pair.MoveTo(moment.Frame);
        return ((IFrameInterpolationProvider)service).FindFrames(Request(moment, waits, step), pair);
    }

    private IReadOnlyList<InterpolatedFrame>? FindOfWidth(LiveInterpolation live, int width, bool waits = false, int phase = 32, int frame = 1)
    {
        using var pair = new VideoFramePair(number => Ref<Bitmap>.Create(DrawTransparent(number, width)));
        pair.MoveTo(frame);
        return live.FindFrames(Request(new FrameMoment(frame, phase), waits), pair);
    }

    private static VideoFramePair CreatePair()
        => new(static frame => frame < MovingSquareVideo.Frames ? Ref<Bitmap>.Create(MovingSquareVideo.Draw(frame)) : null);

    private static int LeftOf(IReadOnlyList<InterpolatedFrame>? made)
        => made is not [var frame] ? -1
            : frame.Picture.Value.GetRow<Bgra8888>(MovingSquareVideo.Height / 2).ToArray().ToList().FindIndex(pixel => pixel.G > 120);

    // One gray that is 40 opaque on the frame 1 and 80 on the frame 2.
    private static Bitmap DrawTransparent(int frame, int width = 16)
    {
        var picture = new Bitmap(width, 16, alphaType: BitmapAlphaType.Premul);
        var value = (byte)(frame * 40);
        picture.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(value, value, value, value));
        return picture;
    }

    private static void WaitFor(FrameInterpolationService service, Func<bool> condition)
    {
        using var changed = new SemaphoreSlim(0);
        EventHandler onChanged = (_, _) => changed.Release();
        service.AnalysesChanged += onChanged;
        try
        {
            while (!condition())
                Assert.That(changed.Wait(s_limit), Is.True, "The analysis did not get there.");
        }
        finally
        {
            service.AnalysesChanged -= onChanged;
        }
    }

    private sealed class Reports(ConcurrentQueue<BackgroundMattePreparationProgress> reports) : IProgress<BackgroundMattePreparationProgress>
    {
        public void Report(BackgroundMattePreparationProgress value) => reports.Enqueue(value);
    }

    // Finds the motion of the square.
    private sealed class Models : IFrameMotionModelSource
    {
        private readonly ManualResetEventSlim _open = new(true);
        private volatile ModelState _state = ModelState.Ready;

        public string? Name { get; init; } = "test";

        public event Action? StatusChanged;

        public ModelState State
        {
            get => _state;
            set
            {
                _state = value;
                StatusChanged?.Invoke();
            }
        }

        // What becomes of the download when it is started.
        public ModelState AfterStart { get; set; } = ModelState.Ready;

        public volatile bool Fails;

        // The moments that were looked at, as numbers of frames.
        public ConcurrentQueue<float> Seen { get; } = [];

        public Action? Entered { get; set; }

        public void Close() => _open.Reset();

        public void Open() => _open.Set();

        public ModelStatus GetStatus()
            => new(_state, 40, 100, _state == ModelState.Failed ? new RuntimeComponentFailure(RuntimeComponentFailureKind.Offline, "No network.") : null);

        public void Start() => State = AfterStart;

        public Task<bool> InstallAsync(CancellationToken cancellationToken)
        {
            State = AfterStart;
            return Task.FromResult(_state == ModelState.Ready);
        }

        public void Cancel() => State = ModelState.Missing;

        IFrameMotionModel IFrameMotionModelSource.Open() => new Model(this);

        public void Dispose()
        {
        }

        private sealed class Model(Models owner) : IFrameMotionModel
        {
            public FrameMotion Find(VideoFramePair pair, float time)
            {
                if (!owner._open.Wait(s_limit))
                    throw new TimeoutException("The test did not let the model go on.");
                if (owner.Fails)
                    throw new InvalidOperationException("The model fails.");
                Assert.That(pair.Before!.GetRow<Bgra8888>(MovingSquareVideo.Height / 2)[MovingSquareVideo.LeftOf(pair.Frame)].G, Is.EqualTo(220));
                owner.Seen.Enqueue(pair.Frame + time);
                owner.Entered?.Invoke();
                return FrameWarpTests.CreateMotion(time);
            }

            public void Dispose()
            {
            }
        }
    }

    private sealed class HookedTime : TimeProvider
    {
        private readonly FakeTimeProvider _time = new();

        public volatile Action? BeforeReading;

        public override long TimestampFrequency => _time.TimestampFrequency;

        public void Advance(TimeSpan delta) => _time.Advance(delta);

        public override long GetTimestamp()
        {
            BeforeReading?.Invoke();
            return _time.GetTimestamp();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => _time.CreateTimer(callback, state, dueTime, period);
    }

    // Lays the two frames over each other, and makes them opaque as macOS does.
    private sealed class Live(Action? disposed = null) : ILiveInterpolator
    {
        public Bitmap[] Make(Bitmap before, Bitmap after, ReadOnlySpan<float> times)
        {
            var made = new Bitmap[times.Length];
            for (int i = 0; i < made.Length; i++)
            {
                made[i] = FrameMixer.Mix(before, after, (int)(times[i] * FrameMoment.Phases));
                foreach (ref Bgra8888 pixel in made[i].GetPixelSpan<Bgra8888>())
                    pixel.A = 255;
            }

            return made;
        }

        public void Dispose() => disposed?.Invoke();
    }
}
