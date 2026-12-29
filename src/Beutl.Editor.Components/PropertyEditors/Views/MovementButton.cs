using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Sits behind the name of a field whose value moves and draws how it moves around the playhead, gray while it rests before
// the first keyframe or after the last, or that a loop repeats it. A click opens the window that changes it.
internal sealed class MovementButton : Button
{
    private readonly PropertyEditorViewModel _viewModel;
    private readonly EasingGraph _graph = new() { Width = 13, Height = 13, StrokeThickness = 1.5 };
    private readonly LoopKindIcon _loop = new() { Width = 20, Height = 14 };
    private IDisposable? _subscription;
    private Flyout? _window;
    private LoopFlyout? _loopWindow;

    public MovementButton(PropertyEditorViewModel viewModel)
    {
        _viewModel = viewModel;
        Width = 22;
        Height = 24;
        Padding = default;
        Margin = new Thickness(-4, 0, 4, 0);
        IsVisible = false;
        IsTabStop = false;
        Content = _graph;
        _loop[!LoopKindIcon.StrokeProperty] = new DynamicResourceExtension("SystemFillColorCautionBrush");
        HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center;
        this[!ThemeProperty] = new DynamicResourceExtension("TransparentButton");
        ToolTip.SetTip(this, Strings.Movement_Change);
        AutomationProperties.SetName(this, Strings.Movement_Change);
    }

    protected override Type StyleKeyOverride => typeof(Button);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // The copy that stands for several elements has a keyframe of each, which only its own element's window can show.
        if (_viewModel.IsDisposed || _viewModel.EditsSeveralElements) return;

        _subscription = MovementPart.Observe(_viewModel)
            .CombineLatest(ObserveLoop(_viewModel), (part, loop) => (part, loop))
            .Subscribe(state =>
            {
                IsVisible = state.part is not null;
                if (state.part is not { } shown) return;

                Show(state.loop);
                _graph.Easing = shown.End.Easing.Value;
                _graph[!BorderBrushProperty] = new DynamicResourceExtension(
                    shown.HoldsPlayhead ? "SystemFillColorCautionBrush" : "TextFillColorTertiaryBrush");
            });
    }

    private static IObservable<KeyFrameLoop?> ObserveLoop(PropertyEditorViewModel viewModel)
        => viewModel.PropertyAdapter is IExpressionPropertyAdapter property
            ? property.ObserveExpression.Select(_ => KeyFrameLoop.Find(property.Expression)).DistinctUntilChanged()
            : Observable.ReturnThenNever<KeyFrameLoop?>(null);

    private void Show(KeyFrameLoop? loop)
    {
        _loop.Mode = loop?.Mode;
        Content = loop is null ? _graph : _loop;
        ToolTip.SetTip(this, loop is null
            ? Strings.Movement_Change
            : $"{Strings.Movement_Change}\n{string.Format(CultureInfo.CurrentCulture, Strings.Loop_ToolTipFormat, LoopView.GetName(loop.Value.Mode))}");
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _subscription?.Dispose();
        _subscription = null;
        _window?.Hide();
        _loopWindow?.Hide();
        base.OnDetachedFromVisualTree(e);
    }

    // Raises no click of its own, which a field that is a button itself, as that of a color, would take for one on it.
    protected override void OnClick()
    {
        if (_viewModel.IsDisposed || _window is not null) return;

        // The two have the same place.
        _loopWindow?.Hide();
        var viewModel = new MovementViewModel(_viewModel);
        var view = new MovementView { DataContext = viewModel };
        _window = new Flyout { Content = view };
        view.Left += (_, _) => _window?.Hide();
        view.LoopRequested += (_, _) => OpenLoop();
        viewModel.Ended += (_, _) => _window?.Hide();
        _window.Closed += (_, _) =>
        {
            _window = null;
            viewModel.Dispose();
        };
        SideWindow.Show(_window, Field);
    }

    private Control Field => (Control?)this.FindAncestorOfType<PropertyEditor>() ?? this;

    // In place of the window of the easing.
    private void OpenLoop()
    {
        _window?.Hide();
        if (LoopFlyout.Create(_viewModel) is not { } window) return;

        _loopWindow = window;
        SideWindow.Show(window, Field);
    }
}
