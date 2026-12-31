using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SubjectFraming;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;
using AvaPoint = Avalonia.Point;
using AvaRect = Avalonia.Rect;
using AvaSize = Avalonia.Size;
using BtlPoint = Beutl.Graphics.Point;
using BtlRect = Beutl.Graphics.Rect;
using Icon = FluentIcons.Common.Icon;
using Matrix = Beutl.Graphics.Matrix;

namespace Beutl.Views;

// While a video is looked at for the people in it, a tag at the upper left says how far that is. Afterwards a click on somebody else has the
// video follow them.
public partial class PlayerView
{
    // Around the picture while somebody in it is picked.
    private const double PickingInset = 12;

    // Where the pointer is on the preview, while it could be on somebody.
    private AvaPoint? _personPointer;
    private PickablePerson? _pointedPerson;
    private PickablePerson? _pressedPerson;
    // While somebody is being picked, everybody has a box.
    private bool _showsAllPeople;
    private Matrix? _matrixBeforePicking;
    private Matrix _matrixOfPicking;

    private void SubscribeSubjectFraming(PlayerViewModel viewModel)
    {
        SubjectFramingSession session = viewModel.EditViewModel.GetRequiredService<SubjectFramingSession>();
        session.Status.CombineLatest(viewModel.IsFrameOnlyView, static (status, isFrameOnly) => isFrameOnly ? null : status)
            .ObserveOnUIDispatcher()
            .Subscribe(ShowFraming)
            .DisposeWith(_disposables);
        // The person moves on with the time, and what is selected can be another video.
        viewModel.AfterRendered.Select(static _ => 0)
            .Merge(viewModel.IsPlaying.Select(static _ => 0))
            .Merge(viewModel.EditViewModel.GetRequiredService<IEditorSelection>().SelectedObject.Select(static _ => 0))
            .ObserveOnUIDispatcher()
            .Subscribe(_ => ShowPersonAt(_personPointer))
            .DisposeWith(_disposables);
        session.Picking.ObserveOnUIDispatcher().Subscribe(element => ShowPicking(viewModel, element)).DisposeWith(_disposables);
        // What else is done ends it.
        viewModel.IsPlaying.Where(static plays => plays).Select(static _ => 0)
            .Merge(viewModel.IsMoveMode.Where(static moves => !moves).Select(static _ => 0))
            .Merge(viewModel.IsFrameOnlyView.Where(static isFrameOnly => isFrameOnly).Select(static _ => 0))
            .Merge(viewModel.EditViewModel.GetRequiredService<IEditorSelection>().SelectedElements.CollectionChangedAsObservable().Select(static _ => 0))
            .ObserveOnUIDispatcher()
            .Subscribe(_ => session.EndPicking())
            .DisposeWith(_disposables);
        Disposable.Create(() =>
        {
            ShowFraming(null);
            if (_showsAllPeople)
            {
                session.EndPicking();
                ShowPicking(viewModel, null);
            }

            ShowPersonAt(null);
        }).DisposeWith(_disposables);
    }

    private void SetupSubjectFraming()
    {
        framePanel.PointerExited += (_, _) =>
        {
            if (!_showsAllPeople) ShowPersonAt(null);
        };
        // While somebody is being picked, the frame is small, and most of the picture lies beside it.
        previewViewport.AddHandler(PointerMovedEvent, OnPersonPickMoved, RoutingStrategies.Tunnel);
        previewViewport.AddHandler(PointerPressedEvent, OnPersonPickPressed, RoutingStrategies.Tunnel);
    }

    private void OnPersonPickMoved(object? sender, PointerEventArgs e)
    {
        if (!_showsAllPeople) return;

        ShowPersonAt(e.GetPosition(image));
        e.Handled = true;
    }

