using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;

namespace Beutl.UnitTests.Media;

// A file that no decoder could open is opened once one of them can, as when the library that it needs has been installed.
[TestFixture]
public sealed class OfflineSourceTests
{
    private string _file = null!;
    private LateDecoder _decoder = null!;
    private DecoderRegistry _decoders = null!;
    private CompositionContext _context = null!;

    [SetUp]
    public void SetUp()
    {
        _file = Path.Combine(Path.GetTempPath(), $"offline-{Guid.NewGuid():N}.mp4");
        File.WriteAllText(_file, "x");
        _decoder = new LateDecoder();
        _decoders = new DecoderRegistry(new ExtensionConfig());
        _decoders.Register(_decoder);
        _context = new CompositionContext(MediaTime.Zero) { Decoders = _decoders };
    }

    [TearDown]
    public void TearDown() => File.Delete(_file);

    [Test]
    public void A_video_is_opened_once_a_decoder_can_open_it()
    {
        var source = new VideoSource();
        source.ReadFrom(new Uri(_file));
        using VideoSource.Resource resource = source.ToResource(_context);
        bool wasOffline = resource.IsOffline;
        int version = resource.Version;
        int asked = _decoder.Asked;

        bool isChanged = Reconcile(resource, source);
        int askedAgain = _decoder.Asked;
        _decoder.CanOpen = true;
        _decoders.Invalidate();
        bool isChangedByDecoder = Reconcile(resource, source);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wasOffline, Is.True);
            Assert.That(
                (isChanged, askedAgain),
                Is.EqualTo((false, asked)),
                "An unchanged source is not opened with every frame."
            );
            Assert.That((isChangedByDecoder, resource.IsOffline), Is.EqualTo((true, false)));
            Assert.That(resource.Version, Is.GreaterThan(version));
            Assert.That(resource.FrameSize, Is.EqualTo(new PixelSize(16, 16)));
        }
    }

    [Test]
    public void A_sound_is_opened_once_a_decoder_can_open_it()
    {
        var source = new SoundSource();
        source.ReadFrom(new Uri(_file));
        using SoundSource.Resource resource = source.ToResource(_context);
        bool wasOpen = resource.MediaReader is not null;
        int asked = _decoder.Asked;

        Reconcile(resource, source);
        int askedAgain = _decoder.Asked;
        _decoder.CanOpen = true;
        _decoders.Invalidate();
        bool isChangedByDecoder = Reconcile(resource, source);

        Assert.That((wasOpen, askedAgain), Is.EqualTo((false, asked)));
        Assert.That((isChangedByDecoder, resource.SampleRate), Is.EqualTo((true, 48000)));
    }

    [Test]
    public void What_is_open_stays_open_when_the_decoders_change()
    {
        _decoder.CanOpen = true;
        var source = new VideoSource();
        source.ReadFrom(new Uri(_file));
        using VideoSource.Resource resource = source.ToResource(_context);
        MediaReader? reader = resource.MediaReader;

        _decoders.Invalidate();
        Reconcile(resource, source);

        Assert.That(resource.MediaReader, Is.SameAs(reader));
    }

    private bool Reconcile(MediaSource.Resource resource, MediaSource source)
    {
        bool versionBumped = false;
        resource.Reconcile(source, _context, ref versionBumped);
        return versionBumped;
    }

    private sealed class LateDecoder : IDecoderInfo
    {
        public bool CanOpen { get; set; }

        public int Asked { get; private set; }

        public string Name => "late";

        public MediaReader? Open(string file, MediaOptions options)
        {
            Asked++;
            return CanOpen ? new Reader() : null;
        }

        public IEnumerable<string> VideoExtensions() => [".mp4"];

        public IEnumerable<string> AudioExtensions() => [".mp4"];
    }

    private sealed class Reader : MediaReader
    {
        public override VideoStreamInfo VideoInfo { get; } =
            new("test", 37, new PixelSize(16, 16), new Rational(25, 1));

        public override AudioStreamInfo AudioInfo { get; } = new("test", new Rational(37, 25), 48000, 2);

        public override bool HasVideo => true;

        public override bool HasAudio => true;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            image = null;
            return false;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            sound = null;
            return false;
        }
    }
}
