using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.Helpers;

// A pointer gesture's edit session: release, capture loss, playback start and detach confirm it; Escape and Undo cancel it.
internal sealed class DragSession : IPropertyEditorDragSession
{
    private readonly EditSession? _session;
    private readonly Action _confirm;
    private readonly Action _cancel;
    private readonly CompositeDisposable _watches = [];
    private bool _ended;

    private DragSession(EditSession? session, Action confirm, Action cancel)
    {
        _session = session;
        _confirm = confirm;
        _cancel = cancel;
    }

    // Null when another gesture holds history. Capture loss reaches captureOwner when it or a descendant holds the capture.
    public static DragSession? Begin(
        IServiceProvider editor,
        Control captureOwner,
        string? name,
        Action confirm,
        Action cancel,
        [CallerArgumentExpression(nameof(name))] string? expression = null
    )
    {
        EditSession? session = null;
        // Without a history, as in a view hosted on its own, the gesture still ends the same ways.
        if (editor.GetService<HistoryManager>() is { } history)
        {
            history.FlushPendingMutations();
            if (history.IsEditing)
                return null;

            session = history.BeginEdit(name, expression);
        }

        var drag = new DragSession(session, confirm, cancel);
        drag.Watch(editor, captureOwner);
        return drag;
    }

    // Ends the edit that a property editor previews in the drag, given whether the drag is confirmed. It runs before what
    // else ends the drag, while the session still takes what it writes.
    public Action<bool>? EndPreview { get; set; }

    public IDisposable Enter() => _session?.Enter() ?? Disposable.Empty;

    public void Confirm() => End(_confirm, complete: true);

    public void Cancel() => End(_cancel, complete: false);

    public void CancelOnTimeChange(IEditorClock clock)
    {
        MediaTime startTime = clock.CurrentTime.Value;
        _watches.Add(clock.CurrentTime.Where(time => time != startTime).Subscribe(_ => Cancel()));
    }

    public static void Connect(
        PropertyEditor control,
        IServiceProvider editor,
        Action<bool> endPreview,
        Action completeRepair
    )
    {
        control.OpenDragSession = (owner, stop) =>
        {
            if (editor.GetService<HistoryManager>() is null)
                return null;

            DragSession? drag = null;
            drag = Begin(
                editor,
                owner,
                CommandNames.EditProperty,
                () =>
                {
                    stop();
                    if (drag?._session?.Transaction.HasOperations == true)
                    {
                        using var scope = drag.Enter();
                        completeRepair();
                    }
                },
                stop
            );
            if (drag is not null)
                drag.EndPreview = endPreview;
            return drag;
        };
    }

    private void Watch(IServiceProvider editor, Control captureOwner)
    {
        if (_session is not null)
            _session.CancelRequested = Cancel;

        captureOwner.AddHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost);
        captureOwner.DetachedFromVisualTree += OnDetached;
        _watches.Add(
            Disposable.Create(() =>
            {
                captureOwner.RemoveHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost);
                captureOwner.DetachedFromVisualTree -= OnDetached;
            })
        );

        // A class handler sees Escape wherever the focus is, also in a flyout whose events stop at its popup.
        _watches.Add(
            InputElement.KeyDownEvent.AddClassHandler<InputElement>(
                (_, e) => OnKeyDown(e),
                RoutingStrategies.Tunnel,
                handledEventsToo: true
            )
        );

        if (editor.GetService<IPreviewPlayer>() is { } player)
        {
            _watches.Add(player.IsPlaying.Skip(1).Where(playing => playing).Subscribe(_ => Confirm()));
        }
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e) => Confirm();

    private void OnDetached(object? sender, Avalonia.VisualTreeAttachmentEventArgs e) => Confirm();

    private void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        e.Handled = true;
        Cancel();
    }

    private void End(Action finish, bool complete)
    {
        if (_ended)
            return;

        _ended = true;
        _watches.Dispose();
        if (_session is not null)
            _session.CancelRequested = null;
        try
        {
            if (EndPreview is { } endPreview)
            {
                using (_session?.IsOpen == true ? _session.Enter() : null)
                    endPreview(complete);
            }

            finish();
        }
        finally
        {
            if (_session?.IsOpen == true)
            {
                if (complete)
                    _session.Complete();
                else
                    _session.Cancel();
            }
        }
    }
}
