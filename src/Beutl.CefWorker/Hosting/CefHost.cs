using System.Diagnostics.CodeAnalysis;
using Beutl.CefWorker.Interop;
using Beutl.Html;
using Beutl.Utilities;

namespace Beutl.CefWorker.Hosting;

/// <summary>Whether Chromium's sandbox runs the processes that draw pages, and why not when it does not.</summary>
internal readonly record struct SandboxDecision(bool Enabled, string? Note);

/// <summary>Starts and stops CEF in the browser process.</summary>
internal static unsafe class CefHost
{
    private const int LogSeverityDisable = 99;

    private const string ProfileMarker = ".beutl-cef-profile";

    // How long a profile without a marker is left alone: a worker that is starting has not made its marker yet, and one of a
    // version before the marker may still run.
    private static readonly TimeSpan s_unmarkedProfileAge = TimeSpan.FromDays(7);

    private static FileStream? s_profileLease;
    private static AppHandler? s_app;
    private static void* s_mainArgs;

    public static SandboxDecision Sandbox { get; private set; }

    /// <summary>Set when the host started the worker in a way the sandbox cannot work in.</summary>
    public static bool SandboxDisabledByHost { get; set; }

    /// <summary>The process that started the worker, which the frames that are shared as textures are given to; zero when it is not known.</summary>
    public static int HostProcessId { get; set; }

    /// <summary>The folder CEF keeps its files for this run in; it is removed at shutdown.</summary>
    public static string? ProfileDirectory { get; private set; }

    /// <summary>
    /// Decides the sandbox for this operating system. Chromium's sandbox is set up by the executables CEF starts for its
    /// renderer and GPU processes, and on some systems also by the browser process, which decides what is possible here.
    /// </summary>
    public static SandboxDecision DecideSandbox()
    {
        string? requested = Environment.GetEnvironmentVariable("BEUTL_CEF_SANDBOX");
        if (OperatingSystem.IsMacOS())
        {
            if (SandboxDisabledByHost)
            {
                return new SandboxDecision(false, "The renderer could not be linked into the CEF folder, which the macOS sandbox needs.");
            }

            if (requested == "0")
            {
                return new SandboxDecision(false, "BEUTL_CEF_SANDBOX=0");
            }

            // The helper apps of the distribution are the CEF project's signed, sandbox-linked build; each process
            // enters the system's sandbox on its own, so a managed browser process does not matter.
            return new SandboxDecision(true, null);
        }

        if (OperatingSystem.IsWindows())
        {
            // The sandbox is set up by CEF's bootstrap, which hosts this program and passes its sandbox info to cef_initialize.
            // Beutl.CefWorker.Host.dll (native/cef-host) is the bootstrap's client DLL; the processes it starts for pages run
            // natively, without .NET. A worker that was not started that way has no sandbox info.
            return WindowsSandbox.Decide(WindowsSandbox.SandboxInfo != 0, requested == "0", SandboxDisabledByHost);
        }

        // Chromium builds its sandbox on Linux in a zygote, which forks. A .NET process cannot be forked: the copy has the one
        // thread that forked, and the runtime in it is not usable. A native helper is the program CEF starts for the zygote,
        // where the system lets a program make the namespaces the sandbox is built from, and not for the root user.
        return LinuxSandbox.Decide(
            LinuxSandbox.HelperPath, LinuxSandbox.RunProbe, requested == "0", SandboxDisabledByHost, Environment.IsPrivilegedProcess);
    }

