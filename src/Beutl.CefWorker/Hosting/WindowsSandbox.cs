using System.Globalization;

namespace Beutl.CefWorker.Hosting;

/// <summary>
/// Chromium's sandbox on Windows: whether the worker was started the way that lets it run, and the sandbox info it passes on.
/// </summary>
/// <remarks>
/// Since M138 the sandbox is set up by CEF's <c>bootstrapc.exe</c>, which loads a client DLL, makes the sandbox info and calls
/// the DLL's <c>RunConsoleMain</c> with it. <c>Beutl.CefWorker.Host.dll</c> (<c>native/cef-host</c>) is that DLL: it starts this
/// program inside the bootstrap's process and passes the sandbox info on in <see cref="SandboxInfoVariable"/>, and it runs the
/// processes CEF starts for pages itself, so that no .NET runtime starts in them. A worker that was started from its own
/// executable has no sandbox info, and page processes run without the sandbox, as before.
/// </remarks>
internal static class WindowsSandbox
{
    /// <summary>The environment variable the host DLL hands the sandbox info in, as the hexadecimal value of the pointer.</summary>
    public const string SandboxInfoVariable = "BEUTL_SANDBOX_INFO";

    private static readonly Lazy<nint> s_info = new(TakeSandboxInfo);

    /// <summary>The sandbox info the bootstrap made, or zero when this worker was not started through it.</summary>
    public static nint SandboxInfo => s_info.Value;

    // Read once and removed: the processes CEF starts inherit the environment, and a pointer of this process means nothing there.
    private static nint TakeSandboxInfo()
    {
        string? value = Environment.GetEnvironmentVariable(SandboxInfoVariable);
        if (value is null)
        {
            return 0;
        }

        Environment.SetEnvironmentVariable(SandboxInfoVariable, null);
        return ulong.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong pointer)
            ? (nint)pointer
            : 0;
    }

    /// <summary>Decides whether the sandbox runs, from how the worker was started and from what asked for it to be off.</summary>
    internal static SandboxDecision Decide(bool hasSandboxInfo, bool turnedOff, bool disabledByHost)
    {
        if (turnedOff)
        {
            return new SandboxDecision(false, "BEUTL_CEF_SANDBOX=0");
        }

        if (disabledByHost)
        {
            return new SandboxDecision(false, "The application started the worker without the sandbox.");
        }

        if (!hasSandboxInfo)
        {
            return new SandboxDecision(
                false,
                "The worker was not started through CEF's bootstrap, which makes the sandbox info, so page processes run without the sandbox."
            );
        }

        return new SandboxDecision(true, null);
    }
}
