using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public partial class PlayerViewModel : IPreviewColorMatcher
{
    private CompositeDisposable? _colorMatchSubscriptions;

    // The match that goes on, or null.
    internal ReactivePropertySlim<ColorMatchSession?> ColorMatch { get; } = new();

    public void StartColorMatch(Element reference, IReadOnlyList<Element> targets)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(targets);
        if (_isDisposing || Scene is not { } scene || targets.Count == 0 || ColorMatchEdits.FindPicture(reference) is null
            || !targets.All(static target => ColorMatchEdits.FindEffects(target) is not null))
        {
            return;
        }

        FinishMatteTools();
        StopPuppetPinPlacement();
        EndEffectComparison();
        PointPick.Value?.Cancel();
        PathEditor.FigureContext.Value = null;
        IsFrameOnlyView.Value = false;
        SelectPreviewTool(PreviewTool.Move);
        _ = Pause();
        EditViewModel.HistoryManager.FlushPendingMutations();

        var session = new ColorMatchSession(
            scene, EditViewModel.GetRequiredService<SceneRenderServices>(), reference, targets, CurrentFrame.Value, _logger);
        session.Failed += _ =>
        {
            if (ColorMatch.Value != session) return;

            CancelColorMatch();
            EditViewModel.GetRequiredService<INotificationService>().ShowError(Strings.ColorMatch, MessageStrings.OperationFailed);
        };
        var subscriptions = new CompositeDisposable();
        _colorMatchSubscriptions = subscriptions;
        ColorMatch.Value = session;

        // Playing and another tool end it, and nothing is written. What plays as it starts is being paused.
        IsPlaying.SkipWhile(static playing => playing).Where(static playing => playing)
            .Subscribe(_ => CancelColorMatch())
            .DisposeWith(subscriptions);
        IsMoveMode.Where(move => !move && _toolAfterTemporaryHand is null)
            .Subscribe(_ => CancelColorMatch())
            .DisposeWith(subscriptions);
        IsFrameOnlyView.Where(static frameOnly => frameOnly).Subscribe(_ => CancelColorMatch()).DisposeWith(subscriptions);
        // A click on another element in the timeline takes the colors from that one.
        _editorSelection.SelectedObject.Skip(1)
            .Subscribe(selected =>
            {
                if (FindElement(selected) is { } element && scene.Children.Contains(element))
                    session.ChangeReference(element, CurrentFrame.Value);
            })
            .DisposeWith(subscriptions);

        targets.Select(target => ElementEditability.Observe(target)).Merge()
            .Where(static editable => !editable)
            .Subscribe(_ => CancelColorMatch())
            .DisposeWith(subscriptions);

        EventHandler edited = (_, _) => CheckColorMatch(session);
        scene.Edited += edited;
        Disposable.Create(() => scene.Edited -= edited).DisposeWith(subscriptions);
        session.Start();
    }

    // Gives the elements the colors, and shows the first of them with its effects.
    internal async void FinishColorMatch()
    {
        if (ColorMatch.Value is not { } session) return;

        // What was clicked last counts too.
        while (!session.Updating.IsCompleted) await session.Updating;
        if (ColorMatch.Value != session || !session.CanApply) return;

        EndColorMatchSubscriptions();
        session.Apply(EditViewModel.HistoryManager);
        ColorMatch.Value = null;
        session.Dispose();
        if (session.Targets.Count == 1) _editorSelection.Select(session.Targets[0]);
        else _editorSelection.SelectOnly(session.Targets);

        // What the match has made, open and in sight.
        if (ColorMatchEdits.FindEffects(session.Targets[0])?.Children.FirstOrDefault() is { } grading)
            EditViewModel.FindToolTab<ElementPropertyTabViewModel>()?.Reveal(grading, null);
    }

    internal void CancelColorMatch()
    {
        if (ColorMatch.Value is not { } session) return;

        EndColorMatchSubscriptions();
        ColorMatch.Value = null;
        session.Dispose();
    }

    private void EndColorMatchSubscriptions()
    {
        _colorMatchSubscriptions?.Dispose();
        _colorMatchSubscriptions = null;
    }

    // Ends the match where its elements are gone or can no longer be edited, and else shows what they have become.
    private void CheckColorMatch(ColorMatchSession session)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => CheckColorMatch(session));
            return;
        }

        if (ColorMatch.Value != session) return;

        ICollection<Element> elements = session.Scene.Children;
        if (!session.Targets.All(target => elements.Contains(target) && ColorMatchEdits.FindEffects(target) is not null)
            || ColorMatchEdits.FindPicture(session.Target.Element) != session.Target.Drawable)
        {
            CancelColorMatch();
            return;
        }

        if (!elements.Contains(session.Reference.Element)
            || ColorMatchEdits.FindPicture(session.Reference.Element) != session.Reference.Drawable)
        {
            if (ColorMatchEdits.FindReference(session.Scene, session.Targets) is { } other && other != session.Reference.Element)
                session.ChangeReference(other, CurrentFrame.Value);
            else
                CancelColorMatch();
            return;
        }

        session.Refresh();
    }
}
