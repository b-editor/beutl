using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Media.Source;

namespace Beutl.UnitTests.TestInfrastructure;

// Videos of 64 x 36 pixels at 30 frames a second, in which a light square moves to the right over a dark ground, Speed pixels a frame. What
// else a video has is told by its content: "cut 5" shows another scene from the frame 5 on, and "repeat 3" the frame 2 again as 3.
internal sealed class MovingSquareVideo : IDecoderInfo
{
    public const int Width = 64;
    public const int Height = 36;
    public const int Side = 12;
    public const int Speed = 4;
    public const int Frames = 12;
    public const string Extension = ".square";
    public static readonly Rational Rate = new(30, 1);

    public string Name => "Moving square";

    // The frames that were read, in their order.
    public List<int> Reads { get; } = [];

    // The frames that cannot be read.
    public HashSet<int> Broken { get; } = [];

    public IEnumerable<string> VideoExtensions() => [Extension];

    public IEnumerable<string> AudioExtensions() => [];

    public MediaReader? Open(string file, MediaOptions options)
        => Path.GetExtension(file) == Extension ? new Reader(this, File.ReadAllText(file)) : null;

    public static DecoderRegistry CreateDecoders(MovingSquareVideo? videos = null)
    {
        var decoders = new DecoderRegistry(new());
        decoders.Register(videos ?? new MovingSquareVideo());
        return decoders;
    }

    public static string CreateFile(string folder, string content = "", string name = "square")
    {
        string path = Path.Combine(folder, name + Extension);
        File.WriteAllText(path, content);
        return path;
    }

    public static SourceVideo CreateVideo(string path, float speed = 25, FrameInterpolation interpolation = FrameInterpolation.OpticalFlow)
    {
        var source = new VideoSource();
        source.ReadFrom(new Uri(path));
        return new SourceVideo
        {
            Source = { Value = source },
            Speed = { Value = speed },
            FrameInterpolation = { Value = interpolation },
        };
    }

    // How far from the left the square of a frame is.
    public static int LeftOf(int frame) => 2 + (frame * Speed);

    public static Bitmap Draw(int frame, string content = "")
    {
        string[] words = content.Split(' ');
        bool isCut = words is ["cut", var at] && frame >= int.Parse(at);
        if (words is ["repeat", var again] && frame == int.Parse(again))
            frame--;

        var picture = new Bitmap(Width, Height, alphaType: BitmapAlphaType.Opaque);
        for (int y = 0; y < Height; y++)
        {
            Span<Bgra8888> row = picture.GetRow<Bgra8888>(y);
            for (int x = 0; x < Width; x++)
            {
                bool isSquare = x >= LeftOf(frame) && x < LeftOf(frame) + Side && y >= 12 && y < 12 + Side;
                byte value = isCut ? (byte)((x / 8 + y / 6) % 2 == 0 ? 250 : 5) : isSquare ? (byte)220 : (byte)20;
                row[x] = new Bgra8888(value, value, value, 255);
            }
        }

        return picture;
    }

    private sealed class Reader(MovingSquareVideo owner, string content) : MediaReader
    {
        public override VideoStreamInfo VideoInfo { get; } = new("square", Frames, new PixelSize(Width, Height), Rate);

        public override AudioStreamInfo AudioInfo => throw new NotSupportedException();

        public override bool HasVideo => true;

        public override bool HasAudio => false;

        public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        {
            image = null;
            lock (owner.Reads)
            {
                owner.Reads.Add(frame);
                if (frame is < 0 or >= Frames || owner.Broken.Contains(frame))
                    return false;
            }

            image = Ref<Bitmap>.Create(Draw(frame, content));
            return true;
        }

        public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
        {
            sound = null;
            return false;
        }
    }
}
