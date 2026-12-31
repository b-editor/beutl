using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Mattes;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.Serialization;
using Microsoft.Extensions.Time.Testing;
using SkiaSharp;

namespace Beutl.UnitTests.Matting;

// The picked subjects. The videos have 30 frames, and frame n has the brightness that tells n. The tracker puts a square where the
// subject was clicked and says on which frames it is not there, and the matte model gives the number of the frame that it looked at.
[TestFixture]
public sealed partial class BackgroundMatteSubjectTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(30);
    private string _folder = null!;
    private NumberedDecoder _decoder = null!;

    [SetUp]
    public void SetUp()
    {
        _decoder = new NumberedDecoder();
        _folder = Directory.CreateTempSubdirectory("beutl_subjects_").FullName;
        File.WriteAllText(VideoPath, "a video");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    private string VideoPath => Path.Combine(_folder, "clip.numbered");

    private string ProjectFolder => Path.Combine(_folder, "project");

    [Test]
    public void The_anchor_at_or_before_a_frame_rules_it_and_else_the_first()
    {
        SubjectAnchors anchors = SubjectAnchors.Of(Picks((5, 0), (12, 0), (8, 1)), isStill: false);
        int[] Ruling(int frame) => [.. anchors.Ruling(frame).Select(anchor => anchor.Frame)];

        Assert.Multiple(() =>
        {
            Assert.That(Ruling(0), Is.EqualTo(new[] { 5, 8 }));
            Assert.That(Ruling(5), Is.EqualTo(new[] { 5, 8 }));
            Assert.That(Ruling(11), Is.EqualTo(new[] { 5, 8 }));
            Assert.That(Ruling(12), Is.EqualTo(new[] { 12, 8 }));
            Assert.That(Ruling(29), Is.EqualTo(new[] { 12, 8 }));
        });
    }

    [Test]
    public void Clicks_that_only_take_away_make_no_anchor_and_an_image_has_its_one_picture()
    {
        var takenAway = new BackgroundRemovalPicks(
        [
            new BackgroundRemovalPick(3, 0.5f, 0.5f, false, 0),
            new BackgroundRemovalPick(7, 0.5f, 0.5f, true, 0),
        ]);

        Assert.Multiple(() =>
        {
            Assert.That(SubjectAnchors.Of(takenAway, isStill: false).Subjects.Single().Select(a => a.Frame), Is.EqualTo(new[] { 7 }));
            Assert.That(SubjectAnchors.Of(takenAway, isStill: true).IsEmpty, Is.True);
            Assert.That(SubjectAnchors.Of(Picks((0, 0)), isStill: true).IsEmpty, Is.False);
        });
    }

    [Test]
    public void A_correction_names_other_mattes_from_its_frame_on_and_numbers_do_not_matter()
    {
        SubjectAnchors before = SubjectAnchors.Of(Picks((0, 0), (0, 1)), isStill: false);
        SubjectAnchors corrected = SubjectAnchors.Of(Picks((0, 0), (0, 1), (10, 1)), isStill: false);
        SubjectAnchors renumbered = SubjectAnchors.Of(Picks((0, 7), (0, 3)), isStill: false);

        Assert.Multiple(() =>
        {
            Assert.That(corrected.GetSetName(9), Is.EqualTo(before.GetSetName(9)));
            Assert.That(corrected.GetSetName(10), Is.Not.EqualTo(before.GetSetName(10)));
            Assert.That(renumbered.GetSetName(0), Is.EqualTo(before.GetSetName(0)));
            Assert.That(corrected.SetNames.Count(), Is.EqualTo(2));
        });
    }

    [Test]
    public void The_matte_model_looks_at_a_square_around_the_subject_that_stays_inside_the_picture()
    {
        // A tall subject at the left edge of a 1280 x 720 picture, 8 x 64 of the mask's pixels.
        var logits = new float[ITrackerModel.MaskLength];
        for (int y = 64; y < 128; y++)
        {
            for (int x = 0; x < 8; x++)
                logits[(y * ITrackerModel.MaskSide) + x] = 1;
        }

        SKRectI area = SubjectMatte.FindArea(logits, 1280, 720)!.Value;

        Assert.Multiple(() =>
        {
            // 64 pixels of the mask are 180 of the picture, and 12 % on each side of that 224.
            Assert.That((area.Width, area.Height), Is.EqualTo((224, 224)));
            Assert.That(area.Left, Is.Zero);
            Assert.That(area.MidY, Is.InRange(268, 272));
            Assert.That(SubjectMatte.FindArea(new float[ITrackerModel.MaskLength], 1280, 720), Is.Null);
        });
    }

    [Test]
    public void The_first_click_takes_the_largest_good_candidate_and_later_ones_correct_it()
    {
        var model = new Tracker();
        using var frame = model.Encode(Gray(0).SKBitmap.Copy());

        TrackedMask one = SubjectTracker.Select(model, frame, [new SubjectClick(0.5f, 0.5f, true)]);
        TrackedMask two = SubjectTracker.Select(
            model, frame, [new SubjectClick(0.5f, 0.5f, true), new SubjectClick(0.6f, 0.5f, false)]);

        Assert.Multiple(() =>
        {
            Assert.That(Area(one), Is.EqualTo(Tracker.Area(Tracker.Large)), "not the best, which is small");
            Assert.That(Area(two), Is.EqualTo(Tracker.Area(Tracker.Small)), "the best one");
            Assert.That(model.Clicked.Select(c => (c.Clicks, c.HasPrior)), Is.EqualTo(new[] { (1, false), (1, false), (2, true) }));
        });
    }

    [Test]
    public void The_memory_has_the_anchor_first_and_the_last_frames_after_it()
    {
        var model = new Tracker();
        using var bitmap = Gray(0);
        using var picked = model.Encode(bitmap.SKBitmap);
        SubjectTracker tracker = SubjectTracker.Start(
            model, picked, TrackEntry.Of(SubjectTracker.Select(model, picked, [new SubjectClick(0.5f, 0.5f, true)])));

        for (int i = 1; i <= 20; i++)
        {
            using Bitmap next = Gray(i);
            using var frame = model.Encode(next.SKBitmap);
            tracker.Follow(frame);
        }

        int[][] memories = [.. model.Memories];
        int[][] pointers = [.. model.Pointers];
        Assert.Multiple(() =>
        {
            Assert.That(memories[0], Is.EqualTo(new[] { 0, 0, 0, 0, 0, 0, 0 }));
            Assert.That(memories[2], Is.EqualTo(new[] { 0, 0, 0, 0, 0, 1, 2 }));
            Assert.That(memories[19], Is.EqualTo(new[] { 0, 14, 15, 16, 17, 18, 19 }));
            Assert.That(pointers[19], Is.EqualTo(new[] { 0 }.Concat(Enumerable.Range(5, 15))));
        });
    }

    [Test]
    public void A_subject_is_followed_backwards_before_its_anchor_and_forwards_after_it()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        BackgroundRemovalPicks picks = Picks((5, 0));
        using IBackgroundMatteAnalysis analysis = service.Open(Subject(picks));

        analysis.Want(MatteFrameSet.Range(0, 10));
        WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(models.Tracker.Followed, Is.EqualTo(new[] { 4, 3, 2, 1, 0, 6, 7, 8, 9 }));
            Assert.That(analysis.Status.HiddenFrames.IsEmpty, Is.True);
            for (int i = 0; i < 10; i++)
            {
                BackgroundMatte matte = service.FindForFile(new MediaFrame(VideoPath, i), Request(picks))!;
                Assert.That(At(matte, 0.5f, 0.5f), Is.EqualTo(Model.ValueOf(i)), $"frame {i} is cut out by its own picture");
                Assert.That(At(matte, 0.05f, 0.05f), Is.Zero);
            }
        });
    }

    [Test]
    public void Subjects_on_one_video_are_followed_together_and_each_frame_is_looked_at_once()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        var picks = new BackgroundRemovalPicks(
        [
            new BackgroundRemovalPick(0, 0.25f, 0.5f, true, 0),
            new BackgroundRemovalPick(0, 0.75f, 0.5f, true, 1),
        ]);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject(picks));

        analysis.Want(MatteFrameSet.Range(0, 4));
        WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(models.Tracker.Followed, Is.EqualTo(new[] { 1, 1, 2, 2, 3, 3 }));
            Assert.That(models.Tracker.Encoded, Is.EqualTo(4));
            Assert.That(models.Found, Is.EqualTo(new[] { 0, 0, 1, 1, 2, 2, 3, 3 }), "each matte as soon as both are on its frame");
        });
    }

    [Test]
    public void Frames_without_the_subject_are_transparent_and_named()
    {
        using var models = new Models();
        models.Tracker.Hidden = [3, 4];
        using BackgroundMatteService service = Create(models);
        BackgroundRemovalPicks picks = Picks((0, 0));
        using IBackgroundMatteAnalysis analysis = service.Open(Subject(picks));

        analysis.Want(MatteFrameSet.Range(0, 7));
        WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(analysis.Status.HiddenFrames, Is.EqualTo(MatteFrameSet.Range(3, 5)));
            Assert.That(analysis.Status.FoundNoSubject, Is.False);
            Assert.That(service.FindForFile(new MediaFrame(VideoPath, 3), Request(picks))!.Values.ContainsAnyExcept((byte)0), Is.False);
            Assert.That(At(service.FindForFile(new MediaFrame(VideoPath, 5), Request(picks))!, 0.5f, 0.5f), Is.EqualTo(Model.ValueOf(5)));
        });
    }

    [Test]
    public void The_hidden_frames_are_known_again_when_the_scene_is_opened_again()
    {
        BackgroundRemovalPicks picks = Picks((0, 0));
        using (var models = new Models())
        {
            models.Tracker.Hidden = [2];
            using BackgroundMatteService service = Create(models);
            using IBackgroundMatteAnalysis analysis = service.Open(Subject(picks));
            analysis.Want(MatteFrameSet.Range(0, 4));
            WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);
        }

        using var later = new Models();
        using BackgroundMatteService again = Create(later);
        using IBackgroundMatteAnalysis reopened = again.Open(Subject(picks));
        reopened.Want(MatteFrameSet.Range(0, 4));
        WaitFor(again, () => reopened.Status.State == BackgroundMatteAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(reopened.Status.HiddenFrames, Is.EqualTo(MatteFrameSet.Range(2, 3)));
            Assert.That(later.Tracker.Followed, Is.Empty);
        });
    }

    [Test]
    public void A_correction_leaves_what_is_before_it_as_it_is()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        using (IBackgroundMatteAnalysis first = service.Open(Subject(Picks((0, 0)))))
        {
            first.Want(MatteFrameSet.Range(0, 10));
            WaitFor(service, () => first.Status.State == BackgroundMatteAnalysisState.Done);
        }

        int followed = models.Tracker.Followed.Count;
        int found = models.Found.Count;
        BackgroundRemovalPicks corrected = Picks((0, 0), (5, 0));
        using IBackgroundMatteAnalysis analysis = service.Open(Subject(corrected));
        analysis.Want(MatteFrameSet.Range(0, 10));
        WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(models.Tracker.Followed.Skip(followed), Is.EqualTo(new[] { 6, 7, 8, 9 }));
            Assert.That(models.Found.Skip(found), Is.EqualTo(new[] { 5, 6, 7, 8, 9 }), "nothing before the correction is made again");
        });
    }

    [Test]
    public void A_track_is_taken_up_where_it_was_left_as_if_it_never_stopped()
    {
        BackgroundRemovalPicks picks = Picks((0, 0));
        using (var models = new Models())
        {
            using BackgroundMatteService service = Create(models);
            using IBackgroundMatteAnalysis analysis = service.Open(Subject(picks));
            analysis.Want(MatteFrameSet.Range(0, 6));
            WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);
        }

        using var later = new Models();
        using BackgroundMatteService again = Create(later);
        using IBackgroundMatteAnalysis resumed = again.Open(Subject(picks));
        resumed.Want(MatteFrameSet.Range(0, 10));
        WaitFor(again, () => resumed.Status.State == BackgroundMatteAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(later.Tracker.Followed, Is.EqualTo(new[] { 6, 7, 8, 9 }));
            Assert.That(later.Tracker.Memories.First(), Is.EqualTo(new[] { 0, 0, 1, 2, 3, 4, 5 }));
            Assert.That(later.Tracker.Pointers.First(), Is.EqualTo(Enumerable.Repeat(0, 11).Concat([1, 2, 3, 4, 5])));
        });
    }

    // As for every subject, an export of a video that another computer's model cut out in part cuts out all of it with this one's.
    [Test]
    public async Task A_preparation_uses_one_model_for_every_frame_and_follows_only_what_is_new()
    {
        BackgroundRemovalPicks picks = Picks((0, 0));
        using (var mac = new Models { Standard = MatteModelNames.Vision })
        using (BackgroundMatteService service = Create(mac))
        {
            using IDisposable first = await service.PrepareAsync(
                [new BackgroundMatteWanted(Subject(picks), MatteFrameSet.Range(0, 3))], null, CancellationToken.None)
                .WaitAsync(s_limit);
        }

        using var models = new Models();
        using BackgroundMatteService here = Create(models);
        using IDisposable prepared = await here.PrepareAsync(
            [new BackgroundMatteWanted(Subject(picks), MatteFrameSet.Range(0, 6))], null, CancellationToken.None)
            .WaitAsync(s_limit);
        int[] madeBeforeTheRender = [.. models.Found];

        Assert.Multiple(() =>
        {
            Assert.That(madeBeforeTheRender, Is.EquivalentTo(Enumerable.Range(0, 6)));
            Assert.That(models.Tracker.Followed, Is.EqualTo(new[] { 3, 4, 5 }));
            for (int i = 0; i < 6; i++)
                Assert.That(here.FindForFile(new MediaFrame(VideoPath, i), Request(picks, waits: true)), Is.Not.Null);
            Assert.That(models.Found, Has.Count.EqualTo(6), "the render made nothing of its own");
        });
    }

    [Test]
    public void Another_accuracy_cuts_out_again_and_follows_no_one_again()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        BackgroundRemovalPicks picks = Picks((0, 0));
        using IBackgroundMatteAnalysis standard = service.Open(Subject(picks));
        standard.Want(MatteFrameSet.Range(0, 6));
        WaitFor(service, () => standard.Status.State == BackgroundMatteAnalysisState.Done);
        int followed = models.Tracker.Followed.Count;
        // A model of its own, as where the computer has two.
        models.High = MatteModelNames.Vision;

        using IBackgroundMatteAnalysis high = service.Open(Subject(picks) with { Accuracy = BackgroundRemovalAccuracy.High });
        high.Want(MatteFrameSet.Range(0, 6));
        WaitFor(service, () => high.Status.State == BackgroundMatteAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(models.Tracker.Followed, Has.Count.EqualTo(followed));
            Assert.That(models.Found, Has.Count.EqualTo(12));
        });
    }

    [Test]
    public void Following_backwards_reads_the_video_in_runs_rather_than_seeking_for_every_frame()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        using IBackgroundMatteAnalysis analysis = service.Open(Subject(Picks((29, 0))));

        analysis.Want(MatteFrameSet.Range(0, 30));
        WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);

        int[] reads = [.. _decoder.Reads];
        int steppedBack = reads.Zip(reads.Skip(1)).Count(pair => pair.Second < pair.First);
        Assert.That(steppedBack, Is.LessThanOrEqualTo(2), string.Join(',', reads));
    }

    [Test]
    public void A_render_that_waits_follows_to_its_frame()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        BackgroundRemovalPicks picks = Picks((2, 0));

        BackgroundMatte matte = service.FindForFile(new MediaFrame(VideoPath, 8), Request(picks, waits: true))!;

        Assert.Multiple(() =>
        {
            Assert.That(models.Tracker.Followed, Is.EqualTo(new[] { 3, 4, 5, 6, 7, 8 }));
            Assert.That(At(matte, 0.5f, 0.5f), Is.EqualTo(Model.ValueOf(8)));
        });
    }

    [Test]
    public void A_preview_follows_no_one_and_shows_the_frame_once_the_analysis_reaches_it()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        BackgroundRemovalPicks picks = Picks((0, 0));
        using var added = new ManualResetEventSlim();
        service.MatteAdded += (_, _) => added.Set();

        BackgroundMatte? before = service.FindForFile(new MediaFrame(VideoPath, 4), Request(picks));
        // Comes after what the preview asked for, so that it has had its turn.
        service.FindForFile(new MediaFrame(VideoPath, 0), Request(picks, waits: true));
        int followed = models.Tracker.Followed.Count;
        using IBackgroundMatteAnalysis analysis = service.Open(Subject(picks));
        analysis.Want(MatteFrameSet.Range(0, 6));
        Assert.That(added.Wait(s_limit), Is.True);
        WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.Null);
            Assert.That(followed, Is.Zero);
            Assert.That(service.FindForFile(new MediaFrame(VideoPath, 4), Request(picks)), Is.Not.Null);
        });
    }

    [TestCase(15, TestName = "A_damaged_record_of_a_track_is_followed_again_from_the_one_before_it")]
    [TestCase(0, TestName = "A_damaged_record_of_an_anchor_has_the_subject_picked_again")]
    public void A_damaged_record_of_a_track_is_made_again(int damaged)
    {
        BackgroundRemovalPicks picks = Picks((0, 0));
        using (var models = new Models())
        using (BackgroundMatteService service = Create(models))
        using (IBackgroundMatteAnalysis analysis = service.Open(Subject(picks)))
        {
            analysis.Want(MatteFrameSet.Range(0, 21));
            WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);
        }

        string track = Directory.GetFiles(Path.Combine(ProjectFolder, ".beutl", "mattes"), "*.track").Single();
        // With a second one further on, which the memory that is taken up reaches as well.
        int[] spoilt = damaged == 0 ? [0] : [damaged, damaged + 2];
        foreach (int frame in spoilt)
            Damage(track, frame);
        using var later = new Models();
        using (BackgroundMatteService service = Create(later))
        using (IBackgroundMatteAnalysis analysis = service.Open(Subject(picks)))
        {
            analysis.Want(MatteFrameSet.Range(0, 26));
            WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);
        }

        using var file = new TrackFile(track);
        Assert.Multiple(() =>
        {
            // A damaged frame is followed again from the one before it, with all of the memory there. A damaged anchor is picked
            // again, and what was followed from it is taken up as it is.
            int again = damaged == 0 ? 21 : damaged;
            Assert.That(later.Tracker.Followed, Is.EqualTo(Enumerable.Range(again, 26 - again)));
            Assert.That(later.Tracker.Memories.First(), Is.EqualTo(new[] { 0, again - 6, again - 5, again - 4, again - 3, again - 2, again - 1 }));
            Assert.That(later.Tracker.Clicked, damaged == 0 ? Is.Not.Empty : Is.Empty);
            Assert.That(spoilt.Select(frame => file.TryGet(frame, out _)), Is.All.True);
        });
    }

    // Spoils the mask of the record of one frame: the records follow the header, each with its frame and length.
    private static void Damage(string track, int frame)
    {
        byte[] bytes = File.ReadAllBytes(track);
        for (int at = 8; at < bytes.Length;)
        {
            int length = BitConverter.ToInt32(bytes, at + 16);
            if (BitConverter.ToUInt64(bytes, at) == (ulong)frame)
            {
                const int Before = sizeof(float) + (ITrackerModel.PointerLength * 2);
                bytes.AsSpan(at + 20 + Before, length - Before).Fill(0xFF);
            }

            at += 20 + length;
        }

        File.WriteAllBytes(track, bytes);
    }

    // As on a Mac with an Intel processor, which has no ONNX Runtime.
    [Test]
    public void Without_a_tracker_what_was_followed_elsewhere_is_shown_and_the_rest_fails()
    {
        BackgroundRemovalPicks picks = Picks((0, 0));
        using (var models = new Models())
        using (BackgroundMatteService service = Create(models))
        using (IBackgroundMatteAnalysis analysis = service.Open(Subject(picks)))
        {
            analysis.Want(MatteFrameSet.Range(0, 3));
            WaitFor(service, () => analysis.Status.State == BackgroundMatteAnalysisState.Done);
        }

        using var without = new Models { HasTracker = false };
        using BackgroundMatteService here = Create(without);
        using IBackgroundMatteAnalysis reopened = here.Open(Subject(picks));
        reopened.Want(MatteFrameSet.Range(0, 3));
        WaitFor(here, () => reopened.Status.State == BackgroundMatteAnalysisState.Done);
        BackgroundMatte? shown = here.FindForFile(new MediaFrame(VideoPath, 2), Request(picks));
        reopened.Want(MatteFrameSet.Range(0, 5));
        WaitFor(here, () => reopened.Status.State == BackgroundMatteAnalysisState.Failed);

        Assert.Multiple(() =>
        {
            Assert.That(shown, Is.Not.Null);
            // A render that writes its output says so, rather than leave the background there.
            Assert.That(
                () => here.FindForFile(new MediaFrame(VideoPath, 4), Request(picks, waits: true)),
                Throws.TypeOf<BackgroundMatteException>());
            Assert.That(without.Tracker.Followed, Is.Empty);
            Assert.That(here.CanPickSubjects, Is.False);
        });
    }

    [Test]
    public async Task The_picker_answers_each_click_with_one_more_look()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        using Bitmap picture = Gray(3);
        using ISubjectPicker picker = service.OpenPicker(picture);
        var click = new BackgroundRemovalPick(0, 0.5f, 0.5f, true, 0);

        BackgroundMatte? one = await picker.SelectAsync([click], CancellationToken.None).WaitAsync(s_limit);
        BackgroundMatte? two = await picker.SelectAsync([click, click with { X = 0.6f }], CancellationToken.None).WaitAsync(s_limit);
        BackgroundMatte? hovered = await picker.SelectAsync([click, click with { X = 0.7f }], CancellationToken.None).WaitAsync(s_limit);
        BackgroundMatte? nothing = await picker.SelectAsync([click with { Adds = false }], CancellationToken.None).WaitAsync(s_limit);

        Assert.Multiple(() =>
        {
            Assert.That(models.Tracker.Clicked.Select(c => c.Clicks), Is.EqualTo(new[] { 1, 2, 2 }));
            Assert.That(models.Tracker.Encoded, Is.EqualTo(1));
            Assert.That(one!.Values[(128 * 256) + 128], Is.GreaterThan(250));
            Assert.That(two, Is.Not.Null);
            Assert.That(hovered, Is.Not.Null);
            Assert.That(nothing, Is.Null);
        });
    }

    [Test]
    public void Picked_subjects_are_saved_with_the_effect_and_keeping_all_saves_nothing_new()
    {
        var all = new BackgroundRemoval();
        var effect = new BackgroundRemoval();
        effect.Subjects.Value = BackgroundRemovalSubjects.Picked;
        effect.Picks.Value = Picks((0, 0), (12, 1));

        JsonObject untouched = CoreSerializer.SerializeToJsonObject(all);
        JsonObject saved = CoreSerializer.SerializeToJsonObject(effect);
        var loaded = (BackgroundRemoval)CoreSerializer.DeserializeFromJsonObject(saved, typeof(BackgroundRemoval));

        Assert.Multiple(() =>
        {
            Assert.That(untouched.ContainsKey("Subjects") || untouched.ContainsKey("Picks"), Is.False);
            Assert.That(loaded.Subjects.Value, Is.EqualTo(BackgroundRemovalSubjects.Picked));
            Assert.That(loaded.Picks.Value, Is.EqualTo(effect.Picks.Value));
        });
    }

    [Test]
    public void No_clicks_at_all_are_never_null()
    {
        var effect = new BackgroundRemoval();
        effect.Subjects.Value = BackgroundRemovalSubjects.Picked;
        effect.Picks.Value = Picks((4, 0));
        JsonObject saved = CoreSerializer.SerializeToJsonObject(effect);
        saved["Picks"] = null;

        var loaded = (BackgroundRemoval)CoreSerializer.DeserializeFromJsonObject(saved, typeof(BackgroundRemoval));
        effect.Picks.Value = null!;

        Assert.Multiple(() =>
        {
            Assert.That(loaded.Picks.Value, Is.Empty);
            Assert.That(effect.Picks.Value, Is.Empty);
            Assert.That(() => CoreSerializer.SerializeToJsonObject(loaded), Throws.Nothing);
        });
    }

    // Vision comes with macOS, so an analysis with it keeps no download of the tracker going.
    [TestCase("vision1", "vision1+edgetam1", false)]
    [TestCase("birefnet1", "birefnet1s+edgetam1", true)]
    [TestCase("vision1+edgetam1", "birefnet1+edgetam1", true)]
    [TestCase("birefnet1", "vision1+edgetam1", false)]
    public void Downloads_are_shared_by_what_is_downloaded(string one, string other, bool shares)
        => Assert.That(MatteModelNames.ShareDownload(one, other), Is.EqualTo(shares));

    [Test]
    public void Closing_does_not_wait_for_the_download_of_the_tracker()
    {
        using var asked = new ManualResetEventSlim();
        using var models = new Models
        {
            Getting = token =>
            {
                asked.Set();
                token.WaitHandle.WaitOne();
                throw new OperationCanceledException(token);
            },
        };
        BackgroundMatteService service = Create(models);
        Task render = Task.Run(() => service.FindForFile(new MediaFrame(VideoPath, 0), Request(Picks((0, 0)), waits: true)));
        Assert.That(asked.Wait(TimeSpan.FromSeconds(30)), Is.True);

        Task closing = Task.Run(service.Dispose);

        Assert.That(closing.Wait(TimeSpan.FromSeconds(30)), Is.True);
        Assert.That(() => render.Wait(TimeSpan.FromSeconds(30)), Throws.InstanceOf<AggregateException>());
    }

    [Test]
    public void What_is_no_click_is_left_out_when_loading()
    {
        var effect = new BackgroundRemoval();
        effect.Subjects.Value = BackgroundRemovalSubjects.Picked;
        effect.Picks.Value = Picks((4, 0));
        JsonObject saved = CoreSerializer.SerializeToJsonObject(effect);
        var picks = (JsonArray)saved["Picks"]!;
        picks.Add(new JsonObject { ["Frame"] = -1, ["X"] = 0.5, ["Y"] = 0.5, ["Adds"] = true, ["Subject"] = 0 });
        picks.Add(new JsonObject { ["Frame"] = 1, ["X"] = 7, ["Y"] = 0.5, ["Adds"] = true, ["Subject"] = 0 });
        picks.Add("a click");
        // A value of another type than its field's.
        picks.Add(new JsonObject { ["Frame"] = "1", ["X"] = 0.5, ["Y"] = 0.5, ["Adds"] = true, ["Subject"] = 0 });
        picks.Add(new JsonObject { ["Frame"] = 1, ["X"] = null, ["Y"] = 0.5, ["Adds"] = true, ["Subject"] = 0 });
        picks.Add(new JsonObject { ["Frame"] = 1, ["X"] = 0.5, ["Y"] = true, ["Adds"] = true, ["Subject"] = 0 });
        picks.Add(new JsonObject { ["Frame"] = 1, ["X"] = 0.5, ["Y"] = 0.5, ["Adds"] = "true", ["Subject"] = 0 });
        picks.Add(new JsonObject { ["Frame"] = 1, ["X"] = 0.5, ["Y"] = 0.5, ["Adds"] = true, ["Subject"] = false });

        var loaded = (BackgroundRemoval)CoreSerializer.DeserializeFromJsonObject(saved, typeof(BackgroundRemoval));

        Assert.That(loaded.Picks.Value, Is.EqualTo(Picks((4, 0))));
    }

    [Test]
    public void Subjects_with_the_same_clicks_are_one_and_the_same_analysis()
    {
        BackgroundMatteSubject one = Subject(Picks((0, 0)));

        Assert.Multiple(() =>
        {
            Assert.That(Subject(Picks((0, 0))), Is.EqualTo(one));
            Assert.That(Subject(Picks((1, 0))), Is.Not.EqualTo(one));
            Assert.That(Subject(Picks((0, 0))).GetHashCode(), Is.EqualTo(one.GetHashCode()));
        });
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

    // A click in the middle of the picture for each frame and subject.
    private static BackgroundRemovalPicks Picks(params (int Frame, int Subject)[] picks)
        => new(picks.Select(pick => new BackgroundRemovalPick(pick.Frame, 0.5f, 0.5f, true, pick.Subject)));

    [Test]
    public void The_video_and_the_pictures_are_let_go_of_once_there_is_nothing_to_do()
    {
        using var models = new Models();
        IBackgroundMatteAnalysis? analysis = null;
        using var waiting = new SemaphoreSlim(0);
        // The worker thread waits to let go once it has run out of work, which it has for good when the analysis is done.
        var time = new IdleTime(() =>
        {
            if (analysis?.Status.State == BackgroundMatteAnalysisState.Done)
                waiting.Release();
        });
        using BackgroundMatteService service = Create(models, time);
        BackgroundRemovalPicks picks = Picks((0, 0));
        using (analysis = service.Open(Subject(picks)))
        {
            analysis.Want(MatteFrameSet.Range(0, 4));
            Assert.That(waiting.Wait(s_limit), Is.True);
            int held = models.Tracker.Held;
            int closed = _decoder.Closed;

            time.Advance(BackgroundMatteService.s_idleDelay);
            // The video is the last of it, after the pictures.
            bool isClosed = _decoder.Closing.Wait(s_limit);
            int left = models.Tracker.Held;
            // What comes next opens the video again.
            BackgroundMatte? later = service.FindForFile(new MediaFrame(VideoPath, 4), Request(picks, waits: true));

            Assert.Multiple(() =>
            {
                Assert.That(held, Is.GreaterThan(0));
                Assert.That(closed, Is.Zero);
                Assert.That(isClosed, Is.True);
                Assert.That(left, Is.Zero);
                Assert.That(At(later!, 0.5f, 0.5f), Is.EqualTo(Model.ValueOf(4)));
            });
        }
    }

    private BackgroundMatteSubject Subject(BackgroundRemovalPicks picks)
        => new(VideoPath, default, false, ProjectFolder, BackgroundRemovalAccuracy.Standard, picks);

    private BackgroundMatteRequest Request(BackgroundRemovalPicks picks, bool waits = false)
        => new(ProjectFolder, BackgroundRemovalAccuracy.Standard, false, waits, CancellationToken.None, picks);

    private BackgroundMatteService Create(Models models, TimeProvider? time = null)
    {
        var decoders = new DecoderRegistry(new());
        decoders.Register(_decoder);
        return new BackgroundMatteService(models, () => decoders, Path.Combine(_folder, "cache"), time);
    }

    private static byte At(BackgroundMatte matte, float x, float y)
        => matte.Values[((int)(y * matte.Height) * matte.Width) + (int)(x * matte.Width)];

    private static int Area(TrackedMask mask) => mask.Logits.Count(logit => logit > 0);

    // Tells the number of a frame, which is its brightness.
    private static Bitmap Gray(int number)
    {
        var bitmap = new Bitmap(64, 36);
        byte level = (byte)(number * 6);
        bitmap.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(level, level, level, 255));
        return bitmap;
    }

    private static int NumberOf(SKBitmap picture) => (int)Math.Round(picture.GetPixelSpan()[0] / 6d);

    private sealed class TrackedFrame(Tracker tracker, int number) : IEncodedFrame
    {
        public int Number => number;

        public void Dispose() => tracker.Release();
    }

    // Says when the worker thread starts to wait for the time after which it lets go.
    private sealed class IdleTime(Action waits) : FakeTimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => new Timer(base.CreateTimer(callback, state, dueTime, period), waits);

        private sealed class Timer(ITimer inner, Action waits) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                bool changed = inner.Change(dueTime, period);
                waits();
                return changed;
            }

            public void Dispose() => inner.Dispose();

            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }

    // A square where the first click was, three sizes of it for a click, and the one that was picked on the frames after it.
    private sealed class Tracker : ITrackerModel
    {
        public const int Small = 8;
        public const int Large = 40;
        private const int Size = ITrackerModel.MaskSide;

        public HashSet<int> Hidden { get; set; } = [];

        private int _held;

        public int Encoded { get; private set; }

        // The encoded frames that have not been let go of.
        public int Held => Volatile.Read(ref _held);

        public void Release() => Interlocked.Decrement(ref _held);

        public ConcurrentQueue<(int Clicks, bool HasPrior)> Clicked { get; } = new();

        public ConcurrentQueue<int> Followed { get; } = new();

        // The frames of the memories and of the pointers that each following was given.
        public ConcurrentQueue<int[]> Memories { get; } = new();

        public ConcurrentQueue<int[]> Pointers { get; } = new();

        public static int Area(int half) => 4 * half * half;

        public IEncodedFrame Encode(SKBitmap picture)
        {
            Encoded++;
            Interlocked.Increment(ref _held);
            return new TrackedFrame(this, NumberOf(picture));
        }

        public TrackedCandidates Click(IEncodedFrame frame, ReadOnlySpan<SubjectClick> clicks, float[]? prior)
        {
            Clicked.Enqueue((clicks.Length, prior != null));
            int number = ((TrackedFrame)frame).Number;
            SubjectClick first = clicks[0];
            TrackedMask Candidate(int half) => Square(number, first.X * Size, first.Y * Size, half, 1);
            return new TrackedCandidates([Candidate(Small), Candidate(Large), Candidate(16)], [0.9f, 0.7f, 0.8f]);
        }

        public float[] Remember(IEncodedFrame frame, float[] logits, bool isClicked)
        {
            // Where the square is, which following puts it again.
            float x = 0, y = 0;
            int count = 0;
            for (int i = 0; i < logits.Length; i++)
            {
                if (logits[i] <= 0)
                    continue;
                x += (i % Size) + 0.5f;
                y += (i / Size) + 0.5f;
                count++;
            }

            return [((TrackedFrame)frame).Number, x / Math.Max(1, count), y / Math.Max(1, count), MathF.Sqrt(count) / 2];
        }

        public TrackedCandidates Follow(IEncodedFrame frame, IReadOnlyList<float[]> memories, IReadOnlyList<float[]> pointers)
        {
            int number = ((TrackedFrame)frame).Number;
            Followed.Enqueue(number);
            Memories.Enqueue([.. memories.Select(memory => (int)memory[0])]);
            Pointers.Enqueue([.. pointers.Select(pointer => (int)pointer[0])]);
            float[] anchor = memories[0];
            TrackedMask mask = Square(number, anchor[1], anchor[2], (int)anchor[3], Hidden.Contains(number) ? -1 : 1);
            return new TrackedCandidates([mask, mask, mask], [0.9f, 0.1f, 0.1f]);
        }

        public void Dispose()
        {
        }

        private static TrackedMask Square(int number, float x, float y, int half, float presence)
        {
            var logits = new float[ITrackerModel.MaskLength];
            for (int row = 0; row < Size; row++)
            {
                for (int column = 0; column < Size; column++)
                {
                    bool isInside = presence > 0 && Math.Abs(column + 0.5f - x) < half && Math.Abs(row + 0.5f - y) < half;
                    logits[(row * Size) + column] = isInside ? 10 : -10;
                }
            }

            var pointer = new float[ITrackerModel.PointerLength];
            pointer[0] = number;
            return new TrackedMask(logits, pointer, presence);
        }
    }

    private sealed class Model(Models owner) : IMatteModel
    {
        public static byte ValueOf(int number) => (byte)(100 + number);

        public BackgroundMatte Find(SKBitmap picture)
        {
            int number = NumberOf(picture);
            owner.Found.Enqueue(number);
            return owner.Making?.Invoke(number) ?? new BackgroundMatte(1, 1, [ValueOf(number)]);
        }

        public void Dispose()
        {
        }
    }

    private sealed class Models : IMatteModelSource
    {
        public Tracker Tracker { get; } = new();

        // The matte of a frame by its number, where it is not one value that belongs to a picture without a subject.
        public Func<int, BackgroundMatte>? Making { get; init; }

        public string Standard { get; init; } = MatteModelNames.BiRefNetForStandard;

        public string High { get; set; } = MatteModelNames.BiRefNet;

        // The frames that the matte model looked at.
        public ConcurrentQueue<int> Found { get; } = new();

        public bool HasTracker { get; init; } = true;

        public string? GetName(BackgroundRemovalAccuracy accuracy)
            => accuracy == BackgroundRemovalAccuracy.High ? High : Standard;

        public IMatteModel? TryGet(string name) => new Model(this);

        public IMatteModel Get(string name, CancellationToken cancellationToken) => new Model(this);

        public ITrackerModel? TryGetTracker() => Tracker;

        // What waits for the tracker, where a test holds it back.
        public Func<CancellationToken, ITrackerModel>? Getting { get; init; }

        public ITrackerModel GetTracker(CancellationToken cancellationToken) => Getting?.Invoke(cancellationToken) ?? Tracker;

        public void Dispose()
        {
        }
    }

    private sealed class NumberedDecoder : IDecoderInfo
    {
        public string Name => "Numbered";

        public ConcurrentQueue<int> Reads { get; } = new();

        private int _closed;

        public int Closed => Volatile.Read(ref _closed);

        public SemaphoreSlim Closing { get; } = new(0);

        public void Close()
        {
            Interlocked.Increment(ref _closed);
            Closing.Release();
        }

        public MediaReader? Open(string file, MediaOptions options) => IsSupported(file) ? new NumberedReader(this) : null;

        public bool IsSupported(string file) => Path.GetExtension(file) == ".numbered";

        public IEnumerable<string> VideoExtensions() => [".numbered"];

        public IEnumerable<string> AudioExtensions() => [];
    }

    private sealed class NumberedReader(NumberedDecoder decoder) : MediaReader
    {
        private const int FrameCount = 30;

        public override VideoStreamInfo VideoInfo { get; }
            = new("test", FrameCount, new PixelSize(64, 36), new Rational(30, 1));

        public override AudioStreamInfo AudioInfo => throw new NotSupportedException();

        public override bool HasVideo => true;

        public override bool HasAudio => false;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            image = frame is >= 0 and < FrameCount ? Ref<Bitmap>.Create(Gray(frame)) : null;
            if (image != null)
                decoder.Reads.Enqueue(frame);
            return image != null;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
            => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                decoder.Close();
            base.Dispose(disposing);
        }
    }
}
