using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.MissingMediaTab.ViewModels;
using Beutl.Language;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.MissingMediaTab.Views;

public partial class MissingMediaView : UserControl
{
    public MissingMediaView()
    {
        InitializeComponent();
    }

    private async void ReplaceClick(object? sender, RoutedEventArgs e)
    {
        if (
            DataContext is not MissingMediaViewModel vm
            || sender is not Control { DataContext: MissingMediaRowViewModel row }
            || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage
        )
            return;
        var options = new FilePickerOpenOptions { Title = MissingMediaStrings.Replace, AllowMultiple = false };
        string? directory = vm.GetRequiredService<GlobalConfiguration>().EditorConfig.LastMediaDirectory.Value;
        if (directory != null && Directory.Exists(directory))
            options.SuggestedStartLocation = await storage.TryGetFolderFromPathAsync(directory);
        var result = await storage.OpenFilePickerAsync(options);
        if (result.FirstOrDefault()?.TryGetLocalPath() is { } path)
            await vm.SetReplacementAsync(row, path);
    }

    private async void ChooseFolderClick(object? sender, RoutedEventArgs e)
    {
        if (
            DataContext is not MissingMediaViewModel vm
            || sender is not Control { DataContext: MissingMediaFolderRowViewModel row }
            || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage
        )
            return;
        var result = await storage.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = MissingMediaStrings.ChooseFolder, AllowMultiple = false }
        );
        if (result.FirstOrDefault()?.TryGetLocalPath() is { } path)
            await vm.SetSharedMediaFolderLocationAsync(row.Name, path);
    }

    private void CloneFolderFlyout_Opening(object? sender, EventArgs e)
    {
        if (
            sender is not FAMenuFlyout { Target.DataContext: MissingMediaFolderRowViewModel row } menu
            || DataContext is not MissingMediaViewModel vm
            || row.Remote is not { } remote
        )
        {
            return;
        }

        SharedMediaDownloadMenu.Fill(
            menu,
            vm.GetDownloadDestinations(row.Name),
            destination => _ = vm.CloneSharedMediaFolderAsync(row.Name, remote, destination),
            () => _ = ChooseCloneDestinationAsync(vm, row, remote)
        );
    }

    private async Task ChooseCloneDestinationAsync(
        MissingMediaViewModel vm,
        MissingMediaFolderRowViewModel row,
        string remote
    )
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            return;

        IStorageFolder? start = null;
        string defaultRoot = vm.DownloadDefaultRoot;
        if (Directory.Exists(defaultRoot))
        {
            try
            {
                start = await storage.TryGetFolderFromPathAsync(defaultRoot);
            }
            catch (Exception ex)
            {
                if (!vm.IsDisposed)
                    vm.Error.Value = ex.Message;
                return;
            }
        }

        IReadOnlyList<IStorageFolder> folders;
        try
        {
            folders = await storage.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = string.Format(Strings.SharedMediaFolder_ChooseDownloadParent, row.Name),
                    AllowMultiple = false,
                    SuggestedStartLocation = start,
                }
            );
        }
        catch (Exception ex)
        {
            if (!vm.IsDisposed)
                vm.Error.Value = ex.Message;
            return;
        }

        if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } picked)
            return;

        string destination;
        try
        {
            destination = await vm.ResolvePickedDestinationAsync(row.Name, remote, picked);
        }
        catch (Exception ex)
        {
            if (!vm.IsDisposed)
                vm.Error.Value = ex.Message;
            return;
        }

        await vm.CloneSharedMediaFolderAsync(row.Name, remote, destination);
    }

    private async void ApplyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MissingMediaViewModel vm)
            await vm.ApplyAsync();
    }

    private async void RefreshClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MissingMediaViewModel vm)
            await vm.RefreshAsync();
    }

    private void UseCandidateClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MissingMediaViewModel vm && sender is Control { DataContext: MissingMediaRowViewModel row })
            vm.UseCandidate(row);
    }

    private void UseAllCandidatesClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MissingMediaViewModel vm)
            vm.UseAllCandidates();
    }

    private void DismissErrorClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MissingMediaViewModel vm)
            vm.Error.Value = null;
    }
}
