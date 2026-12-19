using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Beutl.Configuration;
using Beutl.Editor.Components.MissingMediaTab.ViewModels;
using Beutl.Language;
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
        if (DataContext is not MissingMediaViewModel vm || sender is not Control { DataContext: MissingMediaRowViewModel row }
            || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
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
        if (DataContext is not MissingMediaViewModel vm || sender is not Control { DataContext: MissingMediaFolderRowViewModel row }
            || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var result = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = MissingMediaStrings.ChooseFolder,
            AllowMultiple = false,
        });
        if (result.FirstOrDefault()?.TryGetLocalPath() is { } path)
            await vm.SetSharedMediaFolderLocationAsync(row.Name, path);
    }

    private async void CloneFolderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MissingMediaViewModel vm || sender is not Control { DataContext: MissingMediaFolderRowViewModel row }
            || row.Remote is not { } remote) return;
        await vm.CloneSharedMediaFolderAsync(row.Name, remote);
    }

    private async void ApplyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MissingMediaViewModel vm) await vm.ApplyAsync();
    }

    private async void RefreshClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MissingMediaViewModel vm) await vm.RefreshAsync();
    }

    private void UseCandidateClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MissingMediaViewModel vm && sender is Control { DataContext: MissingMediaRowViewModel row })
            vm.UseCandidate(row);
    }

    private void UseAllCandidatesClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MissingMediaViewModel vm) vm.UseAllCandidates();
    }

    private void DismissErrorClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MissingMediaViewModel vm) vm.Error.Value = null;
    }
}
