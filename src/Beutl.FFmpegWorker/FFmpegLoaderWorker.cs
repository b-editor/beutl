using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Beutl.Extensions.FFmpeg;
using Beutl.FFmpegIpc;
using FFmpeg.AutoGen.Abstractions;
using FFmpeg.AutoGen.Bindings.DynamicallyLoaded;

namespace Beutl.FFmpegWorker;

internal static class FFmpegLoaderWorker
{
    private static readonly string s_defaultFFmpegPath =
        Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "ffmpeg");

    public static string Version => ffmpeg.av_version_info();

    public static string LibraryDirectory => DynamicallyLoadedBindings.LibrariesPath;

    public static void Initialize()
    {
        DynamicallyLoadedBindings.LibrariesPath = GetRootPath();
        DynamicallyLoadedBindings.Initialize();
        SetupLogging();

        var sb = new StringBuilder();
        sb.AppendLine("FFmpegWorker loaded versions:");
        sb.AppendLine($"  avcodec: {GetVersionString(ffmpeg.avcodec_version())}");
        sb.AppendLine($"  avformat: {GetVersionString(ffmpeg.avformat_version())}");
        sb.AppendLine($"  avutil: {GetVersionString(ffmpeg.avutil_version())}");
        sb.AppendLine($"  swresample: {GetVersionString(ffmpeg.swresample_version())}");
        sb.AppendLine($"  swscale: {GetVersionString(ffmpeg.swscale_version())}");
        WorkerLog.Information(sb.ToString());
    }

    internal static void SetupLogging()
    {
        ffmpeg.av_log_set_level(
#if DEBUG
            ffmpeg.AV_LOG_VERBOSE
#else
            ffmpeg.AV_LOG_WARNING
#endif
        );
        ffmpeg.av_log_set_flags(ffmpeg.AV_LOG_SKIP_REPEATED | ffmpeg.AV_LOG_PRINT_LEVEL);
        // av_log invokes its callback even for disabled levels. Parsing a long MP4 emits millions
        // of trace messages, so reject them in FFmpeg instead of marshaling each one into .NET.
        // Resolve the native function itself: passing the generated ffmpeg wrapper would still
        // install a managed callback. The host already drains and records the worker's stderr.
        var callback = DynamicallyLoadedBindings.FunctionResolver
            .GetFunctionDelegate<av_log_set_callback_callback>("avutil", "av_log_default_callback", true);
        ffmpeg.av_log_set_callback(callback);
    }

    internal static string GetRootPath(Func<string, bool>? librariesExist = null)
    {
        string assemblyDirectory = Directory.GetParent(Assembly.GetExecutingAssembly().Location)!.FullName;
        var paths = new List<string>
        {
            s_defaultFFmpegPath,
            assemblyDirectory,
            AppContext.BaseDirectory
        };

        if (OperatingSystem.IsWindows())
        {
            string rid = FFmpegNativeRid.GetWindowsRid();
            paths.Add(Path.Combine(assemblyDirectory,
                "runtimes", rid, "native"));
            paths.Add(Path.Combine(AppContext.BaseDirectory,
                "runtimes", rid, "native"));
        }
        else if (OperatingSystem.IsLinux())
        {
            if (FFmpegNativeRid.GetLinuxMultiarchDirectory() is { } multiarch)
            {
                // A Flatpak runtime's own FFmpeg lacks patented codecs such as H.264; the codecs-extra
                // extension mounts the full build here (b-editor/beutl#5483). Only Flatpaks have this directory.
                paths.Add($"/usr/lib/{multiarch}/codecs-extra/lib");
                paths.Add($"/usr/lib/{multiarch}");
            }
            paths.Add("/usr/lib");
            var libraryPath = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH")?.Split(Path.PathSeparator) ?? [];
            paths.AddRange(libraryPath);
        }
        else if (OperatingSystem.IsMacOS())
        {
            switch (RuntimeInformation.OSArchitecture)
            {
                case Architecture.X64:
                    paths.Add("/usr/local/opt/ffmpeg@8/lib");
                    paths.Add("/usr/local/opt/ffmpeg/lib");
                    paths.Add("/usr/local/lib");
                    break;
                case Architecture.Arm64:
                    paths.Add("/opt/homebrew/opt/ffmpeg@8/lib");
                    paths.Add("/opt/homebrew/opt/ffmpeg/lib");
                    paths.Add("/opt/homebrew/lib");
                    break;
            }
        }

        librariesExist ??= LibrariesExists;
        foreach (string path in paths)
        {
            if (librariesExist(path))
                return path;
        }

        // Keep the searched paths available to callers that need diagnostic details.
        throw new FFmpegLibrariesNotFoundException(
            $"FFmpeg libraries not found. Searched: {string.Join(", ", paths.Select(RedactPath))}");
    }

    internal static string RedactPath(string path)
    {
        string[] privateRoots =
        [
            BeutlEnvironment.GetHomeDirectoryPath(),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ];

        foreach (string root in privateRoots
            .Where(static x => !string.IsNullOrEmpty(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(static x => x.Length))
        {
            if (path.Equals(root, StringComparison.OrdinalIgnoreCase))
                return "~";

            string rootPrefix = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;
            if (path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                return "~" + path[root.Length..];
        }

        return path;
    }

    private static bool LibrariesExists(string basePath)
    {
        if (!Directory.Exists(basePath)) return false;

        string[] files = Directory.GetFiles(basePath);
        foreach (KeyValuePair<string, int> item in DynamicallyLoadedBindings.LibraryVersionMap)
        {
            string versionedLibraryName =
                OperatingSystem.IsWindows() ? $"{item.Key}-{item.Value}.dll" :
                OperatingSystem.IsLinux() ? $"lib{item.Key}.so.{item.Value}" :
                OperatingSystem.IsMacOS() ? $"lib{item.Key}.{item.Value}.dylib" :
                throw new InvalidOperationException();

            if (!files.Any(x => x.Contains(versionedLibraryName)))
                return false;
        }

        return true;
    }

    private static string GetVersionString(uint version)
    {
        uint major = version >> 16 & 0xFF;
        uint minor = version >> 8 & 0xFF;
        uint patch = version & 0xFF;
        return $"{major}.{minor}.{patch}";
    }
}
