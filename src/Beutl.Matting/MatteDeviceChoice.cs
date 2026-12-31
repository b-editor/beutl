using System.Diagnostics;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;

namespace Beutl.Matting;

// Whether the models run on the graphics card, as the first picture on this computer has shown. Losing the file has it tried again.
internal sealed class MatteDeviceChoice(string filePath)
{
    private const string Gpu = "gpu";
    private const string Processor = "cpu";
    private static readonly ILogger s_logger = Log.CreateLogger<MatteDeviceChoice>();

    public bool? UsesGpu
    {
        get
        {
            try
            {
                return File.Exists(filePath)
                    ? File.ReadAllText(filePath).Trim() switch { Gpu => true, Processor => false, _ => null }
                    : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        set
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
                File.WriteAllText(filePath, value == true ? Gpu : Processor);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // It is tried again after the next start.
            }
        }
    }

    // Whether a graph runs on the graphics card. The first time on this computer it is tried, and unless that takes less than
    // surelyFaster, the processor is tried as well.
    public bool Choose(OnnxGraph graph, IReadOnlyDictionary<string, OrtValue> inputs, TimeSpan surelyFaster)
    {
        if (!OnnxRuntimeLibrary.HasGpu)
            return false;
        if (UsesGpu is { } known)
            return known;

        TimeSpan gpuTime = Measure(graph, onGpu: true);
        bool usesGpu = gpuTime < surelyFaster;
        if (!usesGpu)
        {
            using var processor = new OnnxGraph(graph.Path);
            TimeSpan processorTime = Measure(processor, onGpu: false);
            usesGpu = gpuTime <= processorTime;
            s_logger.LogInformation(
                "The graphics card takes {Gpu} for {Graph}, the processor {Processor}", gpuTime, Path.GetFileName(graph.Path), processorTime);
        }

        UsesGpu = usesGpu;
        return usesGpu;

        // The first run also loads the graph, and compiles the shaders.
        TimeSpan Measure(OnnxGraph measured, bool onGpu)
        {
            measured.Run(onGpu, inputs, static _ => 0);
            long start = Stopwatch.GetTimestamp();
            measured.Run(onGpu, inputs, static _ => 0);
            return Stopwatch.GetElapsedTime(start);
        }
    }
}