    /// <summary>Starts CEF. Call it on the thread that runs <see cref="CefMainThread"/>.</summary>
    [ExcludeFromCodeCoverage(Justification = "CEF pages are covered by the real-CEF tests; CI coverage jobs do not install CEF.")]
    public static AppHandler Initialize(string distributionRoot, string[] processArguments)
    {
        Sandbox = DecideSandbox();
        string[] switches = GetSwitches(Sandbox.Enabled);
        var settings = default(cef_settings_t);
        settings.size = (nuint)sizeof(cef_settings_t);
        settings.no_sandbox = Sandbox.Enabled ? 0 : 1;
        settings.external_message_pump = 1;
        settings.multi_threaded_message_loop = 0;
        settings.windowless_rendering_enabled = 1;
        settings.command_line_args_disabled = 1;
        settings.log_severity = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BEUTL_CEF_LOG")) ? LogSeverityDisable : 0;
        settings.disable_signal_handlers = 1;
        settings.background_color = 0;

        try
        {
            if (OperatingSystem.IsMacOS())
            {
                CefObjects.Set(&settings.framework_dir_path, CefLayout.MacFrameworkDirectory(distributionRoot));
                CefObjects.Set(&settings.main_bundle_path, CefLayout.MacMainBundle(distributionRoot));
                CefObjects.Set(&settings.browser_subprocess_path, Environment.GetEnvironmentVariable("BEUTL_CEF_SUBPROCESS") ?? CefLayout.MacHelperExecutable(distributionRoot));
            }
            else
            {
                // This program is started again for each process, except on Linux with the sandbox on, where the helper is.
                // Behind CEF's bootstrap on Windows the processes are the bootstrap itself, which is CEF's default; a path
                // named here would also turn the sandbox off.
                if (!(OperatingSystem.IsWindows() && WindowsSandbox.SandboxInfo != 0))
                {
                    if (OperatingSystem.IsWindows())
                    {
                        // Only the fallback runs the renderer inside a .NET process. With CEF 156 it can fast-fail
                        // when V8 switches a running JavaScript loop to optimized code (#5878).
                        switches = [.. switches, "js-flags=--no-use-osr"];
                    }

                    CefObjects.Set(
                        &settings.browser_subprocess_path,
                        OperatingSystem.IsLinux() && Sandbox.Enabled ? LinuxSandbox.HelperPath : Environment.ProcessPath);
                }

                CefObjects.Set(&settings.resources_dir_path, CefLayout.ResourcesDirectory(distributionRoot));
                CefObjects.Set(&settings.locales_dir_path, Path.Combine(CefLayout.ResourcesDirectory(distributionRoot), "locales"));
            }

            CefObjects.Set(&settings.locale, "en-US");
            if (Environment.GetEnvironmentVariable("BEUTL_CEF_LOG") is { Length: > 0 } log)
            {
                CefObjects.Set(&settings.log_file, log);
            }

            // CEF keeps its profile where it is told to; left alone it is the user's own application-support folder.
            string profile = CreateProfileDirectory();
            s_profileLease = ClaimProfile(profile);
            ProfileDirectory = profile;
            CefObjects.Set(&settings.root_cache_path, profile);
            s_mainArgs = PlatformArguments.CreateMainArgs(processArguments);
            s_app = new AppHandler(switches);
            if (!OperatingSystem.IsMacOS())
            {
                // On macOS CEF starts the helper apps of the distribution, which need no hint; elsewhere it starts this program.
                s_app.BrowserProcess.ChildProcessRoot = distributionRoot;
            }

            void* sandboxInfo = OperatingSystem.IsWindows() && Sandbox.Enabled ? (void*)WindowsSandbox.SandboxInfo : null;
            if (CefLibrary.cef_initialize(s_mainArgs, &settings, s_app.Share(), sandboxInfo) == 0)
            {
                throw new InvalidOperationException("cef_initialize failed.");
            }
        }
        finally
        {
            CefLibrary.cef_string_utf16_clear(&settings.framework_dir_path);
            CefLibrary.cef_string_utf16_clear(&settings.main_bundle_path);
            CefLibrary.cef_string_utf16_clear(&settings.browser_subprocess_path);
            CefLibrary.cef_string_utf16_clear(&settings.resources_dir_path);
            CefLibrary.cef_string_utf16_clear(&settings.locales_dir_path);
            CefLibrary.cef_string_utf16_clear(&settings.locale);
            CefLibrary.cef_string_utf16_clear(&settings.log_file);
            CefLibrary.cef_string_utf16_clear(&settings.root_cache_path);
        }

        return s_app;
    }

    /// <summary>
    /// Makes the folder that holds what CEF writes while it runs, which only this user can read: where the temporary folder is
    /// shared (Linux), a name that others can see is not enough.
    /// </summary>
    /// <remarks>
    /// Chromium makes its databases and caches in it as a page is opened, with many writes that wait for the disk (fsync). Where
    /// <c>TMPDIR</c> is on another volume, such as an external disk, the speed of that volume becomes the page's: with the volume
    /// busy a page took seconds to open instead of a tenth of one (#5823). On macOS the folder is therefore made in the system's own
    /// folder for the user's temporary files first, and in <c>TMPDIR</c> only where that fails.
    /// </remarks>
    /// <exception cref="IOException">The folder could not be made anywhere, and the message says where it tried and why.</exception>
    internal static string CreateProfileDirectory()
        => CreateProfileDirectory(ProfileRoots(Path.GetTempPath(), DarwinPaths.GetUserTemporaryDirectory()));

