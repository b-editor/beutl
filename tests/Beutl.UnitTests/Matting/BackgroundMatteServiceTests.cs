using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Mattes;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using SkiaSharp;

namespace Beutl.UnitTests.Matting;

[TestFixture]
public sealed class BackgroundMatteServiceTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(30);
    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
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
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        using var added = new AutoResetEvent(false);
        service.MatteAdded += (_, _) => added.Set();

        BackgroundMatte? first = service.FindForFile(Frame(4), Request(reducesFlicker: false));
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

    [Test]
    public void Another_video_at_the_same_place_has_mattes_of_its_own()
    {
        using var models = new Models();
        using BackgroundMatteService service = Create(models);
        service.FindForFile(Frame(4), Request(waits: true, reducesFlicker: false));

        File.WriteAllText(VideoPath, "another video");
        service.FindForFile(Frame(4), Request(waits: true, reducesFlicker: false));

        Assert.That(models.Seen, Is.EqualTo(new[] { 4, 4 }));
    }

    // A project from a Mac on another system looks as it did there.
    [Test]
    public void What_another_model_made_is_used_where_the_accuracy_allows_it()
    {
        using (var mac = new Models { Name = MatteModelNames.Vision })
        using (BackgroundMatteService service = Create(mac))
            service.FindForFile(Frame(4), Request(waits: true, reducesFlicker: false));

        using var models = new Models { Name = MatteModelNames.BiRefNet };
        using BackgroundMatteService again = Create(models);
        BackgroundMatte? standard = again.FindForFile(Frame(4), Request(reducesFlicker: false));
        int seenForStandard = models.Seen.Count;
        again.FindForFile(Frame(4), Request(waits: true, reducesFlicker: false) with { Accuracy = BackgroundRemovalAccuracy.High });

        Assert.Multiple(() =>
        {
            Assert.That(standard, Is.Not.Null);
            Assert.That(seenForStandard, Is.Zero);
            Assert.That(models.Seen, Is.EqualTo(new[] { 4 }));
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

    private BackgroundMatteService Create(Models models)
    {
        var decoders = new DecoderRegistry(new());
        decoders.Register(new NumberedDecoder());
        return new BackgroundMatteService(models, () => decoders, Path.Combine(_folder, "cache"));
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
            owner.Entered?.Invoke();
            owner.Gate?.Wait(s_limit);
            if (owner.Fails)
                throw new InvalidOperationException("The model fails.");
            int number = (int)Math.Round(picture.GetPixelSpan()[0] / 6d);
            owner.Seen.Enqueue(number);
            return new BackgroundMatte(2, 1, [owner.Lost.Contains(number) ? (byte)0 : ValueOf(number), 0]);
        }

        public void Dispose()
        {
        }
    }

    private sealed class Models : IMatteModelSource
    {
        public string Name { get; init; } = MatteModelNames.BiRefNet;

        public HashSet<int> Lost { get; } = [];

        public bool Fails { get; init; }

        public ManualResetEventSlim? Gate { get; set; }

        public Action? Entered { get; set; }

        public ConcurrentQueue<int> Seen { get; } = new();

        public string? GetName(BackgroundRemovalAccuracy accuracy) => Name;

        public bool CanRun(string name) => name == Name;

        public IMatteModel? TryGet(string name) => new Model(this);

        public IMatteModel Get(string name, CancellationToken cancellationToken) => new Model(this);

        public void Dispose()
        {
        }
    }

    private sealed class NumberedDecoder : IDecoderInfo
    {
        public string Name => "Numbered";

        public MediaReader? Open(string file, MediaOptions options) => IsSupported(file) ? new NumberedReader() : null;

        public bool IsSupported(string file) => Path.GetExtension(file) == ".numbered";

        public IEnumerable<string> VideoExtensions() => [".numbered"];

        public IEnumerable<string> AudioExtensions() => [];
    }

    private sealed class NumberedReader : MediaReader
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
            return image != null;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
            => throw new NotSupportedException();
    }
}
