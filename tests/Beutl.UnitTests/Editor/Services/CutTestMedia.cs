using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Media.Source;

namespace Beutl.UnitTests.Editor.Services;

internal sealed class CutTestDecoderInfo : IDecoderInfo
{
    public string Name => "Cut Test Decoder";
    public int OpenCount { get; private set; }
    public string? LastFile { get; private set; }
    public Func<MediaReader>? ReaderFactory { get; set; }

    public MediaReader? Open(string file, MediaOptions options)
    {
        if (!Path.GetExtension(file).Equals(".testcuts", StringComparison.OrdinalIgnoreCase))
            return null;
        OpenCount++;
        LastFile = file;
        return ReaderFactory?.Invoke() ?? new CutTestReader();
    }

    public IEnumerable<string> VideoExtensions() => [".testcuts"];

    public IEnumerable<string> AudioExtensions() => [];
}

// By default three one-second solid shots at 30 fps, so a correct detector reports the two boundaries.
internal sealed class CutTestReader : MediaReader
{
    private static readonly (byte R, byte G, byte B)[] s_colors =
    [
        (255, 0, 0),
        (0, 255, 0),
        (0, 0, 255),
        (255, 255, 255),
    ];

    private readonly CancellationTokenSource? _cancelAfterFirstFrame;
    private readonly int? _failAtFrame;
    private readonly Action<int>? _onFrameRead;
    private readonly int _readableFrames;
    private readonly Func<int, double>? _whiteShare;
    private readonly int[] _shotStarts;
    private readonly VideoStreamInfo _videoInfo;
    private readonly AudioStreamInfo _audioInfo = new("cut-test", Rational.Zero, 44100, 2);
    private bool _firstFrame = true;

    public CutTestReader(
        CancellationTokenSource? cancelAfterFirstFrame = null,
        int? failAtFrame = null,
        int frameCount = 90,
        int[]? shotStarts = null,
        Action<int>? onFrameRead = null,
        int? readableFrames = null,
        Func<int, double>? whiteShare = null
    )
    {
        _whiteShare = whiteShare;
        _readableFrames = readableFrames ?? frameCount;
        _cancelAfterFirstFrame = cancelAfterFirstFrame;
        _failAtFrame = failAtFrame;
        _onFrameRead = onFrameRead;
        _shotStarts = shotStarts ?? [30, 60];
        _videoInfo = new VideoStreamInfo("cut-test", frameCount, new PixelSize(16, 9), new Rational(30, 1));
    }

    public override VideoStreamInfo VideoInfo => _videoInfo;
    public override AudioStreamInfo AudioInfo => _audioInfo;
    public override bool HasVideo => true;
    public override bool HasAudio => false;

    public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
    {
        if (frame < 0 || frame >= _readableFrames || frame == _failAtFrame)
        {
            image = null;
            return false;
        }

        _onFrameRead?.Invoke(frame);
        (byte r, byte g, byte b) = s_colors[_shotStarts.Count(start => frame >= start)];
        var bitmap = new Bitmap(_videoInfo.FrameSize.Width, _videoInfo.FrameSize.Height);
        Span<Bgra8888> pixels = bitmap.GetPixelSpan<Bgra8888>();
        pixels.Fill(new Bgra8888(r, g, b, 255));
        if (_whiteShare != null)
        {
            pixels.Fill(new Bgra8888(0, 0, 0, 255));
            pixels[..(int)Math.Round(pixels.Length * _whiteShare(frame))].Fill(new Bgra8888(255, 255, 255, 255));
        }

        image = Ref<Bitmap>.Create(bitmap);
        if (_firstFrame && _cancelAfterFirstFrame != null)
        {
            _firstFrame = false;
            _cancelAfterFirstFrame.Cancel();
        }

        return true;
    }

    public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
    {
        sound = null;
        return false;
    }
}