    /// <summary>Makes the profile folder in the first of <paramref name="roots"/> that can hold it.</summary>
    /// <exception cref="IOException">The folder could not be made in any of them, and the message says where it tried and why.</exception>
    internal static string CreateProfileDirectory(IReadOnlyList<string> roots)
    {
        List<string>? failures = null;
        foreach (string root in roots)
        {
            try
            {
                ReapProfiles(root);
                return CreateProfileDirectoryIn(root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                (failures ??= []).Add($"'{root}': {ex.Message}");
            }
        }

        throw new IOException("CEF has nowhere to keep its files while it runs. " + string.Join(" ", failures!));
    }

    /// <summary>
    /// Where the profile folder may be made, in the order to try: the system's folder for the user's temporary files, where
    /// there is one, then the temporary folder of the process.
    /// </summary>
    internal static string[] ProfileRoots(string temporaryFolder, string? systemTemporaryFolder)
        => systemTemporaryFolder is null || SameFolder(systemTemporaryFolder, temporaryFolder)
            ? [temporaryFolder]
            : [systemTemporaryFolder, temporaryFolder];

    private static bool SameFolder(string a, string b)
        => string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.Ordinal);

    private static string CreateProfileDirectoryIn(string root)
    {
        while (true)
        {
            string path = Path.Combine(root, "bc-" + Guid.NewGuid().ToString("N"));
            if (Directory.Exists(path) || File.Exists(path))
            {
                continue;
            }

            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(path);
            }
            else
            {
                Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            return path;
        }
    }

