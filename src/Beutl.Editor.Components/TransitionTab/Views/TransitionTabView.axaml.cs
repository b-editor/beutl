using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Controls;
using Beutl.Editor.Components.LibraryThumbnails;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TransitionTab.ViewModels;
using Beutl.Graphics.Transitions;
using Beutl.Services;

namespace Beutl.Editor.Components.TransitionTab.Views;

public partial class TransitionTabView : UserControl
{
    private INotificationService Notifications => ControlNotifications.FromDataContextOrDefault(this);

    public TransitionTabView()
    {
        InitializeComponent();
    }

    private async void OnTypeDropDownClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TransitionTabViewModel viewModel)
            return;

        await PickerGuard.RunAsync(typeEditor, typeEditor, async () =>
        {
            try
            {
                var selectVm = CoreObjectPickerHelper.CreateTypePicker(
                    this,
                    viewModel,
                    KnownLibraryItemFormats.ClipTransition,
                    typeof(ClipTransition),
                    LibraryThumbnailCapture.ForEdge(viewModel.ShownElement, viewModel.ShownEdge, viewModel)
                );
                await selectVm.SelectTypeAsync(viewModel.Transition.Value?.GetType());
                object? result = await LibraryItemPickerHelper.ShowAsync(
                    typeEditor,
                    selectVm,
                    KnownLibraryItemFormats.ClipTransition
                );
                switch (result)
                {
                    case Type type:
                        viewModel.ChangeType(type);
                        break;
                    case SingleTypeLibraryItem { InstanceFactory: not null } item:
                        viewModel.ChangeType(item.ImplementationType, item.Id);
                        break;
                }
            }
            catch (Exception ex)
            {
                Notifications.ShowError(Strings.Error, ex.Message);
            }
        });
    }

    private void OnDeleteClick(object? sender, RoutedEventArgs e)
    {
        (DataContext as TransitionTabViewModel)?.ChangeType(null);
    }
}
