using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Language;
using Beutl.Media.Mattes;
using Beutl.ViewModels;
using Reactive.Bindings.Extensions;
using AvaPoint = Avalonia.Point;
using BtlPoint = Beutl.Graphics.Point;

namespace Beutl.Views;

// While a cutout is corrected, a drag on the picture paints what is kept or removed, and does nothing else. A bar at the bottom has the
// brush, takes the last stroke back, and ends the painting. A middle drag still pans and the wheel still zooms.
public partial class PlayerView
{
    // The slider goes from the smallest to the largest brush in equal steps of how much larger each one is.
    private const double BrushSliderEnd = 100;
    private const double BrushKeyStep = 6;
    private static readonly int[] s_brushReaches = [0, CutoutBrushSession.KeepingReach, BackgroundRemovalStroke.WholeVideo];

    private (float X, float Y)? _brushAt;
    private bool _turnsBrushRound;
    private bool _isShowingBrush;

    private CutoutBrushSession? CutoutBrush => (DataContext as PlayerViewModel)?.CutoutBrush.Value;

    private void SetupCutoutBrush()
    {
        previewViewport.AddHandler(PointerPressedEvent, OnBrushPressed, RoutingStrategies.Tunnel);
        previewViewport.AddHandler(PointerMovedEvent, OnBrushMoved, RoutingStrategies.Tunnel);
        previewViewport.AddHandler(PointerReleasedEvent, OnBrushReleased, RoutingStrategies.Tunnel);
        previewViewport.AddHandler(PointerCaptureLostEvent, (_, _) => CutoutBrush?.Finish(), RoutingStrategies.Bubble, handledEventsToo: true);
        previewViewport.PointerExited += (_, _) =>
        {
            if (CutoutBrush is not { IsPainting: false }) return;
            _brushAt = null;
            PlaceBrushOverlay();
        };
        ToolTip.SetTip(brushKeeps, GraphicsStrings.BackgroundRemoval_BrushKeeps_Tip);
        ToolTip.SetTip(brushRemoves, GraphicsStrings.BackgroundRemoval_BrushRemoves_Tip);
        ToolTip.SetTip(brushSize, $"{GraphicsStrings.BackgroundRemoval_BrushSize} ([ ])");
        ToolTip.SetTip(brushCancelButton, $"{Strings.Cancel} (Esc)");
        ToolTip.SetTip(brushDoneButton, $"{Strings.Done} (Enter)");
        brushSize.Maximum = BrushSliderEnd;
        string[] names =
        [
            GraphicsStrings.BackgroundRemoval_ReachFrame,
            string.Format(CultureInfo.CurrentCulture, GraphicsStrings.BackgroundRemoval_ReachFrames, CutoutBrushSession.KeepingReach),
            GraphicsStrings.BackgroundRemoval_ReachVideo,
        ];
        brushReach.ItemsSource = names.Select((name, index) =>
        {
            var item = new ComboBoxItem { Content = name, Tag = s_brushReaches[index] };
            ToolTip.SetTip(item, index == 0 ? GraphicsStrings.BackgroundRemoval_ReachFrame_Tip : GraphicsStrings.BackgroundRemoval_ReachFrames_Tip);
            return item;
        }).ToArray();
        // The keys of the brush are those of the preview.
        brushReach.DropDownClosed += (_, _) => framePanel.Focus();
        brushKind.SelectionChanged += (_, _) =>
        {
            if (!_isShowingBrush) CutoutBrush?.Removes = brushKind.SelectedIndex == 1;
        };
        brushSize.ValueChanged += (_, e) =>
        {
            if (!_isShowingBrush) CutoutBrush?.Size = SizeAt(e.NewValue);
        };
        brushReach.SelectionChanged += (_, _) =>
        {
            if (!_isShowingBrush && brushReach.SelectedItem is ComboBoxItem { Tag: int reach }) CutoutBrush?.Reach = reach;
        };
    }

    private static double SizeAt(double value)
        => CutoutBrushSession.SmallestSize * Math.Pow(CutoutBrushSession.LargestSize / CutoutBrushSession.SmallestSize, value / BrushSliderEnd);

