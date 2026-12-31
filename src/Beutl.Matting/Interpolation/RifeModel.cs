using Beutl.Media;
using Beutl.Media.Interpolation;
using Microsoft.ML.OnnxRuntime;
using SkiaSharp;

namespace Beutl.Matting.Interpolation;

// RIFE 4.25 (https://github.com/hzwer/Practical-RIFE, MIT), as native/matting exports it. It gives the motion and not the frame, so that
// the pictures that it looks at can be smaller than the frames.
internal sealed class RifeModel(string path, MatteDeviceChoice choice) : IFrameMotionModel
{
    // Twice as large takes twice as long, and the frames come no nearer to the real ones that the eye could see.
    internal const int MaxSide = 1280;
    // The network halves the pictures this often.
    private const int Multiple = 64;
    // Slower than this, the graphics card has to prove itself against the processor.
    private static readonly TimeSpan s_surelyFaster = TimeSpan.FromMilliseconds(400);
    private readonly OnnxGraph _graph = new(path);
    // What was looked at last. The next moment is often between the same two, and otherwise one of them is among the next two.
    private (Bitmap? Frame, float[] Values) _first = (null, []), _second = (null, []);
    private PixelSize _size;

    public FrameMotion Find(VideoFramePair pair, float time)
    {
        Bitmap before = pair.Before!, after = pair.After!;
        PixelSize looked = GetLookedAtSize(before.Width, before.Height);
        var padded = new PixelSize(Pad(looked.Width), Pad(looked.Height));
        if (_size != padded)
        {
            _size = padded;
            _first = (null, new float[3 * padded.Width * padded.Height]);
            _second = (null, new float[3 * padded.Width * padded.Height]);
        }

        if (_second.Frame == before)
            (_first, _second) = (_second, (null, _first.Values));
        if (_first.Frame != before)
        {
            Fill(before, looked, padded, _first.Values);
            _first.Frame = before;
        }

        if (_second.Frame != after)
        {
            Fill(after, looked, padded, _second.Values);
            _second.Frame = after;
        }

        long[] shape = [1, 3, padded.Height, padded.Width];
        using OrtValue first = OrtValue.CreateTensorValueFromMemory(_first.Values, shape);
        using OrtValue second = OrtValue.CreateTensorValueFromMemory(_second.Values, shape);
        using OrtValue at = OrtValue.CreateTensorValueFromMemory([time], [1, 1, 1, 1]);
        var inputs = new Dictionary<string, OrtValue> { ["before"] = first, ["after"] = second, ["time"] = at };
        return _graph.Run(choice.Choose(_graph, inputs, s_surelyFaster), inputs, output => Read(output, looked, padded));
    }

    public void Dispose() => _graph.Dispose();

    internal static PixelSize GetLookedAtSize(int width, int height)
    {
        double scale = Math.Min(1.0, (double)MaxSide / Math.Max(width, height));
        return new PixelSize(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    private static int Pad(int side) => (side + Multiple - 1) / Multiple * Multiple;

    // The three channels one after the other, from 0 to 1. What is added at the right and at the bottom goes on as the picture ends.
    private static unsafe void Fill(Bitmap frame, PixelSize looked, PixelSize padded, float[] values)
    {
        // The numbers stay those of the file, whatever colors they stand for.
        using var small = new SKBitmap(new SKImageInfo(
            looked.Width, looked.Height, SKColorType.Rgba8888, SKAlphaType.Premul, frame.SKBitmap.ColorSpace));
        using (var canvas = new SKCanvas(small))
        using (SKImage image = SKImage.FromPixels(frame.SKBitmap.PeekPixels()))
        {
            canvas.Clear(SKColors.Black);
            canvas.DrawImage(
                image, new SKRect(0, 0, looked.Width, looked.Height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        }

        var pixels = (byte*)small.GetPixels();
        int rowBytes = small.RowBytes, plane = padded.Width * padded.Height;
        Parallel.For(0, padded.Height, y =>
        {
            byte* row = pixels + (Math.Min(y, looked.Height - 1) * (long)rowBytes);
            for (int x = 0, at = y * padded.Width; x < padded.Width; x++, at++)
            {
                byte* pixel = row + (Math.Min(x, looked.Width - 1) * 4);
                values[at] = pixel[0] / 255f;
                values[plane + at] = pixel[1] / 255f;
                values[(2 * plane) + at] = pixel[2] / 255f;
            }
        });
    }

    private static FrameMotion Read(Func<string, OrtValue> output, PixelSize looked, PixelSize padded)
    {
        ReadOnlySpan<float> flow = output("flow").GetTensorDataAsSpan<float>();
        ReadOnlySpan<float> mask = output("mask").GetTensorDataAsSpan<float>();
        int columns = FrameMotion.GetCells(looked.Width, FrameMotion.FlowStep), rows = FrameMotion.GetCells(looked.Height, FrameMotion.FlowStep);
        int allColumns = padded.Width / FrameMotion.FlowStep, allRows = padded.Height / FrameMotion.FlowStep;
        var moves = new short[4 * columns * rows];
        for (int i = 0, plane = 0; plane < 4; plane++)
        {
            for (int y = 0; y < rows; y++)
            {
                foreach (float move in flow.Slice(((plane * allRows) + y) * allColumns, columns))
                    moves[i++] = (short)Math.Clamp(MathF.Round(move * FrameMotion.Precision), short.MinValue, short.MaxValue);
            }
        }

        columns = FrameMotion.GetCells(looked.Width, FrameMotion.MaskStep);
        rows = FrameMotion.GetCells(looked.Height, FrameMotion.MaskStep);
        allColumns = padded.Width / FrameMotion.MaskStep;
        var seen = new byte[columns * rows];
        for (int i = 0, y = 0; y < rows; y++)
        {
            foreach (float value in mask.Slice(y * allColumns, columns))
                seen[i++] = (byte)((Math.Clamp(value, 0, 1) * 255) + 0.5f);
        }

        return new FrameMotion(looked.Width, looked.Height, moves, seen);
    }
}

// Has the model downloaded, where ONNX Runtime has a build for this computer.
internal sealed class RifeSource(ModelInstallation? installation, string cacheFolder) : IFrameMotionModelSource
{
    // The motion in projects is kept by it, so a model that finds something else needs another one.
    public string? Name => installation == null ? null : "rife-4.25";

    public event Action? StatusChanged
    {
        add
        {
            if (installation != null)
                installation.StatusChanged += value;
        }
        remove
        {
            if (installation != null)
                installation.StatusChanged -= value;
        }
    }

    public ModelStatus GetStatus() => installation?.GetStatus() ?? new ModelStatus(ModelState.Missing, 0, 0);

    public void Start() => installation?.Start();

    public Task<bool> InstallAsync(CancellationToken cancellationToken)
        => installation?.InstallAsync(cancellationToken) ?? Task.FromResult(false);

    public void Cancel() => installation?.Cancel();

    public IFrameMotionModel Open()
        => new RifeModel(
            Path.Combine(installation!.Load(), RifeComponent.FileName), new MatteDeviceChoice(Path.Combine(cacheFolder, "rife-device.txt")));

    public void Dispose()
    {
    }
}
