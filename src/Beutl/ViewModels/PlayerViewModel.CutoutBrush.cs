using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Editor.Components.BackgroundMattes;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public partial class PlayerViewModel : IPreviewCutoutBrush
{
    private readonly ReactivePropertySlim<BackgroundRemoval?> _brushing = new();
    private CompositeDisposable? _brushSubscriptions;

    // The painting that goes on, or null.
    internal ReactivePropertySlim<CutoutBrushSession?> CutoutBrush { get; } = new();

    IReadOnlyReactiveProperty<BackgroundRemoval?> IPreviewCutoutBrush.Brushing => _brushing;

    public void StartBrush(BackgroundRemoval effect)
    {
        ArgumentNullException.ThrowIfNull(effect);
        if (_isDisposing || IsFrameOnlyView.Value || !CanBrush(effect)
            || EditViewModel.GetService(typeof(BackgroundRemovalSession)) is not BackgroundRemovalSession mattes
            || effect.FindHierarchicalParent<Element>() is not { } element || !ElementEditability.IsEditable(element)
            || effect.FindHierarchicalParent<Drawable>() is not { } drawable)
        {
            return;
        }

        FinishMatteTools();
        StopPuppetPinPlacement();
        EndEffectComparison();
        PointPick.Value?.Cancel();
        PathEditor.FigureContext.Value = null;
        SelectPreviewTool(PreviewTool.Move);
        _ = Pause();

        var session = new CutoutBrushSession(this, mattes, EditViewModel.HistoryManager, effect, element, _logger);
        var subscriptions = new CompositeDisposable();
        _brushSubscriptions = subscriptions;
        CutoutBrush.Value = session;
        _brushing.Value = effect;

        // Playing, another element and another tool end the painting, and keep the strokes. What plays as it starts is being paused.
        IsPlaying.SkipWhile(static playing => playing).Where(static playing => playing)
            .Subscribe(_ => FinishBrush())
            .DisposeWith(subscriptions);
        _editorSelection.SelectedObject.Skip(1)
            .Where(selected => !ReferenceEquals(FindElement(selected), element))
            .Subscribe(_ => FinishBrush())
            .DisposeWith(subscriptions);
        // A hand that is held for a moment to pan is no other tool.
        IsMoveMode.Where(move => !move && _toolAfterTemporaryHand is null)
            .Subscribe(_ => FinishBrush())
            .DisposeWith(subscriptions);
        IsFrameOnlyView.Where(static frameOnly => frameOnly).Subscribe(_ => FinishBrush()).DisposeWith(subscriptions);
        ElementEditability.Observe(element).Where(static editable => !editable).Subscribe(_ => FinishBrush()).DisposeWith(subscriptions);
        CurrentFrame.Skip(1).Subscribe(_ => session.Refresh()).DisposeWith(subscriptions);
        // On the render thread, where the frame has just been drawn: while mattes are added, the renderer soon forgets it again.
        AfterRendered
            .Subscribe(_ =>
            {
                Matrix? placement = MeasureSubjectPlacement(drawable, EditViewModel.Renderer.Value);
                Dispatcher.UIThread.Post(() => session.Place(placement));
            })
            .DisposeWith(subscriptions);

        EventHandler edited = (_, _) => CheckBrushedEffect(session, session.Refresh);
        EventHandler analyzed = (_, _) => CheckBrushedEffect(session, session.RefreshMatte);
        element.Edited += edited;
        mattes.Changed += analyzed;
        Disposable.Create(() =>
        {
            element.Edited -= edited;
            mattes.Changed -= analyzed;
        }).DisposeWith(subscriptions);
        session.Refresh();
    }

    public void FinishBrush() => EndBrush(takesBack: false);

    // Ends the painting and takes back its strokes.
    internal void CancelBrush() => EndBrush(takesBack: true);

    // Picking subjects, painting over their mattes and matching colors are ended by whatever else takes the clicks on the preview.
    private void FinishMatteTools()
    {
        CancelColorMatch();
        FinishPickingSubjects();
        FinishBrush();
    }

    private void EndBrush(bool takesBack)
    {
        if (CutoutBrush.Value is not { } session) return;

        _brushSubscriptions?.Dispose();
        _brushSubscriptions = null;
        CutoutBrush.Value = null;
        _brushing.Value = null;
        if (takesBack) session.TakeBack();
        session.Dispose();
    }

    private static bool CanBrush(BackgroundRemoval effect)
        => BackgroundRemovalFinder.CanPick(effect) && BackgroundRemovalFinder.IsOn(effect);

    // Ends the painting where it would do nothing any more, and else has the session look again at what may have changed.
    private void CheckBrushedEffect(CutoutBrushSession session, Action refresh)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => CheckBrushedEffect(session, refresh));
            return;
        }

        if (CutoutBrush.Value != session) return;

        if (!ReferenceEquals(session.Effect.FindHierarchicalParent<Element>(), session.Element)
            || Scene?.Children.Contains(session.Element) != true || !CanBrush(session.Effect))
        {
            FinishBrush();
            return;
        }

        refresh();
    }
}