    private static double SliderValueOf(double size)
        => BrushSliderEnd * Math.Log(size / CutoutBrushSession.SmallestSize)
            / Math.Log(CutoutBrushSession.LargestSize / CutoutBrushSession.SmallestSize);

    private void SubscribeCutoutBrush(PlayerViewModel viewModel)
    {
        CutoutBrushSession? shown = null;
        viewModel.CutoutBrush
            .ObserveOnUIDispatcher()
            .Subscribe(session =>
            {
                shown?.Changed -= ShowCutoutBrush;
                bool started = session != null && session != shown;
                shown = session;
                shown?.Changed += ShowCutoutBrush;
                RevealMotion.SetIsShown(cutoutBrushBar, session != null);
                if (session == null)
                {
                    RevealMotion.SetIsShown(cutoutBrushProgress, false);
                    _brushAt = null;
                    _turnsBrushRound = false;
                }

                ShowCutoutBrush();
                // The keys that end the painting are those of the preview.
                if (started) Dispatcher.UIThread.Post(() => framePanel.Focus());
            })
            .DisposeWith(_disposables);
        Disposable.Create(() =>
        {
            shown?.Changed -= ShowCutoutBrush;
            shown = null;
            cutoutBrushOverlay.Show(null, default, null);
        }).DisposeWith(_disposables);
    }

    private void ShowCutoutBrush()
    {
        // While the bar leaves, its parts keep the look they had.
        if (CutoutBrush is { } session)
        {
            _isShowingBrush = true;
            brushKind.SelectedIndex = session.Removes ? 1 : 0;
            brushSize.Value = SliderValueOf(session.Size);
            brushReach.IsVisible = session.HasReach;
            brushReach.SelectedIndex = Array.IndexOf(s_brushReaches, session.Reach);
            brushUndoButton.IsEnabled = session.IsPainting || session.CanUndo;
            brushDoneButton.IsEnabled = session.CanUndo;
            _isShowingBrush = false;
            double? progress = session.Progress;
            RevealMotion.SetIsShown(cutoutBrushProgress, progress != null);
            if (progress is { } part)
            {
                cutoutBrushProgressText.Text = string.Format(
                    CultureInfo.CurrentCulture, GraphicsStrings.BackgroundRemoval_BrushFollowing, (int)(part * 100));
            }
        }

        PlaceBrushOverlay();
    }

    private void PlaceBrushOverlay()
    {
        if (CutoutBrush is not { Scene: { } scene } session || ViewportTransform is not { } viewport
            || image.TransformToVisual(cutoutBrushOverlay) is not { } toOverlay)
        {
            cutoutBrushOverlay.Show(null, default, null);
            return;
        }

        cutoutBrushOverlay.Show(
            scene, scene.ToFrame.ToAvaMatrix() * viewport.FrameToPreview * toOverlay,
            _brushAt is var (x, y) && session.BrushRadius is var (radiusX, radiusY)
                ? (new AvaPoint(x, y), radiusX, radiusY, session.Removes != _turnsBrushRound)
                : null);
    }

    private bool IsOnBrushBar(RoutedEventArgs e)
        => e.Source is Visual source && (source == cutoutBrushBar || cutoutBrushBar.IsVisualAncestorOf(source)
            || source.FindAncestorOfType<PopupRoot>() is not null);

    private void OnBrushPressed(object? sender, PointerPressedEventArgs e)
    {
        if (CutoutBrush is not { } session) return;
        // The parts of the bar take their own presses, and one on its ground is for nothing under it.
        if (IsOnBrushBar(e))
        {
            if (e.Source == cutoutBrushBar) e.Handled = true;
            return;
        }

        if (IsOnButton(e)) return;

        PointerPointProperties properties = e.GetCurrentPoint(previewViewport).Properties;
        if (properties.IsMiddleButtonPressed) return;

        framePanel.Focus();
        if (properties.IsLeftButtonPressed && BrushPointAt(e.GetPosition(previewViewport)) is var (x, y))
        {
            _brushAt = (x, y);
            _turnsBrushRound = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            e.Pointer.Capture(previewViewport);
            session.Begin(x, y, _turnsBrushRound);
        }

        e.Handled = true;
    }

