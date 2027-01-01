using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using AvaPoint = Avalonia.Point;
using AvaVector = Avalonia.Vector;

namespace Beutl.Views;

// The way of the selected object, when its position has keyframes. A press on one goes to its time, a drag moves it, and a right click
// opens its menu. A right click on the line between two of them opens the list of easings for it.
public partial class PlayerView
{
    // What the last frame was drawn under, which places the way for any keyframes until the next one.
    private (Drawable Drawable, Element Element, DrawnTransform[] Drawn)? _motionDrawn;

    private MotionPath? _motionPath;

    // Whether the last press went to another time. The second press of a double click is then not for what came under the pointer.
    private bool _soughtKeyFrame;

    // The menu that is open on a keyframe.
    internal FAMenuFlyout? KeyFrameMenu { get; private set; }

    // The list of easings that the line or the menu opened last.
    internal Flyout? EasingList { get; private set; }

    // Those of the list or the menu that is open, whose lines stay marked.
    private KeyFrameEasings? _openEasings;

    // The later keyframes of the lines under the pointer.
    private IKeyFrame[] _linesUnderPointer = [];

    // The frame takes the pointer itself. Beside it, where it is smaller than the preview, only the keyframes are there for a press.
    private void SetupMotionPath()
    {
        previewViewport.PointerPressed += (sender, e) =>
        {
            if (!IsOverFrame(e) && FindMotionPathKey(e.GetPosition(image)) is not null && e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
                OnFramePointerPressed(sender, e);
        };
        previewViewport.PointerMoved += (_, e) =>
        {
            bool isBeside = !IsOverFrame(e) && _mouseState is null;
            MotionPathOverlay.Key? key = isBeside ? FindMotionPathKey(e.GetPosition(image)) : null;
            previewViewport.Cursor = key is null ? null : Cursors.Hand;
            ShowKeyFrameTip(previewViewport, key);
            if (isBeside) MarkLinesAt(e.GetPosition(image));
        };
        previewViewport.PointerExited += (_, _) => MarkLinesAt(null);
        previewViewport.ContextRequested += (_, e) =>
        {
            if (!IsOverFrame(e) && e.TryGetPosition(image, out AvaPoint point)) e.Handled = OpenMotionPathMenu(point);
        };

        bool IsOverFrame(Avalonia.Interactivity.RoutedEventArgs e)
            => e.Source is Avalonia.Visual source && (ReferenceEquals(source, framePanel) || framePanel.IsVisualAncestorOf(source));
    }

    private void SubscribeMotionPath(PlayerViewModel viewModel)
    {
        viewModel.ShowsMotionPath.Skip(1).ObserveOnUIDispatcher().Subscribe(_ => UpdateMotionPath()).DisposeWith(_disposables);
        Disposable.Create(() =>
        {
            _motionDrawn = null;
            ShowMotionPath();
        }).DisposeWith(_disposables);
    }

    private void UpdateMotionPath()
    {
        if (DataContext is not PlayerViewModel { ShowsMotionPath.Value: true, IsPlaybackActive: false, AreEditingHandlesShown.Value: true } viewModel
            || transformHandlesOverlay is not { HidesHandles: false, Drawable: { } drawable, Element: { } element }
            || !MotionPath.HasKeys(drawable, viewModel.DisplayedTime))
        {
            _motionDrawn = null;
            ShowMotionPath();
            return;
        }

        // The one of another object goes at once.
        if (!ReferenceEquals(_motionDrawn?.Drawable, drawable))
        {
            _motionDrawn = null;
            ShowMotionPath();
        }

        int generation = _transformHandleGeneration;
        SceneRenderer renderer = viewModel.EditViewModel.Renderer.Value;
        _ = UpdateAsync();

        async Task UpdateAsync()
        {
            try
            {
                DrawnTransform[]? drawn = await RenderThread.Dispatcher.InvokeAsync(
                    () => renderer.IsDisposed ? null : renderer.GetDrawnTransforms(drawable));
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    // It can have been switched off meanwhile, or a text be edited.
                    if (generation != _transformHandleGeneration || !viewModel.ShowsMotionPath.Value || transformHandlesOverlay.HidesHandles) return;

                    _motionDrawn = drawn is null ? null : (drawable, element, drawn);
                    ShowMotionPath();
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                _logger.LogError(ex, "Failed to find what the selected object is drawn under.");
            }
        }
    }

    // Shows what the keyframes are now, which can be ahead of the frame while one is dragged.
    private void ShowMotionPath()
    {
        MotionPathOverlay.Content? content = null;
        _motionPath = null;
        if (_motionDrawn is var (drawable, element, drawn) && DataContext is PlayerViewModel viewModel && ViewportTransform is { } viewport)
        {
            Rational rate = viewModel.GetFrameRate();
            MediaTime now = viewModel.DisplayedTime;
            _motionPath = MotionPath.Create(drawable, element.Range, rate, drawn, now);
            if (_motionPath is { } path)
            {
                content = new MotionPathOverlay.Content(
                    [.. path.Line.Select(item => Map(item.Point))], [.. path.Frames.Select(Map)], path.FrameStep,
                    [.. path.Keys.Select(key => new MotionPathOverlay.Key(
                        key, Map(key.Position), FindDirection(key, new Vector(1, 0)), FindDirection(key, new Vector(0, 1)),
                        FindShownTime(key.Time, element, rate) == now))],
                    path.Keys.Any(path.CanMove));
            }

            AvaPoint Map(Beutl.Graphics.Point point) => viewport.ToPreview(point.ToAvaPoint());

            AvaVector FindDirection(MotionPathKey key, Vector along)
            {
                AvaVector direction = Map(key.Map(key.Translation + along)) - Map(key.Position);
                return direction.Length > 1e-9 ? direction / direction.Length : default;
            }
        }

        motionPathOverlay.Show(content);
        MarkLines();
    }

    // Marks what a choice of an easing would change: the lines of what is open, or else those under the pointer.
    private void MarkLines()
    {
        motionPathOverlay.Marks = _motionPath is { } path && motionPathOverlay.Shown is { } shown
            ? [.. (_openEasings?.KeyFrames ?? _linesUnderPointer).Select(path.FindWay).OfType<(MediaTime Start, MediaTime End)>()
                .Select(way => shown.Line.Where((_, i) => path.Line[i].Time >= way.Start && path.Line[i].Time <= way.End).ToArray())
                .Where(points => points.Length > 1)]
            : [];
    }

    private void KeepMarked(KeyFrameEasings? easings)
    {
        _openEasings = easings;
        MarkLines();
    }

    // Null for a point that is not for the path.
    private void MarkLinesAt(AvaPoint? point)
    {
        IKeyFrame[] lines = point is { } under ? FindLinesAt(under) : [];
        if (lines.SequenceEqual(_linesUnderPointer)) return;

        _linesUnderPointer = lines;
        MarkLines();
    }

    // The later keyframes of what X and Y do at a point of the line. They can have their keyframes at other times.
    private IKeyFrame[] FindLinesAt(AvaPoint point)
    {
        if (DataContext is not PlayerViewModel { IsMoveMode.Value: true, IsPlaybackActive: false } || _motionPath is not { } path
            || motionPathOverlay.HitTest(point) is not null || motionPathOverlay.HitTestLine(point) is not { } place)
        {
            return [];
        }

        MediaTime start = path.Line[place.Index].Time;
        return path.FindNext(start + new MediaTime((long)((path.Line[place.Index + 1].Time - start).Flicks * place.Progress)));
    }

    // The frame that shows the object at a keyframe: the last one it is in for a keyframe at its end, and the first one for a keyframe
    // at its start where that is between two frames.
    private static MediaTime FindShownTime(MediaTime time, Element element, Rational rate)
    {
        MediaTime frame = time.RoundToFrame(rate, MidpointRounding.AwayFromZero);
        MediaTime last = MediaTime.FromFrames(element.Range.End.ToFrame(rate, MidpointRounding.ToPositiveInfinity) - 1, rate);
        MediaTime first = element.Range.Start.RoundToFrame(rate, MidpointRounding.ToPositiveInfinity);
        return frame > last ? last : frame < first ? first : frame;
    }

    private MotionPathOverlay.Key? FindMotionPathKey(AvaPoint point)
        => DataContext is PlayerViewModel { IsMoveMode.Value: true, IsPlaybackActive: false } ? motionPathOverlay.HitTest(point) : null;

    // Says what a press would do. False while the pointer is on none of the keyframes.
    private bool ShowMotionPathCursor(PointerEventArgs e)
    {
        MotionPathOverlay.Key? key = FindMotionPathKey(e.GetPosition(image));
        ShowKeyFrameTip(framePanel, key);
        if (key is null) return false;

        ShowEditCursor(Cursors.Hand);
        return true;
    }

    private static void ShowKeyFrameTip(Control control, MotionPathOverlay.Key? key)
    {
        string? tip = key?.Axis is { } axis ? string.Format(CultureInfo.CurrentCulture, Strings.MotionPath_OnlyKeyFrame, axis) : null;
        if (!Equals(ToolTip.GetTip(control), tip)) ToolTip.SetTip(control, tip);
    }

    private MouseControlMotionPath? CreateMotionPathHandler(PlayerViewModel viewModel, AvaPoint point, int clickCount)
    {
        if (FindMotionPathKey(point) is not { } key || _motionPath is not { } path || _motionDrawn is not var (_, element, _)
            // A double click on the object where it is now is for the object.
            || (clickCount == 2 && key.IsCurrent && !_soughtKeyFrame))
        {
            return null;
        }

        if (clickCount == 1) _soughtKeyFrame = false;
        return new MouseControlMotionPath(this, viewModel, path, key, element);
    }

    private void SeekToKeyFrame(PlayerViewModel viewModel, MotionPathKey key, Element element)
        => viewModel.EditViewModel.GetRequiredService<IEditorClock>().Seek(FindShownTime(key.Time, element, viewModel.GetFrameRate()));

    // False when nothing of the path is at the point of the preview image.
    private bool OpenMotionPathMenu(AvaPoint point) => OpenKeyFrameMenu(point) || OpenLineEasings(point);

    private bool OpenLineEasings(AvaPoint point)
    {
        if (FindLinesAt(point) is not { Length: > 0 } lines || _motionPath is not { } path || _motionDrawn is not var (_, element, _)) return false;

        ShowEasingList(CreateEasings((PlayerViewModel)DataContext!, path, element, lines), point);
        return true;
    }

    private KeyFrameEasings CreateEasings(PlayerViewModel viewModel, MotionPath path, Element element, IKeyFrame[] lines)
        => new(lines, viewModel.EditViewModel, () => !RefusesEdit(element), () =>
        {
            InvalidatePath(viewModel, path, element);
            ShowMotionPath();
        });

    // Beside a point of the preview image, where it leaves the lines free.
    private void ShowEasingList(KeyFrameEasings easings, AvaPoint point)
    {
        if (Avalonia.VisualExtensions.TransformToVisual(image, previewViewport) is not { } toViewport) return;

        KeepMarked(easings);
        Flyout list = easings.ShowList(
            previewViewport, new Avalonia.Rect(point.Transform(toViewport), default(Avalonia.Size)).Inflate(new Avalonia.Thickness(0, 10)),
            [.. motionPathOverlay.Marks.Select(line => line.Select(item => item.Transform(toViewport)).ToArray())]);
        EasingList = list;
        list.Closed += (_, _) => OnClosed();
        if (!list.IsOpen) OnClosed();

        void OnClosed()
        {
            if (ReferenceEquals(_openEasings, easings)) KeepMarked(null);
        }
    }

    // False when no keyframe is at the point of the preview image.
    private bool OpenKeyFrameMenu(AvaPoint point)
    {
        if (FindMotionPathKey(point) is not { } key || _motionPath is not { } path || _motionDrawn is not var (_, element, _)) return false;

        ShowKeyFrameMenu((PlayerViewModel)DataContext!, path, key, element);
        return true;
    }

    private void ShowKeyFrameMenu(PlayerViewModel viewModel, MotionPath path, MotionPathOverlay.Key key, Element element)
    {
        MotionPathKey model = key.Model;
        bool canEdit = path.CanMove(model);
        var menu = new FAMenuFlyout();
        Add(new FAMenuFlyoutItem { Text = Strings.MotionPath_GoToTime }, () => SeekToKeyFrame(viewModel, model, element));
        menu.Items.Add(new FAMenuFlyoutSeparator());
        // One of the two can follow something that is not changed here.
        KeyFrameEasings easings = CreateEasings(viewModel, path, element, [.. FindLines(path.X, model.X), .. FindLines(path.Y, model.Y)]);
        foreach (FAMenuFlyoutItem item in easings.CreateMenuItems(canEdit && easings.KeyFrames.Count > 0, () => ShowEasingList(easings, key.Position)))
            menu.Items.Add(item);
        if (canEdit) KeepMarked(easings);

        menu.Items.Add(new FAMenuFlyoutSeparator());
        if (key.Axis is { } only && (only == "X" ? path.Y : path.X).CanEdit)
        {
            string missing = only == "X" ? "Y" : "X";
            Add(new FAMenuFlyoutItem { Text = string.Format(CultureInfo.CurrentCulture, Strings.MotionPath_AddKeyFrame, missing) },
                () => Edit(edit => edit.AddMissing(), CommandNames.InsertKeyFrame));
        }

        Add(new FAMenuFlyoutItem { Text = CommandNames.RemoveKeyFrame, IsEnabled = canEdit },
            () => Edit(edit => edit.Remove(), CommandNames.RemoveKeyFrame));
        KeyFrameMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(KeyFrameMenu, menu)) KeyFrameMenu = null;
            if (ReferenceEquals(_openEasings, easings) && EasingList?.IsOpen != true) KeepMarked(null);
            framePanel.Focus();
        };
        menu.ShowAt(framePanel, showAtPointer: true);

