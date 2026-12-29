using System.Diagnostics.CodeAnalysis;
using System.Globalization;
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

// The captures and the texts are those of the Japanese editor in the default theme, which is dark.
internal sealed class JapaneseUi : IDisposable
{
    private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
    private readonly CultureInfo _uiCulture = CultureInfo.CurrentUICulture;
    private readonly ThemeVariant? _theme = Application.Current!.RequestedThemeVariant;
    private readonly Avalonia.Media.Color? _accent
        = Application.Current!.Styles.OfType<FluentAvaloniaTheme>().Single().CustomAccentColor;

    public JapaneseUi()
    {
        var japanese = CultureInfo.GetCultureInfo("ja-JP");
        CultureInfo.CurrentCulture = japanese;
        CultureInfo.CurrentUICulture = japanese;
        ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Dark, BeutlDarkBorderTheme.AccentColor);
    }

    public void Dispose()
    {
        CultureInfo.CurrentCulture = _culture;
        CultureInfo.CurrentUICulture = _uiCulture;
        ThemeCaptureTests.UseCaptureTheme(_theme!, _accent);
    }
}

// The removal of backgrounds as the editor has it, with a model that makes a matte only when the test lets it, so that every state of
// an analysis can be held for as long as it is looked at.
internal sealed class BackgroundRemovalTestHost : IDisposable
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    // The time that each frame takes by the clock that measures it.
    private static readonly TimeSpan s_frameTime = TimeSpan.FromSeconds(6.4);
    private static bool s_isDecoderRegistered;

    private readonly DecoderRegistry _decoders = ((TestApp)Application.Current!).Decoders;
    private readonly string _folder = Directory.CreateTempSubdirectory("beutl_background_").FullName;

    public BackgroundRemovalTestHost(bool hasTwoModels = false)
    {
        if (!s_isDecoderRegistered)
        {
            _decoders.Register(new Decoder());
            s_isDecoderRegistered = true;
        }

        Models = new TestModels(hasTwoModels);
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

    internal sealed class TestModels(bool hasTwoModels) : IMatteModelSource
    {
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

        public string? GetName(BackgroundRemovalAccuracy accuracy)
            => !hasTwoModels ? MatteModelNames.BiRefNetForStandard
                : accuracy == BackgroundRemovalAccuracy.High ? MatteModelNames.BiRefNet : MatteModelNames.Vision;

        public IMatteModel? TryGet(string name) => State == MatteModelDownloadState.Ready ? new Model(this) : null;

        public IMatteModel Get(string name, CancellationToken cancellationToken) => new Model(this);

        public MatteModelDownload GetDownload(string name)
            => new(State, 62L << 20, 134L << 20, State == MatteModelDownloadState.Failed ? Failure : null);

        public MatteModelDownload Download(string name, bool isAskedFor) => GetDownload(name);

        public void CancelDownload(string name) => State = MatteModelDownloadState.Missing;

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
