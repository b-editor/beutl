using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Mattes;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.RuntimeComponents;
using SkiaSharp;

namespace Beutl.UnitTests.Matting;

// What works through a whole video ahead of the preview. The videos have 30 frames, and frame n has the brightness that tells n.
[TestFixture]
public sealed class BackgroundMatteAnalysisTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(30);
    private string _folder = null!;
    private NumberedDecoder _decoder = null!;

    [SetUp]
    public void SetUp()
    {
        _decoder = new NumberedDecoder();
        _folder = Directory.CreateTempSubdirectory("beutl_analysis_").FullName;
        File.WriteAllText(VideoPath, "a video");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    private string VideoPath => Path.Combine(_folder, "clip.numbered");

    private string ProjectFolder => Path.Combine(_folder, "project");

    [Test]
    public void Frames_are_made_from_the_playhead_to_the_end_and_then_from_the_start()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());

        analysis.SetPlayhead(5);
        analysis.Want(MatteFrameSet.Range(0, 8));
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(models.Seen, Is.EqualTo(new[] { 5, 6, 7, 0, 1, 2, 3, 4 }));
            Assert.That(analysis.Status.MadeFrames, Is.EqualTo(8));
            Assert.That(analysis.Status.WantedFrames, Is.EqualTo(8));
            Assert.That(analysis.Status.Remaining, Is.EqualTo(TimeSpan.Zero));
        });
    }

    [Test]
    public void Stopping_keeps_what_was_made_and_going_on_makes_the_rest_once()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());
        models.Entered = () =>
        {
            if (models.Calls == 3)
                analysis.Stop();
        };

        analysis.Want(MatteFrameSet.Range(0, 10));
        WaitFor(service, () => analysis.Status is { State: MediaAnalysisState.Stopped, MadeFrames: 3 });
        int seenAtStop = models.Seen.Count;
        analysis.Resume();
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(seenAtStop, Is.EqualTo(3));
            Assert.That(models.Seen, Is.EqualTo(Enumerable.Range(0, 10)));
        });
    }

    [Test]
    public void A_stopped_analysis_is_not_started_by_the_preview()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());
        analysis.Stop();

        analysis.Want(MatteFrameSet.Range(0, 10));
        BackgroundMatte? drawn = service.FindForFile(new MediaFrame(VideoPath, 4), Request());
        // A render of its own still gets the frame, after which the worker has served what was asked before.
        service.FindForFile(new MediaFrame(VideoPath, 20), Request(waits: true, reducesFlicker: false));

        Assert.Multiple(() =>
        {
            Assert.That(drawn, Is.Null);
            Assert.That(models.Seen, Is.EqualTo(new[] { 20 }));
        });
    }

    [Test]
    public void A_failure_stops_the_analysis_until_it_is_tried_again()
    {
        using var models = new Models { Fails = true };
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());

        analysis.Want(MatteFrameSet.Range(0, 3));
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Failed);
        int calls = models.Calls;
        string message = analysis.Status.Failure!.Message;
        models.Fails = false;
        analysis.Retry();
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(calls, Is.EqualTo(1), "nothing is tried again by itself");
            Assert.That(message, Is.EqualTo("The model fails."));
            Assert.That(analysis.Status.Failure, Is.Null);
            Assert.That(models.Seen, Is.EqualTo(new[] { 0, 1, 2 }));
        });
    }

    [Test]
    public void The_model_is_downloaded_first_and_the_analysis_says_how_far_that_is()
    {
        using var models = new Models { State = MatteModelDownloadState.Missing, AfterAsking = MatteModelDownloadState.Downloading };
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());

        analysis.Want(MatteFrameSet.Range(0, 3));
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Installing);
        BackgroundMatteAnalysisStatus installing = analysis.Status;
        models.Change(MatteModelDownloadState.Ready);
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(installing.DownloadedBytes, Is.EqualTo(62));
            Assert.That(installing.DownloadSize, Is.EqualTo(134));
            Assert.That(models.Asked, Is.EqualTo(new[] { false }), "the model came by itself, not by the user");
        });
    }

    [Test]
    public void A_download_that_failed_is_not_started_again_until_the_user_tries_again()
    {
        using var models = new Models { State = MatteModelDownloadState.Missing, AfterAsking = MatteModelDownloadState.Failed };
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());

        analysis.Want(MatteFrameSet.Range(0, 3));
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Failed);
        RuntimeComponentFailure? failure = analysis.Status.Failure!.Download;
        service.FindForFile(new MediaFrame(VideoPath, 1), Request());
        service.FindForFile(new MediaFrame(VideoPath, 2), Request());
        int askedBefore = models.Asked.Count;
        models.AfterAsking = MatteModelDownloadState.Ready;
        analysis.Retry();
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Kind, Is.EqualTo(RuntimeComponentFailureKind.Offline));
            Assert.That(askedBefore, Is.EqualTo(1));
            Assert.That(models.Asked, Is.EqualTo(new[] { false, true }));
        });
    }

    [Test]
    public void Stopping_cancels_the_download_and_going_on_asks_for_it_again()
    {
        using var models = new Models { State = MatteModelDownloadState.Missing, AfterAsking = MatteModelDownloadState.Downloading };
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());
        analysis.Want(MatteFrameSet.Range(0, 3));
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Installing);

        analysis.Stop();
        MediaAnalysisState stopped = analysis.Status.State;
        int canceled = models.Canceled;
        models.AfterAsking = MatteModelDownloadState.Ready;
        analysis.Resume();
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(stopped, Is.EqualTo(MediaAnalysisState.Stopped));
            Assert.That(canceled, Is.EqualTo(1));
            Assert.That(models.Asked, Is.EqualTo(new[] { false, true }));
        });
    }

    // Nothing was found there, and this computer finds something in a frame that it makes for the other accuracy.
    [Test]
    public void What_this_computer_finds_takes_the_place_of_what_another_one_did_not_find()
    {
        using (var mac = new Models { Name = MatteModelNames.Vision, Lost = [0, 1, 2] })
        using (BackgroundMatteService service = Create(mac))
        {
            for (int i = 0; i < 3; i++)
                service.FindForFile(new MediaFrame(VideoPath, i), Request(waits: true, reducesFlicker: false));
        }

        using var models = new Models { HighName = MatteModelNames.BiRefNet, Lost = [0, 2] };
        using BackgroundMatteService here = Create(models);
        using IBackgroundMatteAnalysis analysis = here.Open(Subject());
        analysis.Want(MatteFrameSet.Range(0, 3));
        WaitFor(here, () => analysis.Status.FoundNoSubject);
        int seenBefore = models.Seen.Count;

        here.FindForFile(
            new MediaFrame(VideoPath, 1), Request(waits: true, reducesFlicker: false) with { Accuracy = BackgroundRemovalAccuracy.High });
        WaitFor(here, () => analysis.Status is { State: MediaAnalysisState.Done, FoundNoSubject: false });
        BackgroundMatte? shown = here.FindForFile(new MediaFrame(VideoPath, 1), Request(reducesFlicker: false));

        Assert.Multiple(() =>
        {
            Assert.That(seenBefore, Is.Zero);
            Assert.That(shown?.Values[0], Is.EqualTo(Model.ValueOf(1)));
            Assert.That(models.Seen, Is.SupersetOf(new[] { 0, 1, 2 }), "All of it is made here.");
        });
    }

    // Another program can cut the file of the mattes off while it is open, except on Windows, which does not let it.
    [Test]
    [Platform(Exclude = "Win")]
    public async Task Mattes_that_are_gone_from_the_file_are_made_again()
    {
        BackgroundMatteWanted[] wanted = [new(Subject(), MatteFrameSet.Range(0, 5))];
        using (var there = new Models())
        using (BackgroundMatteService service = Create(there))
            (await service.PrepareAsync(wanted, null, CancellationToken.None).WaitAsync(s_limit)).Dispose();

        using var models = new Models();
        using BackgroundMatteService again = Create(models);
        // It has the file open from here on.
        await again.EstimateAsync(wanted, CancellationToken.None);
        string file = Directory.GetFiles(Path.Combine(ProjectFolder, ".beutl", "mattes")).Single();
        using (Microsoft.Win32.SafeHandles.SafeFileHandle handle
            = File.OpenHandle(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            RandomAccess.SetLength(handle, 8);
        }

        (await again.PrepareAsync(wanted, null, CancellationToken.None).WaitAsync(s_limit)).Dispose();
        BackgroundMatte? shown = again.FindForFile(new MediaFrame(VideoPath, 3), Request(waits: true, reducesFlicker: false));

        Assert.That(shown?.Values[0], Is.EqualTo(Model.ValueOf(3)));
    }

    [Test]
    public async Task A_preparation_of_no_frames_is_done()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);

        (await service.PrepareAsync([new(Subject(), MatteFrameSet.Empty)], null, CancellationToken.None).WaitAsync(s_limit)).Dispose();

        Assert.That(models.Seen, Is.Empty);
    }

    // The project can come from a computer that has made every matte, and this one can be offline.
    [Test]
    public async Task An_export_that_has_every_matte_downloads_nothing()
    {
        BackgroundMatteWanted[] wanted = [new(Subject(), MatteFrameSet.Range(0, 5))];
        using (var there = new Models())
        using (BackgroundMatteService service = Create(there))
            (await service.PrepareAsync(wanted, null, CancellationToken.None).WaitAsync(s_limit)).Dispose();

        using var models = new Models { State = MatteModelDownloadState.Missing, AfterAsking = MatteModelDownloadState.Failed };
        using BackgroundMatteService again = Create(models);
        (await again.PrepareAsync(wanted, null, CancellationToken.None).WaitAsync(s_limit)).Dispose();

        Assert.That(models.Asked, Is.Empty);
    }

    [Test]
    public async Task Stopping_in_the_editor_leaves_the_download_to_the_export_that_waits_for_it()
    {
        using var models = new Models { State = MatteModelDownloadState.Missing, AfterAsking = MatteModelDownloadState.Downloading };
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());
        analysis.Want(MatteFrameSet.Range(0, 3));
        Task<IDisposable> preparing = service.PrepareAsync([new(Subject(), MatteFrameSet.Range(0, 3))], null, CancellationToken.None);
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Installing);

        analysis.Stop();
        int canceled = models.Canceled;
        models.Change(MatteModelDownloadState.Ready);
        (await preparing.WaitAsync(s_limit)).Dispose();

        Assert.That((canceled, models.Seen.Count), Is.EqualTo((0, 3)));
    }

    // The files that were being written are put away first.
    [Test]
    public void Going_on_while_the_stopped_download_still_ends_starts_the_next_one()
    {
        using var models = new Models
        {
            State = MatteModelDownloadState.Missing,
            AfterAsking = MatteModelDownloadState.Downloading,
            EndsLater = true,
        };
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());
        analysis.Want(MatteFrameSet.Range(0, 3));
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Installing);

        analysis.Stop();
        analysis.Resume();
        // The worker has looked at the analysis once it has made this one.
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Installing);
        models.AfterAsking = MatteModelDownloadState.Ready;
        models.Change(MatteModelDownloadState.Missing);
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        Assert.That(models.Asked, Is.EqualTo(new[] { false, true }));
    }

    // Both accuracies need the same files.
    [Test]
    public void Stopping_keeps_the_download_that_an_analysis_with_the_other_accuracy_needs()
    {
        using var models = new Models { State = MatteModelDownloadState.Downloading, HighName = MatteModelNames.BiRefNet };
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis standard = service.Open(Subject());
        using IBackgroundMatteAnalysis high = service.Open(Subject() with { Accuracy = BackgroundRemovalAccuracy.High });
        standard.Want(MatteFrameSet.Range(0, 3));
        high.Want(MatteFrameSet.Range(0, 3));
        WaitFor(service, () => new[] { standard, high }.Any(item => item.Status.State == MediaAnalysisState.Installing)
            && new[] { standard, high }.All(item => item.Status.State != MediaAnalysisState.Running));

        standard.Stop();
        int afterOne = models.Canceled;
        high.Stop();

        Assert.That((afterOne, models.Canceled), Is.EqualTo((0, 1)));
    }

    [Test]
    public void A_file_that_takes_the_place_of_another_is_analysed_anew()
    {
        using var models = new Models { Lost = [.. Enumerable.Range(0, 5)] };
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());
        analysis.Want(MatteFrameSet.Range(0, 3));
        WaitFor(service, () => analysis.Status.FoundNoSubject);

        models.Lost.Clear();
        File.WriteAllText(VideoPath, "another video");
        BackgroundMatte? output = service.FindForFile(new MediaFrame(VideoPath, 1), Request(waits: true));
        WaitFor(service, () => analysis.Status is { State: MediaAnalysisState.Done, FoundNoSubject: false });

        Assert.That(output?.Values[0], Is.EqualTo(Model.ValueOf(1)));
    }

    [Test]
    public void A_failure_with_the_file_that_was_replaced_is_none_of_the_new_one()
    {
        using var gate = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        using var models = new Models { Fails = true, Gate = gate };
        models.Entered = entered.Set;
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());
        analysis.Want(MatteFrameSet.Range(0, 3));
        Assert.That(entered.Wait(s_limit), Is.True);

        // The preview draws the new file while the model still has a frame of the first one, with which it fails.
        models.Fails = false;
        File.WriteAllText(VideoPath, "another video");
        service.FindForFile(new MediaFrame(VideoPath, 20), Request(reducesFlicker: false));
        gate.Set();
        WaitFor(service, () => analysis.Status.State is MediaAnalysisState.Done or MediaAnalysisState.Failed);

        Assert.That(analysis.Status.State, Is.EqualTo(MediaAnalysisState.Done));
    }

    // The export fails with an analysis that the user had stopped before.
    [Test]
    public async Task Trying_again_after_an_export_failed_goes_on_with_a_stopped_analysis()
    {
        using var models = new Models { Fails = true };
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());
        analysis.Stop();
        analysis.Want(MatteFrameSet.Range(0, 3));
        await Assert.ThrowsAsync<BackgroundMatteException>(
            () => service.PrepareAsync([new(Subject(), MatteFrameSet.Range(0, 3))], null, CancellationToken.None).WaitAsync(s_limit));
        MediaAnalysisState failed = analysis.Status.State;

        models.Fails = false;
        analysis.Retry();
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        Assert.That(failed, Is.EqualTo(MediaAnalysisState.Failed));
    }

    [Test]
    public void A_download_that_the_user_cancels_elsewhere_stops_the_analysis()
    {
        using var models = new Models { State = MatteModelDownloadState.Missing, AfterAsking = MatteModelDownloadState.Downloading };
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());
        analysis.Want(MatteFrameSet.Range(0, 3));
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Installing);

        models.Change(MatteModelDownloadState.Missing);
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Stopped);

        Assert.That(models.Seen, Is.Empty);
    }

    [Test]
    public void The_video_under_the_playhead_comes_first_and_the_others_wait()
    {
        string other = Path.Combine(_folder, "other.numbered");
        // Its frames are one brighter, which tells the two apart.
        File.WriteAllText(other, "a brighter video");
        using var gate = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        using var models = new Models { Gate = gate };
        models.Entered = entered.Set;
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis first = service.Open(Subject());
        using IBackgroundMatteAnalysis second = service.Open(Subject(other));

        first.Want(MatteFrameSet.Range(10, 13));
        Assert.That(entered.Wait(s_limit), Is.True);
        second.Want(MatteFrameSet.Range(0, 3));
        second.SetPlayhead(0);
        MediaAnalysisState running = first.Status.State;
        MediaAnalysisState waiting = second.Status.State;
        gate.Set();
        WaitFor(service, () => first.Status.State == MediaAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(running, Is.EqualTo(MediaAnalysisState.Running));
            Assert.That(waiting, Is.EqualTo(MediaAnalysisState.Waiting));
            Assert.That(models.Seen, Is.EqualTo(new[] { 10, 1, 2, 3, 11, 12 }));
        });
    }

    [Test]
    public void Owners_of_one_file_share_its_analysis_and_only_new_frames_are_made()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis first = service.Open(Subject());
        first.Want(MatteFrameSet.Range(0, 4));
        WaitFor(service, () => first.Status.State == MediaAnalysisState.Done);

        using IBackgroundMatteAnalysis second = service.Open(Subject());
        second.Want(MatteFrameSet.Range(2, 6));
        WaitFor(service, () => first.Status is { State: MediaAnalysisState.Done, WantedFrames: 6 });
        // The element of the first one is extended.
        first.Want(MatteFrameSet.Range(0, 8));
        WaitFor(service, () => second.Status is { State: MediaAnalysisState.Done, WantedFrames: 8 });

        Assert.That(models.Seen, Is.EqualTo(Enumerable.Range(0, 8)));
    }

    [Test]
    public void A_video_in_which_no_subject_is_found_anywhere_is_drawn_as_it_is()
    {
        using var models = new Models { Lost = { 0, 1, 2, 3, 4 } };
        using BackgroundMatteService service = Create(models);
        using var added = new ManualResetEventSlim();
        service.MatteAdded += (_, _) => added.Set();
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());

        analysis.Want(MatteFrameSet.Range(0, 3));
        WaitFor(service, () => analysis.Status.FoundNoSubject);
        Assert.That(added.Wait(s_limit), Is.True);
        BackgroundMatte? drawn = service.FindForFile(new MediaFrame(VideoPath, 1), Request());
        BackgroundMatte? written = service.FindForFile(new MediaFrame(VideoPath, 1), Request(waits: true));

        Assert.Multiple(() =>
        {
            Assert.That(drawn, Is.Null);
            Assert.That(written, Is.Null);
        });
    }

    [Test]
    public void A_single_frame_without_a_subject_stays_empty()
    {
        using var models = new Models { Lost = { 1 } };
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());

        analysis.Want(MatteFrameSet.Range(0, 3));
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);
        BackgroundMatte? matte = service.FindForFile(new MediaFrame(VideoPath, 1), Request(reducesFlicker: false));

        Assert.Multiple(() =>
        {
            Assert.That(analysis.Status.FoundNoSubject, Is.False);
            Assert.That(matte!.Values[0], Is.Zero);
        });
    }

    [Test]
    public void No_subject_is_known_again_when_the_scene_is_opened_again()
    {
        using (var models = new Models { Lost = { 0, 1, 2 } })
        using (BackgroundMatteService service = Create(models))
        using (IBackgroundMatteAnalysis analysis = service.Open(Subject()))
        {
            analysis.Want(MatteFrameSet.Range(0, 3));
            WaitFor(service, () => analysis.Status.FoundNoSubject);
        }

        using var later = new Models();
        using BackgroundMatteService again = Create(later);
        using IBackgroundMatteAnalysis reopened = again.Open(Subject());
        reopened.Want(MatteFrameSet.Range(0, 3));
        WaitFor(again, () => reopened.Status.FoundNoSubject);

        Assert.That(later.Seen, Is.Empty);
    }

    [Test]
    public void An_image_in_which_nothing_is_found_is_drawn_as_it_is()
    {
        string image = Path.Combine(_folder, "picture.png");
        using (Bitmap picture = Gray(4))
            picture.Save(image, EncodedImageFormat.Png);
        using var models = new Models { Lost = { 4 } };
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(
            new BackgroundMatteSubject(image, default, true, ProjectFolder, BackgroundRemovalAccuracy.Standard));

        analysis.Want(MatteFrameSet.Range(0, 1));
        WaitFor(service, () => analysis.Status.FoundNoSubject);

        Assert.That(service.FindForFile(new MediaFrame(image, null), Request(waits: true)), Is.Null);
    }

    // What a Mac made with the model of macOS, taken to a computer that has none.
    [Test]
    public void Mattes_of_another_computers_model_count_only_while_they_have_every_wanted_frame()
    {
        using (var mac = new Models { Name = MatteModelNames.Vision, Offset = 1 })
        using (BackgroundMatteService service = Create(mac))
        {
            for (int i = 0; i < 4; i++)
                service.FindForFile(new MediaFrame(VideoPath, i), Request(waits: true, reducesFlicker: false));
        }

        using var models = new Models();
        using BackgroundMatteService here = Create(models);
        using IBackgroundMatteAnalysis analysis = here.Open(Subject());
        analysis.Want(MatteFrameSet.Range(0, 4));
        WaitFor(here, () => analysis.Status.State == MediaAnalysisState.Done);
        int madeForWhatIsThere = models.Seen.Count;

        analysis.Want(MatteFrameSet.Range(0, 6));
        WaitFor(here, () => analysis.Status is { State: MediaAnalysisState.Done, WantedFrames: 6 });

        Assert.Multiple(() =>
        {
            Assert.That(madeForWhatIsThere, Is.Zero);
            Assert.That(models.Seen, Is.EquivalentTo(Enumerable.Range(0, 6)), "all of it is made here now");
            for (int i = 0; i < 6; i++)
            {
                BackgroundMatte? matte = here.FindForFile(new MediaFrame(VideoPath, i), Request(reducesFlicker: false));
                Assert.That(matte!.Values[0], Is.EqualTo(Model.ValueOf(i)), $"frame {i} comes from this computer's model");
            }
        });
    }

    [Test]
    public async Task An_export_of_a_video_that_was_half_analysed_elsewhere_takes_every_frame_from_this_computers_model()
    {
        using (var mac = new Models { Name = MatteModelNames.Vision, Offset = 1 })
        using (BackgroundMatteService service = Create(mac))
        {
            for (int i = 0; i < 3; i++)
                service.FindForFile(new MediaFrame(VideoPath, i), Request(waits: true, reducesFlicker: false));
        }

        using var models = new Models();
        using BackgroundMatteService here = Create(models);
        using IDisposable prepared = await here.PrepareAsync(
            [new BackgroundMatteWanted(Subject(), MatteFrameSet.Range(0, 6))], null, CancellationToken.None)
            .WaitAsync(s_limit);
        int seenBeforeTheRender = models.Seen.Count;

        Assert.Multiple(() =>
        {
            Assert.That(seenBeforeTheRender, Is.EqualTo(6));
            for (int i = 0; i < 6; i++)
            {
                BackgroundMatte? matte = here.FindForFile(new MediaFrame(VideoPath, i), Request(waits: true, reducesFlicker: false));
                Assert.That(matte!.Values[0], Is.EqualTo(Model.ValueOf(i)));
            }

            Assert.That(models.Seen, Has.Count.EqualTo(6), "the render made nothing of its own");
        });
    }

    [Test]
    public async Task A_preparation_makes_its_frames_and_reports_how_far_it_is()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        var reported = new ConcurrentQueue<BackgroundMattePreparationProgress>();

        using IDisposable prepared = await service.PrepareAsync(
            [new BackgroundMatteWanted(Subject(), MatteFrameSet.Range(2, 6))], new Reports(reported), CancellationToken.None)
            .WaitAsync(s_limit);

        Assert.Multiple(() =>
        {
            Assert.That(models.Seen, Is.EqualTo(new[] { 2, 3, 4, 5 }));
            Assert.That(reported.Last().MadeFrames, Is.EqualTo(4));
            Assert.That(reported.Last().WantedFrames, Is.EqualTo(4));
        });
    }

    [Test]
    public async Task A_preparation_goes_on_though_the_user_stopped_the_analysis()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());
        analysis.Stop();
        analysis.Want(MatteFrameSet.Range(0, 8));

        using IDisposable prepared = await service.PrepareAsync(
            [new BackgroundMatteWanted(Subject(), MatteFrameSet.Range(2, 4))], null, CancellationToken.None)
            .WaitAsync(s_limit);

        Assert.Multiple(() =>
        {
            Assert.That(models.Seen, Is.EqualTo(new[] { 2, 3 }), "only what the export draws");
            Assert.That(analysis.Status.State, Is.EqualTo(MediaAnalysisState.Stopped));
        });
    }

    [Test]
    public async Task A_preparation_that_is_canceled_wants_nothing_more()
    {
        using var gate = new ManualResetEventSlim();
        using var canceled = new CancellationTokenSource();
        using var models = new Models { Gate = gate };
        models.Entered = canceled.Cancel;
        using BackgroundMatteService service = Create(models);

        Task<IDisposable> preparing = service.PrepareAsync(
            [new BackgroundMatteWanted(Subject(), MatteFrameSet.Range(0, 20))], null, canceled.Token);

        await Assert.ThrowsAsync(Is.InstanceOf<OperationCanceledException>(), async () => await preparing.WaitAsync(s_limit));
        gate.Set();
        // The frame that was being made is done, and no more: what is asked next comes right after it.
        service.FindForFile(new MediaFrame(VideoPath, 25), Request(waits: true, reducesFlicker: false));
        Assert.That(models.Seen, Is.EqualTo(new[] { 0, 25 }));
    }

    [Test]
    public async Task A_preparation_that_cannot_go_on_fails_with_the_reason()
    {
        using var models = new Models { Fails = true };
        using BackgroundMatteService service = Create(models);

        BackgroundMatteException? thrown = await Assert.ThrowsAsync<BackgroundMatteException>(
            async () => await service.PrepareAsync(
                [new BackgroundMatteWanted(Subject(), MatteFrameSet.Range(0, 3))], null, CancellationToken.None)
                .WaitAsync(s_limit));

        Assert.That(thrown!.Message, Is.EqualTo("The model fails."));
    }

    // As the last frames of a file that has fewer than it tells of.
    [Test]
    public async Task Frames_that_cannot_be_read_do_not_keep_an_analysis_or_an_export_from_ending()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        _decoder.Unreadable = [8, 9];
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());
        var wanted = new BackgroundMatteWanted(Subject(), MatteFrameSet.Range(0, 10));

        analysis.Want(wanted.Frames);
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);
        BackgroundMatteEstimate estimate = await service.EstimateAsync([wanted], CancellationToken.None);
        (await service.PrepareAsync([wanted], null, CancellationToken.None).WaitAsync(s_limit)).Dispose();
        int[] seen = [.. models.Seen];
        // They were not taken for frames without a subject, and the next export asks for them again.
        _decoder.Unreadable = [];
        (await service.PrepareAsync([wanted], null, CancellationToken.None).WaitAsync(s_limit)).Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(estimate.MissingFrames, Is.Zero);
            Assert.That(seen, Is.EqualTo(Enumerable.Range(0, 8)));
            Assert.That(models.Seen, Is.EqualTo(Enumerable.Range(0, 10)));
        });
    }

    [Test]
    public async Task An_estimate_counts_the_frames_that_have_no_matte()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());
        analysis.Want(MatteFrameSet.Range(0, 3));
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        BackgroundMatteEstimate estimate = await service.EstimateAsync(
            [new BackgroundMatteWanted(Subject(), MatteFrameSet.Range(0, 5))], CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(estimate.MissingFrames, Is.EqualTo(2));
            Assert.That(estimate.Time, Is.Not.Null);
        });
    }

    [Test]
    public void Closing_the_last_owner_stops_the_analysis()
    {
        using var gate = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        using var models = new Models { Gate = gate };
        models.Entered = entered.Set;
        using BackgroundMatteService service = Create(models);
        IBackgroundMatteAnalysis analysis = service.Open(Subject());
        analysis.Want(MatteFrameSet.Range(0, 20));
        Assert.That(entered.Wait(s_limit), Is.True);

        analysis.Dispose();
        gate.Set();
        service.FindForFile(new MediaFrame(VideoPath, 25), Request(waits: true, reducesFlicker: false));

        Assert.That(models.Seen, Is.EqualTo(new[] { 0, 25 }));
    }

    private static void WaitFor(BackgroundMatteService service, Func<bool> condition)
    {
        using var changed = new SemaphoreSlim(0);
        EventHandler handler = (_, _) => changed.Release();
        service.AnalysesChanged += handler;
        try
        {
            while (!condition())
                Assert.That(changed.Wait(s_limit), Is.True, "the analysis did not get there");
        }
        finally
        {
            service.AnalysesChanged -= handler;
        }
    }

    private BackgroundMatteSubject Subject(string? path = null)
        => new(path ?? VideoPath, default, false, ProjectFolder, BackgroundRemovalAccuracy.Standard);

    private BackgroundMatteRequest Request(bool waits = false, bool reducesFlicker = true)
        => new(ProjectFolder, BackgroundRemovalAccuracy.Standard, reducesFlicker, waits, CancellationToken.None);

    private BackgroundMatteService Create(Models models)
    {
        var decoders = new DecoderRegistry(new());
        decoders.Register(_decoder);
        return new BackgroundMatteService(models, () => decoders, Path.Combine(_folder, "cache"));
    }

    private static Bitmap Gray(int number)
    {
        var bitmap = new Bitmap(64, 36);
        byte level = (byte)(number * 6);
        bitmap.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(level, level, level, 255));
        return bitmap;
    }

    private sealed class Reports(ConcurrentQueue<BackgroundMattePreparationProgress> reported)
        : IProgress<BackgroundMattePreparationProgress>
    {
        public void Report(BackgroundMattePreparationProgress value) => reported.Enqueue(value);
    }

    private sealed class Model(Models owner) : IMatteModel
    {
        public static byte ValueOf(int number) => (byte)(200 + number);

        public BackgroundMatte Find(SKBitmap picture)
        {
            bool fails = owner.Fails;
            owner.CountCall();
            owner.Entered?.Invoke();
            owner.Gate?.Wait(s_limit);
            if (fails)
                throw new InvalidOperationException("The model fails.");
            int number = (int)Math.Round(picture.GetPixelSpan()[0] / 6d);
            owner.Seen.Enqueue(number);
            return new BackgroundMatte(2, 1, [owner.Lost.Contains(number) ? (byte)0 : (byte)(ValueOf(number) + owner.Offset), 0]);
        }

        public void Dispose()
        {
        }
    }

    [Test]
    public void Replacing_the_video_while_a_frame_is_being_analyzed_restarts_cleanly()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject());
        int replaced = 0;
        models.Entered = () =>
        {
            if (Interlocked.Exchange(ref replaced, 1) == 0)
            {
                File.WriteAllText(VideoPath, "a brighter video");
                // Triggers ResetIfReplaced on another thread while Analyze() is inside Do(job).
                _ = service.FindForFile(new MediaFrame(VideoPath, 0), Request());
            }
        };

        analysis.Want(MatteFrameSet.Range(0, 6));
        WaitFor(service, () => analysis.Status.State == MediaAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(replaced, Is.EqualTo(1));
            Assert.That(service.StepErrorCount, Is.Zero, "replacing the video mid-analysis must not throw in TryStep");
            Assert.That(analysis.Status.Failure, Is.Null);
            Assert.That(analysis.Status.MadeFrames, Is.EqualTo(6));
        });
    }

    private sealed class Models : IMatteModelSource
    {
        private int _calls;
        private volatile MatteModelDownloadState _state = MatteModelDownloadState.Ready;

        public string Name { get; init; } = MatteModelNames.BiRefNetForStandard;

        // The model of the accuracy High, where it is another one.
        public string? HighName { get; init; }

        public byte Offset { get; init; }

        public HashSet<int> Lost { get; init; } = [];

        public bool Fails { get; set; }

        public ManualResetEventSlim? Gate { get; init; }

        public Action? Entered { get; set; }

        public ConcurrentQueue<int> Seen { get; } = new();

        public int Calls => Volatile.Read(ref _calls);

        public MatteModelDownloadState State
        {
            get => _state;
            init => _state = value;
        }

        // What the download is like once it has been asked for.
        public MatteModelDownloadState AfterAsking { get; set; } = MatteModelDownloadState.Ready;

        // Whether each asking was the user's.
        public ConcurrentQueue<bool> Asked { get; } = new();

        public int Canceled { get; private set; }

        // Whether a download that is canceled goes on until the test ends it.
        public bool EndsLater { get; init; }

        public event Action? DownloadChanged;

        public void CountCall() => Interlocked.Increment(ref _calls);

        public void Change(MatteModelDownloadState state)
        {
            _state = state;
            DownloadChanged?.Invoke();
        }

        public string? GetName(BackgroundRemovalAccuracy accuracy)
            => accuracy == BackgroundRemovalAccuracy.High && HighName != null ? HighName : Name;

        public IMatteModel? TryGet(string name) => _state == MatteModelDownloadState.Ready ? new Model(this) : null;

        public IMatteModel Get(string name, CancellationToken cancellationToken) => new Model(this);

        public MatteModelDownload GetDownload(string name)
            => new(
                _state, 62, 134,
                _state == MatteModelDownloadState.Failed
                    ? new RuntimeComponentFailure(RuntimeComponentFailureKind.Offline, "No connection.")
                    : null);

        public MatteModelDownload Download(string name, bool isAskedFor)
        {
            Asked.Enqueue(isAskedFor);
            Change(AfterAsking);
            return GetDownload(name);
        }

        public void CancelDownload(string name)
        {
            Canceled++;
            if (!EndsLater)
                Change(MatteModelDownloadState.Missing);
        }

        public void Dispose()
        {
        }
    }

    private sealed class NumberedDecoder : IDecoderInfo
    {
        public string Name => "Numbered";

        public int[] Unreadable { get; set; } = [];

        public MediaReader? Open(string file, MediaOptions options) => IsSupported(file)
            ? new NumberedReader(this, File.ReadAllText(file).Contains("brighter") ? 1 : 0)
            : null;

        public bool IsSupported(string file) => Path.GetExtension(file) == ".numbered";

        public IEnumerable<string> VideoExtensions() => [".numbered"];

        public IEnumerable<string> AudioExtensions() => [];
    }

    private sealed class NumberedReader(NumberedDecoder decoder, int step) : MediaReader
    {
        private const int FrameCount = 30;

        public override VideoStreamInfo VideoInfo { get; }
            = new("test", FrameCount, new PixelSize(64, 36), new Rational(30, 1));

        public override AudioStreamInfo AudioInfo => throw new NotSupportedException();

        public override bool HasVideo => true;

        public override bool HasAudio => false;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            image = frame is >= 0 and < FrameCount && !decoder.Unreadable.Contains(frame)
                ? Ref<Bitmap>.Create(Gray(frame + step))
                : null;
            return image != null;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
            => throw new NotSupportedException();
    }
}
