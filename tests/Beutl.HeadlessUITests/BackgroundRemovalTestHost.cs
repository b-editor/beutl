using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Styling;
using Beutl.Audio;
using Beutl.Controls.Styling.Themes;
using Beutl.Graphics;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Mattes;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.RuntimeComponents;
using FluentAvalonia.Styling;
using SkiaSharp;

namespace Beutl.HeadlessUITests;


// The default theme, in which the app is shown. The language has to be set on the test itself (SetUICulture), before the headless
// host starts to run it: what a timer or a worker reports is put into words outside the test's own flow.
internal sealed class DarkBorderTheme : IDisposable
{
    private readonly ThemeVariant? _theme = Application.Current!.RequestedThemeVariant;
    private readonly Avalonia.Media.Color? _accent
        = Application.Current!.Styles.OfType<FluentAvaloniaTheme>().Single().CustomAccentColor;

    public DarkBorderTheme() => ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Dark, BeutlDarkBorderTheme.AccentColor);

    public void Dispose() => ThemeCaptureTests.UseCaptureTheme(_theme!, _accent);
}

// The removal of backgrounds as the editor has it, with a model that makes a matte only when the test lets it, so that every state of
// an analysis can be held for as long as it is looked at.
internal sealed class BackgroundRemovalTestHost : IDisposable
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    // The frames a second of the video that subjects are picked on.
    public const int PickRate = 10;
    // The time that each frame takes by the clock that measures it.
    private static readonly TimeSpan s_frameTime = TimeSpan.FromSeconds(6.4);
    private static bool s_isDecoderRegistered;

    private static bool s_isPickDecoderRegistered;

    private readonly DecoderRegistry _decoders = ((TestApp)Application.Current!).Decoders;
    private readonly string _folder = Directory.CreateTempSubdirectory("beutl_background_").FullName;

    // With canPick, the computer can follow picked subjects, with a tracker that picks a square around each click.
    public BackgroundRemovalTestHost(bool hasTwoModels = false, bool canPick = false)
    {
        if (!s_isPickDecoderRegistered)
        {
            _decoders.Register(new PickDecoder());
            s_isPickDecoderRegistered = true;
        }

        if (!s_isDecoderRegistered)
        {
            _decoders.Register(new Decoder());
            s_isDecoderRegistered = true;
        }

        Models = new TestModels(hasTwoModels, canPick);
        var time = new TestTime();
        Models.Made = () => time.Advance(s_frameTime);
        Service = new BackgroundMatteService(Models, () => _decoders, Path.Combine(_folder, "cache"), time);
        _decoders.BackgroundMattes = Service;
    }

    public TestModels Models { get; }

    public BackgroundMatteService Service { get; }

    public string CreateVideo(string name)
    {
        string path = Path.Combine(_folder, name + ".bgtest");
        File.WriteAllText(path, name);
        return path;
    }

    public SourceVideo CreateVideoObject(string name)
    {
        var source = new VideoSource();
        source.ReadFrom(new Uri(CreateVideo(name)));
        return new SourceVideo { Source = { Value = source } };
    }

    // A video of 640 x 360 with a disc on the left and a box on the right, which fits the frame.
    public SourceVideo CreatePeopleObject(string name)
    {
        string path = Path.Combine(_folder, name + ".bgpick");
        File.WriteAllText(path, name);
        var source = new VideoSource();
        source.ReadFrom(new Uri(path));
        var video = new SourceVideo { Source = { Value = source } };
        video.FrameFit.Value = FrameFit.Fit;
        return video;
    }

    public SourceImage CreateImageObject(string name)
    {
        string path = Path.Combine(_folder, name + ".png");
        using (var bitmap = new Bitmap(64, 36))
        {
            bitmap.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(90, 90, 90, 255));
            bitmap.Save(path, EncodedImageFormat.Png);
        }

        var source = new ImageSource();
        source.ReadFrom(new Uri(path));
        return new SourceImage { Source = { Value = source } };
    }

    public void Dispose()
    {
        _decoders.BackgroundMattes = null;
        Models.Open();
        Service.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    internal sealed class TestModels(bool hasTwoModels, bool canPick) : IMatteModelSource
    {
        private volatile MatteModelDownloadState _trackerState = MatteModelDownloadState.Ready;
        private readonly SemaphoreSlim _permits = new(0);
        private int _made;
        private volatile bool _isOpen;
        private volatile MatteModelDownloadState _state = MatteModelDownloadState.Ready;

        public Action? Made { get; set; }

        public bool Fails { get; set; }

        public bool FindsNothing { get; set; }

        public RuntimeComponentFailure? Failure { get; set; }

        public event Action? DownloadChanged;

        public MatteModelDownloadState State
        {
            get => _state;
            set
            {
                _state = value;
                DownloadChanged?.Invoke();
            }
        }

        // The mattes that have been made.
        public int Count => Volatile.Read(ref _made);

        // Lets the model make this many more mattes.
        public void Allow(int frames) => _permits.Release(frames);

        public void Open()
        {
            _isOpen = true;
            _permits.Release(10000);
        }

        public bool HasTracker => canPick;

        public TestTracker Tracker { get; } = new();

        public MatteModelDownloadState TrackerState
        {
            get => _trackerState;
            set
            {
                _trackerState = value;
                DownloadChanged?.Invoke();
            }
        }

        public ITrackerModel? TryGetTracker() => TrackerState == MatteModelDownloadState.Ready ? Tracker : null;

        public ITrackerModel GetTracker(CancellationToken cancellationToken) => Tracker;

        public string? GetName(BackgroundRemovalAccuracy accuracy)
            => !hasTwoModels ? MatteModelNames.BiRefNetForStandard
                : accuracy == BackgroundRemovalAccuracy.High ? MatteModelNames.BiRefNet : MatteModelNames.Vision;

        public IMatteModel? TryGet(string name) => State == MatteModelDownloadState.Ready ? new Model(this) : null;

        public IMatteModel Get(string name, CancellationToken cancellationToken) => new Model(this);

        public MatteModelDownload GetDownload(string name)
            => name == MatteModelNames.Tracker
                ? new(TrackerState, 38L << 20, 100L << 20, TrackerState == MatteModelDownloadState.Failed ? Failure : null)
                : new(State, 62L << 20, 134L << 20, State == MatteModelDownloadState.Failed ? Failure : null);

        // What the user's asking makes of a download that failed.
        public MatteModelDownloadState AfterRetry { get; set; } = MatteModelDownloadState.Failed;

        public MatteModelDownload Download(string name, bool isAskedFor)
        {
            if (name == MatteModelNames.Tracker)
            {
                if (isAskedFor && TrackerState == MatteModelDownloadState.Failed)
                    TrackerState = AfterRetry;
                return GetDownload(name);
            }

            if (isAskedFor && State == MatteModelDownloadState.Failed)
                State = AfterRetry;
            return GetDownload(name);
        }

        public void CancelDownload(string name)
        {
            if (name == MatteModelNames.Tracker)
                TrackerState = MatteModelDownloadState.Missing;
            else
                State = MatteModelDownloadState.Missing;
        }

        public void Dispose()
        {
        }

        private sealed class Model(TestModels owner) : IMatteModel
        {
            public BackgroundMatte Find(SKBitmap picture)
            {
                if (!owner._isOpen && !owner._permits.Wait(Limit))
                    throw new TimeoutException("The test did not let the model go on.");
                if (owner.Fails)
                    throw new InvalidOperationException("The model fails.");
                owner.Made?.Invoke();
                Interlocked.Increment(ref owner._made);
                return new BackgroundMatte(2, 1, [owner.FindsNothing ? (byte)0 : (byte)200, 0]);
            }

            public void Dispose()
            {
            }
        }
    }

    // What it picks is a square around each click that adds, without the squares around those that take away. It follows a subject by
    // leaving it where it was picked, and does not find it on the hidden frames.
    internal sealed class TestTracker : ITrackerModel
    {
        private const int Side = ITrackerModel.MaskSide;
        private const int Half = 24;

        public HashSet<int> Hidden { get; } = [];

        public IEncodedFrame Encode(SKBitmap picture) => new Frame(FrameOf(picture));

        public TrackedCandidates Click(IEncodedFrame frame, ReadOnlySpan<SubjectClick> clicks, float[]? prior)
        {
            var logits = new float[ITrackerModel.MaskLength];
            logits.AsSpan().Fill(-10);
            foreach (SubjectClick click in clicks)
            {
                for (int y = 0; y < Side; y++)
                {
                    for (int x = 0; x < Side; x++)
                    {
                        if (Math.Abs(x + 0.5f - (click.X * Side)) < Half && Math.Abs(y + 0.5f - (click.Y * Side)) < Half)
                            logits[(y * Side) + x] = click.Adds ? 10 : -10;
                    }
                }
            }

            var mask = new TrackedMask(logits, new float[ITrackerModel.PointerLength], 1);
            return new TrackedCandidates([mask, mask, mask], [0.9f, 0.1f, 0.1f]);
        }

        public float[] Remember(IEncodedFrame frame, float[] logits, bool isClicked) => logits;

        public TrackedCandidates Follow(IEncodedFrame frame, IReadOnlyList<float[]> memories, IReadOnlyList<float[]> pointers)
        {
            bool isThere = !Hidden.Contains(((Frame)frame).Number);
            var mask = new TrackedMask(memories[0], new float[ITrackerModel.PointerLength], isThere ? 1 : -1);
            return new TrackedCandidates([mask, mask, mask], [0.9f, 0.1f, 0.1f]);
        }

        public void Dispose()
        {
        }

        private static int FrameOf(SKBitmap picture) => (int)Math.Round(picture.GetPixel(2, 2).Blue / 4d);

        private sealed class Frame(int number) : IEncodedFrame
        {
            public int Number => number;

            public void Dispose()
            {
            }
        }
    }

    private sealed class PickDecoder : IDecoderInfo
    {
        public string Name => "Background removal picking test";

        public MediaReader? Open(string file, MediaOptions options) => IsSupported(file) ? new PickReader() : null;

        public bool IsSupported(string file) => Path.GetExtension(file) == ".bgpick";

        public IEnumerable<string> VideoExtensions() => [".bgpick"];

        public IEnumerable<string> AudioExtensions() => [];
    }

    // The block in its top left corner tells the number of a frame by its blue. It has few frames, as each is followed for every
    // subject before an analysis is done.
    private sealed class PickReader : MediaReader
    {
        private const int Width = 640, Height = 360, Frames = 20;

        public override VideoStreamInfo VideoInfo { get; }
            = new("test", Frames, new Beutl.Media.PixelSize(Width, Height), new Rational(PickRate, 1));

        public override AudioStreamInfo AudioInfo => throw new NotSupportedException();

        public override bool HasVideo => true;

        public override bool HasAudio => false;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            if (frame is < 0 or >= Frames)
            {
                image = null;
                return false;
            }

            var bitmap = new Bitmap(Width, Height);
            Span<Bgra8888> pixels = bitmap.GetPixelSpan<Bgra8888>();
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    bool isDisc = ((x - 160) * (x - 160)) + ((y - 180) * (y - 180)) < 30 * 30;
                    bool isBox = Math.Abs(x - 480) < 30 && Math.Abs(y - 180) < 40;
                    pixels[(y * Width) + x] = x < 8 && y < 8 ? new Bgra8888(70, 80, (byte)(frame * 4), 255)
                        : isDisc ? new Bgra8888(230, 150, 60, 255)
                        : isBox ? new Bgra8888(60, 180, 170, 255)
                        : new Bgra8888(70, 80, 88, 255);
                }
            }

            image = Ref<Bitmap>.Create(bitmap);
            return true;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
            => throw new NotSupportedException();
    }

    private sealed class TestTime : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private sealed class Decoder : IDecoderInfo
    {
        public string Name => "Background removal test";

        public MediaReader? Open(string file, MediaOptions options) => IsSupported(file) ? new Reader() : null;

        public bool IsSupported(string file) => Path.GetExtension(file) == ".bgtest";

        public IEnumerable<string> VideoExtensions() => [".bgtest"];

        public IEnumerable<string> AudioExtensions() => [];
    }

    private sealed class Reader : MediaReader
    {
        public override VideoStreamInfo VideoInfo { get; }
            = new("test", 300, new Beutl.Media.PixelSize(64, 36), new Rational(30, 1));

        public override AudioStreamInfo AudioInfo => throw new NotSupportedException();

        public override bool HasVideo => true;

        public override bool HasAudio => false;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            if (frame is < 0 or >= 300)
            {
                image = null;
                return false;
            }

            var bitmap = new Bitmap(64, 36);
            bitmap.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(90, 90, 90, 255));
            image = Ref<Bitmap>.Create(bitmap);
            return true;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
            => throw new NotSupportedException();
    }
}
