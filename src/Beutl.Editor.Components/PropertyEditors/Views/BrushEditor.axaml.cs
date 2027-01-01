using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.Converters;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Media;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

internal enum BrushEditorForm
{
    // A row that opens in place, with a preview that opens the window and a button for the menu.
    Row,

    // A field of the element panel: all of it opens the window, and a right click the menu.
    Field,

    // A heading between fields, as in a node: it opens in place, its swatch opens the window, and a right click the menu.
    Heading,
}

public sealed partial class BrushEditor : UserControl
{
    private BrushEditorFlyout? _flyout;
    private readonly LiveEditDrag _drag = new();
    // What the open window shows of the brush.
    private BrushFieldsViewModel? _fields;
    // Of the parts of the window that are not fields of their own.
    private readonly SerialDisposable _shown = new();
    private readonly LazyPresenterEditorParts _parts;
    private readonly BrushEditorForm _form;
    private readonly SerialDisposable _windowRequests = new();
    private readonly SerialDisposable _sharedStop = new();
    // Whose brush the open window shows. The field can be given another one while it closes.
    private BrushEditorViewModel? _windowOwner;

    public BrushEditor() : this(BrushEditorForm.Row)
    {
    }

    internal BrushEditor(BrushEditorForm form)
    {
        _form = form;
        InitializeComponent();
        _parts = new LazyPresenterEditorParts(
            expandToggle,
            content,
            () => DataContext is not BrushEditorViewModel { IsPresenter.Value: true },
            BuildContent,
            BuildReferenceEditor);
        FallbackObjectViewHelper.Attach(this, view =>
        {
            _parts.EnsureContent();
            (content.Child as Panel)?.Children.Add(view);
        });

        var expandFlyout = (FAMenuFlyout)ExpandMenuButton.ContextFlyout!;
        AttachLazyBrushTypeItems(expandFlyout);
        EditorMenuHelper.AttachCopyPasteAndTemplateMenus(this, expandFlyout);
        if (form == BrushEditorForm.Field)
        {
            fieldBorder.ContextFlyout = expandFlyout;
            rootGrid.Children.Remove(expandToggle);
            rootGrid.Children.Remove(content);
        }
        else
        {
            rootGrid.Children.Remove(fieldBorder);
        }

        if (form == BrushEditorForm.Heading)
        {
            ExpandMenuButton.ContextFlyout = null;
            expandToggle.ContextFlyout = expandFlyout;
            expandToggle.Tag = ((IDataTemplate)Resources["HeadingValueTemplate"]!).Build(null);
        }

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // A field shows a reference like any other brush.
        if (_form != BrushEditorForm.Field) _parts.Follow((DataContext as BrushEditorViewModel)?.IsPresenter);
        if (_fields is not null) ShowFields();
        FollowWindowRequests();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FollowWindowRequests();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _windowRequests.Disposable = null;
    }

    // Opens the window for what is not this field. One asked for before the field is on the screen opens once it is there, after
    // the panel has scrolled to it.
    private void FollowWindowRequests()
    {
        _windowRequests.Disposable = DataContext is not BrushEditorViewModel viewModel || !this.IsAttachedToVisualTree()
            ? null
            : viewModel.RequestedWindow.Where(request => request is not null).Subscribe(_ => Dispatcher.UIThread.Post(
                () =>
                {
                    if (viewModel.RequestedWindow.Value is not { } opens || DataContext != viewModel || !this.IsAttachedToVisualTree()) return;

                    viewModel.RequestedWindow.Value = null;
                    if (opens != _flyout is { IsOpen: true }) ToggleWindow();
                },
                DispatcherPriority.Background));
    }

    private void BuildContent()
    {
        if (((IDataTemplate)Resources["ContentTemplate"]!).Build(null) is Control built)
        {
            content.Child = built;
        }
    }

    private void BuildReferenceEditor()
    {
        if (((IDataTemplate)Resources["ReferenceEditorTemplate"]!).Build(null) is ReferenceEditor reference)
        {
            if (reference.MenuContent is Button { Flyout: FAMenuFlyout refFlyout })
            {
                AttachLazyBrushTypeItems(refFlyout);
                EditorMenuHelper.AttachCopyPasteAndTemplateMenus(this, refFlyout);
            }
            rootGrid.Children.Insert(1, reference);
        }
    }

