using Beutl.AgentHost;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels;

// The editor's copy of its scene against what other writers saved of the scene's files meanwhile, such as an agent's own
// tools, git or a sync tool. A copy without unsaved edits reads the files again; one with them leaves the choice to the user,
// and no save writes over such files until they make it.
public sealed partial class EditViewModel
{
    // Set while Overwrite saves: the files are replaced though another writer changed them.
    private bool _overwritesChangesOnDisk;

    // The change is on screen; it is not reported again until the user answers or closes the notice.
    private bool _reportsChangeOnDisk;

    // When the project is shown again.
    internal void CheckFilesOnDisk()
    {
        if (_disposed || !SceneDiskChanges.HasChanged(Scene))
            return;

        // Files that another writer has yet to finish can fail to read, and a change to a locked element waits for the user,
        // who can read them again.
        if (HasUnsavedSceneChanges || TryReadAgainFromDisk(byUser: false) is not { } changes)
        {
            ReportChangeOnDisk();
            return;
        }

        if (changes > 0)
        {
            this.GetRequiredService<INotificationService>()
                .ShowInformation(
                    Strings.ChangedOnDisk,
                    string.Format(Strings.SceneReadAgainFromDiskFormat, Scene.Name.Value)
                );
        }
    }

    // Before a save writes paths. False when another writer changed one of them, which the user is asked about.
    private bool MaySaveOver(IEnumerable<string> paths)
    {
        if (_overwritesChangesOnDisk || !SceneDiskChanges.HasChanged(Scene, paths))
            return true;

        ReportChangeOnDisk();
        return false;
    }

    private void ReportChangeOnDisk()
    {
        if (_reportsChangeOnDisk)
            return;

        _reportsChangeOnDisk = true;
        this.GetRequiredService<INotificationService>()
            .ShowWarning(
                Strings.ChangedOnDisk,
                string.Format(Strings.SceneChangedOnDiskFormat, Scene.Name.Value),
                onClose: () => _reportsChangeOnDisk = false,
                actions: [new NotificationAction(Strings.ReadAgainFromDisk, () =>
                    {
                        if (TryReadAgainFromDisk(byUser: true) is null)
                        {
                            this.GetRequiredService<INotificationService>()
                                .ShowError(Strings.ChangedOnDisk, MessageStrings.OperationFailed);
                        }
                    }), new NotificationAction(Strings.OverwriteOnDisk, () => _ = OverwriteOnDiskAsync())]
            );
    }

    // Reads the scene's files into this copy as one edit, which undo takes back with any unsaved edits it replaced, as
    // reload_from_disk does; the binding records what it read. Only the user's own read changes locked elements. Returns how
    // many changes it made.
    internal int ReadAgainFromDisk(bool byUser)
    {
        _reportsChangeOnDisk = false;
        if (_disposed || Scene.Uri is not { IsFile: true } file)
            return 0;

        IEditingSession session = LiveEditingSession.Create(
            new EditViewModelLiveBinding(this),
            this.GetRequiredService<Media.FontManager>()
        );
        return SceneReload.FromDisk(session, file, honorLocks: !byUser).Plan.ChangeCount;
    }

    // Null when the files could not be read.
    private int? TryReadAgainFromDisk(bool byUser)
    {
        try
        {
            return ReadAgainFromDisk(byUser);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read scene ({SceneId}) again from disk.", Scene.Id.Value);
            return null;
        }
    }

    private async Task OverwriteOnDiskAsync()
    {
        _reportsChangeOnDisk = false;
        _overwritesChangesOnDisk = true;
        // Every element, as the first save writes them: another writer may have changed one this copy has not edited.
        _unsavedElements.AddAll();
        try
        {
            await SaveAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Could not save scene ({SceneId}) over the files another writer changed.",
                Scene.Id.Value
            );
            this.GetRequiredService<INotificationService>()
                .ShowError(Scene.Name.Value, MessageStrings.FileSaveException);
        }
        finally
        {
            _overwritesChangesOnDisk = false;
        }
    }
}
