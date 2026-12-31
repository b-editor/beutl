using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Editor.Components.TimelineTab.ViewModels;

namespace Beutl.Editor.Components.TimelineTab.Views;

// Floats over the bottom of the timeline with what it says of something it does with several elements (TimelineNotice).
internal sealed partial class TimelineNoticeCard : UserControl
{
    public TimelineNoticeCard()
    {
        InitializeComponent();
    }

    private void ActionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TimelineNoticeAction action }) action.Run();
    }

    private void ChoiceChanged(object? sender, SelectionChangedEventArgs e)
    {
        // Not while the switch takes over the words and the choice of another notice.
        if (DataContext is TimelineTabViewModel { Notice.Value.Choice: { } shown } && ReferenceEquals(choice.ItemsSource, shown.Words)
            && choice.SelectedIndex is >= 0 and var index && index != shown.Selected)
        {
            shown.Choose(index);
        }
    }

    private void CloseClick(object? sender, RoutedEventArgs e) => (DataContext as TimelineTabViewModel)?.ShowNotice(null);
}
