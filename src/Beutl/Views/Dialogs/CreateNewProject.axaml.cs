using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Logging;
using Beutl.ViewModels.Dialogs;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;

namespace Beutl.Views.Dialogs;

public sealed partial class CreateNewProject : LargeContentDialog
{
    private static readonly ILogger s_logger = Log.CreateLogger<CreateNewProject>();
    private readonly CompositeDisposable _bindings = [];

    public CreateNewProject()
    {
        InitializeComponent();
    }

    /// <summary>Gets the header of the item that shows a template's file in the file manager.</summary>
    public static string RevealHeader => FileManagerLauncher.MenuHeader;

    private CreateNewProjectViewModel? ViewModel => DataContext as CreateNewProjectViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _bindings.Clear();
        if (ViewModel is { } viewModel)
        {
            // The generic editor's values take no XAML binding, so they are bound here.
            SizeEditor.Bind(Vector2Editor<int>.FirstValueProperty, viewModel.Width.ToPropertyBinding(BindingMode.TwoWay))
                .DisposeWith(_bindings);
            SizeEditor.Bind(Vector2Editor<int>.SecondValueProperty, viewModel.Height.ToPropertyBinding(BindingMode.TwoWay))
                .DisposeWith(_bindings);
            viewModel.ProposedNameReplaced += OnProposedNameReplaced;
            _bindings.Add(Disposable.Create(() => viewModel.ProposedNameReplaced -= OnProposedNameReplaced));
        }
    }

    // The free name comes once the disk has answered, which can be after the name was selected on opening. A name
    // selected as a whole stays selected as a whole, so typing still replaces it, and the focus stays where it is.
    private void OnProposedNameReplaced(string replaced)
    {
        // The box holds the longer new name by now, with the selection it had.
        if (Math.Min(NameBox.SelectionStart, NameBox.SelectionEnd) == 0
            && Math.Max(NameBox.SelectionStart, NameBox.SelectionEnd) == replaced.Length)
        {
            NameBox.SelectAll();
        }
    }

    protected override void OnOpened()
    {
        base.OnOpened();
        // The name is what a new project needs most, so typing replaces it straight away.
        Dispatcher.UIThread.Post(() =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        });
    }

    protected override void OnClosed(FAContentDialogClosedEventArgs args)
    {
        base.OnClosed(args);
        _bindings.Clear();
        // Whichever way the dialog closes, a template deleted in it is gone.
        ViewModel?.FinishTemplateDeletion();
    }

    protected override void OnPrimaryButtonClick(FAContentDialogButtonClickEventArgs args)
    {
        base.OnPrimaryButtonClick(args);
        // Enter reaches here with the button disabled too.
        if (ViewModel is not { CanCreate.Value: true } viewModel)
        {
            args.Cancel = true;
            return;
        }

        viewModel.Create.Execute();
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
        if (viewModel.CanCreate.Value)
        {
            e.Handled = true;
            viewModel.Create.Execute();
            Hide(FAContentDialogResult.Primary);
        }
    }

    private void SwapSize_Click(object? sender, RoutedEventArgs e)
    {
        ViewModel?.SwapSize();
    }

    private async void PickLocation(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel
            && await LocationPicker.PickFolderAsync(this) is { } localPath)
        {
            viewModel.Location.Value = localPath;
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