    private void OnBrushMoved(object? sender, PointerEventArgs e)
    {
        if (CutoutBrush is not { } session) return;

        if (session.IsPainting)
        {
            foreach (PointerPoint point in e.GetIntermediatePoints(previewViewport))
            {
                if (BrushPointAt(point.Position) is var (x, y))
                {
                    _brushAt = (x, y);
                    session.Extend(x, y);
                }
            }

            e.Handled = true;
        }
        else
        {
            _turnsBrushRound = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            // A finger and a pen have no hover.
            _brushAt = e.Pointer.Type == PointerType.Mouse && !IsOnBrushBar(e) ? BrushPointAt(e.GetPosition(previewViewport)) : null;
        }

        PlaceBrushOverlay();
    }

    // The point of the picture at one of the viewport, as shares of it, which can lie past its edges.
    private (float X, float Y)? BrushPointAt(AvaPoint position)
    {
        if (CutoutBrush?.Scene is not { } scene || ViewportTransform is not { } viewport
            || previewViewport.TranslatePoint(position, image) is not { } onImage
            || !scene.ToFrame.TryInvert(out Beutl.Graphics.Matrix fromFrame))
        {
            return null;
        }

        AvaPoint frame = viewport.ToFrame(onImage);
        BtlPoint local = fromFrame.Transform(new BtlPoint((float)frame.X, (float)frame.Y));
        return (local.X / scene.Size.Width, local.Y / scene.Size.Height);
    }

    private void OnBrushReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (CutoutBrush is not { } session || !session.IsPainting || e.InitialPressMouseButton == MouseButton.Middle) return;

        session.Finish();
        e.Pointer.Capture(null);
        if (e.Pointer.Type != PointerType.Mouse) _brushAt = null;
        PlaceBrushOverlay();
        e.Handled = true;
    }

    private void OnBrushUndoClick(object? sender, RoutedEventArgs e)
    {
        CutoutBrush?.Undo();
        framePanel.Focus();
    }

    private void OnBrushCancelClick(object? sender, RoutedEventArgs e) => (DataContext as PlayerViewModel)?.CancelBrush();

    private void OnBrushDoneClick(object? sender, RoutedEventArgs e) => (DataContext as PlayerViewModel)?.FinishBrush();

    private bool HandleBrushKey(KeyEventArgs e)
    {
        if (DataContext is not PlayerViewModel { CutoutBrush.Value: { } session } viewModel) return false;

        if (e.Key is Key.LeftAlt or Key.RightAlt)
        {
            TurnBrushRound(true);
            return true;
        }

        if (e.KeyModifiers != KeyModifiers.None) return false;

        switch (e.Key)
        {
            case Key.Enter:
                // Also the stroke that is still being painted.
                session.Finish();
                viewModel.FinishBrush();
                return true;
            // First the stroke that is being painted, and then all of them.
            case Key.Escape when session.Drop():
                return true;
            case Key.Escape:
                viewModel.CancelBrush();
                return true;
            case Key.OemOpenBrackets:
                session.Size = SizeAt(SliderValueOf(session.Size) - BrushKeyStep);
                return true;
            case Key.OemCloseBrackets:
                session.Size = SizeAt(SliderValueOf(session.Size) + BrushKeyStep);
                return true;
            default:
                return false;
        }
    }

    private void HandleBrushKeyUp(KeyEventArgs e)
    {
        if (e.Key is Key.LeftAlt or Key.RightAlt) TurnBrushRound(false);
    }

    // What the outline of the brush says. A stroke stays what it was begun as.
    private void TurnBrushRound(bool turns)
    {
        if (CutoutBrush is not { IsPainting: false } || _turnsBrushRound == turns) return;

        _turnsBrushRound = turns;
        PlaceBrushOverlay();
    }
}
