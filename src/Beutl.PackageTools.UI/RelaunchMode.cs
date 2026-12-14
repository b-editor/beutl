using System.Diagnostics;
using System.Globalization;
using Beutl.Helpers;

namespace Beutl.PackageTools.UI;

// Waits for the exiting Beutl process and starts a new one without opening the package-tools window.
internal static class RelaunchMode
{
    public const string Flag = "--relaunch";
    public const string WaitPidOption = "--wait-pid";
    private static readonly TimeSpan s_waitTimeout = TimeSpan.FromSeconds(30);

    public static bool TryRun(string[] args)
        => TryRun(args, WaitForProcessExit, StartBeutl);

    internal static bool TryRun(string[] args, Func<int, bool> waitForExit, Action startBeutl)
    {
        if (!args.Contains(Flag, StringComparer.Ordinal))
            return false;

        int? pid = ParseWaitPid(args);
        if (pid is { } processId && !waitForExit(processId))
            return true;

        startBeutl();
        return true;
    }

    internal static int? ParseWaitPid(string[] args)
    {
        int idx = Array.IndexOf(args, WaitPidOption);
        if (idx >= 0
            && idx + 1 < args.Length
            && int.TryParse(args[idx + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid)
            && pid > 0)
        {
            return pid;
        }

        return null;
    }

    private static bool WaitForProcessExit(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return process.WaitForExit(s_waitTimeout);
        }
        catch (ArgumentException)
        {
            // Already exited.
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static void StartBeutl()
    {
        Process.Start(DotNetProcess.CreateBesideApplication("Beutl"))?.Dispose();
    }
}
