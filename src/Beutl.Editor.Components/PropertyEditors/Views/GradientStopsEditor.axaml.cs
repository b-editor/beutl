using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Media.Immutable;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Media;
using AM = Avalonia.Media;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public sealed partial class GradientStopsEditor : UserControl
{
    private readonly LiveEditDrag _drag = new();

    public static IValueConverter CanDeleteStop { get; } =
        new FuncValueConverter<int, bool>(count => count > GradientStopsSlider.MinimumStopCount);

    public GradientStopsEditor()
    {
        InitializeComponent();

        colorPicker.ColorConfirmed += ColorPicker_ColorConfirmed;

        slider.Changed += OnSliderChanged;
        slider.Confirmed += OnSliderConfirmed;
        slider.Deleted += OnSliderDeleted;
        slider.Added += OnSliderAdded;
    }

    private void OnSliderAdded(object? sender, (int Index, AM.GradientStop Object) e)
    {
        if (DataContext is not GradientStopsEditorViewModel { IsDisposed: false } viewModel)
            return;

        viewModel.InsertGradientStop(e.Index, e.Object.ToBtlGradientStop());
    }

    private void OnSliderDeleted(object? sender, (int Index, AM.GradientStop Object) e)
    {
        if (DataContext is not GradientStopsEditorViewModel { IsDisposed: false } viewModel)
            return;

        viewModel.RemoveGradientStop(e.Index);
    }

    private void OnSliderConfirmed(
        object? sender,
        (int OldIndex, int NewIndex, AM.GradientStop Object, ImmutableGradientStop OldObject) e
    )
    {
        if (
            DataContext is GradientStopsEditorViewModel { IsElementEditable: true, Value.Value: { } list } viewModel
            && !_drag.Confirm()
        )
            GradientStopEdits.Release(viewModel, list, e.OldIndex, e.NewIndex);
    }

    private void OnSliderChanged(object? sender, (int OldIndex, int NewIndex, AM.GradientStop Object) e)
    {
        if (DataContext is GradientStopsEditorViewModel { IsElementEditable: true, Value.Value: { } list } viewModel)
            _drag.Write(viewModel, slider, slider.StopDrag, () =>
                GradientStopEdits.Drag(viewModel, list, e.OldIndex, e.NewIndex, e.Object)
            );
    }

    private void Delete_Click(object? sender, RoutedEventArgs e)
    {
        if (slider.SelectedStop is { } stop)
            slider.DeleteStop(stop);
    }

    private void ColorPicker_ColorConfirmed(SimpleColorPickerButton sender, (AM.Color OldValue, AM.Color NewValue) args)
    {
        if (
            DataContext is GradientStopsEditorViewModel { IsElementEditable: true } viewModel
            && viewModel.SelectedItem.Value is AM.GradientStop astop
        )
        {
            int index = viewModel.Stops.Value.IndexOf(astop);
            var bstop = viewModel.Value.Value[index];
            bstop.Color.Value = args.NewValue.ToBtlColor();
            viewModel.ConfirmeGradientStop(index, index);
        }
    }
}
