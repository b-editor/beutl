using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.AgentTab.ViewModels;

namespace Beutl.Editor.Components.AgentTab.Views;

// The notes that wait to go along with the next message.
internal sealed partial class AgentReviewNotesBar : UserControl
{
    public AgentReviewNotesBar()
    {
        InitializeComponent();
        // Ahead of the text box, which would take Enter for a new line.
        NoteRows.AddHandler(KeyDownEvent, OnEditKeyDown, RoutingStrategies.Tunnel);
        NoteRows.PropertyChanged += (_, e) =>
        {
            // A new note comes into sight.
            if (
                e.Property == ItemsControl.ItemCountProperty
                && e is { OldValue: int previous, NewValue: int count }
                && count > previous
            )
                Dispatcher.UIThread.Post(
                    () => NoteRows.ContainerFromIndex(count - 1)?.BringIntoView(),
                    DispatcherPriority.Loaded
                );
        };
    }

    private static AgentReviewNoteItem? ItemOf(object? sender) =>
        (sender as Control)?.DataContext as AgentReviewNoteItem;

    private async void OnGoToNote(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AgentTabViewModel viewModel && ItemOf(sender) is { } item)
            await viewModel.OpenNoteAsync(item.Note);
    }

    private void OnRemoveNote(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AgentTabViewModel viewModel && ItemOf(sender) is { } item)
            viewModel.RemoveNote(item.Note.Id);
    }

    private void OnEditNote(object? sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is not { } item)
            return;
        item.BeginEdit();
        Dispatcher.UIThread.Post(
            () =>
            {
                var box = NoteRows
                    .GetVisualDescendants()
                    .OfType<TextBox>()
                    .FirstOrDefault(box => ReferenceEquals(box.DataContext, item));
                box?.Focus();
                box?.SelectAll();
            },
            DispatcherPriority.Loaded
        );
    }

    private void OnEditKeyDown(object? sender, KeyEventArgs e)
    {
        if (ItemOf(e.Source) is not { IsEditing: true } item || AgentTabView.IsComposing(e))
            return;
        if (e.Key == Key.Escape)
            item.EndEdit();
        else if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            Keep(item);
        else
            return;
        e.Handled = true;
        this.FindAncestorOfType<AgentTabView>()?.FocusComposer();
    }

    private void OnEditLostFocus(object? sender, RoutedEventArgs e)
    {
        if (ItemOf(sender) is { IsEditing: true } item)
            Keep(item);
    }

    private void Keep(AgentReviewNoteItem item)
    {
        item.EndEdit();
        (DataContext as AgentTabViewModel)?.SetNoteText(item.Note.Id, item.EditedText);
    }
}
