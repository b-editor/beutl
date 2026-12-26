using System.ComponentModel;
using System.Diagnostics;

namespace Beutl.CefWorker.Hosting;

/// <summary>
/// Chromium's sandbox on Linux: whether it can run under this worker, and the program that starts the processes it is made of.
/// </summary>
/// <remarks>
/// Chromium builds the sandbox in a zygote, a process that forks the ones which draw pages, and a .NET process cannot be
/// forked. CEF starts the program that <c>browser_subprocess_path</c> names for the zygote and for every other child, so with
/// the sandbox on that is <c>Beutl.CefWorker.Helper</c> (<c>native/cef-host</c>), which only loads CEF and runs its process
/// entry point: no .NET runtime starts in a page's process. The sandbox needs user namespaces, which some systems refuse to a
/// program that is not privileged (AppArmor on Ubuntu 24.04, a container's default seccomp profile, Flatpak), and Chromium does
/// not run its sandbox for the root user at all (it stops with "Running as root without --no-sandbox is not supported"); there
/// the pages are drawn without it, as before, and the worker says why.
/// </remarks>
internal static class LinuxSandbox
{
    public const string HelperName = "Beutl.CefWorker.Helper";

    private static readonly TimeSpan s_probeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Where the helper is: next to the worker, which is where the build puts it.</summary>
    public static string HelperPath => Path.Combine(AppContext.BaseDirectory, HelperName);

    /// <summary>What asking the helper whether the sandbox's namespaces can be made here gave, and why not.</summary>
    internal readonly record struct Probe(bool Usable, string? Reason);

    /// <summary>Decides whether the sandbox runs, from what the helper says and from what asked for it to be off.</summary>
    internal static SandboxDecision Decide(
        string helperPath,
        Func<string, Probe> probe,
        bool turnedOff,
        bool disabledByHost,
        bool root
    )
    {
        if (turnedOff)
        {
            return new SandboxDecision(false, "BEUTL_CEF_SANDBOX=0");
        }

        if (disabledByHost)
        {
            return new SandboxDecision(false, "The application started the worker without the sandbox.");
        }

        if (root)
        {
            // Chromium exits at start-up when the root user asks for its sandbox, so the worker must not.
            return new SandboxDecision(
                false,
                "Chromium does not run its sandbox for the root user; page processes run without it."
            );
        }

        if (!File.Exists(helperPath))
        {
            return new SandboxDecision(
                false,
                $"{HelperName}, which starts Chromium's zygote, is not next to the worker, so page processes run without the sandbox."
            );
        }

        Probe result = probe(helperPath);
        if (!result.Usable)
        {
            string reason = string.IsNullOrWhiteSpace(result.Reason) ? "" : $" ({result.Reason.Trim()})";
            return new SandboxDecision(
                false,
                $"Chromium's sandbox needs user namespaces, which this system does not give a program without privileges{reason}; page processes run without it."
            );
        }

        return new SandboxDecision(true, null);
    }

    /// <summary>Asks the helper whether the user, mount, pid and network namespaces the zygote needs can be made.</summary>
    internal static Probe RunProbe(string helperPath)
    {
        var info = new ProcessStartInfo(helperPath, "--probe-userns")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };

        try
        {
            using Process process = Process.Start(info)
                ?? throw new InvalidOperationException("The helper did not start.");
            Task<string> error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(s_probeTimeout))
            {
                process.Kill(entireProcessTree: true);
                return new Probe(false, "the helper did not answer in time");
            }

            return process.ExitCode == 0 ? new Probe(true, null) : new Probe(false, error.GetAwaiter().GetResult());
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return new Probe(false, ex.Message);
        }
    }
}
