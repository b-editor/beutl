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
using Microsoft.Extensions.Time.Testing;
using SkiaSharp;

namespace Beutl.UnitTests.Matting;

[TestFixture]
public sealed class BackgroundMatteServiceTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(30);
    private string _folder = null!;
    private NumberedDecoder _decoder = null!;

    [SetUp]
    public void SetUp()
    {
        _decoder = new NumberedDecoder();
        _folder = Directory.CreateTempSubdirectory("beutl_matting_").FullName;
        File.WriteAllText(VideoPath, "a video");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    private string VideoPath => Path.Combine(_folder, "clip.numbered");

    private string ProjectFolder => Path.Combine(_folder, "project");

    [Test]
    public void A_preview_gets_nothing_first_and_is_told_when_the_matte_is_there()
    {
        using var gate = new ManualResetEventSlim();
        using var models = new Models { Gate = gate };
        using BackgroundMatteService service = Create(models);
        using var added = new AutoResetEvent(false);
        service.MatteAdded += (_, _) => added.Set();

        BackgroundMatte? first = service.FindForFile(Frame(4), Request(reducesFlicker: false));
        gate.Set();
        bool wasTold = added.WaitOne(s_limit);
        BackgroundMatte? second = service.FindForFile(Frame(4), Request(reducesFlicker: false));

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Null);
            Assert.That(wasTold, Is.True);
            Assert.That(second!.Values[0], Is.EqualTo(Model.ValueOf(4)));
            Assert.That(models.Seen, Is.EqualTo(new[] { 4 }));
        });
    }

    [Test]
    public void A_render_that_waits_gets_the_matte_at_once()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);

        BackgroundMatte? matte = service.FindForFile(Frame(4), Request(waits: true, reducesFlicker: false));

        Assert.That(matte!.Values[0], Is.EqualTo(Model.ValueOf(4)));
    }

    [Test]
    public void A_frame_that_lost_its_subject_gets_what_the_frames_around_it_have()
    {
        using var models = new Models { Lost = { 10 } };
        using BackgroundMatteService service = Create(models);

        BackgroundMatte? steady = service.FindForFile(Frame(10), Request(waits: true));
        BackgroundMatte? alone = service.FindForFile(Frame(10), Request(waits: true, reducesFlicker: false));

        Assert.Multiple(() =>
        {
            Assert.That(models.Seen, Is.EquivalentTo(new[] { 8, 9, 10, 11, 12 }));
            Assert.That(steady!.Values[0], Is.EqualTo(Model.ValueOf(9)), "0, and what 8, 9, 11 and 12 have");
            Assert.That(alone!.Values[0], Is.Zero);
        });
    }

    // The first one has two frames after it and none before, and so on.
    [TestCase(0, 1)]
    [TestCase(1, 1)]
    [TestCase(29, 28)]
    public void The_ends_of_a_video_have_fewer_frames_around_them(int frame, int middle)
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);

        BackgroundMatte? matte = service.FindForFile(Frame(frame), Request(waits: true));

        Assert.That(matte!.Values[0], Is.EqualTo(Model.ValueOf(middle)));
    }

    [Test]
    public void After_the_end_of_a_video_there_is_nothing_and_it_is_looked_for_once()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);

        Assert.Multiple(() =>
        {
            Assert.That(service.FindForFile(Frame(40), Request(waits: true)), Is.Null);
            Assert.That(service.FindForFile(Frame(40), Request(waits: true)), Is.Null);
            Assert.That(models.Seen, Is.Empty);
        });
    }

    [Test]
    public void The_mattes_stay_with_the_project_and_follow_the_file_that_was_moved()
    {
        using (var models = new Models())
        using (BackgroundMatteService service = Create(models))
            service.FindForFile(Frame(4), Request(waits: true, reducesFlicker: false));

        string moved = Path.Combine(_folder, "elsewhere.numbered");
        File.Move(VideoPath, moved);
        File.SetLastWriteTimeUtc(moved, DateTime.UtcNow.AddDays(-3));
        using var later = new Models();
        using BackgroundMatteService again = Create(later);
        BackgroundMatte? matte = again.FindForFile(new MediaFrame(moved, 4), Request(reducesFlicker: false));

        Assert.Multiple(() =>
        {
            Assert.That(matte, Is.Not.Null);
            Assert.That(later.Seen, Is.Empty);
            Assert.That(Directory.GetFiles(Path.Combine(ProjectFolder, ".beutl", "mattes")), Has.Length.EqualTo(1));
        });
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "Making a link needs a right there that not every user has.")]
    public void Links_in_a_project_do_not_lead_out_of_it([Values(".beutl", ".beutl/mattes")] string link)
    {
        string outside = Directory.CreateDirectory(Path.Combine(_folder, "outside")).FullName;
        string path = Path.Combine(ProjectFolder, link);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Directory.CreateSymbolicLink(path, outside);
        using var models = new Models();
        using BackgroundMatteService service = Create(models);

        BackgroundMatte? matte = service.FindForFile(Frame(4), Request(waits: true));

        Assert.Multiple(() =>
        {
            Assert.That(matte, Is.Not.Null);
            Assert.That(Directory.EnumerateFileSystemEntries(outside), Is.Empty);
        });
    }

    // Its frames are a step brighter, which the reader of the first one would not show.
    [Test]
    public void Another_video_at_the_same_place_is_read_anew()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        service.FindForFile(Frame(4), Request(waits: true, reducesFlicker: false));

        File.WriteAllText(VideoPath, "another video, brighter");
        BackgroundMatte? matte = service.FindForFile(Frame(4), Request(waits: true, reducesFlicker: false));

        Assert.Multiple(() =>
        {
            Assert.That(models.Seen, Is.EqualTo(new[] { 4, 5 }));
            Assert.That(matte!.Values[0], Is.EqualTo(Model.ValueOf(5)));
        });
    }

    // A project from a Mac on another system looks as it did there, and the other way round.
    [TestCase(MatteModelNames.Vision, MatteModelNames.BiRefNetForStandard)]
    [TestCase(MatteModelNames.BiRefNetForStandard, MatteModelNames.Vision)]
    public void What_another_computer_made_is_used_as_it_is(string there, string here)
    {
        using (var other = new Models { Standard = there })
        using (BackgroundMatteService service = Create(other))
            service.FindForFile(Frame(4), Request(waits: true));

        using var models = new Models { Standard = here };
        using BackgroundMatteService again = Create(models);
        BackgroundMatte? preview = again.FindForFile(Frame(4), Request());
        BackgroundMatte? output = again.FindForFile(Frame(4), Request(waits: true));

        Assert.Multiple(() =>
        {
            Assert.That(preview!.Values[0], Is.EqualTo(Model.ValueOf(4)));
            Assert.That(output!.Values[0], Is.EqualTo(Model.ValueOf(4)));
            Assert.That(models.Seen, Is.Empty);
        });
    }

    [Test]
    public void One_video_does_not_have_the_mattes_of_two_models()
    {
        using (var mac = new Models { Standard = MatteModelNames.Vision, Offset = 50 })
        using (BackgroundMatteService service = Create(mac))
            service.FindForFile(Frame(4), Request(waits: true, reducesFlicker: false));

        using var models = new Models { Standard = MatteModelNames.BiRefNetForStandard };
        using BackgroundMatteService again = Create(models);
        BackgroundMatte? missing = again.FindForFile(Frame(5), Request(waits: true, reducesFlicker: false));
        BackgroundMatte? meanwhile = again.FindForFile(Frame(4), Request(reducesFlicker: false));
        BackgroundMatte? output = again.FindForFile(Frame(4), Request(waits: true, reducesFlicker: false));

        Assert.Multiple(() =>
        {
            Assert.That(missing!.Values[0], Is.EqualTo(Model.ValueOf(5)));
            Assert.That(meanwhile!.Values[0], Is.EqualTo(Model.ValueOf(4) + 50).Or.EqualTo(Model.ValueOf(4)), "either, as it is made now");
            Assert.That(output!.Values[0], Is.EqualTo(Model.ValueOf(4)));
        });
    }

    [Test]
    public void Frames_around_that_another_computer_was_not_asked_for_are_made_here_with_the_frame()
    {
        using (var mac = new Models { Standard = MatteModelNames.Vision, Offset = 50 })
        using (BackgroundMatteService service = Create(mac))
            service.FindForFile(Frame(4), Request(waits: true, reducesFlicker: false));

        using var models = new Models { Standard = MatteModelNames.BiRefNetForStandard };
        using BackgroundMatteService again = Create(models);
        BackgroundMatte? matte = again.FindForFile(Frame(4), Request(waits: true));

        Assert.Multiple(() =>
        {
            Assert.That(matte!.Values[0], Is.EqualTo(Model.ValueOf(4)));
            Assert.That(models.Seen, Is.EquivalentTo(new[] { 2, 3, 4, 5, 6 }));
        });
    }

    // On a Mac, which has both models.
    [Test]
    public void Each_accuracy_shows_what_its_own_model_made()
    {
        using var models = new Models { Standard = MatteModelNames.Vision };
        using BackgroundMatteService service = Create(models);
        BackgroundMatteRequest standard = Request(waits: true, reducesFlicker: false);
        BackgroundMatteRequest high = standard with { Accuracy = BackgroundRemovalAccuracy.High };

        service.FindForFile(Frame(4), high);
        service.FindForFile(Frame(4), standard);
        int seen = models.Seen.Count;
        service.FindForFile(Frame(4), high);
        service.FindForFile(Frame(4), standard);

        Assert.That((seen, models.Seen.Count), Is.EqualTo((2, 2)));
    }

    // Elsewhere both are the same model.
    [Test]
    public void The_same_model_does_not_do_a_frame_twice_for_the_other_accuracy()
    {
        using var models = new Models { Standard = MatteModelNames.BiRefNetForStandard };
        using BackgroundMatteService service = Create(models);
        BackgroundMatteRequest standard = Request(waits: true, reducesFlicker: false);

        service.FindForFile(Frame(4), standard with { Accuracy = BackgroundRemovalAccuracy.High });
        service.FindForFile(Frame(4), standard);

        Assert.That(models.Seen, Is.EqualTo(new[] { 4 }));
    }

    // As on a Mac with an Intel processor, where the accuracy High has only Vision as well.
    [Test]
    public void A_drawn_picture_is_found_again_where_both_accuracies_have_one_model()
    {
        using var models = new Models { Standard = MatteModelNames.Vision, High = MatteModelNames.Vision };
        using BackgroundMatteService service = Create(models);
        using Bitmap picture = Gray(3);
        BackgroundMatteRequest high = Request() with { Accuracy = BackgroundRemovalAccuracy.High };

        service.FindForPicture(picture, high with { Waits = true });

        Assert.That(service.FindForPicture(picture, high), Is.Not.Null);
    }

    [Test]
    public void A_render_makes_the_matte_of_a_picture_again_that_is_damaged()
    {
        using Bitmap picture = Gray(3);
        BackgroundMatteRequest request = Request(waits: true);
        using (var models = new Models())
        using (BackgroundMatteService service = Create(models))
            service.FindForPicture(picture, request);
        DamageMattes();

        using var later = new Models();
        using BackgroundMatteService again = Create(later);
        BackgroundMatte? matte = again.FindForPicture(picture, request);

        Assert.Multiple(() =>
        {
            Assert.That(matte?.Values[0], Is.EqualTo(Model.ValueOf(3)));
            Assert.That(later.Seen, Is.EqualTo(new[] { 3 }));
        });
    }

    [TestCase(MatteModelNames.BiRefNetForStandard)]
    [TestCase(MatteModelNames.Vision)]
    public void A_render_makes_the_matte_of_a_frame_again_that_is_damaged(string there)
    {
        BackgroundMatteRequest request = Request(waits: true, reducesFlicker: false);
        using (var models = new Models { Standard = there })
        using (BackgroundMatteService service = Create(models))
            service.FindForFile(Frame(4), request);
        DamageMattes();

        using var later = new Models { Standard = MatteModelNames.BiRefNetForStandard };
        using BackgroundMatteService again = Create(later);
        BackgroundMatte? matte = again.FindForFile(Frame(4), request);

        Assert.Multiple(() =>
        {
            Assert.That(matte?.Values[0], Is.EqualTo(Model.ValueOf(4)));
            Assert.That(later.Seen, Is.EqualTo(new[] { 4 }));
        });
    }

    [Test]
    public void What_a_project_cannot_take_goes_to_the_cache()
    {
        using (var models = new Models())
        using (BackgroundMatteService service = Create(models))
            service.FindForFile(Frame(4), Request(waits: true, reducesFlicker: false));
        string file = Directory.GetFiles(Path.Combine(ProjectFolder, ".beutl", "mattes")).Single();
        using (var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        using (var models = new Models())
        using (BackgroundMatteService service = Create(models))
        {
            Assert.That(service.FindForFile(Frame(4), Request(reducesFlicker: false)), Is.Not.Null);
            service.FindForFile(Frame(5), Request(waits: true, reducesFlicker: false));
        }

        using var later = new Models();
        using BackgroundMatteService again = Create(later);
        Assert.Multiple(() =>
        {
            Assert.That(again.FindForFile(Frame(5), Request(reducesFlicker: false)), Is.Not.Null);
            Assert.That(later.Seen, Is.Empty);
        });
    }

    [Test]
    public void A_drawn_picture_is_known_by_what_it_shows()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        using Bitmap one = Gray(3);
        using Bitmap same = Gray(3);
        using Bitmap other = Gray(5);

        BackgroundMatte? first = service.FindForPicture(one, Request(waits: true));
        BackgroundMatte? second = service.FindForPicture(same, Request());
        BackgroundMatte? third = service.FindForPicture(other, Request(waits: true));

        Assert.Multiple(() =>
        {
            Assert.That(first!.Values[0], Is.EqualTo(Model.ValueOf(3)));
            Assert.That(second!.Values[0], Is.EqualTo(Model.ValueOf(3)));
            Assert.That(third!.Values[0], Is.EqualTo(Model.ValueOf(5)));
            Assert.That(models.Seen, Is.EqualTo(new[] { 3, 5 }));
        });
    }

    [Test]
    public void A_model_that_fails_is_told_to_the_render_that_waits_and_not_to_the_preview()
    {
        using var models = new Models { Fails = true };
        using BackgroundMatteService service = Create(models);

        Assert.Multiple(() =>
        {
            Assert.That(() => service.FindForFile(Frame(4), Request(waits: true)), Throws.InstanceOf<BackgroundMatteException>());
            Assert.That(service.FindForFile(Frame(4), Request()), Is.Null);
        });
    }

    [Test]
    public void A_preview_tries_again_a_while_after_a_failure()
    {
        using var failed = new AutoResetEvent(false);
        using var models = new Models { Fails = true };
        models.Entered = () => failed.Set();
        var time = new FakeTimeProvider();
        using BackgroundMatteService service = Create(models, time);
        using var added = new AutoResetEvent(false);
        service.MatteAdded += (_, _) => added.Set();
        BackgroundMatteRequest request = Request(reducesFlicker: false);

        service.FindForFile(Frame(4), request);
        Assert.That(failed.WaitOne(s_limit), Is.True);
        // Another frame is done only once the first one has failed for good.
        models.Fails = false;
        service.FindForFile(Frame(5), Request(waits: true, reducesFlicker: false));
        service.FindForFile(Frame(4), request);
        service.FindForFile(Frame(6), Request(waits: true, reducesFlicker: false));
        int[] seenAtOnce = [.. models.Seen];
        time.Advance(BackgroundMatteService.s_retryDelay);
        service.FindForFile(Frame(4), request);

        Assert.Multiple(() =>
        {
            Assert.That(seenAtOnce, Is.EqualTo(new[] { 5, 6 }));
            Assert.That(added.WaitOne(s_limit), Is.True);
            Assert.That(service.FindForFile(Frame(4), request), Is.Not.Null);
        });
    }

    [Test]
    public void A_preview_that_failed_is_told_when_a_render_gets_the_matte()
    {
        using var models = new Models { Fails = true };
        using BackgroundMatteService service = Create(models);
        using var added = new AutoResetEvent(false);
        service.MatteAdded += (_, _) => added.Set();
        using var failed = new AutoResetEvent(false);
        models.Entered = () => failed.Set();

        service.FindForFile(Frame(4), Request(reducesFlicker: false));
        Assert.That(failed.WaitOne(s_limit), Is.True);
        models.Fails = false;
        service.FindForFile(Frame(4), Request(waits: true, reducesFlicker: false));

        Assert.That(added.WaitOne(s_limit), Is.True);
    }

    [Test]
    public void A_reader_that_fails_is_opened_again()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        BackgroundMatteRequest request = Request(waits: true, reducesFlicker: false);
        service.FindForFile(Frame(3), request);
        _decoder.FailsUntilOpened = true;

        BackgroundMatte? matte = service.FindForFile(Frame(4), request);

        Assert.That((matte?.Values[0], _decoder.Opened), Is.EqualTo(((byte?)Model.ValueOf(4), 2)));
    }

    [Test]
    public void A_video_can_have_more_frames_than_it_says()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        _decoder.Extra = 1;

        BackgroundMatte? matte = service.FindForFile(Frame(30), Request(waits: true, reducesFlicker: false));

        Assert.That(matte?.Values[0], Is.EqualTo(Model.ValueOf(30)));
    }

    // The end of the video is remembered, and this is not.
    [Test]
    public void A_frame_that_cannot_be_read_is_tried_again_and_does_not_end_a_render()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        BackgroundMatteRequest request = Request(waits: true, reducesFlicker: false);
        _decoder.Unreadable = 4;

        BackgroundMatte? unread = service.FindForFile(Frame(4), request);
        BackgroundMatte? beside = service.FindForFile(Frame(5), Request(waits: true));
        _decoder.Unreadable = null;
        BackgroundMatte? later = service.FindForFile(Frame(4), request);
        BackgroundMatte? besideLater = service.FindForFile(Frame(5), Request(waits: true));

        Assert.Multiple(() =>
        {
            Assert.That(unread, Is.Null);
            Assert.That(beside?.Values[0], Is.InRange(Model.ValueOf(5), Model.ValueOf(6)), "The middle of the four that are there.");
            Assert.That(later?.Values[0], Is.EqualTo(Model.ValueOf(4)));
            Assert.That(besideLater?.Values[0], Is.EqualTo(Model.ValueOf(5)), "Not what it was without the frame.");
        });
    }

    [Test]
    public void The_file_of_an_image_is_one_picture()
    {
        string path = Path.Combine(_folder, "still.png");
        using (Bitmap picture = Gray(7))
            Assert.That(picture.Save(path, EncodedImageFormat.Png), Is.True);
        using var models = new Models();
        using BackgroundMatteService service = Create(models);

        BackgroundMatte? matte = service.FindForFile(new MediaFrame(path, null), Request(waits: true));

        Assert.That(matte?.Values[0], Is.EqualTo(Model.ValueOf(7)));
        Assert.That(models.Seen, Is.EqualTo(new[] { 7 }));
    }

    [Test]
    public void An_image_that_cannot_be_read_is_told_to_the_render_that_waits()
    {
        string path = Path.Combine(_folder, "still.png");
        File.WriteAllText(path, "no image");
        using var models = new Models();
        using BackgroundMatteService service = Create(models);

        Assert.That(() => service.FindForFile(new MediaFrame(path, null), Request(waits: true)), Throws.TypeOf<BackgroundMatteException>());
    }

    [Test]
    public void Without_any_model_only_a_render_is_told()
    {
        using var models = new Models { Standard = null };
        using BackgroundMatteService service = Create(models);
        using Bitmap picture = Gray(3);

        Assert.Multiple(() =>
        {
            Assert.That(service.FindForFile(Frame(4), Request()), Is.Null);
            Assert.That(service.FindForPicture(picture, Request()), Is.Null);
            Assert.That(() => service.FindForFile(Frame(4), Request(waits: true)), Throws.TypeOf<BackgroundMatteException>());
            Assert.That(() => service.FindForPicture(picture, Request(waits: true)), Throws.TypeOf<BackgroundMatteException>());
        });
    }

    [Test]
    public void A_preview_is_told_when_the_matte_of_a_drawn_picture_is_there()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        using var added = new AutoResetEvent(false);
        service.MatteAdded += (_, _) => added.Set();
        using Bitmap picture = Gray(3);

        BackgroundMatte? first = service.FindForPicture(picture, Request());
        bool wasTold = added.WaitOne(s_limit);

        Assert.That((first, wasTold, service.FindForPicture(picture, Request())?.Values[0]),
            Is.EqualTo(((BackgroundMatte?)null, true, (byte?)Model.ValueOf(3))));
    }

    [Test]
    public void A_file_that_is_not_there_is_told_to_the_render_that_waits_and_not_to_the_preview()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        var frame = new MediaFrame(Path.Combine(_folder, "missing.numbered"), 4);

        Assert.Multiple(() =>
        {
            Assert.That(() => service.FindForFile(frame, Request(waits: true)), Throws.InstanceOf<BackgroundMatteException>());
            Assert.That(service.FindForFile(frame, Request()), Is.Null);
        });
    }

    [Test]
    public void Waiting_ends_with_the_render()
    {
        using var models = new Models();
        using var gate = new ManualResetEventSlim();
        models.Gate = gate;
        using BackgroundMatteService service = Create(models);
        using var canceled = new CancellationTokenSource();
        models.Entered = canceled.Cancel;

        Assert.That(
            () => service.FindForFile(Frame(4), Request(waits: true) with { CancellationToken = canceled.Token }),
            Throws.InstanceOf<OperationCanceledException>());
        gate.Set();
    }

    private MediaFrame Frame(int index) => new(VideoPath, index);

    private BackgroundMatteRequest Request(bool waits = false, bool reducesFlicker = true)
        => new(ProjectFolder, BackgroundRemovalAccuracy.Standard, reducesFlicker, waits, CancellationToken.None);

    private BackgroundMatteService Create(Models models, TimeProvider? time = null)
    {
        var decoders = new DecoderRegistry(new());
        decoders.Register(_decoder);
        return new BackgroundMatteService(models, () => decoders, Path.Combine(_folder, "cache"), time);
    }

    // The data of the only matte in each file, after the headers of the file and the matte.
    private void DamageMattes()
    {
        foreach (string file in Directory.GetFiles(Path.Combine(ProjectFolder, ".beutl", "mattes")))
        {
            byte[] bytes = File.ReadAllBytes(file);
            bytes.AsSpan(8 + 20).Fill(0xFF);
            File.WriteAllBytes(file, bytes);
        }
    }

    // Tells the number of a frame, which is its brightness.
    private static Bitmap Gray(int number)
    {
        var bitmap = new Bitmap(64, 36);
        byte level = (byte)(number * 6);
        bitmap.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(level, level, level, 255));
        return bitmap;
    }

    private sealed class Model(Models owner) : IMatteModel
    {
        public static byte ValueOf(int number) => (byte)(100 + number);

        public BackgroundMatte Find(SKBitmap picture)
        {
            // Before the test hears of the call, as it may change it for the next one then.
            bool fails = owner.Fails;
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

    private sealed class Models : IMatteModelSource
    {
        public string? Standard { get; init; } = MatteModelNames.BiRefNetForStandard;

        public string High { get; init; } = MatteModelNames.BiRefNet;

        // Tells the mattes of two computers apart.
        public byte Offset { get; init; }

        public HashSet<int> Lost { get; } = [];

        public bool Fails { get; set; }

        public ManualResetEventSlim? Gate { get; set; }

        public Action? Entered { get; set; }

        public ConcurrentQueue<int> Seen { get; } = new();

        public string? GetName(BackgroundRemovalAccuracy accuracy) => accuracy == BackgroundRemovalAccuracy.High ? High : Standard;

        public IMatteModel? TryGet(string name) => new Model(this);

        public IMatteModel Get(string name, CancellationToken cancellationToken) => new Model(this);

        public void Dispose()
        {
        }
    }

    private sealed class NumberedDecoder : IDecoderInfo
    {
        public string Name => "Numbered";

        public int Opened { get; private set; }

        // As a reader does that has failed for good.
        public bool FailsUntilOpened { get; set; }

        public int? Unreadable { get; set; }

        // The frames that are there beyond the number that the reader tells.
        public int Extra { get; set; }

        public MediaReader? Open(string file, MediaOptions options)
        {
            if (!IsSupported(file))
                return null;
            Opened++;
            FailsUntilOpened = false;
            return new NumberedReader(this, File.ReadAllText(file).Contains("brighter") ? 1 : 0);
        }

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
            image = frame >= 0 && frame < FrameCount + decoder.Extra && frame != decoder.Unreadable && !decoder.FailsUntilOpened
                ? Ref<Bitmap>.Create(Gray(frame + step))
                : null;
            return image != null;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
            => throw new NotSupportedException();
    }
}
