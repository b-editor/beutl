using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Xaml.Interactivity;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class ListItemEditor : UserControl
{
    private readonly ListEditorDragBehavior _behavior = new();

    public ListItemEditor()
        : this(ViewModelToViewConverter.Instance) { }

    // rows makes the control of an item, an IListItemEditor, from the item's editor context.
    private protected ListItemEditor(IValueConverter rows)
    {
        Resources["ViewModelToViewConverter"] = rows;
        InitializeComponent();
    }

    public sealed class ViewModelToViewConverter : IValueConverter
    {
        public static readonly ViewModelToViewConverter Instance = new();

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is IPropertyEditorContext viewModel)
            {
                bool isField =
                    viewModel is IServiceProvider services
                    && PropertiesEditorViewModel.SurfaceOf(services) == PropertyEditorSurface.Field;
                if (
                    isField
                    && PropertyEditorResolver.RegistrationOf(viewModel)?.Registration is { HasListItemControl: false }
                    && FieldListItem.TryCreate(viewModel) is { } row
                )
                {
                    row.DataContext = viewModel;
                    return row;
                }

                if (
                    PropertyEditorHost.TryCreateControl(viewModel, PropertyEditorSurface.ListItem, out Control? control)
                    && control is IListItemEditor
                )
                {
                    control.DataContext = viewModel;
                    if (isField)
                        (control as IFieldView)?.ShowAsField();
                    return control;
                }
                else
                {
                    return new Label
                    {
                        Height = 24,
                        Margin = new Thickness(0, 4),
                        Content = viewModel.Extension.DisplayName,
                    };
                }
            }
            else
            {
                return BindingNotification.Null;
            }
        }

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            return BindingNotification.Null;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ContentProperty)
        {
            _behavior.CancelPendingGesture();
            BehaviorCollection behaviors = Interaction.GetBehaviors(this);
            behaviors.Clear();
            if (change.NewValue is IListItemEditor newControl)
            {
                newControl.DeleteRequested += OnDeleteRequested;
                newControl.PropertyChanged += OnInnerPropertyChanged;
                if (newControl.ReorderHandle != null)
                {
                    _behavior.DragControl = newControl.ReorderHandle;
                    behaviors.Add(_behavior);
                }
            }

            if (change.OldValue is IListItemEditor oldControl)
            {
                oldControl.DeleteRequested -= OnDeleteRequested;
                oldControl.PropertyChanged -= OnInnerPropertyChanged;
            }
        }
    }

    private void OnInnerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IListItemEditor.ReorderHandle) && sender is IListItemEditor typedSender)
        {
            _behavior.CancelPendingGesture();
            BehaviorCollection behaviors = Interaction.GetBehaviors(this);
            behaviors.Clear();
            _behavior.DragControl = typedSender.ReorderHandle!;
            behaviors.Add(_behavior);
        }
    }

    private void OnDeleteRequested(object? sender, EventArgs e)
    {
        if (DataContext is IListItemEditorViewModel viewModel)
        {
            viewModel.OnDeleteRequested();
        }
    }
}
