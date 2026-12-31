using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media.Immutable;
using Beutl.Controls;
using Beutl.Controls.Converters;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Media;
using AM = Avalonia.Media;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public sealed partial class GradientStopsEditor : UserControl, IFieldView
{
    // Of the name above the slider, close to it.
    private const double NameLine = 20;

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

    // The slider takes the width of the fields, and what it has selected is in fields below it. Its menu deletes a stop.
    void IFieldView.ShowAsField()
    {
        layout.Children.Remove(menu);
        layout.Children.Remove(stopActions);
        // The menu of the slider deletes a stop, so the name has that of the property.
        var fieldMenu = new PropertyEditorMenu { IsField = true };
        Grid.SetColumn(fieldMenu, 1);
        layout.Children.Add(fieldMenu);
        fieldMenu.OpenFrom(nameText);
        nameText.HorizontalAlignment = HorizontalAlignment.Stretch;
        nameText.Background = AM.Brushes.Transparent;
        Padding = default;
        nameText.Height = NameLine;
        nameText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextFieldNameBrush");
        nameText.Bind(MarginProperty, this.GetObservable(PropertyFieldPanel.GripWidthProperty)
            .Select(grip => new Thickness(FieldLayout.TextInset + grip, 0, 0, 0)).ToBinding());
        slider.Margin = default;
        Grid.SetColumnSpan(slider, 2);
        stopFields.IsVisible = true;
        stopFields.ItemsPanel = PropertyFieldsPanel.Template;
        stopFields.Bind(MarginProperty, this.GetObservable(PropertyFieldsPanel.IsInNodeProperty)
            .Select(_ => new Thickness(0, PropertyFieldsPanel.GapIn(this), 0, 0)).ToBinding());
        this.GetObservable(DataContextProperty).OfType<GradientStopsEditorViewModel>().Subscribe(viewModel =>
        {
            stopFields.ItemTemplate = PropertyEditorContextToViewConverter.For(PropertiesEditorViewModel.SurfaceOf(viewModel));
            viewModel.ShowFields();
        });
    }

    private void OnSliderAdded(object? sender, (int Index, AM.GradientStop Object) e)
    {
        if (DataContext is not GradientStopsEditorViewModel { IsDisposed: false } viewModel) return;

        viewModel.InsertGradientStop(e.Index, e.Object.ToBtlGradientStop());
    }

    private void OnSliderDeleted(object? sender, (int Index, AM.GradientStop Object) e)
    {
        if (DataContext is not GradientStopsEditorViewModel { IsDisposed: false } viewModel) return;

        viewModel.RemoveGradientStop(e.Index);
    }

    private void OnSliderConfirmed(
        object? sender,
        (int OldIndex, int NewIndex, AM.GradientStop Object, ImmutableGradientStop OldObject) e)
    {
        if (DataContext is GradientStopsEditorViewModel { IsElementEditable: true, Value.Value: { } list } viewModel
            && !_drag.Confirm())
            GradientStopEdits.Release(viewModel, list, e.OldIndex, e.NewIndex);
    }

    private void OnSliderChanged(object? sender, (int OldIndex, int NewIndex, AM.GradientStop Object) e)
    {
        if (DataContext is GradientStopsEditorViewModel { IsElementEditable: true, Value.Value: { } list } viewModel)
        {
            _drag.Write(
                viewModel, slider, slider.StopDrag,
                () => GradientStopEdits.Drag(viewModel, list, e.OldIndex, e.NewIndex, e.Object), viewModel.EndPreview);
        }
    }

    private void Delete_Click(object? sender, RoutedEventArgs e)
    {
        if (slider.SelectedStop is { } stop) slider.DeleteStop(stop);
    }

    private void ColorPicker_ColorConfirmed(SimpleColorPickerButton sender, (AM.Color OldValue, AM.Color NewValue) args)
    {
        if (DataContext is GradientStopsEditorViewModel { IsElementEditable: true } viewModel
            && viewModel.SelectedItem.Value is AM.GradientStop astop)
        {
            int index = viewModel.Stops.Value.IndexOf(astop);
            var bstop = viewModel.Value.Value[index];
            PlacedSceneInputEdits.Prepare(viewModel);
            bstop.Color.Value = args.NewValue.ToBtlColor();
            viewModel.ConfirmeGradientStop(index, index);
        }
    }
}
