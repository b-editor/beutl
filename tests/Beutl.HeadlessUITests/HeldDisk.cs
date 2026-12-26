using Avalonia.Threading;

namespace Beutl.HeadlessUITests;

// The disk as the new project dialog, the new scene dialog and phones ask it, holding each answer back until the test
// lets it through, so a test decides when, and in which order, the answers come. A question on the UI thread fails
// instead of waiting, as waiting there would stop the app until the drive answers.
internal sealed class HeldDisk : IDisposable
{
    // Only a test that hangs should reach this, as a failing one releases its answers through `using`. It is far above
    // what a slow machine needs: under load a test can hold an answer for half a minute and more, and a dialog takes a
    // question that gave up for a folder that is not there.
    private static readonly TimeSpan s_patience = TimeSpan.FromMinutes(5);
    private readonly object _sync = new();
    private readonly List<(string Path, bool OnUIThread)> _asked = [];
    private readonly List<Func<string, bool>> _released = [];
    private string? _givenUp;

    // The questions asked so far, in the order they came.
    public IReadOnlyList<(string Path, bool OnUIThread)> Asked
    {
        get
        {
            lock (_sync)
                return [.. _asked];
        }
    }

    public bool Exists(string path)
    {
        bool onUIThread = Dispatcher.UIThread.CheckAccess();
        lock (_sync)
        {
            _asked.Add((path, onUIThread));
            while (!_released.Exists(released => released(path)))
            {
                if (onUIThread)
                    throw new InvalidOperationException(
                        $"The UI thread asked about '{path}', and would wait for the disk."
                    );
                if (!Monitor.Wait(_sync, s_patience))
                {
                    _givenUp = path;
                    throw new TimeoutException($"The question about '{path}' was never let through.");
                }
            }
        }

        return Directory.Exists(path);
    }

    // Lets the questions about matching paths through, both those asked already and those asked later.
    public void Release(Func<string, bool> paths)
    {
        lock (_sync)
        {
            _released.Add(paths);
            Monitor.PulseAll(_sync);
        }
    }

    public void Release() => Release(static _ => true);

    public void Dispose()
    {
        Release();
        // Names the cause, as what a given up question leads to looks like a fault of the dialog.
        if (_givenUp is { } path)
        {
            Assert.Fail(
                $"The test held the answer about '{path}' for {s_patience.TotalMinutes} minutes, so HeldDisk "
                    + "gave it up. Other failures of this test may follow from that."
            );
        }
    }
}
