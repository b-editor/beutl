using Beutl.Api.Services.SettingsSync;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

// Exporting what settings sync covers to a file, and importing such a file (#5196), from the section's "…" menu. Both
// work whatever the state of sync.
//
// An import takes two steps: RequestImportAsync reads the file and, unless the file is refused, asks in the section;
// ImportAsync then takes its values. What either did, or why a file was refused, is said in the line under the status.
internal sealed partial class SettingsSyncSectionViewModel
{
    // The file that was read and waits for the confirmation, with its name.
    private (SettingsSyncFileImport Import, string FileName)? _pendingImport;
    private readonly IDisposable _importConfirmationFollowsSync;

    // Whether the menu offers the file actions: wherever there is a service, whatever the state of sync.
    public bool CanUseFiles => _service is not null;

    public ReactivePropertySlim<bool> IsConfirmingImport { get; } = new();

    // Whether the section has details to unfold: while sync is on, and for the import's confirmation, which is shown
    // among them whatever the state of sync.
    public ReadOnlyReactivePropertySlim<bool> HasDetails { get; }

    // What the confirmation says: that the settings here are overwritten, what of the file is and is not taken, and
    // while sync is on, that the other environments get the changes too. It follows sync, which can be turned on and
    // off beside the confirmation.
    public ReactivePropertySlim<string> ImportConfirmation { get; } = new("");

    // What the last export or import did, or why a file was refused. Null until there was one, and while the next one
    // runs or waits for its confirmation.
    public ReactivePropertySlim<string?> FileMessage { get; } = new();

    public ReactivePropertySlim<bool> IsFileMessageCaution { get; } = new();

    // The name an export suggests for its file.
    internal static string ExportFileName(DateTimeOffset now) =>
        $"beutl-settings-{now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.json";

