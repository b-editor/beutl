using System.Reactive;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Styling;
using Avalonia.Threading;
using Beutl.Composition;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PathEditorTab.ViewModels;
using Beutl.Editor.Components.Views;
using Beutl.Editor.Services;
using Beutl.Media;
using Microsoft.Extensions.DependencyInjection;
using BtlPoint = Beutl.Graphics.Point;

namespace Beutl.Editor.Components.PathEditorTab.Views;

public partial class PathEditorTabView : PathEditorViewBase
{
    private readonly Flyout _pointSettingsFlyout = new() { Placement = PlacementMode.Center };
    private readonly ScrollViewer _pointSettingsScroll = new();
    private bool _updatingCoordinates;
    private bool _compact;

    private IDisposable? _strokeBindingRevoker;
    private IDisposable? _fillBindingRevoker;

    public PathEditorTabView()
    {
        InitializeComponent();
        PointProperties.Bind(DataContextProperty, this.GetObservable(DataContextProperty));
        InitializeEditor(canvas, view, delta => Matrix *= Matrix.CreateTranslation(delta), Zoom, Fit, ToolSlot);
        PointPosition.OpenDragSession = Interaction.BeginSelectionPositionDrag;
        PathEditorInteraction.SetShortcutToolTip(ZoomOutButton, "zoomOut", Strings.PathEditor_ZoomOut);
        PathEditorInteraction.SetShortcutToolTip(ZoomValueButton, "resetZoom", Strings.ResetZoom);
        PathEditorInteraction.SetShortcutToolTip(ZoomInButton, "zoomIn", Strings.PathEditor_ZoomIn);
        PathEditorInteraction.SetShortcutToolTip(FitButton, "fitAll", Strings.PathEditor_Fit);

        PointPropertyList.AddHandler(
            PropertyEditor.ValueChangedEvent,
            OnInspectorPropertyChanged,
            handledEventsToo: true
        );
        PointPropertyList.AddHandler(
            PropertyEditor.ValueConfirmedEvent,
            OnInspectorPropertyChanged,
            handledEventsToo: true
        );
        AddHandler(PointerTouchPadGestureMagnifyEvent, OnMagnify);

        this.GetObservable(DataContextProperty)
            .Select(v => v as PathEditorTabViewModel)
            .Select(v =>
                v?.EditorContext.GetService<IPreviewPlayer>()?.AfterRendered ?? Observable.ReturnThenNever(Unit.Default)
            )
            .Switch()
            .CombineLatest(view.GetObservable(PathGeometryControl.FigureProperty))
            .Subscribe(_ =>
            {
                UpdateBackgroundGeometry();
                // A render follows every change, so this also reads the ones made elsewhere, such as an Undo.
                Dispatcher.UIThread.Post(UpdatePointProperties);
            });

        this.GetObservable(MatrixProperty)
            .Subscribe(m =>
            {
                double scale = Math.Sqrt(m.M11 * m.M11 + m.M12 * m.M12);
                path.StrokeThickness = 1.5 / Math.Max(scale, 0.05);
                ZoomValueButton.Content = $"{scale * 100:0}%";
            });
        this.GetObservable(BoundsProperty).Subscribe(_ => UpdateResponsiveLayout());

        StrokeToggleButton
            .GetObservable(ToggleButton.IsCheckedProperty)
            .Subscribe(v =>
                BindToggledBrush(v, ref _strokeBindingRevoker, Shape.StrokeProperty, "AccentFillColorDefaultBrush")
            );

        FillToggleButton
            .GetObservable(ToggleButton.IsCheckedProperty)
            .Subscribe(v =>
                BindToggledBrush(v, ref _fillBindingRevoker, Shape.FillProperty, "ControlFillColorDefaultBrush")
            );
    }

    private void BindToggledBrush(
        bool? isChecked,
        ref IDisposable? revoker,
        StyledProperty<Avalonia.Media.IBrush?> property,
        string resourceKey
    )
    {
        revoker?.Dispose();
        revoker = null;
        if (isChecked == true)
        {
            revoker = path.Bind(property, new DynamicResourceExtension(resourceKey));
        }
        else
        {
            path.SetValue(property, null);
        }
    }

