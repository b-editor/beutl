using Avalonia.Threading;
using Beutl.Animation;
using Beutl.Editor;
using Beutl.Language;

namespace Beutl.Views;

// Camera wheel steps that follow each other closely share one history entry.
internal sealed class CameraWheelEdit
{
    private readonly DispatcherTimer _timer = new();
    private HistoryManager? _history;
    private EditSession? _session;
    private IDisposable? _beforeMutation;

    public CameraWheelEdit() => _timer.Tick += (_, _) => Complete();

    // How long after a step the next one begins an entry of its own. Settable for tests, where a step can take longer.
    internal static TimeSpan Pause { get; set; } = TimeSpan.FromMilliseconds(400);

    // The steps of one entry are one edit, so they hold the easings beside their keyframes as they were before the first.
    public AddedKeyFrames Easings { get; } = new();

    // Null while another edit owns history; the step is then committed on its own.
    public IDisposable? Enter(HistoryManager history)
    {
        if (_session is not { IsOpen: true } || !ReferenceEquals(_history, history))
        {
            Complete();
            if (history.IsEditing) return null;

            _history = history;
            _session = history.BeginYieldingEdit(CommandNames.TransformElement);
            _beforeMutation = history.BeforeMutation.Subscribe(_ => Complete());
        }

        _timer.Stop();
        _timer.Interval = Pause;
        _timer.Start();
        return _session.Enter();
    }

    public void Complete()
    {
        _timer.Stop();
        _beforeMutation?.Dispose();
        _beforeMutation = null;
        Easings.Clear();
        EditSession? session = _session;
        _session = null;
        _history = null;
        if (session is { IsOpen: true })
            session.Complete();
    }
}
