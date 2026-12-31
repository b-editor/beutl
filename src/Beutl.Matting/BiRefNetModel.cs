using System.Diagnostics;
using Beutl.Logging;
using Beutl.Media.Mattes;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using SkiaSharp;

namespace Beutl.Matting;

// BiRefNet lite (https://github.com/ZhengPeng7/BiRefNet, MIT) at 768 pixels a side, as native/matting exports it.
internal sealed class BiRefNetModel : IMatteModel
{
    private const int Side = IMatteModel.Side;
    // What the network was trained with: the mean and the deviation of each channel.
    private static readonly float[] s_mean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] s_deviation = [0.229f, 0.224f, 0.225f];
    // Slower than this, the graphics card has to prove itself against the processor: an old one can take longer.
    private static readonly TimeSpan s_surelyFaster = TimeSpan.FromMilliseconds(900);
    private static readonly ILogger s_logger = Log.CreateLogger<BiRefNetModel>();

    private readonly string _path;
    private readonly MatteDeviceChoice _choice;
    private readonly float[] _input = new float[3 * Side * Side];
    private InferenceSession? _session;
    private bool _isOnGpu;

    public BiRefNetModel(string path, MatteDeviceChoice choice)
    {
        _path = path;
        _choice = choice;
    }

    public BackgroundMatte Find(SKBitmap picture)
    {
        Fill(picture);
        if (_session == null)
            return Choose();

        try
        {
            return Run(_session);
        }
        catch (OnnxRuntimeException ex) when (_isOnGpu)
        {
            // Out of video memory for example, which other programs use as well.
            s_logger.LogWarning(ex, "The graphics card failed; the processor goes on");
            InferenceSession failed = _session;
            // First, as a session that is disposed ends the process when it is run, and the next one may not come about.
            (_session, _isOnGpu) = (null, false);
            failed.Dispose();
            _session = OnnxRuntimeLibrary.CreateSession(_path, onGpu: false);
            return Run(_session);
        }
    }

    public void Dispose() => _session?.Dispose();

    // The first picture decides which of the two is used, and later starts go by that.
    private BackgroundMatte Choose()
    {
        bool? known = _choice.UsesGpu;
        if (!OnnxRuntimeLibrary.HasGpu || known == false)
        {
            _session = OnnxRuntimeLibrary.CreateSession(_path, onGpu: false);
            return Run(_session);
        }

        InferenceSession? gpu = null;
        BackgroundMatte matte;
        TimeSpan gpuTime;
        try
        {
            gpu = OnnxRuntimeLibrary.CreateSession(_path, onGpu: true);
            // The first run also compiles the shaders.
            matte = Run(gpu);
            if (known == true)
            {
                (_session, _isOnGpu) = (gpu, true);
                return matte;
            }

            long start = Stopwatch.GetTimestamp();
            matte = Run(gpu);
            gpuTime = Stopwatch.GetElapsedTime(start);
        }
        catch (OnnxRuntimeException ex)
        {
            s_logger.LogWarning(ex, "The model does not run on the graphics card");
            gpu?.Dispose();
            _choice.UsesGpu = false;
            _session = OnnxRuntimeLibrary.CreateSession(_path, onGpu: false);
            return Run(_session);
        }

        if (gpuTime < s_surelyFaster)
        {
            (_session, _isOnGpu, _choice.UsesGpu) = (gpu, true, true);
            return matte;
        }

        InferenceSession processor = OnnxRuntimeLibrary.CreateSession(_path, onGpu: false);
        long processorStart = Stopwatch.GetTimestamp();
        _ = Run(processor);
        TimeSpan processorTime = Stopwatch.GetElapsedTime(processorStart);
        bool usesGpu = gpuTime <= processorTime;
        s_logger.LogInformation("The graphics card takes {Gpu}, the processor {Processor}", gpuTime, processorTime);
        (_session, _isOnGpu, _choice.UsesGpu) = (usesGpu ? gpu : processor, usesGpu, usesGpu);
        (usesGpu ? processor : gpu).Dispose();
        return matte;
    }

    private BackgroundMatte Run(InferenceSession session)
    {
        using OrtValue input = OrtValue.CreateTensorValueFromMemory(_input, [1, 3, Side, Side]);
        using var options = new RunOptions();
        using IDisposableReadOnlyCollection<OrtValue> outputs = session.Run(
            options, new Dictionary<string, OrtValue> { [session.InputNames[0]] = input }, session.OutputNames);
        ReadOnlySpan<float> alpha = outputs[0].GetTensorDataAsSpan<float>();
        var values = new byte[Side * Side];
        for (int i = 0; i < values.Length; i++)
            values[i] = (byte)(Math.Clamp(alpha[i], 0f, 1f) * 255f + 0.5f);
        return new BackgroundMatte(Side, Side, values);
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
}
