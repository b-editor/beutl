using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Logging;
using Beutl.ViewModels.Dialogs;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;

namespace Beutl.Views.Dialogs;

public sealed partial class CreateNewProject : LargeContentDialog
{
    private static readonly ILogger s_logger = Log.CreateLogger<CreateNewProject>();

    public CreateNewProject()
    {
        InitializeComponent();
    }

    /// <summary>Gets the header of the item that shows a template's file in the file manager.</summary>
    public static string RevealHeader => FileManagerLauncher.MenuHeader;

    private CreateNewProjectViewModel? ViewModel => DataContext as CreateNewProjectViewModel;

    protected override void OnOpened()
    {
        base.OnOpened();
        // The name is what a new project needs most, so typing replaces it straight away.
        Fields.FocusName();
    }

    protected override void OnClosed(FAContentDialogClosedEventArgs args)
    {
        base.OnClosed(args);
        // Whichever way the dialog closes, a template deleted in it is gone.
        ViewModel?.FinishTemplateDeletion();
    }

    protected override void OnPrimaryButtonClick(FAContentDialogButtonClickEventArgs args)
    {
        base.OnPrimaryButtonClick(args);
        if (ViewModel?.TryCreate() != true)
            args.Cancel = true;
    }

    // Enter in the search box keeps the dialog open rather than creating the project.
    private void SearchBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            e.Handled = true;
    }

    // A double click on a template creates the project from it, as selecting it and pressing Create does.
    private void Template_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is not { } viewModel
            || e.Source is not ILogical source
            || source.GetSelfAndLogicalAncestors().OfType<Button>().Any()
            || source.GetSelfAndLogicalAncestors().OfType<ListBoxItem>().FirstOrDefault()?.DataContext
                is not ProjectTemplateItem template)
        {
            return;
        }

        viewModel.SelectTemplate(template);
        if (viewModel.TryCreate())
        {
            e.Handled = true;
            Hide(FAContentDialogResult.Primary);
        }
    }

    private void RenameTemplate_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { TemplateLibrary: not null } viewModel
            || (sender as Control)?.DataContext is not ProjectTemplateItem template
            || FindCard(template) is not { } anchor)
        {
            return;
        }

        var flyout = new RenameFlyout { Text = template.Name };
        flyout.Confirmed += (_, name) => viewModel.RenameUserTemplate(template, name);
        flyout.ShowAt(anchor);
    }

    private void DeleteTemplate_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel && (sender as Control)?.DataContext is ProjectTemplateItem template)
            viewModel.DeleteUserTemplate(template);
    }

    private void UndoTemplateDeletion_Click(object? sender, RoutedEventArgs e)
    {
        ViewModel?.UndoTemplateDeletion();
    }

    private async void RevealTemplate_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel
            && (sender as Control)?.DataContext is ProjectTemplateItem { PackagePath: { } path })
        {
            await FileManagerLauncher.RevealAsync(
                viewModel.Notifications, path, isDirectory: false, FileManagerLauncher.LaunchAsync, s_logger);
        }
    }

    private Control? FindCard(ProjectTemplateItem template)
        => UserTemplates.ContainerFromItem(template);
}
