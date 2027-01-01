using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

/// <summary>
/// How much space the cloud files that were dragged to other applications take, and a way to delete them. They are on this PC, so the
/// page of another environment, which has no notifications, shows none.
/// </summary>
public sealed class GivenCloudFilesViewModel(INotificationService? notifications) : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<GivenCloudFilesViewModel>();
    private readonly CancellationTokenSource _lifetime = new();
    private (int Count, long Bytes) _measured;

    /// <summary>Whether there are any. Without one the page says nothing of them.</summary>
    public ReactivePropertySlim<bool> IsVisible { get; } = new();

    public ReactivePropertySlim<string> Size { get; } = new(string.Empty);

    /// <summary>Whether their number is known, which the question before deleting them tells.</summary>
    public ReactivePropertySlim<bool> CanDelete { get; } = new();

    public string DeletionMessage
        => string.Format(SettingsStrings.GivenCloudFiles_DeleteMessage, _measured.Count, MediaFileInfo.FormatFileSize(_measured.Bytes));

    // The folder can hold many files and be on a slow disk.
    public async Task RefreshAsync()
    {
        if (notifications is null || _lifetime.IsCancellationRequested) return;

        CancellationToken cancellation = _lifetime.Token;
        try
        {
            CanDelete.Value = false;
            if (await Task.Run(GivenCloudFiles.Any, cancellation))
            {
                Size.Value = Strings.VersionControl_CombineHistoryCalculating;
                IsVisible.Value = true;
            }

            _measured = await Task.Run(() => GivenCloudFiles.Measure(cancellation), cancellation);
            Size.Value = MediaFileInfo.FormatFileSize(_measured.Bytes);
            IsVisible.Value = CanDelete.Value = _measured.Count > 0;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Could not measure the cloud files given to other applications.");
            IsVisible.Value = false;
        }
    }

    public async Task DeleteAsync()
    {
        CanDelete.Value = false;
        try
        {
            await Task.Run(GivenCloudFiles.Delete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Could not delete the cloud files given to other applications.");
        }

        await RefreshAsync();
        if (IsVisible.Value)
        {
            notifications!.ShowWarning(
                SettingsStrings.GivenCloudFiles, string.Format(SettingsStrings.GivenCloudFiles_NotDeleted, _measured.Count));
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
