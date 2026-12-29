using System.Diagnostics;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using SkiaSharp;

namespace Beutl.Matting;

// EdgeTAM (https://github.com/facebookresearch/EdgeTAM, Apache-2.0) as native/matting exports it, in four graphs.
internal sealed class EdgeTamModel : ITrackerModel
{
    public const string EncoderFile = "edgetam-encoder.onnx";
    public const string ClickFile = "edgetam-click.onnx";
    public const string RememberFile = "edgetam-remember.onnx";
    public const string FollowFile = "edgetam-follow.onnx";
    // The side of the pictures that the model looks at.
    private const int Side = 1024;
    private const int MemoryLength = 512 * 64;
    // As for BiRefNet: slower than this, the graphics card has to prove itself against the processor.
    private static readonly TimeSpan s_surelyFaster = TimeSpan.FromMilliseconds(900);
    private static readonly float[] s_mean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] s_deviation = [0.229f, 0.224f, 0.225f];
    private static readonly ILogger s_logger = Log.CreateLogger<EdgeTamModel>();

    private readonly OnnxGraph _encoder;
    private readonly OnnxGraph _click;
    private readonly OnnxGraph _remember;
    private readonly OnnxGraph _follow;
    private readonly MatteDeviceChoice _choice;
    private readonly float[] _input = new float[3 * Side * Side];
    private bool? _usesGpu;

    public EdgeTamModel(string folder, MatteDeviceChoice choice)
    {
        _encoder = new OnnxGraph(Path.Combine(folder, EncoderFile));
        _click = new OnnxGraph(Path.Combine(folder, ClickFile));
        _remember = new OnnxGraph(Path.Combine(folder, RememberFile));
        _follow = new OnnxGraph(Path.Combine(folder, FollowFile));
        _choice = choice;
    }

    public IEncodedFrame Encode(SKBitmap picture)
    {
        Fill(picture);
        using OrtValue image = OrtValue.CreateTensorValueFromMemory(_input, [1, 3, Side, Side]);
        var inputs = new Dictionary<string, OrtValue> { ["image"] = image };
        return _usesGpu is { } usesGpu ? Encode(usesGpu, inputs) : Choose(inputs);
    }

    public TrackedCandidates Click(IEncodedFrame frame, ReadOnlySpan<SubjectClick> clicks, float[]? prior)
    {
        var points = new float[clicks.Length * 2];
        var labels = new long[clicks.Length];
        for (int i = 0; i < clicks.Length; i++)
        {
            points[i * 2] = clicks[i].X * Side;
            points[(i * 2) + 1] = clicks[i].Y * Side;
            labels[i] = clicks[i].Adds ? 1 : 0;
        }

        var encoded = (Frame)frame;
        using var inputs = new Tensors();
        inputs.Add("high0", encoded.High0, [1, 32, 256, 256]);
        inputs.Add("high1", encoded.High1, [1, 64, 128, 128]);
        inputs.Add("features", encoded.Features, [1, 256, 64, 64]);
        inputs.Add("points", points, [1, 1, clicks.Length, 2]);
        inputs.Add("labels", labels, [1, 1, clicks.Length]);
        inputs.Add("prior", prior ?? new float[ITrackerModel.MaskLength], [1, 1, ITrackerModel.MaskSide, ITrackerModel.MaskSide]);
        inputs.Add("has_prior", [prior == null ? 0f : 1f], [1]);
        return _click.Run(_usesGpu == true, inputs.Values, ReadCandidates);
    }

    public float[] Remember(IEncodedFrame frame, float[] logits, bool isClicked)
    {
        var encoded = (Frame)frame;
        using var inputs = new Tensors();
        inputs.Add("features", encoded.Features, [1, 256, 64, 64]);
        inputs.Add("mask", logits, [1, 1, ITrackerModel.MaskSide, ITrackerModel.MaskSide]);
        inputs.Add("clicked", [isClicked ? 1f : 0f], [1]);
        return _remember.Run(_usesGpu == true, inputs.Values, static output => output("memory").GetTensorDataAsSpan<float>().ToArray());
    }

    public TrackedCandidates Follow(IEncodedFrame frame, IReadOnlyList<float[]> memories, IReadOnlyList<float[]> pointers)
    {
        var encoded = (Frame)frame;
        var memory = new float[SubjectTracker.Memories * MemoryLength];
        for (int i = 0; i < SubjectTracker.Memories; i++)
            memories[i].CopyTo(memory, i * MemoryLength);
        var pointer = new float[SubjectTracker.Pointers * ITrackerModel.PointerLength];
        for (int i = 0; i < SubjectTracker.Pointers; i++)
            pointers[i].CopyTo(pointer, i * ITrackerModel.PointerLength);

        using var inputs = new Tensors();
        inputs.Add("high0", encoded.High0, [1, 32, 256, 256]);
        inputs.Add("high1", encoded.High1, [1, 64, 128, 128]);
        inputs.Add("features", encoded.Features, [1, 256, 64, 64]);
        inputs.Add("memories", memory, [SubjectTracker.Memories, 512, 64]);
        inputs.Add("memory_pointers", pointer, [SubjectTracker.Pointers, ITrackerModel.PointerLength]);
        return _follow.Run(_usesGpu == true, inputs.Values, ReadCandidates);
    }

    public void Dispose()
    {
        _encoder.Dispose();
        _click.Dispose();
        _remember.Dispose();
        _follow.Dispose();
    }

    // The first picture decides where the graphs run, as it does for BiRefNet, and later starts go by that. The encoder does most of the
    // work, so it speaks for the others.
    private Frame Choose(IReadOnlyDictionary<string, OrtValue> inputs)
    {
        bool? known = _choice.UsesGpu;
        if (!OnnxRuntimeLibrary.HasGpu || known == false)
        {
            _usesGpu = false;
            return Encode(false, inputs);
        }

        if (known == true)
        {
            _usesGpu = true;
            return Encode(true, inputs);
        }

        // The first run also compiles the shaders.
        Encode(true, inputs);
        long start = Stopwatch.GetTimestamp();
        Frame frame = Encode(true, inputs);
        TimeSpan gpuTime = Stopwatch.GetElapsedTime(start);
        bool usesGpu = gpuTime < s_surelyFaster;
        if (!usesGpu)
        {
            using var processor = new OnnxGraph(_encoder.Path);
            // The first run also loads the graph, as it does on the graphics card.
            processor.Run(false, inputs, static _ => 0);
            long processorStart = Stopwatch.GetTimestamp();
            processor.Run(false, inputs, static _ => 0);
            TimeSpan processorTime = Stopwatch.GetElapsedTime(processorStart);
            usesGpu = gpuTime <= processorTime;
            s_logger.LogInformation("The graphics card takes {Gpu} to look at a frame, the processor {Processor}", gpuTime, processorTime);
        }

        _usesGpu = _choice.UsesGpu = usesGpu;
        return frame;
    }

    private Frame Encode(bool usesGpu, IReadOnlyDictionary<string, OrtValue> inputs)
        => _encoder.Run(usesGpu, inputs, static output => new Frame(
            output("high0").GetTensorDataAsSpan<float>().ToArray(),
            output("high1").GetTensorDataAsSpan<float>().ToArray(),
            output("features").GetTensorDataAsSpan<float>().ToArray()));

    private static TrackedCandidates ReadCandidates(Func<string, OrtValue> output)
    {
        ReadOnlySpan<float> masks = output("masks").GetTensorDataAsSpan<float>();
        ReadOnlySpan<float> pointers = output("pointers").GetTensorDataAsSpan<float>();
        float presence = output("presence").GetTensorDataAsSpan<float>()[0];
        ReadOnlySpan<float> scores = output("scores").GetTensorDataAsSpan<float>();
        var tracked = new TrackedMask[scores.Length];
        for (int i = 0; i < tracked.Length; i++)
        {
            tracked[i] = new TrackedMask(
                masks.Slice(i * ITrackerModel.MaskLength, ITrackerModel.MaskLength).ToArray(),
                pointers.Slice(i * ITrackerModel.PointerLength, ITrackerModel.PointerLength).ToArray(),
                presence);
        }

        return new TrackedCandidates(tracked, scores.ToArray());
    }

    // The network looks at a square, whatever the shape of the picture, and wants the three channels one after the other.
    private void Fill(SKBitmap picture)
    {
        using SKBitmap square = MattePictures.Scale(picture, Side, Side);
        ReadOnlySpan<byte> pixels = square.GetPixelSpan();
        for (int channel = 0; channel < 3; channel++)
        {
            Span<float> plane = _input.AsSpan(channel * Side * Side, Side * Side);
            float scale = 1 / (255 * s_deviation[channel]);
            float offset = s_mean[channel] / s_deviation[channel];
            for (int i = 0; i < plane.Length; i++)
                plane[i] = pixels[(i * 4) + channel] * scale - offset;
        }
    }

    private sealed class Frame(float[] high0, float[] high1, float[] features) : IEncodedFrame
    {
        public float[] High0 => high0;

        public float[] High1 => high1;

        public float[] Features => features;

        public void Dispose()
        {
        }
    }

    // The inputs of one run, whose values do not outlive it.
    private sealed class Tensors : IDisposable
    {
        public Dictionary<string, OrtValue> Values { get; } = [];

        public void Add<T>(string name, T[] data, long[] shape)
            where T : unmanaged
            => Values[name] = OrtValue.CreateTensorValueFromMemory(data, shape);

        public void Dispose()
        {
            foreach (OrtValue value in Values.Values)
                value.Dispose();
        }
    }
}
