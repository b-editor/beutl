using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Beutl.Controls;
using Beutl.Editor.Components.AgentTab.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.AgentTab.Views;

// Edits the project's instructions for agents. It ends with Secondary when the agent is to draft them.
internal sealed partial class AgentInstructionsDialog : LargeContentDialog
{
    public AgentInstructionsDialog()
    {
        InitializeComponent();
    }

    private AgentInstructionsViewModel? ViewModel => DataContext as AgentInstructionsViewModel;

    protected override void OnOpened()
    {
        base.OnOpened();
        Dispatcher.UIThread.Post(() => Editor.Focus());
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // What was written goes only with Cancel, and not with a key that also ends a composition.
        if (e.Key == Key.Escape && ViewModel is { IsChanged: true })
            e.Handled = true;
        base.OnKeyDown(e);
    }

    protected override async void OnPrimaryButtonClick(FAContentDialogButtonClickEventArgs args)
    {
        base.OnPrimaryButtonClick(args);
        var deferral = args.GetDeferral();
        // What is typed meanwhile would be lost.
        Editor.IsReadOnly = true;
        try
        {
            args.Cancel = ViewModel is not { CanSave: true } viewModel || !await viewModel.SaveAsync();
        }
        finally
        {
            Editor.IsReadOnly = false;
            deferral.Complete();
        }
    }

    private void OnDraft(object? sender, RoutedEventArgs e) => Hide(FAContentDialogResult.Secondary);
}
