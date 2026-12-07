using Avalonia.Threading;
using Beutl.AgentToolkit.Rendering;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.AgentHost;

// An export an agent runs in this Beutl. It is among the running outputs until it is disposed.
internal sealed class AgentExport : IRunningOutput, IObservedExport
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentExport>();

    // Never disposed: it has no timer, and the user can stop an export that has just ended.
    private readonly CancellationTokenSource _stop = new();
    private readonly string _outputPath;
    private readonly INotificationService _notifications;
    private readonly OutputProgressTracker _progress = new();
    private readonly Stopwatch _elapsed = new();
    private readonly IDisposable _tracking;

    internal AgentExport(
        EditorWorkspace workspace, Scene scene, string outputPath, INotificationService notifications, Guid? agentThreadId = null)
    {
        _outputPath = outputPath;
        _notifications = notifications;
        AgentThreadId = agentThreadId;
        Name = Path.GetFileName(outputPath);
        Title = scene.Uri is { } uri ? $"{Path.GetFileName(uri.LocalPath)} - {Name}" : Name;
        // Last, as it is listed from here on.
        _tracking = workspace.TrackRunningOutput(this);
    }

    public string Name { get; }

    public string Title { get; }

    string? IRunningOutput.DestinationFile => _outputPath;

    public bool IsByAgent => true;

    public Guid? AgentThreadId { get; }

    public IReadOnlyReactiveProperty<OutputProgress> Progress => _progress.Progress;

    public CancellationToken StopRequested => _stop.Token;

    public void Start()
    {
        _elapsed.Start();
        _progress.Start();
    }

    public void Report(long done, long total)
    {
        if (done < total)
            _progress.Report((double)done / total, _elapsed.Elapsed);
        else
            _progress.CompletePublishing();
    }

    public async void StopWithItsRun()
    {
        try
        {
            // The job and the encoder are cancelled on the thread pool, as the caller is on the UI thread.
            await _stop.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            s_logger.LogWarning(ex, "A cancellation callback of an agent's export failed.");
        }
    }

    // As for an export of the user's own. A turn can end before its export does, and then no agent says that it is done.
    public void Complete() => Notify(() => ExportNotices.ShowCompleted(_notifications, _outputPath));

    public void Fail(Exception exception)
        => Notify(() =>
        {
            if (!MacFileAccessPermission.TryShow(_notifications, exception))
            {
                _notifications.ShowError(
                    MessageStrings.OutputException, $"{Name}: {exception.Message}");
            }
        });

    public void Dispose() => _tracking.Dispose();

    // Only the UI thread has the language the user chose for Beutl; the request of an agent runs in the system's.
    private static void Notify(Action show) => Dispatcher.UIThread.Post(show);
}
