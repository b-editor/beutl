using System.ComponentModel;
using System.Diagnostics;

namespace Beutl.RuntimeComponents;

// Runs a program that an installation needs, such as tar or a package manager, until it ends or the installation is canceled.
internal static class RuntimeComponentProcess
{
    public static async Task<(int ExitCode, string Output, string Error)> RunAsync(ProcessStartInfo info, CancellationToken cancellationToken)
    {
        using Process process = Start(info);
        Task<string> output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It has just ended.
            }

            // Killing is asynchronous, and the caller deletes the folder that the program writes to as soon as this returns; on Windows a
            // file that it still holds open cannot be deleted.
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }

            throw;
        }

        return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    private static Process Start(ProcessStartInfo info)
    {
        try
        {
            return Process.Start(info) ?? throw new RuntimeComponentException($"{info.FileName} could not be started.");
        }
        catch (Win32Exception ex)
        {
            throw new RuntimeComponentException($"{info.FileName} could not be started: {ex.Message}", ex);
        }
    }
}