    public override double Scale => 1;

    public override void Refresh()
    {
        UpdateControlPointVisibility();
        view.SelectedOperations = GetSelectedAnchors().Select(t => t.DataContext).OfType<PathSegment>().ToArray();
        UpdateThumbPosition();
        UpdateBackgroundGeometry();
        UpdatePointProperties();
        view.InvalidateVisual();
    }

    private void UpdateResponsiveLayout()
    {
        bool compact = Bounds.Width < 560;
        CompactSettingsButton.IsVisible = compact;
        ZoomOutButton.IsVisible = ZoomInButton.IsVisible = Bounds.Width >= 320;
        Inspector.IsVisible = !compact;
        panel.ColumnDefinitions[1].Width = new GridLength(compact ? 0 : 240);
        _pointSettingsScroll.MaxHeight = Math.Max(80, Bounds.Height - 48);
        if (compact == _compact)
            return;
        _compact = compact;
        _pointSettingsFlyout.Hide();
        if (compact)
        {
            PropertiesScroll.Content = null;
            PointProperties.Width = 240;
            _pointSettingsScroll.Content = PointProperties;
            _pointSettingsFlyout.Content = _pointSettingsScroll;
        }
        else
        {
            _pointSettingsFlyout.Content = null;
            _pointSettingsScroll.Content = null;
            PointProperties.Width = double.NaN;
            PropertiesScroll.Content = PointProperties;
        }
    }

    private void ShowPointSettingsClicked(object? sender, RoutedEventArgs e)
    {
        _pointSettingsFlyout.ShowAt(this);
    }

    private void UpdatePointProperties()
    {
        if (DataContext is not PathEditorTabViewModel model)
            return;
        var clock = model.EditorContext.GetRequiredService<IEditorClock>();
        var composition = new CompositionContext(clock.CurrentTime.Value);
        BtlPoint[] points = GetSelectedAnchors()
            .Select(PathEditorHelper.GetProperty)
            .Where(p => p != null)
            .Select(p => p!.Evaluate(composition))
            .ToArray();
        _updatingCoordinates = true;
        try
        {
            // Multiple anchors retain the group-translation field. A single anchor uses
            // the real point property editors, including their animation and reset menus.
            PointPosition.IsVisible = points.Length > 1;
            PointPosition.IsEnabled = points.Length > 1;
            PointPosition.FirstValue = points.Length == 0 ? 0 : (points.Min(p => p.X) + points.Max(p => p.X)) / 2;
            PointPosition.SecondValue = points.Length == 0 ? 0 : (points.Min(p => p.Y) + points.Max(p => p.Y)) / 2;
        }
        finally
        {
            _updatingCoordinates = false;
        }
    }

    private void OnInspectorPropertyChanged(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        // Refresh after the standard editor and its engine-resource bindings have applied the edit.
        Dispatcher.UIThread.Post(Refresh);
    }

    private void OnPointPositionChanged(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        if (!_updatingCoordinates && e is PropertyEditorValueChangedEventArgs<(float X, float Y)> args)
            Interaction.PreviewSelectionPosition(new(args.NewValue.X, args.NewValue.Y));
        e.Handled = true;
    }

    private void OnPointPositionConfirmed(object? sender, PropertyEditorValueChangedEventArgs e)
    {
        if (!_updatingCoordinates)
            Interaction.CommitSelectionPosition();
        e.Handled = true;
    }

    private Point ViewportCenter => new(canvas.Bounds.Width / 2, canvas.Bounds.Height / 2);

    private void ZoomInClicked(object? sender, RoutedEventArgs e) => Zoom(1.2, ViewportCenter);

    private void ZoomOutClicked(object? sender, RoutedEventArgs e) => Zoom(1 / 1.2, ViewportCenter);

    private void FitClicked(object? sender, RoutedEventArgs e) => Fit(false);

