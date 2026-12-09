using Avalonia.Threading;
using Beutl.Logging;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

// What a start of Beutl asks for: the arguments of the first start, and a window that a later start asks the running process
// for over PackageLinkBroker (#5307). A later start without a project gets a window as New Window opens one. Project files
// are shown where MainWindows.OpenProjectAsync shows them (#5308), on the first start too. Links go where the links of the
// first start go.
internal sealed class LaunchRequests
{
    private readonly ILogger _logger = Log.CreateLogger<LaunchRequests>();
    private readonly MainWindows _windows;
    private readonly Func<CancellationToken, Task> _waitForStartup;
    private readonly Action<string> _openLink;
    private readonly CancellationTokenSource _stopped = new();

    // waitForStartup completes once the startup tasks have registered the extensions, which a project can need to be read.
    public LaunchRequests(MainWindows windows, Func<CancellationToken, Task> waitForStartup, Action<string> openLink)
    {
        _windows = windows;
        _waitForStartup = waitForStartup;
        _openLink = openLink;
    }

    // From any thread, as the broker asks on its own. From the exit on it is refused at once, without the UI thread, which
    // may have stopped by then.
    public Task<LaunchAnswer> AnswerAsync(WindowRequest request)
        => _stopped.IsCancellationRequested
            ? Task.FromResult(LaunchAnswer.Refused)
            : Dispatcher.UIThread.InvokeAsync(() => Answer(request)).GetTask();

    // A window without a project opens here, before the answer, so that a window that cannot open leaves the start to go on by
    // itself. Projects are shown after the answer, once the startup tasks are over.
    public LaunchAnswer Answer(WindowRequest request)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_stopped.IsCancellationRequested)
            return LaunchAnswer.Refused;
        if (!_windows.Opened.IsCompleted)
            return LaunchAnswer.Starting;
        if (!_windows.CanOpenWindow || !request.TryTake())
            return LaunchAnswer.Refused;

        string[] projects = LaunchArguments.GetProjectFiles(request.Arguments);
        if (projects.Length == 0)
        {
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
        }
        else
        {
            OpenProjects(projects);
        }

        OpenLinks(request.Arguments);
        return LaunchAnswer.Accepted;
    }

    // Those of the first start.
    public void OpenArguments(IReadOnlyList<string> arguments)
    {
        OpenLinks(arguments);
        if (LaunchArguments.GetProjectFiles(arguments) is { Length: > 0 } projects)
            OpenProjects(projects);
    }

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

    // One after another, so that each finds the windows as the one before has left them.
    private async void OpenProjects(string[] files)
    {
        CancellationToken token = _stopped.Token;
        try
        {
            await _windows.Opened.WaitAsync(token);
            await _waitForStartup(token);
            foreach (string file in files)
            {
                token.ThrowIfCancellationRequested();
                await _windows.OpenProjectAsync(file);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open the projects that Beutl was started with.");
        }
    }
}
