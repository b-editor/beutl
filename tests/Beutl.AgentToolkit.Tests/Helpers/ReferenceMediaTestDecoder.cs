using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Media.Source;

namespace Beutl.AgentToolkit.Tests.Helpers;

internal sealed class ReferenceMediaDecoderInfo : IDecoderInfo
{
    public string Name => "Reference Media Test Decoder";
    public PixelSize FrameSize { get; set; } = new(160, 90);
    public int FrameCount { get; set; } = 90;
    public int? ReadableFrames { get; set; }
    public Rational FrameRate { get; set; } = new(30, 1);
    public int[] ShotStarts { get; set; } = [];
    public int? FailAtFrame { get; set; }
    public (byte R, byte G, byte B)? SolidColor { get; set; }

    public MediaReader? Open(string file, MediaOptions options)
    {
        if (!Path.GetExtension(file).Equals(".testmedia", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new ReferenceMediaTestReader(
            FrameCount,
            ReadableFrames ?? FrameCount,
            FrameSize,
            FrameRate,
            ShotStarts,
            FailAtFrame,
            SolidColor
        );
    }

    public IEnumerable<string> VideoExtensions() => [".testmedia"];

    public IEnumerable<string> AudioExtensions() => [];
}

internal sealed class ReferenceMediaTestReader : MediaReader
{
    private static readonly (byte R, byte G, byte B)[] s_shotColors =
    [
        (200, 80, 40),
        (40, 180, 90),
        (50, 90, 200),
        (220, 210, 200),
    ];

    private readonly int _readableFrames;
    private readonly PixelSize _frameSize;
    private readonly int[] _shotStarts;
    private readonly int? _failAtFrame;
    private readonly (byte R, byte G, byte B)? _solidColor;
    private readonly VideoStreamInfo _videoInfo;
    private readonly AudioStreamInfo _audioInfo = new("reference-test", Rational.Zero, 44100, 2);

    public ReferenceMediaTestReader(
        int declaredFrames,
        int readableFrames,
        PixelSize frameSize,
        Rational frameRate,
        int[] shotStarts,
        int? failAtFrame,
        (byte R, byte G, byte B)? solidColor
    )
    {
        _readableFrames = readableFrames;
        _frameSize = frameSize;
        _shotStarts = shotStarts;
        _failAtFrame = failAtFrame;
        _solidColor = solidColor;
        _videoInfo = new VideoStreamInfo("reference-test", declaredFrames, frameSize, frameRate);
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

        var bitmap = new Bitmap(
            _frameSize.Width,
            _frameSize.Height,
            BitmapColorType.Bgra8888,
            BitmapAlphaType.Unpremul,
            BitmapColorSpace.Srgb
        );
        Span<Bgra8888> pixels = bitmap.GetPixelSpan<Bgra8888>();
        if (_solidColor is { } solid)
        {
            pixels.Fill(new Bgra8888(solid.R, solid.G, solid.B, 255));
        }
        else
        {
            int shotIndex = _shotStarts.Count(start => frame >= start);
            (byte r, byte g, byte b) = s_shotColors[shotIndex % s_shotColors.Length];
            pixels.Fill(new Bgra8888(r, g, b, 255));
            int barWidth = Math.Max(1, Math.Min(16, _frameSize.Width));
            int barLeft = _frameSize.Width <= 1 ? 0 : (int)(((long)frame * 3) % _frameSize.Width);
            int barRight = Math.Min(_frameSize.Width, barLeft + barWidth);
            for (int y = 0; y < _frameSize.Height; y++)
            {
                Span<Bgra8888> row = pixels.Slice(y * _frameSize.Width, _frameSize.Width);
                for (int x = barLeft; x < barRight; x++)
                {
                    row[x] = new Bgra8888(30, 20, 10, 255);
                }
            }
        }

        image = Ref<Bitmap>.Create(bitmap);
        return true;
    }

    public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
    {
        sound = null;
        return false;
    }
}
