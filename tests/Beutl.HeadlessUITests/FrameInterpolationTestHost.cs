using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Beutl.Audio;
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
using PixelSize = Beutl.Media.PixelSize;

namespace Beutl.HeadlessUITests;

// The interpolation of slow videos as the editor has it, with a model that looks at a moment only when the test lets it, so that every state
// of an analysis can be held for as long as it is looked at.
internal sealed class FrameInterpolationTestHost : IDisposable
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    // The time that each moment takes by the clock that measures it.
    private static readonly TimeSpan s_momentTime = TimeSpan.FromSeconds(3);
    private static bool s_isDecoderRegistered;

    private readonly DecoderRegistry _decoders = ((TestApp)Application.Current!).Decoders;
    private readonly string _folder = Directory.CreateTempSubdirectory("beutl_slow_").FullName;

    // With live, the system makes the frames while they are drawn, once the test lets it get ready.
    public FrameInterpolationTestHost(bool isAvailable = true, bool isLive = false)
    {
        if (!s_isDecoderRegistered)
        {
            _decoders.Register(new Decoder());
            s_isDecoderRegistered = true;
        }

        var time = new TestTime();
        Models = new TestModels(isAvailable) { Looked = () => time.Advance(s_momentTime) };
        Service = new FrameInterpolationService(
            Models, isLive ? _ => Models.GetReady() : null, () => _decoders, Path.Combine(_folder, "cache"), time);
        Service.RegisterTo(_decoders);
    }

    public TestModels Models { get; }

    public FrameInterpolationService Service { get; }

    // A video of 3 seconds, whose frames differ from each other.
    public SourceVideo CreateVideoObject(string name = "walk", int rate = 30, float speed = 50)
    {
        string path = Path.Combine(_folder, $"{name}.slow{rate}");
        File.WriteAllText(path, name);
        var source = new VideoSource();
        source.ReadFrom(new Uri(path));
        return new SourceVideo
        {
            Source = { Value = source },
            Speed = { Value = speed },
            FrameInterpolation = { Value = FrameInterpolation.OpticalFlow },
        };
    }

    // Gets the system ready for the frames of video, as an export does.
    public Task<IDisposable> PrepareAsync(SourceVideo video)
        => ((IFrameInterpolationPreparer)Service).PrepareAsync(
            [new InterpolatedMoments(new InterpolatedVideo(video.Source.Value!.Uri.LocalPath, default, null), MatteFrameSet.Range(1, 2))], null,
            CancellationToken.None);

    public void Dispose()
    {
        _decoders.FrameInterpolation = null;
        Models.Open();
        Service.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    internal sealed class TestModels(bool isAvailable) : IFrameMotionModelSource
    {
        private readonly SemaphoreSlim _permits = new(0);
        private volatile bool _isOpen;
        private volatile ModelState _state = ModelState.Ready;

        public Action? Looked { get; init; }

        public string? Name => isAvailable ? "test" : null;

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

        // What the user's asking makes of a download that failed.
        public ModelState AfterRetry { get; set; } = ModelState.Failed;

        public bool FailsToGetReady { get; set; }

        // Lets the model look at this many more moments.
        public void Allow(int moments) => _permits.Release(moments);

        public void Open()
        {
            _isOpen = true;
            _permits.Release(10000);
        }

        public ILiveInterpolator GetReady()
        {
            Wait();
            return FailsToGetReady ? throw new InvalidOperationException("The system fails.") : new Live();
        }

        public ModelStatus GetStatus()
            => new(
                _state, 12L << 20, 23L << 20,
                _state == ModelState.Failed ? new RuntimeComponentFailure(RuntimeComponentFailureKind.Offline, "No network.") : null);

        public void Start()
        {
        }

        public Task<bool> InstallAsync(CancellationToken cancellationToken)
        {
            State = AfterRetry;
            return Task.FromResult(_state == ModelState.Ready);
        }

        public void Cancel() => State = ModelState.Missing;

        IFrameMotionModel IFrameMotionModelSource.Open() => new Model(this);

        public void Dispose()
        {
        }

        private void Wait()
        {
            if (!_isOpen && !_permits.Wait(Limit))
                throw new TimeoutException("The test did not let it go on.");
        }

        private sealed class Model(TestModels owner) : IFrameMotionModel
        {
            public FrameMotion Find(VideoFramePair pair, float time)
            {
                owner.Wait();
                owner.Looked?.Invoke();
                return new FrameMotion(8, 4, new short[4], new byte[2]);
            }

            public void Dispose()
            {
            }
        }

        private sealed class Live : ILiveInterpolator
        {
            public Bitmap[] Make(Bitmap before, Bitmap after, ReadOnlySpan<float> times)
                => [.. times.ToArray().Select(_ => before.Clone())];

            public void Dispose()
            {
            }
        }
    }

    // Frames of stripes that move, 30 or 24 of them a second, as the extension says.
    private sealed class Decoder : IDecoderInfo
    {
        public string Name => "Slow videos of tests";

        public IEnumerable<string> VideoExtensions() => [".slow30", ".slow24"];

        public IEnumerable<string> AudioExtensions() => [];

        public MediaReader? Open(string file, MediaOptions options)
            => VideoExtensions().Contains(Path.GetExtension(file)) ? new Reader(int.Parse(Path.GetExtension(file)[^2..])) : null;
    }

    private sealed class Reader(int rate) : MediaReader
    {
        public override VideoStreamInfo VideoInfo { get; } = new("slow", rate * 3, new PixelSize(64, 36), new Rational(rate, 1));

        public override AudioStreamInfo AudioInfo => throw new NotSupportedException();

        public override bool HasVideo => true;

        public override bool HasAudio => false;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            image = null;
            if (frame < 0 || frame >= rate * 3)
                return false;

            var picture = new Bitmap(64, 36, alphaType: BitmapAlphaType.Opaque);
            for (int y = 0; y < 36; y++)
            {
                Span<Bgra8888> row = picture.GetRow<Bgra8888>(y);
                for (int x = 0; x < 64; x++)
                {
                    var value = (byte)((x - frame) / 16 % 2 == 0 ? 90 : 130);
                    row[x] = new Bgra8888(value, value, value, 255);
                }
            }

            image = Ref<Bitmap>.Create(picture);
            return true;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            sound = null;
            return false;
        }
    }

    private sealed class TestTime : TimeProvider
    {
        private long _now;

        public void Advance(TimeSpan time) => Interlocked.Add(ref _now, time.Ticks);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _now);
    }
}