    // A unique profile is never reopened. Its marker is held until cef_shutdown returns, or until the OS closes
    // this process's handles on a crash. A worker starting at the same time sees either no marker or a busy one.
    [ExcludeFromCodeCoverage(Justification = "CEF pages are covered by the real-CEF tests; CI coverage jobs do not install CEF.")]
    internal static FileStream ClaimProfile(string profile)
    {
        var lease = new FileStream(Path.Combine(profile, ProfileMarker), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            // On Unix the file can be visible briefly before its lock is acquired. Only a complete marker counts.
            lease.WriteByte(1);
            lease.Flush();
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    [ExcludeFromCodeCoverage(Justification = "CEF pages are covered by the real-CEF tests; CI coverage jobs do not install CEF.")]
    private static void ReapProfiles(string root)
    {
        try
        {
            foreach (string path in Directory.EnumerateDirectories(root, "bc-*"))
            {
                if (!Guid.TryParseExact(Path.GetFileName(path).AsSpan(3), "N", out _))
                    continue;

                try
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                        continue;
                    if (!OperatingSystem.IsWindows()
                        && (PipeNames.Inspect(path) is not { IsDirectory: true } entry || entry.Owner != PipeNames.GetEffectiveUserId()))
                        continue;

                    string marker = Path.Combine(path, ProfileMarker);
                    if (!File.Exists(marker))
                    {
                        if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(path) < s_unmarkedProfileAge)
                            continue;
                    }
                    else
                    {
                        if ((File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0)
                            continue;

                        using var lease = new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                        if (lease.Length != 1 || lease.ReadByte() != 1)
                            continue;
                    }

                    RemoveProfile(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    // In use, already gone, or inaccessible to this user.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The temporary folder may allow creation but not enumeration.
        }
    }

    /// <summary>Removes a profile folder, its marker last, so that a folder that could not be emptied is still reaped later.</summary>
    /// <remarks>
    /// On Windows this always leaves something at shutdown: CEF keeps its log (<c>chrome_debug.log</c>) open in the profile until
    /// the process ends, even with logging disabled. The next worker removes the rest.
    /// </remarks>
    /// <exception cref="IOException">Something in the folder could not be removed; the marker is still there.</exception>
    internal static void RemoveProfile(string profile)
    {
        Exception? failure = null;
        foreach (FileSystemInfo entry in new DirectoryInfo(profile).GetFileSystemInfos())
        {
            if (entry.Name == ProfileMarker)
                continue;

            try
            {
                if (entry is DirectoryInfo directory)
                    directory.Delete(recursive: true);
                else
                    entry.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure ??= ex;
            }
        }

        if (failure is not null)
            throw new IOException($"The profile folder '{profile}' could not be emptied.", failure);

        Directory.Delete(profile, recursive: true);
    }

    [ExcludeFromCodeCoverage(Justification = "CEF pages are covered by the real-CEF tests; CI coverage jobs do not install CEF.")]
    public static void Shutdown()
    {
        CefLibrary.cef_shutdown();
        s_app?.Release();
        s_app = null;
        s_profileLease?.Dispose();
        s_profileLease = null;
        if (ProfileDirectory is { } profile)
        {
            try
            {
                RemoveProfile(profile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next worker reaps what is left.
            }
        }
    }

    /// <summary>The switches every page process gets, for a worker that runs without Chromium's sandbox.</summary>
    public static string[] GetSwitches() => GetSwitches(sandbox: false);

    /// <summary>The switches every page process gets: no network, no sound, nothing that waits for a person.</summary>
    /// <param name="sandbox">Whether Chromium's sandbox runs, which on Linux means its zygote does.</param>
    public static string[] GetSwitches(bool sandbox)
    {
        var list = new List<string>
        {
            // Every host name fails to resolve; the page's own files come from the worker, not from a server.
            "host-resolver-rules=MAP * ~NOTFOUND",
            // An address needs no resolving, so a page could still name one on this machine. Everything that goes through
            // the network stack is sent to a proxy that nothing listens on, loopback included (the bypass list takes away the
            // exception for loopback), which also leaves the machine's own proxy settings out of it.
            "proxy-server=socks5://127.0.0.1:1",
            "proxy-bypass-list=<-loopback>",
            "mute-audio",
            "autoplay-policy=no-user-gesture-required",
            "disable-background-networking",
            "disable-component-update",
            "disable-sync",
            "disable-default-apps",
            "no-default-browser-check",
            // Asks for no UDP unless a proxy carries it. It did not keep the datagrams of a peer connection from reaching a
            // listener when it was the only measure, so what holds is that the page has no peer connection (see the
            // script PageSession runs before a page's own); this stays for builds of CEF that act on it.
            "force-webrtc-ip-handling-policy=disable_non_proxied_udp",
            // IsolateSandboxedIframes: a sandboxed frame stays in the page's own process, where the script that takes away the
            // peer connection (see PageSession) runs, instead of being drawn in a process that the script does not reach.
            "disable-features=Translate,MediaRouter,OptimizationHints,InterestFeedContentSuggestions,IsolateSandboxedIframes",
            // One begin frame commits, activates and draws what the page changed, instead of drawing the last commit
            // first; HyperFrames' own renderer runs its begin-frame capture with the same switches.
            "run-all-compositor-stages-before-draw",
            // Chromium plays no animated picture by the clock of the machine, which in the mode above could also keep a frame from
            // finishing: the helper that seeks the page gives an <img> of one the picture of the time (see PageSession).
            // It would also load an <img loading="lazy"> only near the viewport, while the seek waits for every image: one far below it
            // would keep the frame from being drawn.
            "blink-settings=imageAnimationPolicy=2,lazyLoadEnabled=false",
            "disable-threaded-animation",
            "disable-checker-imaging",
            "disable-image-animation-resync",
        };
        if (OperatingSystem.IsMacOS())
        {
            // Without it the first launch asks for access to the keychain, which nobody is there to grant.
            list.Add("use-mock-keychain");
        }
        else if (OperatingSystem.IsLinux())
        {
            // Chromium connects to the display server at start-up, and refuses to start where there is none: on a server, in a
            // container, over ssh. Nothing here is shown in a window, so it takes the platform that has no display at all,
            // which also keeps the page's processes away from the user's X server.
            list.Add("ozone-platform=headless");
            if (!sandbox)
            {
                // Its processes are started from the executable, one by one, and not forked from a zygote (see DecideSandbox).
                list.Add("no-zygote");
            }

            // The headless platform has no display to draw on, so the GPU process cannot start its graphics there; the page
            // is drawn into memory by the software compositor, which this says at once instead of after several tries.
            list.Add("disable-gpu");
        }

        return [.. list];
    }
}
