using Avalonia.Controls;
using Beutl.Controls;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Services;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// Lets the user pick what an editor of a list of objects, such as effects, adds to it.
internal static class ObjectListPicker
{
    public static async Task AddAsync(Control control, Control? button, IObjectListEditorViewModel viewModel)
    {
        object? picked = await PickAsync(control, button, viewModel);
        if (viewModel.IsDisposed)
            return;

        try
        {
            switch (picked)
            {
                case Type type:
                    viewModel.AddItem(type, null);
                    break;
                case SingleTypeLibraryItem item:
                    viewModel.AddItem(item.ImplementationType, item.Id);
                    break;
                case CoreObject target:
                    viewModel.AddTarget(target);
                    break;
            }
        }
        catch (Exception ex)
        {
            ControlNotifications.FromDataContextOrDefault(control).ShowError(Strings.Error, ex.Message);
        }
    }

    // The type, library item or object that the user picked, or null for none.
    public static Task<object?> PickAsync(Control control, Control? button, IObjectListEditorViewModel viewModel) =>
        PickerGuard.RunAsync(control, button, () =>
            CoreObjectPickerHelper.ShowTypeOrReferenceAsync(
                control,
                viewModel,
                viewModel.LibraryFormat,
                viewModel.ItemType,
                viewModel.ShowsThumbnails,
                viewModel.FindTargets
            )
        );
}
