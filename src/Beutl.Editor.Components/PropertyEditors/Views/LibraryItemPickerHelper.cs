using Avalonia.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Services;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public static class LibraryItemPickerHelper
{
    // The confirmed item as what it adds: an object to refer to, the type for a type-based item, or the
    // configured library item itself for one that creates a configured instance.
    public static async Task<object?> ShowAsync(
        Control host,
        SelectLibraryItemDialogViewModel selectVm,
        string multipleTypeFormat
    )
    {
        PinnableLibraryItem? item = await ShowItemAsync(host, selectVm);
        selectVm.ReleaseThumbnails();
        return item?.UserData switch
        {
            TargetObjectInfo target => target.Object,
            SingleTypeLibraryItem single when single.IsConfigured => single,
            SingleTypeLibraryItem single => single.ImplementationType,
            MultipleTypeLibraryItem multi => multi.Types.GetValueOrDefault(multipleTypeFormat),
            _ => null,
        };
    }

    // Shows the same picker for a picker of its own, returning the item it confirmed.
    internal static Task<PinnableLibraryItem?> ShowItemAsync(Control host, ILibraryItemPickerViewModel selectVm)
    {
        var dialog = new LibraryItemPickerFlyout(selectVm);
        PickerGuard.Show(host, dialog);
        var tcs = new TaskCompletionSource<PinnableLibraryItem?>();
        dialog.Dismissed += (_, _) =>
        {
            tcs.TrySetResult(null);
        };
        dialog.Confirmed += (_, _) =>
        {
            tcs.TrySetResult(selectVm.SelectedItem.Value);
        };

        return tcs.Task;
    }
}