    // A press beside everybody ends it.
    private void OnPersonPickPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_showsAllPeople || IsOnButton(e) || !e.GetCurrentPoint(previewViewport).Properties.IsLeftButtonPressed
            || DataContext is not PlayerViewModel viewModel)
        {
            return;
        }

        e.Handled = true;
        ShowPersonAt(e.GetPosition(image));
        var session = viewModel.EditViewModel.GetRequiredService<SubjectFramingSession>();
        if (_pointedPerson is { } person) session.Pick(person);
        else session.EndPicking();
    }

    // Makes the preview small enough for all of the picture, also what the frame leaves out, and as it was before once that is over.
    private void ShowPicking(PlayerViewModel viewModel, Element? element)
    {
        _showsAllPeople = element is not null;
        // Only the people count meanwhile.
        motionPathOverlay.Opacity = transformHandlesOverlay.Opacity = _showsAllPeople ? 0 : 1;
        if (element is null)
        {
            // Unless the user has moved it meanwhile.
            if (_matrixBeforePicking is { } before && viewModel.FrameMatrix.Value == _matrixOfPicking) viewModel.FrameMatrix.Value = before;
            _matrixBeforePicking = null;
        }
        else if (viewModel.EditViewModel.GetRequiredService<SubjectFramingSession>().FindPeople(element, viewModel.DisplayedTime) is [var person, ..]
            && ViewportTransform is { } viewport && image.TransformToVisual(framePanel) is { } toPanel)
        {
            var area = new AvaRect(0, 0, 1, 1).TransformToAABB(person.Placement.ToAvaMatrix() * viewport.FrameToPreview * toPanel);
            AvaSize room = framePanel.Bounds.Size;
            float scale = (float)Math.Clamp(
                Math.Min((room.Width - (2 * PickingInset)) / area.Width, (room.Height - (2 * PickingInset)) / area.Height), MinFrameMatrixScale, 1);
            _matrixBeforePicking = viewModel.FrameMatrix.Value;
            _matrixOfPicking = Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(
                (float)((room.Width / 2) - (area.Center.X * scale)), (float)((room.Height / 2) - (area.Center.Y * scale)));
            viewModel.FrameMatrix.Value = _matrixOfPicking;
            framePanel.Focus();
        }

        ShowPersonAt(_personPointer);
        UpdateSelectionBar();
    }

    private bool HandlePersonPickKey(KeyEventArgs e)
    {
        if (!_showsAllPeople || e.Key != Key.Escape || DataContext is not PlayerViewModel viewModel) return false;

        viewModel.EditViewModel.GetRequiredService<SubjectFramingSession>().EndPicking();
        return true;
    }

    // The person that a click at a point of the preview would have the selected video follow, with a box around them. Whether there is one.
    private bool ShowPersonAt(AvaPoint? pointer)
    {
        _personPointer = pointer;
        IReadOnlyList<PickablePerson> people = pointer is not null || _showsAllPeople ? FindPeople() : [];
        personPickOverlay.ShowOutlines(_showsAllPeople ? [.. people.Select(FindCorners).OfType<AvaPoint[]>()] : []);
        PickablePerson? person = pointer is { } point && ViewportTransform is { } viewport
            && (_showsAllPeople || transformHandlesOverlay.HitTest(point) is TransformHandlesOverlay.HandleKind.None)
            && viewport.ToFrame(point) is var place
                ? SubjectFramingSession.FindAt(people, new BtlPoint((float)place.X, (float)place.Y))
                : null;
        if (person is null && _pointedPerson is null) return false;

        bool wasShown = _pointedPerson is not null;
        _pointedPerson = person;
        personPickOverlay.ShowBox(person is null ? null : FindCorners(person), Strings.FitSubject_Pick, Icon.PersonCircle);
        if (person is not null || wasShown) ShowEditCursor(person is null ? null : Cursors.Hand);
        return person is not null;
    }

    private AvaPoint[]? FindCorners(PickablePerson person)
    {
        if (ViewportTransform is not { } viewport || image.TransformToVisual(personPickOverlay) is not { } toOverlay) return null;

        var box = new BtlRect(person.Box.X, person.Box.Y, person.Box.Width, person.Box.Height);
        return
        [
            .. new[] { box.TopLeft, box.TopRight, box.BottomRight, box.BottomLeft }
                .Select(corner => toOverlay.Transform(viewport.ToPreview(person.Placement.Transform(corner).ToAvaPoint()))),
        ];
    }

    private IReadOnlyList<PickablePerson> FindPeople()
        => DataContext is PlayerViewModel { IsMoveMode.Value: true, IsPlaybackActive: false, AreEditingHandlesShown.Value: true } viewModel
            && viewModel.EditViewModel.GetRequiredService<IEditorSelection>().SelectedElements is [Element element]
            && ElementEditability.IsEditable(element)
                ? viewModel.EditViewModel.GetRequiredService<SubjectFramingSession>().FindPeople(element, viewModel.DisplayedTime)
                : [];

    // Whom a press was on that has ended where it began.
    private void PickPressedPerson(PickablePerson? pressed)
    {
        _pressedPerson = null;
        if (pressed is null || DataContext is not PlayerViewModel viewModel) return;

        viewModel.EditViewModel.GetRequiredService<SubjectFramingSession>().Pick(pressed);
        ShowPersonAt(null);
    }

    private void ShowFraming(FramingStatus? status)
    {
        framingTag.IsVisible = status is not null;
        if (status is null) return;

        string percent = $"{Math.Floor(status.Progress * 100):0}%";
        framingText.Text = status.State switch
        {
            FramingState.Downloading => $"{GraphicsStrings.BackgroundRemoval_Downloading} {percent}",
            FramingState.Analyzing => string.Format(CultureInfo.CurrentCulture, Strings.FitSubject_Analyzing, percent),
            FramingState.NotFound => Strings.FitSubject_NotFound,
            FramingState.DownloadFailed => GraphicsStrings.BackgroundRemoval_DownloadFailed,
            _ => Strings.FitSubject_Failed,
        };
        framingWarning.IsVisible = !status.IsRunning;
        framingCancelButton.IsVisible = status.IsRunning;
        framingTag.Padding = new Thickness(8, 0, status.IsRunning ? 4 : 8, 0);
        framingText.Margin = new Thickness(0, 0, status.IsRunning ? 4 : 0, 0);
    }

    private void OnFramingCancelClick(object? sender, RoutedEventArgs e)
        => (DataContext as PlayerViewModel)?.EditViewModel.GetRequiredService<SubjectFramingSession>().Cancel();
}
