using System.Reactive.Subjects;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.JsonConverters;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels;

public partial class EditViewModel : IContextCommandStateNotifier
{
    private readonly Subject<System.Reactive.Unit> _commandStateChangedSubject = new();
    private bool _commandStateNotifierDisposed;

    public IObservable<System.Reactive.Unit> CanExecuteChanged => _commandStateChangedSubject;

    // EditViewModel ctor で Player を初期化した直後に呼び、Player 系コマンドの ICommand.CanExecuteChanged を
    // 通知 Subject へ流す。これによりパレット表示中の再生状態遷移にも CanExecute が追従する。
    private void HookCommandStateNotifier()
    {
        foreach (System.Windows.Input.ICommand command in PlayerCommands())
        {
            command.CanExecuteChanged += OnPlayerCanExecuteChanged;
        }
    }

    private System.Windows.Input.ICommand[] PlayerCommands()
    {
        return [Player.PlayPause, Player.RenderAndPlay, Player.Next, Player.Previous, Player.Start, Player.End];
    }

    private void OnPlayerCanExecuteChanged(object? sender, EventArgs e)
    {
        if (!_commandStateNotifierDisposed)
        {
            _commandStateChangedSubject.OnNext(System.Reactive.Unit.Default);
        }
    }

    private void DisposeCommandStateNotifier()
    {
        _commandStateNotifierDisposed = true;
        foreach (System.Windows.Input.ICommand command in PlayerCommands())
        {
            command.CanExecuteChanged -= OnPlayerCanExecuteChanged;
        }

        _commandStateChangedSubject.Dispose();
    }

    // The frame the playhead is on, never before zero, and the name a new marker gets there.
    private (Rational Rate, MediaTime Time, string DefaultName) GetMarkerPlacement()
    {
        Rational rate = Player.GetFrameRate();
        MediaTime time = _editorClock.CurrentTime.Value.RoundToFrame(rate, MidpointRounding.AwayFromZero);
        if (time < MediaTime.Zero) time = MediaTime.Zero;
        return (rate, time, MarkerEditing.DefaultName(Scene.Markers.Count));
    }

    internal void ToggleMarkerAtCurrentTime()
    {
        (Rational rate, MediaTime time, string defaultName) = GetMarkerPlacement();

        // A marker pinned to a point on the frame is a note on the picture, which this key neither adds nor removes.
        SceneMarker? existing = Scene.Markers
            .FirstOrDefault(m => !m.IsPinned && m.Time.Value.RoundToFrame(rate, MidpointRounding.AwayFromZero) == time);
        if (existing != null)
        {
            Scene.Markers.Remove(existing);
            _logger.LogInformation("Removed marker at {Time}.", time);
        }
        else
        {
            Scene.Markers.Add(new SceneMarker(time, defaultName));
            _logger.LogInformation("Added marker at {Time}.", time);
        }

        HistoryManager.Commit(
            existing != null ? CommandNames.RemoveMarker : CommandNames.AddMarker,
            existing != null ? "CommandNames.RemoveMarker" : "CommandNames.AddMarker");
    }

    internal void SeekToAdjacentMarker(bool forward)
    {
        MediaTime current = _editorClock.CurrentTime.Value;
        MediaTime? target = null;
        Rational rate = Player.GetFrameRate();
        // A marker or scene bound within a tick of a frame, as one written by hand can be, counts as that frame.
        foreach (MediaTime marker in Scene.Markers.Select(m => m.Time.Value).Union([MediaTime.Zero, Scene.Start.Value, Scene.Duration.Value + Scene.Start.Value])
                     .Select(time => MediaTimeJsonConverter.SnapToFrame(time, rate)))
        {
            if (forward)
            {
                if (marker > current
                    && (target == null || marker < target.Value))
                {
                    target = marker;
                }
            }
            else
            {
                if (marker < current
                    && (target == null || marker > target.Value))
                {
                    target = marker;
                }
            }
        }

        if (target != null)
        {
            SeekAndScroll(target.Value);
        }
    }

    internal void SeekToAdjacentKeyFrame(bool forward)
    {
        if (this.GetService<FieldKeyFrameNavigation>()?.FindPointed() is { } field)
        {
            SeekToAdjacentKeyFrame(field, forward);
            return;
        }

        MediaTime current = _editorClock.CurrentTime.Value;

        CoreObject? sel = _editorSelection.SelectedObject.Value;
        Element? scope = sel as Element
            ?? (sel as IHierarchical)?.FindHierarchicalParent<Element>();
        if (sel != null && scope == null)
        {
            _logger.LogDebug(
                "Key frame seek: selection ({Type}) could not be resolved to an Element; falling back to scene-wide search.",
                sel.GetType().Name);
        }
        IReadOnlyList<Element> roots = scope != null
            ? new[] { scope }
            : Scene.Children.ToArray();

        SeekToKeyFrame(KeyFrameNavigationHelper.FindAdjacentKeyFrame(roots, current, forward), forward);
    }

    private void SeekToAdjacentKeyFrame(PropertyEditorViewModel field, bool forward)
        => SeekToKeyFrame(field.FindAdjacentKeyFrame(forward), forward);

    private void SeekToKeyFrame(MediaTime? target, bool forward)
    {
        if (target == null)
        {
            this.GetRequiredService<INotificationService>().ShowInformation(
                forward ? Strings.NextKeyFrame : Strings.PreviousKeyFrame,
                Strings.NoKeyFrameToSeek);
            return;
        }

        SeekAndScroll(target.Value);
    }

    internal void SeekAndScroll(MediaTime time)
    {
        _editorClock.Seek(time);

        if (FindToolTab<TimelineTabViewModel>() is { } timeline)
        {
            int currentZIndex = timeline.ToLayerNumber(timeline.Options.Value.Offset.Y);
            timeline.ScrollTo.Execute((new TimeRange(time, new MediaTime(1)), currentZIndex));
        }
    }
}
