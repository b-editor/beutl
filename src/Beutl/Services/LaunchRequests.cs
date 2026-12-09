using Avalonia.Threading;
using Beutl.Logging;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// What a start of Beutl asks for: the arguments of the first start, and a window that a later start asks the running process
// for over PackageLinkBroker (#5307). A later start gets a window as New Window opens one. Links go where the links of the
// first start go.
internal sealed class LaunchRequests
{
    private readonly ILogger _logger = Log.CreateLogger<LaunchRequests>();
    private readonly MainWindows _windows;
    private readonly Action<string> _openLink;
    private readonly CancellationTokenSource _stopped = new();

    public LaunchRequests(MainWindows windows, Action<string> openLink)
    {
        _windows = windows;
        _openLink = openLink;
    }

    // From any thread, as the broker asks on its own. From the exit on it is refused at once, without the UI thread, which
    // may have stopped by then.
    public Task<LaunchAnswer> AnswerAsync(WindowRequest request)
        => _stopped.IsCancellationRequested
            ? Task.FromResult(LaunchAnswer.Refused)
            : Dispatcher.UIThread.InvokeAsync(() => Answer(request)).GetTask();

    // The window opens here, before the answer, so that a window that cannot open leaves the start to go on by itself.
    public LaunchAnswer Answer(WindowRequest request)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_stopped.IsCancellationRequested)
            return LaunchAnswer.Refused;
        if (!_windows.Opened.IsCompleted)
            return LaunchAnswer.Starting;
        if (!_windows.CanOpenWindow || !request.TryTake())
            return LaunchAnswer.Refused;

        try
        {
            if (!_windows.TryOpen(out MainViewModel? opened))
                return LaunchAnswer.Refused;

            // Shown with the keyboard already; this restores the one it was opened beside when that is minimized.
            if (_windows.Find(opened) is { } window)
                MainWindows.BringToFront(window);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open a window for another start of Beutl.");
            return LaunchAnswer.Refused;
        }

        OpenLinks(request.Arguments);
        return LaunchAnswer.Accepted;
    }

    // Those of the first start.
    public void OpenArguments(IReadOnlyList<string> arguments) => OpenLinks(arguments);

    // From the exit of the application on.
    public void Stop() => _stopped.Cancel();

    private void OpenLinks(IReadOnlyList<string> arguments)
    {
        foreach (string argument in arguments)
        {
            if (BeutlLinkRequest.TryParse(argument, out _))
                _openLink(argument);
        }
    }
}