    private void AttachLazyBrushTypeItems(FAMenuFlyout flyout)
        => LazyPresenterEditorParts.PopulateOnFirstOpening(flyout, () => AddBrushTypeItems(flyout));

    // The type menu and the reference editor's menu offer the same brush types.
    private void AddBrushTypeItems(FAMenuFlyout flyout)
    {
        var items = new (string Tag, string IsChecked, string Text)[]
        {
            ("Solid", "IsSolid.Value", GraphicsStrings.SolidColorBrush),
            ("LinearGradient", "IsLinearGradient.Value", GraphicsStrings.LinearGradientBrush),
            ("ConicGradient", "IsConicGradient.Value", GraphicsStrings.ConicGradientBrush),
            ("RadialGradient", "IsRadialGradient.Value", GraphicsStrings.RadialGradientBrush),
            ("PerlinNoise", "IsPerlinNoise.Value", GraphicsStrings.PerlinNoiseBrush),
            ("Drawable", "IsDrawable.Value", GraphicsStrings.Drawable),
            ("Presenter", "IsPresenter.Value", Strings.Brush_ReferToAnother),
            ("Null", "!Value.Value", StatusStrings.None)
        };
        foreach ((string tag, string isChecked, string text) in items)
        {
            var item = new FARadioMenuFlyoutItem
            {
                Tag = tag,
                Text = text,
                [!FARadioMenuFlyoutItem.IsCheckedProperty] = new ReflectionBinding(isChecked) { Mode = BindingMode.OneWay }
            };
            item.Click += ChangeBrushType;
            flyout.Items.Add(item);
        }
    }

    private void Drop(object? sender, DragEventArgs e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel) return;

