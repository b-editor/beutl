using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;

namespace Beutl.Editor.Components.GraphEditorTab.Views;

// The easings of the lines between the keyframes. The button in the bar names that of the selected keyframes and opens the list that
// changes it, as the menu of a keyframe does, and a right click on a line opens the list for the line. A click on it selects its two
// ends. While one of them is open, or
// the pointer is on what would change an easing, the lines that it goes to are marked.
public partial class GraphEditorView
{
    // How near the pointer is to a line that it is on, and to a keyframe, which comes first.
    private const double LineReach = 6;
    private const double KeyReach = 7;

    // Those of the list or the menu that is open.
    private KeyFrameEasings? _openEasings;

    private IKeyFrame? _lineUnderPointer;

    internal Flyout? EasingList { get; private set; }

    private void SetupLines()
    {
        graphPanel.PointerMoved += (_, e) => PointAt(
            _interactionPointer is null && ControlPointMoveState is null && DataContext is GraphEditorViewModel { CanEdit.Value: true }
                ? FindLine(e.GetPosition(graphPanel), e.Source)?.Item
                : null);
        graphPanel.PointerExited += (_, _) => PointAt(null);
        // Before the menu of the background.
        graphPanel.AddHandler(ContextRequestedEvent, OnLineContextRequested, RoutingStrategies.Tunnel);
        EasingButton.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsPointerOverProperty && DataContext is GraphEditorViewModel model) MarkLines(model);
        };

        void PointAt(GraphEditorKeyFrameViewModel? line)
        {
            if (ReferenceEquals(line?.Model, _lineUnderPointer)) return;

            _lineUnderPointer = line?.Model;
            if (DataContext is GraphEditorViewModel model) MarkLines(model);
        }
    }

    private void AttachEasings(GraphEditorViewModel model)
    {
        model.EasingTargets.CombineLatest(model.CanEdit).Subscribe(state =>
        {
            ShowSelectedEasing(model, state.First, state.Second);
            MarkLines(model);
        }).DisposeWith(_disposables);
        model.IsEasingOffered.Skip(1).Subscribe(_ => MarkLines(model)).DisposeWith(_disposables);
        model.MarkedLines.Skip(1).Subscribe(_ => SpeedGraph.InvalidateVisual()).DisposeWith(_disposables);
    }

    private void DetachEasings(GraphEditorViewModel model)
    {
        _openEasings = null;
        _lineUnderPointer = null;
        model.MarkedLines.Value = [];
    }

    private void MarkLines(GraphEditorViewModel model)
    {
        model.MarkedLines.Value = !model.CanEdit.Value ? []
            : _openEasings is { } open ? open.KeyFrames
            : EasingButton.IsPointerOver || model.IsEasingOffered.Value ? model.EasingTargets.Value
            : _lineUnderPointer is { } line ? [line]
            : [];
    }

    private void KeepMarked(GraphEditorViewModel model, KeyFrameEasings? easings)
    {
        _openEasings = easings;
        MarkLines(model);
    }

    private void ShowSelectedEasing(GraphEditorViewModel model, IKeyFrame[] keyFrames, bool canEdit)
    {
        Easing? easing = KeyFrameEasings.FindCommon(keyFrames);
        EasingButton.IsEnabled = canEdit && keyFrames.Length > 0;
        EasingButtonCurve.IsVisible = easing is not null;
        EasingButtonCurve.Easing = easing;
        // One with values changes in place, too.
        EasingButtonCurve.InvalidateVisual();
        EasingButtonText.Text = easing is not null ? EasingItems.GetName(easing, model.EditorContext.GetRequiredService<LibraryService>())
            : keyFrames.Length > 0 ? Strings.Easing_Several
            : Strings.Easing;
    }

    private void ShowEasingList() => ShowEasingList((_, easings) => easings.ShowList(EasingButton, PlacementMode.TopEdgeAlignedLeft));

    // Beside a point of the graph, where it leaves the lines free.
    private void ShowEasingList(Point place)
        => ShowEasingList((channel, easings) => easings.ShowList(graphPanel, new Rect(place, default(Size)).Inflate(new Thickness(0, 10)),
            [.. channel.KeyFrames.Where(item => easings.KeyFrames.Contains(item.Model)).Select(FindLinePoints)]));

    private void ShowEasingList(Func<GraphEditorViewViewModel, KeyFrameEasings, Flyout> show)
    {
        if (EasingList?.IsOpen == true || DataContext is not GraphEditorViewModel { SelectedView.Value: { } channel } model
            || !model.CanSetEasingOfSelection())
        {
            return;
        }

        KeyFrameEasings easings = CreateEasings(model);
        Flyout list = show(channel, easings);
        EasingList = list;
        if (!list.IsOpen) return;

        KeepMarked(model, easings);
        list.Closed += (_, _) =>
        {
            if (ReferenceEquals(_openEasings, easings)) KeepMarked(model, null);
        };
    }

    internal void AddEasings(FAMenuFlyout menu, GraphEditorKeyFrameViewModel keyFrame)
    {
        if (DataContext is not GraphEditorViewModel model) return;

        KeyFrameEasings easings = CreateEasings(model);
        KeyFrameEasings.ReplaceItems(menu, easings.CreateMenuItems(
            model.CanSetEasingOfSelection(), () => ShowEasingList(GetKeyPoint(keyFrame))));
        KeepMarked(model, easings);
        menu.Closed += OnClosed;

        void OnClosed(object? sender, EventArgs e)
        {
            menu.Closed -= OnClosed;
            if (ReferenceEquals(_openEasings, easings)) KeepMarked(model, null);
        }
    }

    // A selection that stands for the line stays, with the other lines that it stands for. Otherwise the two ends of the line become it.
    private void OnLineContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_interactionPointer is not null || ControlPointMoveState is not null
            || DataContext is not GraphEditorViewModel { CanEdit.Value: true } model
            || !e.TryGetPosition(graphPanel, out Point position) || FindLine(position, e.Source) is not var (previous, item))
        {
            return;
        }

        e.Handled = true;
        if (!model.EasingTargets.Value.Contains(item.Model)) item.Parent.SetSelection([previous.Model, item.Model]);
        Focus();
        ShowEasingList(position);
    }

    // The line of the selected view that a point of the graph is on.
    private (GraphEditorKeyFrameViewModel Previous, GraphEditorKeyFrameViewModel Item)? FindLine(Point position, object? source)
    {
        // A keyframe and a handle are paths.
        if (source is AvaloniaPath || DataContext is not GraphEditorViewModel { SelectedView.Value: { } channel }) return null;

        (GraphEditorKeyFrameViewModel, GraphEditorKeyFrameViewModel)? nearest = null;
        double reach = LineReach;
        Point? start = null;
        for (int i = 0; i < channel.KeyFrames.Count; i++)
        {
            GraphEditorKeyFrameViewModel item = channel.KeyFrames[i];
            Point end = GetKeyPoint(item);
            if (new Rect(end, default(Size)).Inflate(KeyReach).Contains(position)) return null;

            if (start is { } from && position.X >= from.X - LineReach && position.X <= end.X + LineReach
                && DrawnLine.FindNearest(FindLinePoints(item), position).Distance is var distance && distance <= reach)
            {
                reach = distance;
                nearest = (channel.KeyFrames[i - 1], item);
            }

            start = end;
        }

        return nearest;
    }

    // What is drawn from the keyframe before to this one, as a value or as a speed.
    private Point[] FindLinePoints(GraphEditorKeyFrameViewModel item)
    {
        GraphEditorViewViewModel channel = item.Parent;
        GraphEditorViewModel model = channel.Parent;
        IKeyFrame previous = channel.KeyFrames[channel.KeyFrames.IndexOf(item) - 1].Model;
        Easing easing = item.Model.Easing.Value;
        float scale = model.Options.Value.Scale;
        double left = previous.KeyTime.Value.TimeToPixel(scale) + model.Margin.Value.Left;
        double width = item.Model.KeyTime.Value.TimeToPixel(scale) + model.Margin.Value.Left - left;
        double value = channel.ConvertToDouble(previous.Value);
        double difference = channel.ConvertToDouble(item.Model.Value) - value;
        double duration = (item.Model.KeyTime.Value - previous.KeyTime.Value).ToSeconds();
        int steps = (int)Math.Clamp(width / 2, 8, 512);
        var points = new Point[steps + 1];
        for (int i = 0; i <= steps; i++)
        {
            double progress = i / (double)steps;
            double height = model.IsSpeedGraph.Value
                ? GraphEditorCurveMath.Velocity(easing, progress, difference, duration)
                : value + (easing.Ease((float)progress) * difference);
            points[i] = new Point(left + (width * progress), model.Baseline.Value - (height * model.ScaleY.Value));
        }

        return points;
    }

    private KeyFrameEasings CreateEasings(GraphEditorViewModel model)
        => model.CreateEasingsOfSelection(() =>
        {
            InvalidateGraphPreview(model);
            model.RefreshVerticalRange();
            UpdateSelectionAdorner();
        });
}
