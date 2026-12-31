using System.Reflection;
using System.Runtime.InteropServices;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;

namespace Beutl.Matting;

// ONNX Runtime from the folder that OnnxRuntimeComponent installed it in. It is loaded once and stays: a process cannot change to another
// version, and the plugin for WebGPU aborts the process when the environment is disposed.
internal static class OnnxRuntimeLibrary
{
    private const string WebGpuName = "beutl_webgpu";
    private static readonly ILogger s_logger = Log.CreateLogger("OnnxRuntimeLibrary");
    private static readonly Lock s_lock = new();
    private static OrtEpDevice? s_webGpu;
    private static string? s_directory;

    public static string LibraryName
        => OperatingSystem.IsWindows() ? "onnxruntime.dll" : OperatingSystem.IsMacOS() ? "libonnxruntime.dylib" : "libonnxruntime.so";

    public static string WebGpuLibraryName
        => OperatingSystem.IsMacOS() ? "libonnxruntime_providers_webgpu.dylib" : "libonnxruntime_providers_webgpu.so";

    public const string DirectMLLibraryName = "DirectML.dll";

    // Whether anything but the processor can run a model here.
    public static bool HasGpu { get; private set; }

    public static void Load(string directory)
    {
        lock (s_lock)
        {
            if (s_directory != null)
                return;

            string library = Path.Combine(directory, LibraryName);
            OrtEnv.DisableDllImportResolver = true;
            NativeLibrary.SetDllImportResolver(typeof(OrtEnv).Assembly, (name, _, _) => Resolve(name, library));
            if (OperatingSystem.IsWindows())
            {
                // ONNX Runtime asks for it by its name alone, and would get the older one of Windows.
                HasGpu = NativeLibrary.TryLoad(Path.Combine(directory, DirectMLLibraryName), out _);
                _ = OrtEnv.Instance();
            }
            else
            {
                OrtEnv environment = OrtEnv.Instance();
                s_webGpu = FindWebGpu(environment, Path.Combine(directory, WebGpuLibraryName));
                HasGpu = s_webGpu != null;
            }

            s_directory = directory;
            s_logger.LogInformation(
                "Loaded ONNX Runtime {Version} from {Directory}; GPU: {HasGpu}", OrtEnv.Instance().GetVersionString(), directory, HasGpu);
        }
    }

    // For a small model that is run hundreds of times a second, which more threads would only slow down.
    public static InferenceSession CreateSingleThreadedSession(string model)
    {
        using var options = new SessionOptions
        {
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1,
        };
        return new InferenceSession(model, options);
    }

    public static InferenceSession CreateSession(string model, bool onGpu)
    {
        using var options = new SessionOptions { LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR };
        if (!onGpu)
        {
            // The editor goes on meanwhile, and playback needs a few cores.
            options.IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2);
        }
        else if (s_webGpu != null)
        {
            options.AppendExecutionProvider(OrtEnv.Instance(), [s_webGpu], new Dictionary<string, string>());
        }
        else
        {
            options.EnableMemoryPattern = false;
            options.AppendExecutionProvider_DML(0);
        }

        return new InferenceSession(model, options);
    }

    private static nint Resolve(string name, string library)
        => name.StartsWith("onnxruntime", StringComparison.Ordinal) && !name.Contains("extensions", StringComparison.Ordinal)
            ? NativeLibrary.Load(library)
            : 0;

    private static OrtEpDevice? FindWebGpu(OrtEnv environment, string plugin)
    {
        if (!File.Exists(plugin))
            return null;

        try
        {
            environment.RegisterExecutionProviderLibrary(WebGpuName, plugin);
            return environment.GetEpDevices().FirstOrDefault(static device => device.EpName.Contains("WebGpu", StringComparison.Ordinal));
        }
        catch (OnnxRuntimeException ex)
        {
            // As without Vulkan on Linux. The processor does it then.
            s_logger.LogWarning(ex, "WebGPU cannot be used");
            return null;
        }
    }
}
