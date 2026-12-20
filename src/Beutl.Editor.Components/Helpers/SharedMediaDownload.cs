using Beutl.Editor.Components.VersionControlTab.ViewModels;

namespace Beutl.Editor.Components.Helpers;

// A shared media folder download from its remote while it runs.
internal sealed class SharedMediaDownload
{
    private readonly object _sync = new();
    private readonly CancellationTokenSource _cancellation = new();
    private string? _progressText;
    private int? _percentage;
    private bool _isCanceling;

    public SharedMediaDownload(string name, string destination)
    {
        Name = name;
        Destination = destination;
    }

    public string Name { get; }

    public string Destination { get; }

    public string? ProgressText
    {
        get
        {
            lock (_sync)
            {
                return _progressText;
            }
        }
    }

    public int? Percentage
    {
        get
        {
            lock (_sync)
            {
                return _percentage;
            }
        }
    }

    public bool IsCanceling
    {
        get
        {
            lock (_sync)
            {
                return _isCanceling;
            }
        }
    }

    internal CancellationToken Token => _cancellation.Token;

    public event EventHandler? Changed;

    public void Cancel()
    {
        lock (_sync)
        {
            if (_isCanceling)
                return;
            _isCanceling = true;
        }

        try
        {
            _cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void Report(string output)
    {
        VersionControlRemoteProgress progress = VersionControlRemoteProgress.FromOutput(output);
        lock (_sync)
        {
            _progressText = progress.Text;
            _percentage = progress.Percentage;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void DisposeCancellation() => _cancellation.Dispose();
}
