using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Language;
using Beutl.ViewModels;
using Reactive.Bindings.Extensions;
using AvaPoint = Avalonia.Point;
using BtlPoint = Beutl.Graphics.Point;

namespace Beutl.Views;

// While subjects are picked, a click on the picture adds one or takes one away, and does nothing else. A bar at the bottom takes the
// last click back, and ends the picking. A middle drag still pans and
// the wheel still zooms. The handlers tunnel over the whole viewport, as the picture is shown uncut and can reach past the frame.
public partial class PlayerView
{
    private void SetupSubjectPicking()
    {
        previewViewport.AddHandler(PointerPressedEvent, OnSubjectPickPressed, RoutingStrategies.Tunnel);
        previewViewport.AddHandler(PointerReleasedEvent, OnSubjectPickReleased, RoutingStrategies.Tunnel);
        previewViewport.AddHandler(PointerMovedEvent, OnSubjectPickMoved, RoutingStrategies.Tunnel);
        previewViewport.PointerExited += (_, _) => SubjectPicking?.Hover(null);
        // Each names the key that does the same.
        ToolTip.SetTip(subjectPickCancelButton, $"{Strings.Cancel} (Esc)");
        ToolTip.SetTip(subjectPickDoneButton, $"{Strings.Done} (Enter)");
    }

    private SubjectPickingSession? SubjectPicking => (DataContext as PlayerViewModel)?.SubjectPicking.Value;

    private void SubscribeSubjectPicking(PlayerViewModel viewModel)
    {
        SubjectPickingSession? shown = null;
        viewModel.SubjectPicking
            .ObserveOnUIDispatcher()
            .Subscribe(session =>
            {
                shown?.Changed -= ShowSubjectPicking;
                bool started = session != null && session != shown;
                shown = session;
                shown?.Changed += ShowSubjectPicking;
                ShowSubjectPicking();
                // The keys that end picking are those of the preview.
                if (started) Dispatcher.UIThread.Post(() => framePanel.Focus());
            })
            .DisposeWith(_disposables);
        Disposable.Create(() =>
        {
            shown?.Changed -= ShowSubjectPicking;
            shown = null;
            subjectPickOverlay.Show(null, default);
        }).DisposeWith(_disposables);
    }

    private void ShowSubjectPicking()
    {
        // While the bar leaves, its buttons keep the look they had.
        if (SubjectPicking is { } session)
        {
            subjectPickUndoButton.IsEnabled = session.CanUndo;
            subjectPickDoneButton.IsEnabled = session.HasPicks;
        }

        PlaceSubjectOverlay();
    }

    private void OnSubjectPickUndoClick(object? sender, RoutedEventArgs e)
    {
        ColorMatch?.UndoClick();
        SubjectPicking?.UndoClick();
        framePanel.Focus();
    }

    private void OnSubjectPickCancelClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PlayerViewModel viewModel) return;

        viewModel.CancelColorMatch();
        viewModel.CancelPickingSubjects();
    }

    private void OnSubjectPickDoneClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PlayerViewModel viewModel) return;

        viewModel.FinishColorMatch();
        viewModel.FinishPickingSubjects();
    }

    private bool IsOnSubjectPickBar(RoutedEventArgs e)
        => e.Source is Visual source && (source == subjectPickBar || subjectPickBar.IsVisualAncestorOf(source));

    private void PlaceSubjectOverlay()
    {
        if (SubjectPicking?.Scene is not { } scene || ViewportTransform is not { } viewport
            || image.TransformToVisual(subjectPickOverlay) is not { } toOverlay)
        {
            subjectPickOverlay.Show(null, default);
            return;
        }

        subjectPickOverlay.Show(scene, scene.ToFrame.ToAvaMatrix() * viewport.FrameToPreview * toOverlay);
    }

    // The point of the picture under the pointer, as fractions of it, or null off the picture.
    private (float X, float Y)? PicturePointUnder(PointerEventArgs e)
    {
        if (SubjectPicking?.Scene is not { } scene || ViewportTransform is not { } viewport
            || !scene.ToFrame.TryInvert(out Beutl.Graphics.Matrix fromFrame))
        {
            return null;
        }

        AvaPoint frame = viewport.ToFrame(e.GetPosition(image));
        BtlPoint local = fromFrame.Transform(new BtlPoint((float)frame.X, (float)frame.Y));
        float x = local.X / scene.Size.Width, y = local.Y / scene.Size.Height;
        return x is >= 0 and <= 1 && y is >= 0 and <= 1 ? (x, y) : null;
    }

    // What lies over the preview with buttons of its own keeps its clicks.
    private static bool IsOnButton(RoutedEventArgs e) => (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null;

    private void OnSubjectPickPressed(object? sender, PointerPressedEventArgs e)
    {
        if (SubjectPicking is not { } session) return;
        if (IsOnSubjectPickBar(e))
        {
            // A press on the ground of the bar is for nothing under it.
            if (!IsOnButton(e)) e.Handled = true;
            return;
        }

        if (IsOnButton(e)) return;

        PointerPointProperties properties = e.GetCurrentPoint(previewViewport).Properties;
        if (properties.IsMiddleButtonPressed) return;

        framePanel.Focus();
        // A click off the picture picks nothing.
        if (properties.IsLeftButtonPressed && PicturePointUnder(e) is var (x, y))
            session.Click(x, y, e.KeyModifiers.HasFlag(KeyModifiers.Alt));

        e.Handled = true;
    }

    private void OnSubjectPickReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (SubjectPicking is null || IsOnButton(e) || e.InitialPressMouseButton == MouseButton.Middle) return;

        e.Handled = true;
    }

    private void OnSubjectPickMoved(object? sender, PointerEventArgs e)
    {
        // A finger and a pen have no hover.
        if (e.Pointer.Type == PointerType.Mouse) SubjectPicking?.Hover(IsOnSubjectPickBar(e) ? null : PicturePointUnder(e));
    }

    private bool HandleSubjectPickKey(KeyEventArgs e)
    {
        if (DataContext is not PlayerViewModel { SubjectPicking.Value: not null } viewModel || e.KeyModifiers != KeyModifiers.None)
            return false;

        switch (e.Key)
        {
            case Key.Enter:
                viewModel.FinishPickingSubjects();
                return true;
            case Key.Escape:
                viewModel.CancelPickingSubjects();
                return true;
            default:
                return false;
        }
    }
}
