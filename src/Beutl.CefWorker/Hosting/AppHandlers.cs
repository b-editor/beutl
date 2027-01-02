using Beutl.CefWorker.Interop;

namespace Beutl.CefWorker.Hosting;

/// <summary>The <c>cef_app_t</c> of the browser process: command-line switches and the message pump.</summary>
internal sealed unsafe class AppHandler : CefHandler<cef_app_t>
{
    private readonly BrowserProcessHandler _browserProcess = new();
    private readonly string[] _switches;

    public AppHandler(string[] switches)
    {
        _switches = switches;
    }

    public BrowserProcessHandler BrowserProcess => _browserProcess;

    protected override void Fill(cef_app_t* native)
    {
        native->on_before_command_line_processing = &OnBeforeCommandLineProcessing;
        native->get_browser_process_handler = &GetBrowserProcessHandler;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnBeforeCommandLineProcessing(cef_app_t* self, cef_string_t* processType, cef_command_line_t* commandLine)
    {
        try
        {
            // Only the browser process (an empty type) decides the switches; its children receive them.
            if (processType != null && processType->length != 0)
            {
                return;
            }

            foreach (string argument in Of<AppHandler>(self)._switches)
            {
                int separator = argument.IndexOf('=');
                using var name = new ScopedCefString(separator < 0 ? argument : argument[..separator]);
                if (separator < 0)
                {
                    commandLine->append_switch(commandLine, name.Pointer);
                }
                else
                {
                    using var value = new ScopedCefString(argument[(separator + 1)..]);
                    commandLine->append_switch_with_value(commandLine, name.Pointer, value.Pointer);
                }
            }
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF AppHandler.OnBeforeCommandLineProcessing failed.", ex);
        }
        finally
        {
            // The command line is a reference CEF gave to this call, whether or not a switch was added.
            CefObjects.Release(commandLine);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static cef_browser_process_handler_t* GetBrowserProcessHandler(cef_app_t* self)
    {
        try
        {
            return Of<AppHandler>(self)._browserProcess.Share();
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF AppHandler.GetBrowserProcessHandler failed.", ex);
            return null;
        }
    }
}

/// <summary>Tells the loop when CEF wants a turn, and when the browser process is ready, and tells each process it starts where CEF is.</summary>
internal sealed unsafe class BrowserProcessHandler : CefHandler<cef_browser_process_handler_t>
{
    /// <summary>The switch that carries the CEF folder to the processes started from this executable (Windows and Linux).</summary>
    public const string RootSwitch = "beutl-cef-dir";

    private readonly TaskCompletionSource _contextInitialized = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task ContextInitialized => _contextInitialized.Task;

    /// <summary>The CEF folder to hand to the processes CEF starts; they load the library from there.</summary>
    public string? ChildProcessRoot { get; set; }

    protected override void Fill(cef_browser_process_handler_t* native)
    {
        native->on_context_initialized = &OnContextInitialized;
        native->on_before_child_process_launch = &OnBeforeChildProcessLaunch;
        native->on_schedule_message_pump_work = &OnScheduleMessagePumpWork;
    }

    // A process started by CEF has the command line CEF gives it, and the environment this one has when it starts it; a
    // .NET program on Unix cannot change that environment, so the folder goes on the command line.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnBeforeChildProcessLaunch(cef_browser_process_handler_t* self, cef_command_line_t* commandLine)
    {
        try
        {
            if (Of<BrowserProcessHandler>(self).ChildProcessRoot is not { } root)
            {
                return;
            }

            using var name = new ScopedCefString(RootSwitch);
            using var value = new ScopedCefString(root);
            commandLine->append_switch_with_value(commandLine, name.Pointer, value.Pointer);
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF BrowserProcessHandler.OnBeforeChildProcessLaunch failed.", ex);
        }
        finally
        {
            CefObjects.Release(commandLine);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnContextInitialized(cef_browser_process_handler_t* self)
    {
        try
        {
            Of<BrowserProcessHandler>(self)._contextInitialized.TrySetResult();
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF BrowserProcessHandler.OnContextInitialized failed.", ex);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnScheduleMessagePumpWork(cef_browser_process_handler_t* self, long delayMs)
    {
        try
        {
            CefMainThread.Current?.SchedulePumpWork(delayMs);
        }
        catch (Exception ex)
        {
            WorkerLog.Error("CEF BrowserProcessHandler.OnScheduleMessagePumpWork failed.", ex);
        }
    }
}
