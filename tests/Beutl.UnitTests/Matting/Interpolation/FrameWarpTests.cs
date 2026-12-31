using Beutl.Graphics;
using Beutl.Matting.Interpolation;
using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.Media.Pixel;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Matting.Interpolation;

// How the pixels of two frames are moved by the motion that a model found, and how the motion is kept.
[TestFixture]
public sealed class FrameWarpTests
{
    private const int Width = MovingSquareVideo.Width;
    private const int Height = MovingSquareVideo.Height;

    // The motion is found in pictures that can be smaller than the frames.
    [TestCase(1)]
    [TestCase(2)]
    public void Both_frames_are_moved_to_the_moment_between_them(int shrink)
    {
        using Bitmap before = MovingSquareVideo.Draw(2);
        using Bitmap after = MovingSquareVideo.Draw(3);

        using Bitmap made = FrameWarp.Apply(before, after, CreateMotion(time: 0.5f, shrink));

        int left = MovingSquareVideo.LeftOf(2) + (MovingSquareVideo.Speed / 2);
        ReadOnlySpan<Bgra8888> row = made.GetRow<Bgra8888>(Height / 2);
        int[] light = [.. Enumerable.Range(0, Width).Where(x => made.GetRow<Bgra8888>(Height / 2)[x].G > 120)];
        Assert.That(light, Is.EqualTo(Enumerable.Range(left, MovingSquareVideo.Side)));
        Assert.That(row[left + 5].A, Is.EqualTo(255));
    }

    [Test]
    public void Frames_with_16_bits_a_channel_keep_them()
    {
        using var before = new Bitmap(Width, Height, BitmapColorType.Rgba16161616, BitmapAlphaType.Opaque);
        using var after = new Bitmap(Width, Height, BitmapColorType.Rgba16161616, BitmapAlphaType.Opaque);
        before.GetPixelSpan<ushort>().Fill(1001);
        after.GetPixelSpan<ushort>().Fill(1001);

        using Bitmap made = FrameWarp.Apply(before, after, CreateMotion(0.5f));

        Assert.Multiple(() =>
        {
            Assert.That(made.ColorType, Is.EqualTo(BitmapColorType.Rgba16161616));
            Assert.That(made.GetPixelSpan<ushort>().ToArray(), Is.All.EqualTo(1001));
        });
    }

    [Test]
    public void The_mask_tells_how_much_of_the_first_frame_is_seen()
    {
        using Bitmap before = Fill(200);
        using Bitmap after = Fill(100);
        FrameMotion still = CreateMotion(0) with { Flow = new short[CreateMotion(0).Flow.Length] };
        still.Mask.AsSpan().Fill(51);

        using Bitmap made = FrameWarp.Apply(before, after, still);

        Assert.That(made.GetPixelSpan<Bgra8888>()[0].G, Is.EqualTo(120));
    }

    [Test]
    public void A_matte_moves_like_the_picture()
    {
        BackgroundMatte before = CreateMatte(2);
        BackgroundMatte after = CreateMatte(3);

        BackgroundMatte made = FrameWarp.Apply(before, after, CreateMotion(0.5f));

        int left = MovingSquareVideo.LeftOf(2) + (MovingSquareVideo.Speed / 2);
        byte[] row = made.Values.Slice(Height / 2 * Width, Width).ToArray();
        Assert.That(Enumerable.Range(0, Width).Where(x => row[x] > 127), Is.EqualTo(Enumerable.Range(left, MovingSquareVideo.Side)));
    }

    [Test]
    public void The_motion_is_read_again_as_it_was()
    {
        string folder = Directory.CreateTempSubdirectory("beutl_motion_").FullName;
        try
        {
            string path = Path.Combine(folder, "a.motion");
            // Numbers of both signs that need two bytes, at a size that fills no whole cell at the edges.
            int columns = FrameMotion.GetCells(61, FrameMotion.FlowStep), rows = FrameMotion.GetCells(35, FrameMotion.FlowStep);
            int cells = FrameMotion.GetCells(61, FrameMotion.MaskStep) * FrameMotion.GetCells(35, FrameMotion.MaskStep);
            var random = new Random(1);
            var motion = new FrameMotion(
                61, 35, [.. Enumerable.Range(0, 4 * columns * rows).Select(_ => (short)random.Next(short.MinValue, short.MaxValue))],
                [.. Enumerable.Range(0, cells).Select(_ => (byte)random.Next(256))]);
            using (var file = new MotionFile(path))
            {
                file.Add(7, motion);
                file.Add(9, null);
            }

            using var again = new MotionFile(path);
            bool isKnown = again.TryGet(7, out FrameMotion? read);
            bool isStill = again.TryGet(9, out FrameMotion? nothing);

            Assert.Multiple(() =>
            {
                Assert.That(isKnown, Is.True);
                Assert.That(read!.Flow, Is.EqualTo(motion.Flow));
                Assert.That(read.Mask, Is.EqualTo(motion.Mask));
                Assert.That((read.Width, read.Height), Is.EqualTo((61, 35)));
                Assert.That(isStill, Is.True);
                Assert.That(nothing, Is.Null);
                Assert.That(again.TryGet(8, out _), Is.False);
            });
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    public void Motion_that_is_damaged_is_as_if_it_were_not_there()
    {
        string folder = Directory.CreateTempSubdirectory("beutl_motion_").FullName;
        try
        {
            string path = Path.Combine(folder, "a.motion");
            using (var file = new MotionFile(path))
                file.Add(7, CreateMotion(0.5f));
            byte[] data = File.ReadAllBytes(path);
            data.AsSpan(data.Length - 20).Fill(0xff);
            File.WriteAllBytes(path, data);

            using var again = new MotionFile(path);

            Assert.Multiple(() =>
            {
                Assert.That(again.TryGet(7, out _), Is.False);
                Assert.That(again.Contains(7), Is.False);
            });
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // What a model finds between two frames of the square, whose ground moves with it.
    internal static FrameMotion CreateMotion(float time, int shrink = 1)
    {
        (int width, int height) = (Width / shrink, Height / shrink);
        int plane = FrameMotion.GetCells(width, FrameMotion.FlowStep) * FrameMotion.GetCells(height, FrameMotion.FlowStep);
        var flow = new short[4 * plane];
        float speed = (float)MovingSquareVideo.Speed / shrink * FrameMotion.Precision;
        flow.AsSpan(0, plane).Fill((short)-(speed * time));
        flow.AsSpan(2 * plane, plane).Fill((short)(speed * (1 - time)));
        var mask = new byte[FrameMotion.GetCells(width, FrameMotion.MaskStep) * FrameMotion.GetCells(height, FrameMotion.MaskStep)];
        mask.AsSpan().Fill((byte)(255 * (1 - time)));
        return new FrameMotion(width, height, flow, mask);
    }

    private static Bitmap Fill(byte value)
    {
        var picture = new Bitmap(Width, Height, alphaType: BitmapAlphaType.Opaque);
        picture.GetPixelSpan<Bgra8888>().Fill(new Bgra8888(value, value, value, 255));
        return picture;
    }

    private static BackgroundMatte CreateMatte(int frame)
    {
        using Bitmap picture = MovingSquareVideo.Draw(frame);
        return new BackgroundMatte(Width, Height, [.. picture.GetPixelSpan<Bgra8888>().ToArray().Select(pixel => pixel.G > 120 ? byte.MaxValue : (byte)0)]);
    }
}
