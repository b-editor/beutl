using System.Text.Json.Nodes;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.OutputTab.ViewModels;

public class OutputTabViewModel : IToolContext
{
    private readonly OutputService _outputService;
    private readonly INotificationService _notifications;
    private readonly ILogger _logger = Log.CreateLogger<OutputTabViewModel>();
    private readonly IDisposable _checksSaving;

    public OutputTabViewModel(IEditorContext editorContext)
    {
        _logger.LogInformation("Initializing OutputTabViewModel.");
        _notifications = editorContext.GetRequiredService<INotificationService>();
        Scene = editorContext.GetRequiredService<Scene>();
        Presets = editorContext.GetRequiredService<IOutputPresetStore>();
        _outputService = new OutputService(editorContext);
        CanRemove = SelectedItem
            .Select(x => x?.IsRunning.Inverse() ?? Observable.ReturnThenNever(false))
            .Switch()
            .ToReadOnlyReactivePropertySlim();
        ReadFromJson(null);
        // The checks are saved with the profiles, so the next run needs only the export button.
        _checksSaving = _outputService.ChecksChanged.Subscribe(_ => Save());
        CanExportChecked = CheckedCount.Select(count => count > 0).ToReadOnlyReactivePropertySlim();
        ExportCheckedTip = CheckedCount
            .Select(count => string.Format(CultureInfo.CurrentCulture, Strings.Output_ExportCheckedProfilesTip, count))
            .ToReadOnlyReactivePropertySlim();
        IsExportingChecked = CheckedRun.Select(run => run != null).ToReadOnlyReactivePropertySlim();
        CanStopExportingAfterCurrent = CheckedRun
            .Select(run => run?.IsStopRequested.Select(stopping => !stopping) ?? Observable.Return(false))
            .Switch()
            .ToReadOnlyReactivePropertySlim();
        ExportingStatus = CheckedRun
            .Select(run => run == null ? Observable.Return<string?>(null) : FollowStatus(run))
            .Switch()
            .ToReadOnlyReactivePropertySlim();
        ExportingProgress = CheckedRun
            .Select(run => run == null ? Observable.Return<string?>(null) : FollowProgress(run))
            .Switch()
            .ToReadOnlyReactivePropertySlim();
        StopExportingTip = ExportingStatus
            .Select(status =>
                status == null ? Strings.Output_StopExporting : $"{Strings.Output_StopExporting}\n{status}"
            )
            .ToReadOnlyReactivePropertySlim();
        _logger.LogInformation("OutputTabViewModel initialized.");
    }

    // "2/3": the number of the profile exporting now and how many the run has. Null while none is exporting, as the
    // status is.
    private static IObservable<string?> FollowProgress(OutputBatchRun run)
    {
        return run.CurrentNumber.Select(number =>
            number == 0 ? null : string.Create(CultureInfo.InvariantCulture, $"{number}/{run.Count}")
        );
    }

    // "Exporting 2 of 3: <profile>", following a rename of the profile too.
    private static IObservable<string?> FollowStatus(OutputBatchRun run)
    {
        return run.CurrentNumber.CombineLatest(
            run.CurrentProfile.Select(profile => profile?.Context.Name ?? Observable.Return("")).Switch(),
            (number, name) =>
                number == 0
                    ? null
                    : string.Format(
                        CultureInfo.CurrentCulture,
                        Strings.Output_ExportingProfile,
                        number,
                        run.Count,
                        name
                    )
        );
    }

    public Scene Scene { get; }

    internal IOutputPresetStore Presets { get; }

    public ToolTabExtension Extension => OutputTabExtension.Instance;

    public IReactiveProperty<bool> IsSelected { get; } = new ReactiveProperty<bool>();

    public IReadOnlyReactiveProperty<string> Header { get; } = new ReactivePropertySlim<string>(Strings.Output);

    public ICoreList<OutputProfileItem> Items => _outputService.Items;

    public ICoreList<OutputPresetItem> PresetItems => Presets.Items;

    public IReactiveProperty<OutputProfileItem?> SelectedItem => _outputService.SelectedItem;

    public ReadOnlyReactivePropertySlim<bool> CanRemove { get; }

    internal IReadOnlyReactiveProperty<int> CheckedCount => _outputService.CheckedCount;

    // The run of the checked profiles that is going on, or null.
    internal IReadOnlyReactiveProperty<OutputBatchRun?> CheckedRun => _outputService.CheckedRun;

    internal ReadOnlyReactivePropertySlim<bool> CanExportChecked { get; }

    internal ReadOnlyReactivePropertySlim<string?> ExportCheckedTip { get; }

    internal ReadOnlyReactivePropertySlim<bool> IsExportingChecked { get; }

    internal ReadOnlyReactivePropertySlim<bool> CanStopExportingAfterCurrent { get; }

    // What the run is exporting, while one is going.
    internal ReadOnlyReactivePropertySlim<string?> ExportingStatus { get; }

