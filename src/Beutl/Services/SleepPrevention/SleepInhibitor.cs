namespace Beutl.Services.SleepPrevention;

/// <summary>
/// Asks the OS not to sleep for lack of input. The display may still turn off, and a user can still put the computer to
/// sleep. The OS forgets a request when the process ends, however it ends.
/// </summary>
internal static partial class SleepInhibitor
{
    // Disposing the result lets the system sleep again. The reason is shown to users who look up what keeps it awake.
    internal static Task<IDisposable> AcquireAsync(string reason)
    {
        if (OperatingSystem.IsWindows())
            return Task.FromResult<IDisposable>(WindowsPowerRequest.Create(reason));
        if (OperatingSystem.IsMacOS())
            return Task.FromResult<IDisposable>(MacOSPowerAssertion.Create(reason));
        if (OperatingSystem.IsLinux())
            return AcquireOnLinuxAsync(reason, DBusAddresses.OfThisProcess);

        throw new PlatformNotSupportedException();
    }
}