    private void UpdateBackgroundGeometry()
    {
        Dispatcher.UIThread.Post(() =>
        {
            bool applied = false;
            if (DataContext is PathEditorTabViewModel { GeometryResource.Value: { } handle })
            {
                // Read holds the resource's owner off, so ApplyTo cannot walk a figure list the owner is
                // midway through replacing.
                applied = handle.Read(geometry =>
                {
                    using (var context = new GeometryContext { FillType = geometry.FillType })
                    {
                        geometry.ApplyTo(context);
                        string s = context.NativeObject.ToSvgPathData();

                        var newGeometry = Avalonia.Media.PathGeometry.Parse(s);
                        newGeometry.FillRule =
                            geometry.FillType == PathFillType.Winding
                                ? Avalonia.Media.FillRule.NonZero
                                : Avalonia.Media.FillRule.EvenOdd;
                        path.Data = newGeometry;
                    }
                });
            }

            if (!applied)
            {
                path.Data = null;
            }
        });
    }

    private void Fit(bool selectionOnly)
    {
        Thumb[] thumbs = selectionOnly ? GetSelectedAnchors() : canvas.Children.OfType<Thumb>().ToArray();
        if (thumbs.Length == 0 || !Matrix.TryInvert(out var inverse))
            return;
        Point[] points = thumbs.Select(t => inverse.Transform(PathEditorHelper.GetCanvasPosition(t))).ToArray();
        double left = points.Min(p => p.X),
            top = points.Min(p => p.Y);
        double width = Math.Max(1, points.Max(p => p.X) - left);
        double height = Math.Max(1, points.Max(p => p.Y) - top);
        double availableWidth = canvas.Bounds.Width;
        double scale = Math.Clamp(
            Math.Min(Math.Max(1, availableWidth - 120) / width, Math.Max(1, canvas.Bounds.Height - 80) / height),
            0.05,
            64
        );
        Matrix =
            Matrix.CreateTranslation(-left - width / 2, -top - height / 2)
            * Matrix.CreateScale(scale, scale)
            * Matrix.CreateTranslation(availableWidth / 2, canvas.Bounds.Height / 2);
    }

    private void Zoom(double ratio, Point center)
    {
        if (ratio == 0)
        {
            Matrix = Matrix.Identity;
            return;
        }
        double scale = Math.Sqrt(Matrix.M11 * Matrix.M11 + Matrix.M12 * Matrix.M12);
        if (!double.IsFinite(scale) || scale <= 0)
            return;
        ratio = Math.Clamp(scale * ratio, 0.05, 64) / scale;
        Matrix *=
            Matrix.CreateTranslation(-center.X, -center.Y)
            * Matrix.CreateScale(ratio, ratio)
            * Matrix.CreateTranslation(center.X, center.Y);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!new Rect(canvas.Bounds.Size).Contains(e.GetPosition(canvas)))
            return;
        if (SkipUpdatePosition)
        {
            e.Handled = true;
            return;
        }
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
            Zoom(Math.Pow(1.2, e.Delta.Y), e.GetPosition(canvas));
        else
        {
            Vector delta = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? new Vector(e.Delta.Y, e.Delta.X) : e.Delta;
            Matrix *= Matrix.CreateTranslation(delta * 24);
        }
        e.Handled = true;
    }

    private void OnMagnify(object? sender, PointerDeltaEventArgs e)
    {
        if (!new Rect(canvas.Bounds.Size).Contains(e.GetPosition(canvas)))
            return;
        if (!SkipUpdatePosition && NativeScrollInput.TryGetMagnifyFactor(e, out double factor))
            Zoom(factor, e.GetPosition(canvas));
        e.Handled = true;
    }

    private void ToggleDragModeClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is string tag && DataContext is PathEditorTabViewModel viewModel)
            PathEditorHelper.ApplyDragMode(viewModel, tag);
    }

    // Test seam: only the headless tests look up anchor thumbs by segment.
    internal Thumb? FindAnchorThumb(PathSegment segment)
    {
        return canvas.Children.FirstOrDefault(v =>
                ReferenceEquals(v.DataContext, segment) && !v.Classes.Contains("control")
            ) as Thumb;
    }

    private void ResetZoomClicked(object? sender, RoutedEventArgs e)
    {
        Matrix = Matrix.Identity;
    }
}
