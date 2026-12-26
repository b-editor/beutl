using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.ObjectPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public sealed partial class BrushEditor : UserControl
{
    private BrushEditorFlyout? _flyout;
    private readonly LiveEditDrag _drag = new();
    private Media.DrawableBrush? _followedBrush;
    private readonly LazyPresenterEditorParts _parts;
    private readonly bool _isField;

    public BrushEditor()
        : this(isField: false) { }

    // isField shows the brush as a field of the element panel: a swatch that opens the picker, and the menu with a right
    // click.
    internal BrushEditor(bool isField)
    {
        _isField = isField;
        InitializeComponent();
        _parts = new LazyPresenterEditorParts(
            expandToggle,
            content,
            () => DataContext is not BrushEditorViewModel { IsPresenter.Value: true },
            BuildContent,
            BuildReferenceEditor
        );
        FallbackObjectViewHelper.Attach(this, view =>
        {
            _parts.EnsureContent();
            (content.Child as Panel)?.Children.Add(view);
        });

        var expandFlyout = (FAMenuFlyout)ExpandMenuButton.ContextFlyout!;
        AttachLazyBrushTypeItems(expandFlyout);
        EditorMenuHelper.AttachCopyPasteAndTemplateMenus(this, expandFlyout);
        if (isField)
        {
            fieldBorder.ContextFlyout = expandFlyout;
            rootGrid.Children.Remove(expandToggle);
            rootGrid.Children.Remove(content);
        }
        else
        {
            rootGrid.Children.Remove(fieldBorder);
        }

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _parts.Follow((DataContext as BrushEditorViewModel)?.IsPresenter);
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
                if (_isField)
                {
                    reference.EditorStyle = PropertyEditorStyle.Field;
                    reference.MenuContent = null;
                    reference.ContextFlyout = refFlyout;
                }
            }
            rootGrid.Children.Insert(1, reference);
        }
    }

    private void AttachLazyBrushTypeItems(FAMenuFlyout flyout) =>
        LazyPresenterEditorParts.PopulateOnFirstOpening(flyout, () => AddBrushTypeItems(flyout));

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
            ("Presenter", "IsPresenter.Value", GraphicsStrings.Presenter),
            ("Null", "!Value.Value", StatusStrings.None),
        };
        foreach ((string tag, string isChecked, string text) in items)
        {
            var item = new FARadioMenuFlyoutItem
            {
                Tag = tag,
                Text = text,
                [!FARadioMenuFlyoutItem.IsCheckedProperty] = new ReflectionBinding(isChecked)
                {
                    Mode = BindingMode.OneWay,
                },
            };
            item.Click += ChangeBrushType;
            flyout.Items.Add(item);
        }
    }

    private void Drop(object? sender, DragEventArgs e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel)
            return;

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
        if (_flyout == null)
            return;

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
            _flyout.OriginalBrush = OriginalBrush;
            _flyout.DrawableName = GetDrawableName((OriginalBrush as Media.DrawableBrush)?.Drawable.Value);
            _flyout.CanEditDrawable = (OriginalBrush as Media.DrawableBrush)?.Drawable.Value is not null;
            if (_flyout.IsOpen)
                FollowDrawable(OriginalBrush as Media.DrawableBrush);
        }
    }

    // Follows the drawable of the brush the open flyout shows, so that its name stays current. Following
    // only while the flyout is open keeps the brush from holding on to an editor that was removed.
    private void FollowDrawable(Media.DrawableBrush? brush)
    {
        if (_followedBrush != null)
            _followedBrush.Drawable.ValueChanged -= OnDrawableBrushPropertyChanged;
        _followedBrush = brush;
        if (brush != null)
            brush.Drawable.ValueChanged += OnDrawableBrushPropertyChanged;
    }

    private void OnDrawableBrushPropertyChanged(object? sender, PropertyValueChangedEventArgs<Drawable?> e)
    {
        if (_flyout == null)
            return;

        _flyout.DrawableName = GetDrawableName(e.NewValue);
        _flyout.CanEditDrawable = e.NewValue is not null;
    }

    private static string GetDrawableName(Drawable? drawable)
    {
        if (drawable == null)
        {
            return Strings.CreateNew;
        }

        var type = drawable.GetType();
        return TypeDisplayHelpers.GetLocalizedName(type);
    }

    private Task<object?> SelectTypeOrReference(Control button)
    {
        return PickerGuard.RunAsync(this, button, () =>
        {
            var selectVm = CoreObjectPickerHelper.CreateTypePicker(
                this,
                DataContext,
                KnownLibraryItemFormats.Drawable,
                typeof(Drawable)
            );

            if (DataContext is BrushEditorViewModel { IsDisposed: false } vm)
            {
                var targets = vm.GetAvailableDrawableTargets();
                selectVm.InitializeReferences(targets);
            }

            return LibraryItemPickerHelper.ShowAsync(this, selectVm, KnownLibraryItemFormats.Drawable);
        });
    }

    private void OpenFlyout_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not BrushEditorViewModel)
            return;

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
            _flyout.BrushTypeChanged += OnBrushTypeChanged;
            _flyout.ChangeDrawableClicked += OnChangeDrawableClicked;
            _flyout.EditDrawableClicked += OnEditDrawableClicked;
            _flyout.Closed += (_, _) => FollowDrawable(null);
        }

        _flyout.Brush = Brush;
        _flyout.OriginalBrush = OriginalBrush;
        _flyout.BackgroundStops = BackgroundStops;
        _flyout.DrawableName = GetDrawableName((OriginalBrush as Media.DrawableBrush)?.Drawable.Value);
        _flyout.CanEditDrawable = (OriginalBrush as Media.DrawableBrush)?.Drawable.Value is not null;

        // Pointer placement keeps the native popup's initial size, but the spectrum and tabs change its height.
        if (_isField)
            SideWindow.Show(_flyout, fieldButton);
        else
            _flyout.ShowAt(BrushPreviewButton);
        FollowDrawable(OriginalBrush as Media.DrawableBrush);
    }

    private void OnEditDrawableClicked(object? sender, EventArgs e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel)
            return;
        if (viewModel.Value.Value is not DrawableBrush { Drawable.Value: { } drawable })
            return;
        if (viewModel.GetService<IEditorContext>() is not { } editorContext)
            return;

        ObjectPropertyTabViewModel.Open(editorContext, drawable, viewModel);
    }

    private async void OnChangeDrawableClicked(object? sender, Button e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel)
            return;

        object? result = await SelectTypeOrReference(e);

        switch (result)
        {
            case Type type:
                viewModel.ChangeDrawableType(type);
                break;
            case SingleTypeLibraryItem item:
                viewModel.ChangeDrawableType(item.ImplementationType, item.Id);
                break;
            case Drawable target:
                viewModel.SetDrawableTarget(target);
                break;
        }
    }

    private void OnBrushTypeChanged(object? sender, BrushType e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel)
            return;

        if (e == BrushType.SolidColorBrush)
        {
            viewModel.SetValue(viewModel.Value.Value, new SolidColorBrush { Color = { Value = Colors.White } });
        }
        else if (e == BrushType.Null)
        {
            viewModel.SetValue(viewModel.Value.Value, null);
        }
        else if (e is BrushType.ConicGradientBrush or BrushType.LinearGradientBrush or BrushType.RadialGradientBrush)
        {
            GradientBrush brush = CreateGradientBrush(e, viewModel.Value.Value);

            viewModel.SetValue(viewModel.Value.Value, brush);
        }
        else if (e == BrushType.DrawableBrush)
        {
            viewModel.SetValue(viewModel.Value.Value, new DrawableBrush());
        }
        else if (e == BrushType.Presenter)
        {
            viewModel.SetValue(viewModel.Value.Value, new BrushPresenter());
        }
    }

    // Keeps the stops of the current gradient and how they mix, or starts from white to black.
    internal static GradientBrush CreateGradientBrush(BrushType e, Media.Brush? current)
    {
        GradientBrush brush = e switch
        {
            BrushType.LinearGradientBrush => new LinearGradientBrush(),
            BrushType.ConicGradientBrush => new ConicGradientBrush(),
            BrushType.RadialGradientBrush => new RadialGradientBrush(),
            _ => throw new ArgumentOutOfRangeException(nameof(e), e, null),
        };
        if (current is GradientBrush oldBrush)
        {
            brush.GradientStops.Replace([
                .. oldBrush.GradientStops.Select(v => new GradientStop(v.Color.Value, v.Offset.Value)),
            ]);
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
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel)
            return;

        switch (viewModel.Value.Value)
        {
            // A color confirmed with no brush, as a pick in the palette, becomes a solid brush in one step.
            case null:
                viewModel.SetValue(null, new SolidColorBrush { Color = { Value = e.NewValue.ToBtlColor() } });
                break;
            case SolidColorBrush:
                // A drag's session holds its writes and commits them.
                if (!_drag.Confirm())
                    viewModel.SetColor(e.OldValue.ToBtlColor(), e.NewValue.ToBtlColor());
                break;
        }
    }

    private void OnColorChanged(object? sender, (Color2 OldValue, Color2 NewValue) e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel)
            return;
        if (viewModel.FindEditedColor() is null)
            return;

        _drag.Write(
            viewModel,
            DragOwner,
            StopFlyoutDrag,
            () => viewModel.WriteColor(e.NewValue.ToBtlColor()),
            viewModel.EndPreview
        );
        viewModel.InvalidateFrameCache();
    }

    private Control? FlyoutPresenter => _flyout?.Popup.Child;

    // Only a drag in the flyout opens a session; a typed value is confirmed at once.
    private Control? DragOwner =>
        FlyoutPresenter is BrushEditorFlyoutPresenter { IsDragging: true } presenter ? presenter : null;

    private void StopFlyoutDrag() => (FlyoutPresenter as BrushEditorFlyoutPresenter)?.StopDrag();

    private void OnGradientStopAdded(object? sender, (int Index, Avalonia.Media.GradientStop Object) e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel)
            return;

        viewModel.InsertGradientStop(e.Index, e.Object.ToBtlGradientStop());
    }

    private void OnGradientStopDeleted(object? sender, (int Index, Avalonia.Media.GradientStop Object) e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel)
            return;

        viewModel.RemoveGradientStop(e.Index);
    }

    private void OnGradientStopConfirmed(
        object? sender,
        (
            int OldIndex,
            int NewIndex,
            Avalonia.Media.GradientStop Object,
            Avalonia.Media.Immutable.ImmutableGradientStop OldObject
        ) e
    )
    {
        if (
            DataContext
                is BrushEditorViewModel
                {
                    IsElementEditable: true,
                    Value.Value: GradientBrush { GradientStops: { } list }
                } viewModel
            && !_drag.Confirm()
        )
            GradientStopEdits.Release(viewModel, list, e.OldIndex, e.NewIndex);
    }

    private void OnGradientStopChanged(
        object? sender,
        (int OldIndex, int NewIndex, Avalonia.Media.GradientStop Object) e
    )
    {
        if (
            DataContext is BrushEditorViewModel
            {
                IsElementEditable: true,
                Value.Value: GradientBrush { GradientStops: { } list }
            } viewModel
        )
            _drag.Write(viewModel, DragOwner, StopFlyoutDrag, () =>
                GradientStopEdits.Drag(viewModel, list, e.OldIndex, e.NewIndex, e.Object)
            );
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
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } viewModel)
            return;
        if (sender is not FARadioMenuFlyoutItem { Tag: string tag })
            return;

        if (tag is "PerlinNoise")
        {
            viewModel.SetValue(viewModel.Value.Value, new PerlinNoiseBrush());
        }
        else
        {
            OnBrushTypeChanged(
                null,
                tag switch
                {
                    "Solid" => BrushType.SolidColorBrush,
                    "LinearGradient" => BrushType.LinearGradientBrush,
                    "ConicGradient" => BrushType.ConicGradientBrush,
                    "RadialGradient" => BrushType.RadialGradientBrush,
                    "Drawable" => BrushType.DrawableBrush,
                    "Presenter" => BrushType.Presenter,
                    _ => BrushType.Null,
                }
            );
        }

        expandToggle.IsChecked = true;
    }

    private async void SelectTarget_Requested(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not BrushEditorViewModel { IsDisposed: false } vm)
            return;

        await TargetSelectionHelper.PickTargetAsync(this, sender as Control, vm);
    }
}