    // Writes what this environment has to the file. The file is opened only once there is something to write, so that
    // an export that fails leaves no empty file behind.
    public Task ExportAsync(Func<Task<Stream>> openWrite, string fileName) =>
        RunFileActionAsync(async service =>
        {
            try
            {
                SettingsSyncFileExport export = await service.ExportAsync();
                await using (Stream stream = await openWrite())
                {
                    await stream.WriteAsync(export.Content);
                    // A file that was there before may have been longer than this one.
                    if (stream.CanSeek)
                        stream.SetLength(stream.Position);
                }

                if (export.LeftOut.Count == 0)
                {
                    ShowFileMessage(string.Format(SettingsStrings.SettingsSync_Export_Done, fileName), caution: false);
                }
                else
                {
                    ShowFileMessage(
                        string.Format(SettingsStrings.SettingsSync_Export_Partial, fileName, Names(export.LeftOut)),
                        caution: true
                    );
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not export the settings to a file.");
                ShowFileMessage(string.Format(SettingsStrings.SettingsSync_Export_Failed, fileName), caution: true);
            }
        });

    // Reads the file and asks before anything changes. A file that is refused is answered at once and asks nothing:
    // everything that can refuse it is decided here.
    public Task RequestImportAsync(Func<Task<Stream>> openRead, string fileName) =>
        RunFileActionAsync(async service =>
        {
            try
            {
                SettingsSyncFileImport import;
                await using (Stream stream = await openRead())
                {
                    import = await service.ReadImportAsync(stream);
                }

                _pendingImport = (import, fileName);
                RefreshImportConfirmation();
                IsConfirmingImport.Value = true;
            }
            catch (SettingsSyncFileException ex)
            {
                _logger.LogWarning(ex, "A settings file was refused.");
                ShowFileMessage(DescribeRefusal(ex.Error, fileName), caution: true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read a settings file.");
                ShowFileMessage(string.Format(SettingsStrings.SettingsSync_Import_Unreadable, fileName), caution: true);
            }
        });

    public void CancelImport()
    {
        _pendingImport = null;
        IsConfirmingImport.Value = false;
    }

    // Takes the values of the file that was confirmed.
    public async Task ImportAsync()
    {
        if (_pendingImport is not { } pending || IsBusy.Value)
            return;

        (SettingsSyncFileImport import, string fileName) = pending;
        await RunFileActionAsync(
            async service =>
            {
                try
                {
                    SettingsSyncFileImportResult result = await service.ImportAsync(import);
                    bool partial = result.Failed.Count > 0;
                    string message = partial
                        ? string.Format(SettingsStrings.SettingsSync_Import_Partial, fileName, Names(result.Failed))
                        : string.Format(SettingsStrings.SettingsSync_Import_Done, fileName);
                    // The app keeps the language it started in. Nothing to restart for when the file's is that one.
                    if (result.UICulture is { } culture && !culture.Equals(CultureInfo.CurrentUICulture))
                        message += Environment.NewLine + SettingsStrings.SettingsSync_Import_LanguageChanged;

                    ShowFileMessage(message, caution: partial);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not import the settings from a file.");
                    ShowFileMessage(string.Format(SettingsStrings.SettingsSync_Import_Failed, fileName), caution: true);
                }
            },
            keepConfirmation: true
        );
        CancelImport();
    }

    // Says the confirmation of the file that waits again, as sync is now.
    private void RefreshImportConfirmation()
    {
        if (_pendingImport is { } pending)
            ImportConfirmation.Value = DescribeImport(pending.Import, pending.FileName, IsOn.Value);
    }

    // What the confirmation says of a file: one line that the settings here are overwritten, one for each thing the
    // file's origin decides, and one while sync is on. An import is recorded as an edit is, so what it changes in a
    // category that syncs goes to the other environments.
    internal static string DescribeImport(SettingsSyncFileImport import, string fileName, bool syncOn)
    {
        List<string> lines =
        [
            string.Format(SettingsStrings.SettingsSync_Import_Confirm, fileName),
            import.Context.IsSameEnvironment
                ? SettingsStrings.SettingsSync_Import_SameEnvironment
                : SettingsStrings.SettingsSync_Import_OtherEnvironment,
        ];
        if (!import.Context.IsSameOs && import.Documents.Contains(SettingsSyncKeymapDocument.DocumentName))
            lines.Add(
                string.Format(
                    SettingsStrings.SettingsSync_Import_OtherOs,
                    SettingsSyncEnvironmentIdentity.OsDisplayName(import.Header.Os)
                )
            );

        if (syncOn)
            lines.Add(SettingsStrings.SettingsSync_Import_SyncOn);

        return string.Join(Environment.NewLine, lines);
    }

    internal static string DescribeRefusal(SettingsSyncFileError error, string fileName) =>
        string.Format(
            error switch
            {
                SettingsSyncFileError.NewerFormat => SettingsStrings.SettingsSync_Import_NewerFormat,
                SettingsSyncFileError.Malformed => SettingsStrings.SettingsSync_Import_Malformed,
                SettingsSyncFileError.TooLarge => SettingsStrings.SettingsSync_Import_TooLarge,
                _ => SettingsStrings.SettingsSync_Import_NotSettingsFile,
            },
            fileName
        );

    private static string Names(IReadOnlyList<string> documents) => string.Join(", ", documents.Select(CategoryName));

    private void ShowFileMessage(string text, bool caution)
    {
        IsFileMessageCaution.Value = caution;
        FileMessage.Value = text;
    }

    // Runs one file action while the section's controls wait. Each action answers for itself in the file line, so
    // nothing of it reaches the status line. A confirmation that is open is closed, unless the action is its own.
    private async Task RunFileActionAsync(Func<SettingsSyncService, Task> action, bool keepConfirmation = false)
    {
        if (_service is not { } service || IsBusy.Value || _disposed)
            return;

        if (!keepConfirmation)
            CancelImport();

        FileMessage.Value = null;
        IsBusy.Value = true;
        try
        {
            await action(service);
        }
        finally
        {
            IsBusy.Value = false;
        }
    }
}
