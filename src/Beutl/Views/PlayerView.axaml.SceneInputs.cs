using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.Components.SceneInputs.Views;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using AvaPoint = Avalonia.Point;
using AvaRect = Avalonia.Rect;
using Point = Beutl.Graphics.Point;
using Size = Beutl.Graphics.Size;

namespace Beutl.Views;

// While inputs of the scene are added, a click on an element opens the menu of its properties, and selects nothing.
public partial class PlayerView
{
    // In pixels of the screen, how far apart two clicks can be that are at the same place.
    private const double SameClickDistance = 4;

    // The element that the pointer is on, or whose menu is open.
    private InputTarget? _inputTarget;

    // What the last frame shows of the elements that inputs were made from.
    private IReadOnlyList<(Point[] Corners, int Count)> _inputBadges = [];

    private int _inputBadgesGeneration;

    // Where the pointer has been since the last search for the element there, which goes on.
    private AvaPoint? _inputPointer;

    private bool _findsInputTarget;

    private (AvaPoint At, Element Element)? _lastInputClick;

    // The menu that is open.
    internal Flyout? InputMenu { get; private set; }

    private sealed record InputTarget(Element Element, Drawable Drawable, Point[]? Corners);

    private static bool AddsInputs(PlayerViewModel viewModel) => viewModel is { AddsSceneInputs.Value: true, IsPlaybackActive: false };

    // The hand moves the frame, while the numbers stay.
    private static bool TakesInputClicks(PlayerViewModel viewModel) => AddsInputs(viewModel) && !viewModel.IsHandMode.Value;

    private void SetupSceneInputs() => framePanel.PointerExited += (_, _) => LeaveInputTarget();

    private void SubscribeSceneInputs(PlayerViewModel viewModel)
    {
        viewModel.AddsSceneInputs.CombineLatest(viewModel.IsPlaying, viewModel.IsHandMode, static (adds, plays, isHand) => adds && !plays && !isHand)
            .DistinctUntilChanged()
            .ObserveOnUIDispatcher()
            .Subscribe(adds =>
            {
                if (adds) return;

                InputMenu?.Hide();
                LeaveInputTarget();
            })
            .DisposeWith(_disposables);
        // Each input that is made or taken out is told as well.
        viewModel.EditViewModel.GetRequiredService<IPropertyLinkSelection>().IsSelectingLinkTarget.Select(_ => 0)
            .Merge(viewModel.AfterRendered.Select(_ => 0))
            .Merge(viewModel.AddsSceneInputs.CombineLatest(viewModel.IsPlaying, static (_, _) => 0))
            .ObserveOnUIDispatcher()
            .Subscribe(_ => UpdateInputBadges())
            .DisposeWith(_disposables);
        Disposable.Create(() =>
        {
            InputMenu?.Hide();
            LeaveInputTarget();
            _inputBadgesGeneration++;
            _inputBadges = [];
            PlaceInputOverlay();
        }).DisposeWith(_disposables);
    }

