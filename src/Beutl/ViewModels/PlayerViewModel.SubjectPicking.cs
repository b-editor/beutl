using System.Reactive.Disposables;
using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Editor.Components.BackgroundMattes;
using Beutl.Editor.Components.Helpers;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public partial class PlayerViewModel : IPreviewSubjectPicker
{
    private readonly ReactivePropertySlim<BackgroundRemoval?> _pickingSubjects = new();
    private readonly ReactivePropertySlim<BackgroundRemoval?> _pickingFailed = new();
    private CompositeDisposable? _pickingSubscriptions;
    // Those that are over, but still wait for the model to answer their last clicks.
    private readonly List<SubjectPickingSession> _answeringPickings = [];

    // The picking that goes on, or null.
    internal ReactivePropertySlim<SubjectPickingSession?> SubjectPicking { get; } = new();

    IReadOnlyReactiveProperty<BackgroundRemoval?> IPreviewSubjectPicker.PickingSubjects => _pickingSubjects;

    IReadOnlyReactiveProperty<BackgroundRemoval?> IPreviewSubjectPicker.PickingFailed => _pickingFailed;

    public void StartPickingSubjects(BackgroundRemoval effect)
    {
        ArgumentNullException.ThrowIfNull(effect);
        if (_isDisposing || IsFrameOnlyView.Value || !BackgroundRemovalFinder.IsOn(effect)
            || EditViewModel.GetService(typeof(BackgroundRemovalSession)) is not BackgroundRemovalSession mattes
            || effect.FindHierarchicalParent<Element>() is not { } element
            || effect.FindHierarchicalParent<Drawable>() is not { } drawable)
        {
            return;
        }

        FinishBrush();
        EndPickingSubjects(ReferenceEquals(SubjectPicking.Value?.Effect, effect) ? SubjectPickEnd.HandsOver : SubjectPickEnd.Keeps);
        StopPuppetPinPlacement();
        EndEffectComparison();
        PointPick.Value?.Cancel();
        PathEditor.FigureContext.Value = null;
        SelectPreviewTool(PreviewTool.Move);
        _pickingFailed.Value = null;
        _ = Pause();
        // As where picking is tried again after a failure, which left every subject kept.
        if (effect.Subjects.Value != BackgroundRemovalSubjects.Picked)
        {
            effect.Subjects.Value = BackgroundRemovalSubjects.Picked;
            EditViewModel.HistoryManager.Commit(CommandNames.PickSubject);
        }

        var session = new SubjectPickingSession(this, mattes, EditViewModel.HistoryManager, effect, element, _logger);
        session.Failed += () =>
        {
            if (SubjectPicking.Value != session) return;

            FinishPickingSubjects();
            _pickingFailed.Value = effect;
        };
        var subscriptions = new CompositeDisposable();
        _pickingSubscriptions = subscriptions;
        SubjectPicking.Value = session;
        _pickingSubjects.Value = effect;

        // Playing, another element and another tool end picking, and keep the clicks. What plays as picking starts is being paused.
        IsPlaying.SkipWhile(static playing => playing).Where(static playing => playing)
            .Subscribe(_ => FinishPickingSubjects())
            .DisposeWith(subscriptions);
        _editorSelection.SelectedObject.Skip(1)
            .Where(selected => !ReferenceEquals(FindElement(selected), element))
            .Subscribe(_ => EndPickingSubjects(SubjectPickEnd.Keeps, isWithinChange: true))
            .DisposeWith(subscriptions);
        // A hand that is held for a moment to pan is no other tool.
        IsMoveMode.Where(move => !move && _toolAfterTemporaryHand is null)
            .Subscribe(_ => FinishPickingSubjects())
            .DisposeWith(subscriptions);
        IsFrameOnlyView.Where(static frameOnly => frameOnly).Subscribe(_ => FinishPickingSubjects()).DisposeWith(subscriptions);
        CurrentFrame.Skip(1).Subscribe(_ => session.Refresh()).DisposeWith(subscriptions);
        // On the render thread, where the frame has just been drawn: while mattes are added, the renderer soon forgets it again.
        AfterRendered
            .Subscribe(_ =>
            {
                Matrix? placement = MeasureSubjectPlacement(drawable, EditViewModel.Renderer.Value);
                Dispatcher.UIThread.Post(() => session.Place(placement));
            })
            .DisposeWith(subscriptions);

        EventHandler edited = (_, _) => CheckPickedEffect(session, session.Refresh);
        EventHandler analyzed = (_, _) => CheckPickedEffect(session, session.RefreshTracks);
        element.Edited += edited;
        mattes.Changed += analyzed;
        Disposable.Create(() =>
        {
            element.Edited -= edited;
            mattes.Changed -= analyzed;
        }).DisposeWith(subscriptions);
        session.Refresh();
    }

    public void FinishPickingSubjects() => EndPickingSubjects(SubjectPickEnd.Keeps);

    private void EndPickingSubjects(SubjectPickEnd how, bool isWithinChange = false)
    {
        if (SubjectPicking.Value is not { } session) return;

        _pickingSubscriptions?.Dispose();
        _pickingSubscriptions = null;
        SubjectPicking.Value = null;
        _pickingSubjects.Value = null;
        session.End(how, isWithinChange);
        _answeringPickings.RemoveAll(static other => other.IsDisposed);
        if (!session.IsDisposed) _answeringPickings.Add(session);
    }

    // When the editor closes, nothing more is written to the project.
    private void LeavePickingSubjects()
    {
        EndPickingSubjects(SubjectPickEnd.Leaves);
        foreach (SubjectPickingSession session in _answeringPickings)
            session.Dispose();
        _answeringPickings.Clear();
    }

    // Ends picking and takes back the clicks that it added.
    internal void CancelPickingSubjects() => EndPickingSubjects(SubjectPickEnd.TakesBack);

    // Ends picking where the effect can no longer take a click, and else has the session look again at what may have changed.
    private void CheckPickedEffect(SubjectPickingSession session, Action refresh)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => CheckPickedEffect(session, refresh));
            return;
        }

        if (SubjectPicking.Value != session) return;

        if (!ReferenceEquals(session.Effect.FindHierarchicalParent<Element>(), session.Element)
            || Scene?.Children.Contains(session.Element) != true)
        {
            EndPickingSubjects(SubjectPickEnd.Leaves);
            return;
        }

        // With every subject kept again, or with the effect switched off or behind another one, a click would do nothing.
        if (session.Effect.Subjects.Value != BackgroundRemovalSubjects.Picked || !BackgroundRemovalFinder.CanPick(session.Effect)
            || !BackgroundRemovalFinder.IsOn(session.Effect))
        {
            EndPickingSubjects(SubjectPickEnd.Keeps, isWithinChange: true);
            return;
        }

        refresh();
    }

    private static Element? FindElement(object? selected)
        => selected as Element ?? (selected as IHierarchical)?.FindHierarchicalParent<Element>();

    // Where the preview has the picture that effect gets, from the pixels that it is drawn by to those of the frame, or null while the
    // frame shows none, or while the renderer has yet to draw it again.
    internal async Task<Matrix?> FindSubjectPlacementAsync(BackgroundRemoval effect)
    {
        if (effect.FindHierarchicalParent<Drawable>() is not { } drawable) return null;

        SceneRenderer renderer = EditViewModel.Renderer.Value;
        return await RenderThread.Dispatcher.InvokeAsync(() => MeasureSubjectPlacement(drawable, renderer));
    }

    // On the render thread.
    private static Matrix? MeasureSubjectPlacement(Drawable drawable, SceneRenderer renderer)
    {
        if (renderer.IsDisposed) return null;

        (FrameFit Fit, PixelSize Size)? source = renderer.TryGetRenderedDrawableResource(drawable) switch
        {
            SourceVideo.Resource { Source: { } video } resource => (resource.FrameFit, video.LogicalFrameSize),
            SourceImage.Resource { Source: { } image } resource => (resource.FrameFit, image.FrameSize),
            _ => null,
        };
        if (source is not { } picture || renderer.GetLocalBoundary(drawable) is not var (_, transform)) return null;

        float scale = picture.Fit.CalculateScale(renderer.FrameSize.ToSize(1), picture.Size.ToSize(1));
        return Matrix.CreateScale(scale, scale) * transform;
    }
}
