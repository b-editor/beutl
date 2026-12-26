using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using FluentIcons.Avalonia.Fluent;

namespace Beutl.Editor.Components.TimelineTab.Views;

// The box around the rows that a group holds, behind the elements. The group's own bar covers its first row.
public sealed class ElementScopeView : Panel
{
    private const double CornerRadius = 6;
    private const double FitButtonHeight = 28;

    private readonly Rectangle _box = new()
    {
        RadiusX = CornerRadius,
        RadiusY = CornerRadius,
        StrokeThickness = 1.5,
    };
    private readonly TextBlock _dropHint = new()
    {
        Text = Strings.Group_DropHere,
        FontSize = 12,
        VerticalAlignment = VerticalAlignment.Top,
        TextAlignment = TextAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        IsHitTestVisible = false,
    };
    private readonly Button _fit = new()
    {
        FontSize = 14,
        MinHeight = 0,
        Padding = new Thickness(12, 0),
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                new FluentIcon
                {
                    Icon = FluentIcons.Common.Icon.ArrowMinimize,
                    FontSize = 14,
                    VerticalAlignment = VerticalAlignment.Center,
                },
                new TextBlock { Text = Strings.Group_FitToContent, VerticalAlignment = VerticalAlignment.Center },
            },
        },
    };
    private readonly CompositeDisposable _disposables = [];
    private ElementScopeViewModel? _viewModel;
    private Rect _viewport;

    static ElementScopeView()
    {
        HorizontalAlignmentProperty.OverrideDefaultValue<ElementScopeView>(HorizontalAlignment.Left);
        VerticalAlignmentProperty.OverrideDefaultValue<ElementScopeView>(VerticalAlignment.Top);
        ZIndexProperty.OverrideDefaultValue<ElementScopeView>(-1);
    }

    public ElementScopeView()
    {
        Children.AddRange([_box, _dropHint, _fit]);
        _dropHint.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("TextFillColorSecondaryBrush"));
        UsageTracking.SetFeature(_fit, "Timeline.FitGroupToContent");
        _fit.Click += OnFitClick;
        ActualThemeVariantChanged += (_, _) => UpdateBox();

        IObservable<ElementScopeViewModel?> dataContext = this.GetObservable(DataContextProperty)
            .Select(v => v as ElementScopeViewModel);

        Bind(
            MarginProperty,
            dataContext.Select(v => v?.Margin ?? Observable.ReturnThenNever((Thickness)default)).Switch()
        );
        Bind(WidthProperty, dataContext.Select(v => v?.Width ?? Observable.ReturnThenNever(0d)).Switch());
        Bind(HeightProperty, dataContext.Select(v => v?.Height ?? Observable.ReturnThenNever(0d)).Switch());
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _disposables.Clear();
        if (DataContext is ElementScopeViewModel viewModel)
        {
            _viewModel = viewModel;
            _viewModel.AnimationRequested = OnAnimationRequested;

            ElementViewModel parent = viewModel.Parent;
            parent
                .Color.CombineLatest(parent.Group, parent.IsGroupHighlighted, (_, _, _) => System.Reactive.Unit.Default)
                .Merge(
                    parent.IsSelected.CombineLatest(parent.IsEditable, parent.IsEnabled, (_, _, _) =>
                        System.Reactive.Unit.Default
                    )
                )
                .Subscribe(_ => UpdateBox())
                .DisposeWith(_disposables);
        }
        else if (_viewModel != null)
        {
            _viewModel.AnimationRequested = (_, _) => Task.CompletedTask;
            _viewModel = null;
        }
    }

    private void UpdateBox()
    {
        if (_viewModel?.Parent is not { } parent)
            return;

        Color color = parent.Color.Value;
        bool highlighted = parent.IsGroupHighlighted.Value;
        _box.Fill = new ImmutableSolidColorBrush(color, highlighted ? 0.24 : 0.12);
        _box.Stroke =
            highlighted
            && this.TryFindResource("TextControlForeground", ActualThemeVariant, out object? found)
            && found is IBrush brush
                ? brush
                : new ImmutableSolidColorBrush(color, 0.75);
        GroupBoxLayout? group = parent.Group.Value;
        _box.StrokeDashArray = group is { ShowsDropRow: true } ? [2, 2] : null;
        _dropHint.IsVisible = group is { ShowsDropRow: true };
        _fit.IsVisible = group is { HasSpareRows: true } && parent.IsSelected.Value && parent.IsEditable.Value;
        Opacity = CompactElementLayer.ClipOpacity(parent.IsEditable.Value, parent.IsEnabled.Value);
        InvalidateArrange();
    }

    // Keeps the hint and the button in the middle of the part on screen; a group can be much longer.
    internal void SetViewport(Rect viewport)
    {
        if (_viewport == viewport)
            return;
        _viewport = viewport;
        if (_dropHint.IsVisible || _fit.IsVisible)
            InvalidateArrange();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _box.Arrange(new Rect(finalSize));
        if (_viewModel is not { Parent: { Group.Value: { } group } parent })
            return finalSize;

        double left = Math.Clamp(_viewport.Left - Margin.Left, 0, finalSize.Width);
        double right = Math.Clamp(_viewport.Right - Margin.Left, left, finalSize.Width);
        if (right == left)
            (left, right) = (0, finalSize.Width);
        TimelineTabViewModel timeline = parent.Timeline;
        // The rows of an empty group are all spare, but the hint has the first one while the button is there.
        double spareTop = GetRowTop((group.ShowsDropRow ? 1 : group.ContentRows) + 1);
        if (_dropHint.IsVisible)
        {
            double top = GetRowTop(1);
            double bottom = _fit.IsVisible ? spareTop : finalSize.Height;
            double height = _dropHint.DesiredSize.Height;
            _dropHint.Arrange(new Rect(left, (top + bottom - height) / 2, right - left, height));
        }

        if (_fit.IsVisible)
        {
            double top = spareTop;
            double height = Math.Min(FitButtonHeight, Math.Max(0, finalSize.Height - top - 2));
            double width = Math.Min(_fit.DesiredSize.Width, right - left);
            _fit.Arrange(new Rect((left + right - width) / 2, (top + finalSize.Height - height) / 2, width, height));
        }

        return finalSize;

        // From the top of the bar, whose row is higher while it shows animations.
        double GetRowTop(int row) =>
            timeline.CalculateLayerTop(group.Layer + row) - timeline.CalculateLayerTop(group.Layer);
    }

    private void OnFitClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel?.Parent is { } parent)
            parent.Timeline.FitGroupToContent(parent.Model);
    }

    private async Task OnAnimationRequested(
        (Thickness Margin, double Width, double Height) args,
        CancellationToken token
    )
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var animation = TimelineSettleAnimation.Create(
                this,
                [
                    new Setter(MarginProperty, Margin),
                    new Setter(WidthProperty, Width),
                    new Setter(HeightProperty, Height),
                ],
                [
                    new Setter(MarginProperty, args.Margin),
                    new Setter(WidthProperty, args.Width),
                    new Setter(HeightProperty, args.Height),
                ]
            );

            await animation.RunAsync(this, token);
        });
    }
}
