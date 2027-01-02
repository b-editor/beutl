using Avalonia.Threading;
using Beutl.Logging;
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
    private readonly Task _startup;
    private readonly Action<string> _openLink;
    private readonly CancellationTokenSource _stopped = new();
    // Starts that come together, such as several files opened at once, each find the windows as the one before has left them.
    private readonly SemaphoreSlim _projectGate = new(1, 1);

    // startup completes once the startup tasks that projects need are over. They register the extensions, which a project can need
    // to be read, and bring back the projects of a crash.
    public LaunchRequests(MainWindows windows, Task startup, Action<string> openLink)
    {
        _windows = windows;
        _startup = startup;
        _openLink = openLink;
    }

    // From any thread, as the broker asks on its own. From the exit on it is refused at once, without the UI thread, which
    // may have stopped by then. Before the first window is there the start is told to ask again, also without the UI thread,
    // which is busy while Beutl starts.
    public Task<LaunchAnswer> AnswerAsync(WindowRequest request)
    {
        if (_stopped.IsCancellationRequested)
            return Task.FromResult(LaunchAnswer.Refused);
        if (!_windows.Opened.IsCompleted)
            return Task.FromResult(LaunchAnswer.Starting);

        return Dispatcher.UIThread.InvokeAsync(() => Answer(request)).GetTask();
    }

    // What the broker tells a start when the UI thread has not answered in time. While the startup tasks run, the UI thread
    // can be busy for a while, and the start asks again. Later the start goes on by itself.
    public LaunchAnswer AnswerLate()
        => !_stopped.IsCancellationRequested && !_startup.IsCompleted ? LaunchAnswer.Starting : LaunchAnswer.Refused;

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
                // It is shown with the keyboard, which the start has handed over to this process.
                if (!_windows.TryOpen(out _))
                    return LaunchAnswer.Refused;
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
        bool entered = false;
        try
        {
            await _projectGate.WaitAsync(token);
            entered = true;
            await _windows.Opened.WaitAsync(token);
            await _startup.WaitAsync(token);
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
        finally
        {
            if (entered)
                _projectGate.Release();
        }
    }
}