    private void UpdateInputBadges()
    {
        int generation = ++_inputBadgesGeneration;
        if (DataContext is not PlayerViewModel viewModel) return;

        Scene scene = viewModel.EditViewModel.Scene;
        if (InputMenu?.Content is SceneInputChoiceList { DataContext: SceneInputChoicesViewModel { IsValid: false } }) InputMenu.Hide();

        MediaTime time = viewModel.DisplayedTime;
        (Drawable Drawable, int Count)[] counts = AddsInputs(viewModel)
            ?
            [
                .. scene.Children.Where(element => element.IsEnabled.Value && element.Range.Contains(time))
                    .Select(element => (Drawable: element.Objects.OfType<Drawable>().FirstOrDefault()!, Count: SceneInputOperations.CountFollowed(scene, element)))
                    .Where(item => item is { Drawable: not null, Count: > 0 }),
            ]
            : [];
        // The box stays with its element as well.
        Drawable? target = AddsInputs(viewModel) ? _inputTarget?.Drawable : null;
        if (counts.Length == 0 && target is null)
        {
            if (_inputBadges.Count == 0) return;

            _inputBadges = [];
            PlaceInputOverlay();
            return;
        }

        SceneRenderer renderer = viewModel.EditViewModel.Renderer.Value;
        Size frame = scene.FrameSize.Value.ToSize(1);
        _ = UpdateAsync();

        async Task UpdateAsync()
        {
            try
            {
                ((Point[]? Corners, int Count)[] found, Point[]? corners) = await RenderThread.Dispatcher.InvokeAsync(
                    () => renderer.IsDisposed
                        ? ([], null)
                        : (counts.Select(item => (PlayerViewModel.FindCorners(renderer, item.Drawable, frame), item.Count)).ToArray(),
                            target is null ? null : PlayerViewModel.FindCorners(renderer, target, frame)));
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _inputBadgesGeneration) return;

                    _inputBadges = [.. found.Where(item => item.Corners is not null).Select(item => (item.Corners!, item.Count))];
                    if (_inputTarget is { } shown && ReferenceEquals(shown.Drawable, target)) _inputTarget = shown with { Corners = corners };
                    PlaceInputOverlay();
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                _logger.LogError(ex, "Failed to find the elements that inputs were made from.");
            }
        }
    }

    private void PlaceInputOverlay()
    {
        if (ViewportTransform is not { } viewport || image.TransformToVisual(inputPickOverlay) is not { } toOverlay)
        {
            inputPickOverlay.ShowTarget(null, null);
            inputPickOverlay.ShowBadges([], default);
            return;
        }

        inputPickOverlay.ShowTarget(_inputTarget?.Element, _inputTarget?.Corners is { } corners ? Map(corners) : null);
        inputPickOverlay.ShowBadges(
            [.. _inputBadges.Select(badge => ((IReadOnlyList<AvaPoint>)Map(badge.Corners), badge.Count))],
            new AvaRect(image.Bounds.Size).TransformToAABB(toOverlay));

        AvaPoint[] Map(Point[] points) => [.. points.Select(point => toOverlay.Transform(viewport.ToPreview(point.ToAvaPoint())))];
    }

    private void ShowInputTarget(InputTarget? target)
    {
        _inputTarget = target;
        PlaceInputOverlay();
        // A locked element only says why it is not for a click.
        ShowEditCursor(target is not null && ElementEditability.IsEditable(target.Element) ? Cursors.Hand : null);
    }

    private void LeaveInputTarget()
    {
        _inputPointer = null;
        if (InputMenu is null && _inputTarget is not null) ShowInputTarget(null);
    }

    // Says what a click would be for. False while no inputs are added.
    private bool ShowInputTargetAt(PointerEventArgs e)
    {
        if (DataContext is not PlayerViewModel viewModel || !TakesInputClicks(viewModel)) return false;
        // The menu stays with its element.
        if (InputMenu is not null) return true;

        _inputPointer = e.GetPosition(image);
        if (!_findsInputTarget) _ = FindAsync();
        return true;

        // One search at a time, the next one for where the pointer is then.
        async Task FindAsync()
        {
            _findsInputTarget = true;
            try
            {
                while (_inputPointer is { } point && IsWanted() && CreateInputQuery(viewModel, point) is { } query)
                {
                    _inputPointer = null;
                    InputTarget? target = FindElements(viewModel, await RenderThread.Dispatcher.InvokeAsync(query)).FirstOrDefault();
                    if (InputMenu is null && IsWanted() && framePanel.IsPointerOver) ShowInputTarget(target);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                _logger.LogError(ex, "Failed to find the element under the pointer.");
            }
            finally
            {
                _findsInputTarget = false;
            }

            bool IsWanted() => ReferenceEquals(DataContext, viewModel) && TakesInputClicks(viewModel);
        }
    }

    // What is at a point of the preview image, from the top down, with the corners of its box. For the render thread.
    private Func<(Drawable Drawable, Point[]? Corners)[]>? CreateInputQuery(PlayerViewModel viewModel, AvaPoint at)
    {
        if (ViewportTransform is not { } viewport) return null;

        AvaPoint point = viewport.ToFrame(at);
        MediaTime time = viewModel.DisplayedTime;
        SceneRenderer renderer = viewModel.EditViewModel.Renderer.Value;
        Size frame = viewModel.EditViewModel.Scene.FrameSize.Value.ToSize(1);
        return () => renderer.IsDisposed
            ? []
            : [.. renderer.HitTestAll(renderer.Compositor.EvaluateGraphics(time), new Point((float)point.X, (float)point.Y))
                .Select(FindOwnObject)
                .Distinct()
                .Select(drawable => (drawable, PlayerViewModel.FindCorners(renderer, drawable, frame)))];

        // The object of the element that holds the drawable, or the drawable where that is it.
        static Drawable FindOwnObject(Drawable drawable)
        {
            for (IHierarchical? parent = drawable.HierarchicalParent; parent is not null and not Element; parent = parent.HierarchicalParent)
            {
                if (parent is Drawable holder) drawable = holder;
            }

            return drawable;
        }
    }

    // Each element of the scene once, with its uppermost object there. What a nested scene shows is not of this one.
    private static IEnumerable<InputTarget> FindElements(PlayerViewModel viewModel, IEnumerable<(Drawable Drawable, Point[]? Corners)> hits)
        => hits.Select(hit => (Element: hit.Drawable.FindHierarchicalParent<Element>(), hit.Drawable, hit.Corners))
            .Where(hit => hit.Element is not null && viewModel.EditViewModel.Scene.Children.Contains(hit.Element))
            .DistinctBy(hit => hit.Element)
            .Select(hit => new InputTarget(hit.Element!, hit.Drawable, hit.Corners));

    // A click at the place of the last one is for the element below that one.
    private void ClickInputTarget(PlayerViewModel viewModel, AvaPoint at, Element? last, bool closedMenu)
    {
        if (!TakesInputClicks(viewModel) || CreateInputQuery(viewModel, at) is not { } query) return;

        InputTarget[] targets = [.. FindElements(viewModel, QueryRenderThread(query, []))];
        if (targets.Length == 0 || (closedMenu && targets is [var only] && only.Element == last))
        {
            ShowInputTarget(targets.FirstOrDefault());
            return;
        }

        InputTarget target = targets[(Array.FindIndex(targets, item => item.Element == last) + 1) % targets.Length];
        ShowInputTarget(target);
        if (!RefusesEdit(target.Element)) OpenInputMenu(viewModel, target);
        _lastInputClick = (at, target.Element);
    }

    private void OpenInputMenu(PlayerViewModel viewModel, InputTarget target)
    {
        var choices = new SceneInputChoicesViewModel(viewModel.EditViewModel, target.Element, target.Drawable);
        if (choices.IsEmpty)
        {
            choices.Dispose();
            return;
        }

        var menu = new Flyout
        {
            Content = new SceneInputChoiceList { DataContext = choices },
            FlyoutPresenterTheme = this.FindResource("CompactFlyoutPresenterTheme") as ControlTheme,
            HorizontalOffset = SameClickDistance,
            VerticalOffset = SameClickDistance,
            // The next click is for the element below, or for another one.
            OverlayInputPassThroughElement = framePanel,
        };
        InputMenu = menu;
        menu.Closed += (_, _) =>
        {
            choices.Dispose();
            if (!ReferenceEquals(InputMenu, menu)) return;

            InputMenu = null;
            _lastInputClick = null;
            LeaveInputTarget();
            framePanel.Focus();
        };
        menu.ShowAt(framePanel, showAtPointer: true);
    }

    private MouseControlSceneInput? CreateInputHandler(PlayerViewModel viewModel)
        => TakesInputClicks(viewModel) ? new MouseControlSceneInput(this, viewModel) : null;

    private sealed class MouseControlSceneInput(PlayerView view, PlayerViewModel viewModel) : IMouseControlHandler
    {
        private AvaPoint _press;
        private Element? _last;
        private bool _closedMenu;

        public bool IsDragging => false;

        public void OnPressed(PointerPressedEventArgs e)
        {
            e.Handled = true;
            _press = e.GetPosition(view.image);
            if (view._lastInputClick is var (at, element) && IsSamePlace(at)) _last = element;
            _closedMenu = view.InputMenu is not null;
            view.InputMenu?.Hide();
            view._lastInputClick = null;
            e.Pointer.Capture(view.framePanel);
        }

        public void OnMoved(PointerEventArgs e) => e.Handled = true;

        public void OnReleased(PointerReleasedEventArgs e)
        {
            e.Handled = true;
            e.Pointer.Capture(null);
            if (IsSamePlace(e.GetPosition(view.image))) view.ClickInputTarget(viewModel, _press, _last, _closedMenu);
        }

        private bool IsSamePlace(AvaPoint point)
            => AvaPoint.Distance(point, _press) * viewModel.FrameMatrix.Value.M11 <= SameClickDistance;
    }
}
