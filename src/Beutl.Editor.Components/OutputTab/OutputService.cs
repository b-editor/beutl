using System.Text.Json.Nodes;
using Beutl.Api.Services;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.OutputTab;

public sealed class OutputService : IDisposable
{
    private readonly IEditorContext _editorContext;
    // The editor lets go of it when it closes, and what an export came to is saved after that too.
    private readonly CoreObject _object;
    private readonly CoreList<OutputProfileItem> _items = [];
    private readonly IOutputRunHost _runHost;
    private readonly ExtensionProvider _extensionProvider;
    private readonly string _filePath;
    private readonly ILogger _logger = Log.CreateLogger<OutputService>();
    private bool _isRestored;
    private bool _disposed;
    // The file as this service last read or wrote it.
    private DateTime? _fileTime;
    // Dismisses the notice that the file could not be read, once the file is read or reset, or the editor closes.
    private CancellationTokenSource? _unreadableNotice;

    public OutputService(IEditorContext editorContext)
        : this(editorContext, Path.Combine(
            Path.GetDirectoryName(editorContext.GetRequiredService<Scene>().Uri!.LocalPath)!,
            EditorConstants.BeutlFolder, "output-profile.json"))
    {
    }

    // For a scene whose folder is not on this computer.
    internal OutputService(IEditorContext editorContext, string filePath)
    {
        _editorContext = editorContext;
        _object = editorContext.Object;
        _runHost = editorContext.GetRequiredService<IOutputRunHost>();
        _extensionProvider = editorContext.GetRequiredService<ExtensionProvider>();
        _filePath = filePath;
    }

    public ICoreList<OutputProfileItem> Items => _items;

    // The extensions that have an output for the scene.
    internal IEnumerable<OutputExtension> Extensions
        => _extensionProvider.GetExtensions<OutputExtension>().Where(extension => ExtensionGuard.Call(
            extension, _editorContext.GetService<INotificationService>(), () => extension.IsSupported(_object.GetType())));

    // An output of the extension that is not on the list yet, with the settings when they are given. Null when the extension has
    // none for the scene, or fails to make one.
    internal OutputProfileItem? Create(OutputExtension extension, JsonObject? settings = null)
        => ExtensionGuard.Call(extension, _editorContext.GetService<INotificationService>(), () =>
        {
            if (!extension.TryCreateContext(_editorContext, out IOutputContext? context)) return null;

            if (settings is not null) context.ReadFromJson(settings);
            return new OutputProfileItem(context, _editorContext, _runHost);
        });

    private readonly List<(OutputProfileItem? Item, JsonNode? Unavailable)> _restoredProfileOrder = [];

    public void SaveItems() => TrySaveItems();

    // For what is saved after the scene has closed: when it is open again, the entries belong to its new editor.
    internal void SaveItemsUnlessChanged()
    {
        if (_fileTime is null || File.GetLastWriteTimeUtc(_filePath) == _fileTime) SaveItems();
    }

    // False when nothing was written: saving is stopped, or the profiles of other scenes in the file could not be read.
    private bool TrySaveItems()
    {
        if (!_isRestored) return false;

        var array = new JsonArray();
        var current = _items.ToHashSet();
        var before = new Dictionary<OutputProfileItem, List<JsonNode>>();
        var pending = new List<JsonNode>();
        if (!TryReadSiblingSceneEntries(out List<JsonNode>? diskSiblingEntries))
        {
            return false;
        }
        foreach (var slot in _restoredProfileOrder)
        {
            if (slot.Unavailable is { } unavailable)
            {
                if (diskSiblingEntries != null && IsOtherSceneEntry(unavailable))
                {
                    continue;
                }
                pending.Add(unavailable);
            }
            else if (slot.Item is { } item && current.Contains(item))
            {
                before[item] = pending;
                pending = [];
            }
        }
        // Hidden profiles stay attached to the next surviving restored profile.
        // New profiles append after the old trailing hidden entries.
        OutputProfileItem? lastRestored = _items.LastOrDefault(before.ContainsKey);
        if (lastRestored is null)
            foreach (JsonNode unavailable in pending) array.Add(unavailable.DeepClone());
        foreach (OutputProfileItem item in _items.AsSpan())
        {
            if (before.TryGetValue(item, out List<JsonNode>? hidden))
                foreach (JsonNode unavailable in hidden) array.Add(unavailable.DeepClone());
            array.Add(OutputProfileItem.ToJson(item));
            if (ReferenceEquals(item, lastRestored))
                foreach (JsonNode unavailable in pending) array.Add(unavailable.DeepClone());
        }
        if (diskSiblingEntries != null)
        {
            foreach (JsonNode sibling in diskSiblingEntries)
                array.Add(sibling);
        }

        array.JsonSave(_filePath);
        _fileTime = File.GetLastWriteTimeUtc(_filePath);
        _logger.LogInformation("Saved {Count} OutputProfileItems to file: {FilePath}", _items.Count, _filePath);
        return true;
    }