        void Add(FAMenuFlyoutItem item, Action act)
        {
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }

        IKeyFrame[] FindLines(MotionPathAxis axis, KeyFrame<float>? keyFrame)
            => keyFrame is null || axis.Animation is not { } animation || (canEdit && !axis.CanEdit)
                ? []
                : KeyFrameEasings.FindLines(animation.KeyFrames, keyFrame);

        void Edit(Action<MotionPathEdit> change, string name)
        {
            if (RefusesEdit(element)) return;

            var edit = new MotionPathEdit(path, model, viewModel.EditViewModel.Scene, _logger);
            viewModel.EditViewModel.HistoryManager.ExecuteInTransaction(() => change(edit), name);
            InvalidatePath(viewModel, path, element);
            ShowMotionPath();
        }
    }

    // Adding and removing a keyframe tells the frame cache nothing.
    private static void InvalidatePath(PlayerViewModel viewModel, MotionPath path, Element element)
    {
        var invalidator = (IFrameCacheInvalidator)viewModel.EditViewModel;
        invalidator.Invalidate(element.Range);
        foreach (MotionPathAxis axis in new[] { path.X, path.Y })
        {
            if ((axis.Edited?.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<Element>(includeSelf: true) is { } other
                && !ReferenceEquals(other, element))
            {
                invalidator.Invalidate(other.Range);
            }
        }
    }

    private sealed class MouseControlMotionPath(
        PlayerView view, PlayerViewModel model, MotionPath path, MotionPathOverlay.Key key, Element element) : IEditingInteraction
    {
        // In pixels of the screen.
        private const double MoveThreshold = 4;
        private const double AxisReach = 12;

        private IPointer? _pointer;
        private AvaPoint _press;
        private MotionPathEdit? _edit;
        private DragSession? _drag;

        public bool IsDragging => _drag is not null;

        private double Zoom => view.motionPathOverlay.Zoom;

        public void OnPressed(PointerPressedEventArgs e)
        {
            e.Handled = true;
            _press = e.GetPosition(view.image);
            _pointer = e.Pointer;
            _pointer.Capture(view.framePanel);
        }

        public void OnMoved(PointerEventArgs e)
        {
            if (_pointer is null) return;
            if (model.IsPlaybackActive || view.ViewportTransform is not { } viewport)
            {
                EndInteraction();
                return;
            }

            e.Handled = true;
            AvaPoint pointer = e.GetPosition(view.image);
            if (_drag is null)
            {
                if (AvaPoint.Distance(pointer, _press) * Zoom < MoveThreshold) return;
                if (view.RefusesEdit(element) || !path.CanMove(key.Model) || !Begin())
                {
                    Reset();
                    return;
                }
            }

            AvaPoint moved = viewport.ToFrame(pointer) - viewport.ToFrame(_press);
            using (_drag!.Enter())
            {
                _edit!.Move(
                    new Vector((float)moved.X, (float)moved.Y), (float)(AxisReach / (viewport.FrameScale * Zoom)),
                    onlyPressed: e.KeyModifiers.HasFlag(KeyModifiers.Alt));
            }

            InvalidatePath(model, path, element);
            view.ShowMotionPath();
        }

        public void OnReleased(PointerReleasedEventArgs e)
        {
            if (_pointer is null) return;

            e.Handled = true;
            bool isClick = _drag is null;
            EndInteraction();
            if (!isClick || key.IsCurrent) return;

            view._soughtKeyFrame = true;
            view.SeekToKeyFrame(model, key.Model, element);
        }

        public void OnPointerCaptureLost(PointerCaptureLostEventArgs e) => EndInteraction();

        public void EndInteraction()
        {
            if (_drag is { } drag) drag.Confirm();
            else Reset();
        }

        private bool Begin()
        {
            _drag = DragSession.Begin(model.EditViewModel, view.framePanel, CommandNames.MoveKeyFrame, Reset, Cancel);
            if (_drag is null) return false;

            _edit = new MotionPathEdit(path, key.Model, model.EditViewModel.Scene, view._logger);
            return true;
        }

        // The history takes the keyframes back once the drag has ended.
        private void Cancel()
        {
            Reset();
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                InvalidatePath(model, path, element);
                view.ShowMotionPath();
            });
        }

        private void Reset()
        {
            IPointer? pointer = _pointer;
            _pointer = null;
            _drag = null;
            _edit = null;
            if (pointer is not null && ReferenceEquals(pointer.Captured, view.framePanel)) pointer.Capture(null);
            view.ShowMotionPath();
        }
    }
}
