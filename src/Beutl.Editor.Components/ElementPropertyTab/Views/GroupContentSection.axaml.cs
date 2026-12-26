using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Services;

namespace Beutl.Editor.Components.ElementPropertyTab.Views;

// The first section of the element panel of a group: what is in it.
internal sealed partial class GroupContentSection : UserControl
{
    // What is in a group of the group starts below the name of that one.
    public static readonly IValueConverter Indent = new FuncValueConverter<int, Thickness>(depth => new Thickness(
        depth * 16,
        0,
        0,
        0
    ));

    public GroupContentSection()
    {
        InitializeComponent();
    }

    private GroupContentViewModel? ViewModel => DataContext as GroupContentViewModel;

    private async void AddClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel)
            return;

        object? picked = await PickerGuard.RunAsync(this, addButton, () =>
            LibraryItemPickerHelper.ShowAsync(
                this,
                viewModel.CreatePicker(CoreObjectPickerHelper.GetRenderServices(this, viewModel)),
                KnownLibraryItemFormats.EngineObject
            )
        );
        switch (picked)
        {
            case Type type:
                await viewModel.AddAsync(type, null);
                break;
            case SingleTypeLibraryItem item:
                await viewModel.AddAsync(item.ImplementationType, item.Id);
                break;
        }
    }

    private void MemberClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: GroupMemberViewModel member })
            ViewModel?.Select(member.Element);
    }

    // The eye is in the row, whose click selects.
    private void VisibilityClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is ToggleButton { DataContext: GroupMemberViewModel member } button)
        {
            ViewModel?.ToggleEnabled(member);
            // The click has turned the button; it shows what the element is.
            button.SetCurrentValue(ToggleButton.IsCheckedProperty, member.IsEnabled.Value);
        }
    }

    private void MoreClick(object? sender, RoutedEventArgs e) => ViewModel?.ShowAll();
}