    private bool TryReadSiblingSceneEntries(out List<JsonNode>? siblings)
    {
        if (!File.Exists(_filePath))
        {
            siblings = null;
            return true;
        }
        try
        {
            using FileStream stream = File.OpenRead(_filePath);
            if (JsonNode.Parse(stream) is not JsonArray diskArray)
            {
                _logger.LogWarning("Could not re-read sibling scene output profiles from {FilePath}: expected JSON array", _filePath);
                siblings = null;
                return false;
            }
            siblings = new List<JsonNode>();
            foreach (JsonNode? entry in diskArray)
            {
                if (entry != null && IsOtherSceneEntry(entry))
                {
                    siblings.Add(entry.DeepClone());
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not re-read sibling scene output profiles from {FilePath}", _filePath);
            siblings = null;
            return false;
        }
    }

    // A profile of another scene that keeps its profiles in the same file.
    private bool IsOtherSceneEntry(JsonNode entry)
        => entry is JsonObject obj
           && OutputProfileItem.TryClassifyObject(_object, obj, out bool matchesCurrent)
           && !matchesCurrent;

    public void RestoreItems()
    {
        // 再試行時に前回の成功状態が残ると、IO/JSON 失敗後も SaveItems が有効になり
        // 空または不整合な _items が書き込まれてユーザーのプロファイルを消す恐れがある。
        _isRestored = false;
        DismissUnreadableNotice();
        try
        {
            if (!File.Exists(_filePath))
            {
                _logger.LogWarning("Output profile file not found: {FilePath}", _filePath);
                _isRestored = true;
                return;
            }

            using FileStream stream = File.OpenRead(_filePath);
            var jsonNode = JsonNode.Parse(stream);
            if (jsonNode is not JsonArray jsonArray)
            {
                _logger.LogWarning("Invalid JSON format in output profile file: {FilePath}", _filePath);
                ShowUnreadableNotice();
                return;
            }

            var items = _items.ToArray();
            _items.Clear();
            foreach (OutputProfileItem item in items)
            {
                item.Dispose();
            }

            _restoredProfileOrder.Clear();
            _items.EnsureCapacity(jsonArray.Count);

            foreach (JsonNode? jsonItem in jsonArray)
            {
                if (jsonItem == null) continue;

                var item = OutputProfileItem.FromJson(_editorContext, jsonItem, _logger, _extensionProvider, _runHost);
                if (item != null)
                {
                    _items.Add(item);
                    _restoredProfileOrder.Add((item, null));
                }
                else
                {
                    _restoredProfileOrder.Add((null, jsonItem.DeepClone()));
                }
            }

            // 既存ファイルの読み込みに成功した場合のみ書き込みを許可する。
            // try 冒頭で true にすると、IO 失敗や JSON 破損時に後続の SaveItems が
            // 空の _items を書き込み、ユーザーの保存済みプロファイルが消える。
            _isRestored = true;
            _fileTime = File.GetLastWriteTimeUtc(_filePath);
            _logger.LogInformation("Restored {Count} OutputProfileItems from file: {FilePath}", _items.Count, _filePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception has occurred while restoring output profile file: {FilePath}", _filePath);
            ShowUnreadableNotice();
        }
    }

    // Saving stays stopped while the file cannot be read, so that the profiles it holds are not overwritten (#1806).
    // The user is told so, as every output added to the queue would otherwise be lost without a word. Reset moves the file aside
    // and saves the outputs the queue shows.
    private void ShowUnreadableNotice()
    {
        if (_disposed || _editorContext.GetService<INotificationService>() is not { } notifications)
            return;

        DismissUnreadableNotice();
        var notice = new CancellationTokenSource();
        _unreadableNotice = notice;
        notifications.Show(new Beutl.Services.Notification(
            Strings.Output,
            string.Format(CultureInfo.CurrentCulture, ExportStrings.Queue_Unreadable, _filePath),
            NotificationType.Warning,
            Expiration: Timeout.InfiniteTimeSpan,
            // The notice stays when the reset fails, so that it can be tried again; a reset that works dismisses it.
            Actions: [new NotificationAction(Strings.Reset, ResetUnreadableFile, DismissOnInvoke: false)])
        {
            CancellationToken = notice.Token,
        });
    }

    // Readable as the save reads it: an array whose profiles of other scenes can be told apart.
    private bool IsReadableFile()
        => TryReadSiblingSceneEntries(out List<JsonNode>? siblings) && siblings is not null;

    private void DismissUnreadableNotice()
    {
        if (_unreadableNotice is not { } notice)
            return;

        _unreadableNotice = null;
        notice.Cancel();
        notice.Dispose();
    }

    // Keeps the unreadable file next to it under a new name, then saves the outputs the queue shows in its place.
    internal void ResetUnreadableFile()
    {
        if (_disposed || _isRestored)
            return;

        INotificationService? notifications = _editorContext.GetService<INotificationService>();
        string kept = string.Create(
            CultureInfo.InvariantCulture,
            $"{_filePath}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..8]}");
        bool moved;
        try
        {
            // Another scene in the folder may have reset the file since this one could not read it. That file is
            // kept, and the save below merges the profiles shown here into it.
            if (IsReadableFile())
            {
                moved = false;
            }
            else
            {
                File.Move(_filePath, kept);
                moved = true;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Another scene in the folder has reset the file already, or it was removed; nothing is left to keep.
            moved = false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not move the unreadable output profile file aside: {FilePath}", _filePath);
            notifications?.ShowError(
                Strings.Output,
                string.Format(CultureInfo.CurrentCulture, ExportStrings.Queue_ResetFailed, _filePath, ex.Message));
            return;
        }

        _restoredProfileOrder.Clear();
        _isRestored = true;
        bool saved;
        try
        {
            saved = TrySaveItems();
        }
        catch (Exception ex)
        {
            // Saving stays stopped, and the notice stays with its Reset, which saves again.
            _isRestored = false;
            _logger.LogError(ex, "Could not save the output profiles after resetting {FilePath}", _filePath);
            if (moved)
                _logger.LogInformation("The unreadable output profile file was kept as {Kept}", kept);
            notifications?.ShowError(
                Strings.Output,
                string.Format(CultureInfo.CurrentCulture, ExportStrings.Queue_ResetFailed, _filePath, ex.Message));
            return;
        }

        if (!saved)
        {
            // The file changed again and cannot be read; saving stays stopped and the notice keeps its Reset.
            _isRestored = false;
            _logger.LogError("Could not save the output profiles after resetting {FilePath}", _filePath);
            if (moved)
                _logger.LogInformation("The unreadable output profile file was kept as {Kept}", kept);
            return;
        }

        DismissUnreadableNotice();
        if (moved)
        {
            _logger.LogInformation("Reset the unreadable output profile file: {FilePath}, kept as {Kept}", _filePath, kept);
            notifications?.ShowSuccess(
                Strings.Output,
                string.Format(CultureInfo.CurrentCulture, ExportStrings.Queue_Reset, kept));
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _logger.LogInformation("Disposing OutputService.");
        _disposed = true;
        DismissUnreadableNotice();

        var items = _items.ToArray();
        _items.Clear();
        foreach (OutputProfileItem item in items)
        {
            item.Dispose();
        }

        _logger.LogInformation("OutputService disposed.");
    }
}
