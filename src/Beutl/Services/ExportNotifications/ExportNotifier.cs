using System.Collections.Concurrent;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Editor.Components.OutputTab;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Services.ExportNotifications;

// What the system tells of exports that ended. Open is for a click on the notification, and Act for one on its button. Without Open
// a click only brings Beutl to the front.
internal sealed record ExportNotice(string Title, string Body, Action? Open = null)
{
    public string? Button { get; init; }

    public Action? Act { get; init; }

    // Act shows something in Beutl.
    public bool ActsInBeutl { get; init; }

    public Avalonia.Media.IImage? Picture { get; init; }

    // Of one export. name is that of its file.
    public static ExportNotice Of(OutputResult result, string name) => result.End == OutputEnd.Failed
        ? new ExportNotice(ExportStrings.FailedTitle, Join(result.Computer, result.Error ?? ExportStrings.Failed))
        : new ExportNotice(ExportStrings.Notification_Completed, Join(result.Computer, name)).WithFolderOf(result.File);

    public ExportNotice WithFolderOf(string? file) => file is null
        ? this
        : this with { Button = ExportStrings.OpenFolder, Act = () => ExportNotices.OpenContainingFolder(file) };

    public static string Join(string? first, string second) => first is null ? second : first + ExportFormat.Separator + second;
}

// Tells of the end of exports through the notifications of the system while the user is in another app. The app has one of these.
// Used on the UI thread.
internal sealed class ExportNotifier : IDisposable
{
    // The system keeps them for days, and Beutl what they open for as long as it runs. Nobody goes back further than this.
    private const int MaxKept = 20;

    private readonly ILogger _logger = Log.CreateLogger<ExportNotifier>();
    private readonly ISystemNotifier? _system;
    private readonly EditorConfig _config;
    private readonly Func<bool> _isInFront;
    private readonly Action _bringToFront;
    private readonly ConcurrentQueue<string> _order = [];
    private readonly ConcurrentDictionary<string, ExportNotice> _notices = new();

    // system is null where Beutl cannot show any. isInFront tells whether the user is in a window of Beutl.
    public ExportNotifier(ISystemNotifier? system, EditorConfig config, Func<bool> isInFront, Action bringToFront)
    {
        _system = system;
        _config = config;
        _isInFront = isInFront;
        _bringToFront = bringToFront;
        if (_system is not null) _system.Clicked += OnClicked;
    }

    // Whether the system keeps the notifications of Beutl from the user, for the settings.
    public ReactivePropertySlim<bool> IsTurnedOff { get; } = new();

    // An export has started. The system asks for the permission now, as the user is still there to answer.
    public async void Prepare()
    {
        if (_system is null || !_config.NotifiesExportEnd.Value) return;

        try
        {
            await _system.PrepareAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The permission for notifications could not be asked for.");
        }
    }

    public async void Tell(ExportNotice notice)
    {
        if (_system is null || !_config.NotifiesExportEnd.Value || _isInFront()) return;

        string id = Guid.NewGuid().ToString("N");
        try
        {
            _notices[id] = notice;
            _order.Enqueue(id);
            while (_order.Count > MaxKept && _order.TryDequeue(out string? oldest)) _notices.TryRemove(oldest, out _);

            await _system.ShowAsync(new SystemNotification(
                id, notice.Title, notice.Body, notice.Act is null ? null : notice.Button, notice.ActsInBeutl, SavePicture(id, notice.Picture)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The system could not tell of the end of an export.");
        }
    }

    // The user can turn them off and on in the settings of the system at any time.
    public async Task UpdateIsTurnedOffAsync()
    {
        if (_system is null) return;

        try
        {
            IsTurnedOff.Value = await _system.IsTurnedOffAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Whether the notifications are turned off could not be told.");
            IsTurnedOff.Value = false;
        }
    }

    public void OpenSystemSettings()
    {
        try
        {
            _system?.OpenSettings();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The settings of the system could not be opened.");
        }
    }

    // The window that was used last.
    public void BringToFront() => _bringToFront();

    private void OnClicked(SystemNotificationClick click) => Dispatcher.UIThread.Post(() =>
    {
        // One of an earlier start of Beutl has nothing to open any more.
        ExportNotice? notice = _notices.GetValueOrDefault(click.Id);
        Action act = (click.IsButton ? notice?.Act : null) ?? notice?.Open ?? _bringToFront;
        try
        {
            act();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "What a notification stands for could not be shown.");
        }
    });

    // The last ones are kept, as the system can read the file only when it shows the notification.
    private string? SavePicture(string id, Avalonia.Media.IImage? picture)
    {
        if (picture is not Avalonia.Media.Imaging.Bitmap bitmap) return null;

        try
        {
            // Not in the folder for temporary files, which can be one for all users of the computer.
            DirectoryInfo pictures = Directory.CreateDirectory(HomeLayout.GetPath(HomeLayout.ExportNotifications));
            foreach (FileInfo old in pictures.GetFiles("*.png").OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaxKept - 1))
                old.Delete();

            string file = Path.Combine(pictures.FullName, id + ".png");
            bitmap.Save(file, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            return file;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "A notification goes without its picture.");
            return null;
        }
    }

    public void Dispose()
    {
        if (_system is not null) _system.Clicked -= OnClicked;
        IsTurnedOff.Dispose();
    }
}