        if (EditorDragDropHelper.TryApplyDroppedTemplate(e, viewModel))
        {
            e.Handled = true;
        }
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        EditorDragDropHelper.HandleTemplateFileDragOver(e);
    }

    [GeneratedStyledProperty]
    public partial Avalonia.Media.Brush? Brush { get; set; }

    [GeneratedStyledProperty]
    public partial Media.Brush? OriginalBrush { get; set; }

    [GeneratedStyledProperty]
    public partial Avalonia.Media.GradientStops? BackgroundStops { get; set; }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        (DataContext as BrushEditorViewModel)?.UpdateBrushPreview();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_flyout == null) return;

        if (change.Property == BrushProperty)
        {
            _flyout.Brush = Brush;
        }

        if (change.Property == BackgroundStopsProperty)
        {
            _flyout.BackgroundStops = BackgroundStops;
        }

        if (change.Property == OriginalBrushProperty)
        {
            if (_flyout.IsOpen) ShowFields();
            _flyout.OriginalBrush = OriginalBrush;
        }
    }

    // Gives the window the fields of the brush it shows, which it has only while it is open.
    private void ShowFields()
    {
        if (_flyout is null) return;

        BrushFieldsViewModel? previous = _fields;
        _fields = (DataContext as BrushEditorViewModel)?.CreateFields(OriginalBrush);
        // First, as it clears the parts that the next one fills.
        _shown.Disposable = null;
        if (OriginalBrush is SolidColorBrush)
        {
            _shown.Disposable = ShowSolid(_flyout, _fields);
            _flyout.Fields = null;
        }
        else
        {
            _flyout.Fields = _fields is null ? null : new BrushFieldsView { DataContext = _fields };
        }

        _flyout.Details = _fields is { Details: { Count: > 0 } details } ? CreateDetails(details) : null;
        OpenColorMenuFromField();
        previous?.Dispose();
    }

    // The color of a solid brush and its opacity, which are in the picker, until the result is disposed.
    private static IDisposable? ShowSolid(BrushEditorFlyout flyout, BrushFieldsViewModel? fields)
    {
        if (fields is not { Color: { } color, Opacity: { } opacity, WholeOpacity: { } whole }) return null;

        SimpleColorPicker picker = flyout.Picker;
        flyout.OpacityField = CreateField(opacity);
        picker.ColorNameContent = color.PropertyAdapter is IAnimatablePropertyAdapter ? new MovementButton(color) : null;
        picker.ColorMenu = new PropertyEditorMenu { IsField = true, ShowsAtRest = true, DataContext = color };
        return new CompositeDisposable(
            whole.Subscribe(value => flyout.SolidOpacity = value),
            color.KeyFrameCount.Subscribe(count => picker.ColorHasKeyFrames = count > 0),
            Disposable.Create(() =>
            {
                flyout.OpacityField = picker.ColorNameContent = picker.ColorMenu = null;
                flyout.SolidOpacity = null;
                picker.ColorHasKeyFrames = false;
            }));
    }

    // A right click on the color opens the same menu as on other fields, once the window has that field.
    private void OpenColorMenuFromField()
    {
        if (_flyout?.Picker is not { ColorField: { } field } picker) return;

        field.ContextFlyout = null;
        (picker.ColorMenu as PropertyEditorMenu)?.OpenFrom(field);
    }

    private void HideFields()
    {
        if (_flyout is not null) _flyout.Fields = _flyout.Details = null;

        _shown.Disposable = null;
        _fields?.Dispose();
        _fields = null;
    }

    private static Control? CreateField(IPropertyEditorContext? context)
    {
        if (context is null || !PropertyEditorHost.TryCreateControl(context, PropertyEditorSurface.Field, out Control? field)) return null;

        field.DataContext = context;
        return field;
    }

    private static ItemsControl CreateDetails(IReadOnlyList<IPropertyEditorContext> details) => new()
    {
        ItemsPanel = PropertyFieldsPanel.Template,
        ItemTemplate = PropertyEditorContextToViewConverter.Field,
        ItemsSource = details,
    };

    // The same as the field's own menu has, and what changes the brush as a whole.
    private FAMenuFlyout CreateWindowMenu()
    {
        var menu = new FAMenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        EditorMenuHelper.AttachCopyPasteAndTemplateMenus(this, menu);
        // After the helpers have added theirs.
        LazyPresenterEditorParts.PopulateOnFirstOpening(menu, () =>
        {
            var refer = new FAMenuFlyoutItem { Text = Strings.Brush_ReferToAnother };
            refer.Click += (_, _) => OnBrushTypeChanged(null, BrushType.Presenter);
            menu.Items.Insert(2, new FAMenuFlyoutSeparator());
            menu.Items.Insert(3, refer);
            var reset = new FAMenuFlyoutItem { Text = Strings.Reset };
            reset.Click += (_, _) => (DataContext as BrushEditorViewModel)?.Reset();
            menu.Items.Add(new FAMenuFlyoutSeparator());
            menu.Items.Add(reset);
        });
        return menu;
    }

    private void OpenFlyout_Click(object? sender, RoutedEventArgs e) => ToggleWindow();

    private void ToggleWindow()
    {
        if (DataContext is not BrushEditorViewModel viewModel) return;

        // The picker does not light-dismiss, so the button that opened it closes it again.
        if (_flyout is { IsOpen: true })
        {
            _flyout.Hide();
            return;
        }

        if (_flyout == null)
        {
            _flyout = new BrushEditorFlyout();
            _flyout.GradientStopChanged += OnGradientStopChanged;
            _flyout.GradientStopConfirmed += OnGradientStopConfirmed;
            _flyout.GradientStopDeleted += OnGradientStopDeleted;
            _flyout.GradientStopAdded += OnGradientStopAdded;
            _flyout.ColorChanged += OnColorChanged;
            _flyout.ColorConfirmed += OnColorConfirmed;
            _flyout.SolidOpacityChanged += OnSolidOpacityChanged;
            _flyout.SolidOpacityConfirmed += OnSolidOpacityConfirmed;
            _flyout.BrushTypeChanged += OnBrushTypeChanged;
            _flyout.GradientFlipped += (_, _) => (DataContext as BrushEditorViewModel)?.FlipGradient();
            _flyout.GradientRotated += (_, _) => (DataContext as BrushEditorViewModel)?.RotateGradient();
            _flyout.Menu = CreateWindowMenu();
            _flyout.Opened += (_, _) =>
            {
                OpenColorMenuFromField();
                _windowOwner?.IsWindowOpen.Value = true;
                if (_windowOwner is { } owner) owner.GetService<OpenBrush>()?.Open(owner);
                // A drag of the number holds the session that its writes to the stop go to.
                if (FlyoutPresenter is BrushEditorFlyoutPresenter presenter)
                {
                    ShareSelectedStop(presenter);
                    presenter.OpenStopPositionDrag = (owner, stop) =>
                        DataContext is BrushEditorViewModel { IsDisposed: false } edited ? _drag.Open(edited, owner, stop) : null;
                }
            };
            _flyout.Closed += (_, _) =>
            {
                HideFields();
                _sharedStop.Disposable = null;
                _windowOwner?.IsWindowOpen.Value = false;
                if (_windowOwner is { } owner) owner.GetService<OpenBrush>()?.Close(owner);
                _windowOwner = null;
            };
        }

        _windowOwner = viewModel;
        ShowFields();
        _flyout.Title = viewModel.Header;
        _flyout.Brush = Brush;
        _flyout.OriginalBrush = OriginalBrush;
        _flyout.BackgroundStops = BackgroundStops;

        // Pointer placement keeps the native popup's initial size, but the spectrum and tabs change its height.
        if (_form == BrushEditorForm.Row)
            _flyout.ShowAt(BrushPreviewButton);
        else
            SideWindow.Show(_flyout, _form == BrushEditorForm.Field ? fieldButton : expandToggle);
    }

    // The preview selects colors too, and marks the one that is selected.
    private void ShareSelectedStop(BrushEditorFlyoutPresenter presenter)
    {
        if (_windowOwner is not { } owner) return;

        owner.SelectedStop.Value = Math.Max(0, presenter.SelectedStopIndex);
        presenter.SelectedStopChanged += Take;
        _sharedStop.Disposable = new CompositeDisposable(
            owner.SelectedStop.Subscribe(index => presenter.SelectedStopIndex = index),
            Disposable.Create(() => presenter.SelectedStopChanged -= Take));

        void Take(object? sender, EventArgs e)
        {
            if (presenter.SelectedStopIndex >= 0) owner.SelectedStop.Value = presenter.SelectedStopIndex;
        }
    }

    private void OnBrushTypeChanged(object? sender, BrushType e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel) return;

        if (e == BrushType.SolidColorBrush)
        {
            viewModel.SetValue(viewModel.Value.Value, new SolidColorBrush { Color = { Value = Colors.White } });
        }
        else if (e == BrushType.Null)
        {
            viewModel.SetValue(viewModel.Value.Value, null);
        }
        else if (e is BrushType.ConicGradientBrush
                 or BrushType.LinearGradientBrush
                 or BrushType.RadialGradientBrush)
        {
            GradientBrush brush = CreateGradientBrush(e, viewModel.Value.Value);

            viewModel.SetValue(viewModel.Value.Value, brush);
        }
        else if (e == BrushType.DrawableBrush)
        {
            viewModel.SetValue(viewModel.Value.Value, new DrawableBrush());
        }
        else if (e == BrushType.PerlinNoiseBrush)
        {
            viewModel.SetValue(viewModel.Value.Value, CreateNoiseBrush());
        }
        else if (e == BrushType.Presenter)
        {
            viewModel.SetValue(viewModel.Value.Value, new BrushPresenter());
        }
    }

    // The brush's own defaults draw nothing.
    private static PerlinNoiseBrush CreateNoiseBrush()
        => new() { BaseFrequencyX = { Value = 2 }, BaseFrequencyY = { Value = 2 }, Octaves = { Value = 3 } };

    // Keeps the stops of the current gradient and how they mix, or starts from white to black.
    internal static GradientBrush CreateGradientBrush(BrushType e, Media.Brush? current)
    {
        GradientBrush brush = e switch
        {
            BrushType.LinearGradientBrush => new LinearGradientBrush(),
            BrushType.ConicGradientBrush => new ConicGradientBrush(),
            BrushType.RadialGradientBrush => new RadialGradientBrush(),
            _ => throw new ArgumentOutOfRangeException(nameof(e), e, null)
        };
        if (current is GradientBrush oldBrush)
        {
            brush.GradientStops.Replace([.. oldBrush.GradientStops.Select(v => new GradientStop(v.Color.Value, v.Offset.Value))]);
            brush.InterpolationSpace.Value = oldBrush.InterpolationSpace.Value;
            brush.InterpolatePremultiplied.Value = oldBrush.InterpolatePremultiplied.Value;
        }
        else
        {
            brush.GradientStops.Replace([new GradientStop(Colors.White, 0), new GradientStop(Colors.Black, 1)]);
        }

        return brush;
    }

    private void OnColorConfirmed(object? sender, (Color2 OldValue, Color2 NewValue) e)
    {
        // A drag's session holds its writes and commits them.
        if (DataContext is BrushEditorViewModel { IsDisposed: false, Value.Value: SolidColorBrush } viewModel && !_drag.Confirm())
            viewModel.SetColor(e.OldValue.ToBtlColor(), e.NewValue.ToBtlColor());
    }

    private void OnColorChanged(object? sender, (Color2 OldValue, Color2 NewValue) e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel) return;
        if (viewModel.FindEditedColor() is null) return;

        _drag.Write(viewModel, DragOwner, StopFlyoutDrag, () => viewModel.WriteColor(e.NewValue.ToBtlColor()), viewModel.EndPreview);
        viewModel.InvalidateFrameCache();
    }

    private void OnSolidOpacityChanged(object? sender, double e)
    {
        if (_fields?.Opacity is { IsDisposed: false } opacity)
            _drag.Write(opacity, DragOwner, StopFlyoutDrag, () => opacity.SetCurrentValueAndGetCoerced((float)e), opacity.EndPreview);
    }

    private void OnSolidOpacityConfirmed(object? sender, (double OldValue, double NewValue) e)
    {
        if (_fields?.Opacity is { IsDisposed: false } opacity && !_drag.Confirm())
            opacity.SetValue((float)e.OldValue, (float)e.NewValue);
    }

    private Control? FlyoutPresenter => _flyout?.Popup.Child;

    // Only a drag in the flyout opens a session; a typed value is confirmed at once.
    private Control? DragOwner => FlyoutPresenter is BrushEditorFlyoutPresenter { IsDragging: true } presenter ? presenter : null;

    private void StopFlyoutDrag() => (FlyoutPresenter as BrushEditorFlyoutPresenter)?.StopDrag();

    private void OnGradientStopAdded(object? sender, (int Index, Avalonia.Media.GradientStop Object) e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel) return;

        viewModel.InsertGradientStop(e.Index, e.Object.ToBtlGradientStop());
    }

    private void OnGradientStopDeleted(object? sender, (int Index, Avalonia.Media.GradientStop Object) e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel) return;

        viewModel.RemoveGradientStop(e.Index);
    }

    private void OnGradientStopConfirmed(
        object? sender,
        (int OldIndex, int NewIndex,
            Avalonia.Media.GradientStop Object, Avalonia.Media.Immutable.ImmutableGradientStop OldObject) e)
    {
        if (DataContext is BrushEditorViewModel { IsElementEditable: true, Value.Value: GradientBrush { GradientStops: { } list } } viewModel
            && !_drag.Confirm())
            GradientStopEdits.Release(viewModel, list, e.OldIndex, e.NewIndex);
    }

    private void OnGradientStopChanged(object? sender,
        (int OldIndex, int NewIndex, Avalonia.Media.GradientStop Object) e)
    {
        if (DataContext is BrushEditorViewModel { IsElementEditable: true, Value.Value: GradientBrush { GradientStops: { } list } } viewModel)
        {
            _drag.Write(
                viewModel, DragOwner, StopFlyoutDrag,
                () => GradientStopEdits.Drag(viewModel, list, e.OldIndex, e.NewIndex, e.Object), viewModel.EndPreview);
        }
    }

    private void Menu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button)
        {
            button.ContextFlyout?.ShowAt(button);
        }
    }

    private void ChangeBrushType(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel) return;
        if (sender is not FARadioMenuFlyoutItem { Tag: string tag }) return;

        OnBrushTypeChanged(null, tag switch
        {
            "Solid" => BrushType.SolidColorBrush,
            "LinearGradient" => BrushType.LinearGradientBrush,
            "ConicGradient" => BrushType.ConicGradientBrush,
            "RadialGradient" => BrushType.RadialGradientBrush,
            "Drawable" => BrushType.DrawableBrush,
            "PerlinNoise" => BrushType.PerlinNoiseBrush,
            "Presenter" => BrushType.Presenter,
            _ => BrushType.Null
        });

        expandToggle.IsChecked = true;
    }

    private async void SelectTarget_Requested(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } vm) return;

        await TargetSelectionHelper.PickTargetAsync(this, sender as Control, vm);
    }
}