    // The text of the Stop button, while a profile is exporting.
    internal ReadOnlyReactivePropertySlim<string?> ExportingProgress { get; }

    // The name of the Stop command, and under it the status while there is one.
    internal ReadOnlyReactivePropertySlim<string?> StopExportingTip { get; }

    // Exports the checked profiles one after another, in the order the profile picker lists them.
    internal OutputBatchRun? ExportCheckedProfiles()
    {
        _logger.LogInformation("Exporting the checked output profiles.");
        return _outputService.StartCheckedRun();
    }

    // Cancels the profile exporting now and ends the run.
    internal void StopExportingChecked()
    {
        _logger.LogInformation("Stopping the export of the checked output profiles.");
        CheckedRun.Value?.StopNow();
    }

    // Ends the run once the profile exporting now has finished.
    internal void StopExportingCheckedAfterCurrent()
    {
        _logger.LogInformation("Stopping the export of the checked output profiles after the current one.");
        CheckedRun.Value?.StopAfterCurrent();
    }

    public void AddItem(OutputExtension extension)
    {
        try
        {
            _logger.LogInformation("Adding item with extension: {ExtensionName}", extension.Name);
            string path = Scene.Uri!.LocalPath;
            _outputService.AddItem(path, extension);
            _logger.LogInformation("Item added successfully.");
        }
        catch (Exception e)
        {
            _logger.LogError(e, "An exception occurred while adding an item.");
            if (e is not OperationCanceledException)
                _notifications.ShowError(Strings.Error, e.Message);
        }
    }

    public void RemoveItem(OutputProfileItem item)
    {
        _logger.LogInformation("Removing item: {ItemName}", item.Context.Name.Value);
        int index = Items.IndexOf(item);
        if (index < 0)
        {
            _logger.LogWarning("The output profile is not part of this tab.");
            return;
        }

        if (!item.TryClaimDisposalIfIdle())
        {
            _logger.LogWarning(
                "Cannot remove an output profile while it is encoding: {ItemName}",
                item.Context.Name.Value
            );
            _notifications.ShowWarning(Strings.Output, Strings.Output_ProfileRunning);
            return;
        }

        try
        {
            try
            {
                Items.RemoveAt(index);
            }
            finally
            {
                // CoreList updates its backing collection before notifying observers. Repair the
                // selection even when one of those observers throws after the removal committed.
                RestoreSelectionAfterRemoval(index);
            }
        }
        finally
        {
            try
            {
                item.CompleteClaimedDisposal();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The removed output profile failed during disposal.");
                _notifications.ShowError(Strings.Output, ex.Message);
            }
        }

        _logger.LogInformation("Item removed successfully.");
    }

    // The item that moved into the removed one's place, else the new last item, else none.
    private void RestoreSelectionAfterRemoval(int index)
    {
        if (Items.Count > 0)
        {
            if (index < Items.Count)
            {
                SelectedItem.Value = Items[index];
            }
            else if (index == Items.Count)
            {
                SelectedItem.Value = Items[^1];
            }
        }
        else
        {
            SelectedItem.Value = null;
        }
    }

    public void Save()
    {
        _logger.LogInformation("Saving items.");
        _outputService.SaveItems();
        _logger.LogInformation("Items saved successfully.");
    }

    public void Dispose()
    {
        // Dropped first, so that nothing the service does while it disposes can save over the profiles.
        _checksSaving.Dispose();
        CanExportChecked.Dispose();
        ExportCheckedTip.Dispose();
        IsExportingChecked.Dispose();
        CanStopExportingAfterCurrent.Dispose();
        StopExportingTip.Dispose();
        ExportingStatus.Dispose();
        ExportingProgress.Dispose();
        _outputService.Dispose();
    }

    public void WriteToJson(JsonObject json)
    {
        _logger.LogInformation("Writing items to JSON.");
        _outputService.SaveItems();
        _logger.LogInformation("Items written to JSON successfully.");
    }

    public void ReadFromJson(JsonObject? json)
    {
        try
        {
            _logger.LogInformation("Reading items from JSON.");
            _outputService.RestoreItems();
            CreateDefaultProfile();
            SelectedItem.Value = Items.FirstOrDefault();
            _logger.LogInformation("Items read from JSON successfully.");
        }
        catch (Exception e)
        {
            _logger.LogError(e, "An exception occurred while reading items from JSON.");
        }
    }

    // Exposes the editor session's output extensions (filtered for the scene type) so views and
    // dialogs that hold this tab VM can reach them.
    public OutputExtension[] GetExtensions(Type type)
    {
        return _outputService.GetExtensions(type);
    }

    private void CreateDefaultProfile()
    {
        if (Items.Count != 0)
            return;

        _logger.LogInformation("Creating default profile.");
        var ext = _outputService.GetExtensions(Scene.GetType());
        if (ext.Length == 1)
        {
            AddItem(ext[0]);
            _logger.LogInformation("Default profile created with extension: {ExtensionName}", ext[0].Name);
        }
    }

    public object? GetService(Type serviceType)
    {
        return null;
    }
}
