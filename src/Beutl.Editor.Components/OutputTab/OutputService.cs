using System.Reactive;
using System.Reactive.Subjects;
using System.Text.Json.Nodes;
using Beutl.Api.Services;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.OutputTab;

public sealed class OutputService : IDisposable
{
    private readonly IEditorContext _editorContext;
    private readonly CoreList<OutputProfileItem> _items = [];
    private readonly ReactivePropertySlim<OutputProfileItem?> _selectedItem = new();
    private readonly IOutputRunHost _runHost;
    private readonly ExtensionProvider _extensionProvider;
    private readonly string _filePath;
    private readonly ILogger _logger = Log.CreateLogger<OutputService>();
    private readonly Dictionary<OutputProfileItem, IDisposable> _checkSubscriptions = [];
    private readonly ReactivePropertySlim<int> _checkedCount = new();
    private readonly Subject<Unit> _checksChanged = new();
    private readonly ReactivePropertySlim<OutputBatchRun?> _checkedRun = new();
    private readonly IDisposable _checksSaving;
    private bool _isRestored;
    private bool _isInitialized;
    private bool _disposed;
    // Dismisses the notice that the file could not be read, once the file is read or reset, or the editor closes.
    private CancellationTokenSource? _unreadableNotice;

    public OutputService(IEditorContext editorContext)
    {
        _editorContext = editorContext;
        _runHost = editorContext.GetRequiredService<IOutputRunHost>();
        _extensionProvider = editorContext.GetRequiredService<ExtensionProvider>();
        _filePath = Path.Combine(
            Path.GetDirectoryName(editorContext.GetRequiredService<Scene>().Uri!.LocalPath)!,
            EditorConstants.BeutlFolder, "output-profile.json");
        _items.Attached += OnItemAttached;
        _items.Detached += OnItemDetached;
        // The checks are saved with the profiles, so the next run needs only the export button.
        _checksSaving = ChecksChanged.Subscribe(_ => SaveItems());
    }

    public ICoreList<OutputProfileItem> Items => _items;

    public IReactiveProperty<OutputProfileItem?> SelectedItem => _selectedItem;

    internal IOutputRunHost RunHost => _runHost;

    // Supplied by the app-level OutputQueueCoordinator so a scene batch and the queue cannot run together.
    internal Func<OutputBatchRun?>? ActiveQueueRunProvider { get; set; }

    internal IReadOnlyReactiveProperty<int> CheckedCount => _checkedCount;

    // Notified when a listed profile is checked or unchecked, and on nothing else: not when profiles are added,
    // removed or restored.
    internal IObservable<Unit> ChecksChanged => _checksChanged;

    // The run of the checked profiles that is going on, or null.
    internal IReadOnlyReactiveProperty<OutputBatchRun?> CheckedRun => _checkedRun;

    public void AddItem(string file, OutputExtension extension)
    {
        if (ExtensionGuard.Call(
                extension, _editorContext.GetService<INotificationService>(),
                () => extension.TryCreateContext(_editorContext, out IOutputContext? created) ? created : null,
                out bool declined)
            is not { } context)
        {
            // The guard has already reported an extension that threw or is turned off.
            if (!declined)
                return;

            _logger.LogError("Failed to create context for file: {File}", file);
            throw new Exception("Failed to create context");
        }

        context.Name.Value = Items.Count == 0 ? "Default" : $"Profile {Items.Count}";
        var item = new OutputProfileItem(context, _editorContext, _runHost);
        Items.Add(item);
        SelectedItem.Value = item;
        _logger.LogInformation("Added new OutputProfileItem. File: {File}, Context: {Context}", file, context);
    }

    // Restores the profiles this scene saved and gives a new scene its default profile. The scene editor calls this
    // once when it opens, so the profiles exist whether or not the Output tab does.
    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_isInitialized)
            return;

        _isInitialized = true;
        try
        {
            RestoreItems();
            CreateDefaultProfile();
            _selectedItem.Value = _items.FirstOrDefault();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception has occurred while initializing output profiles.");
        }
    }

    private void CreateDefaultProfile()
    {
        if (_items.Count != 0)
            return;

        _logger.LogInformation("Creating default profile.");
        Scene scene = _editorContext.GetRequiredService<Scene>();
        OutputExtension[] extensions = GetExtensions(scene.GetType());
        if (extensions.Length == 1)
        {
            AddItem(scene.Uri?.LocalPath ?? string.Empty, extensions[0]);
            _logger.LogInformation("Default profile created with extension: {ExtensionName}", extensions[0].Name);
        }
    }

    public OutputExtension[] GetExtensions(Type type)
    {
        return _extensionProvider
            .GetExtensions<OutputExtension>()
            .Where(x => x.IsSupported(type)).ToArray();
    }

    // Exports the checked profiles in the order the picker lists them. While a run is going, that run is returned
    // instead. Returns null when no profile is checked, or when the workspace is busy, which the run has warned of.
    internal OutputBatchRun? StartCheckedRun()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_checkedRun.Value is { } active)
        {
            return active;
        }

        if (ActiveQueueRunProvider?.Invoke() is { } queued)
        {
            return queued;
        }

        OutputProfileItem[] profiles = OutputPickerOrder.SortProfiles(_items.Where(item => item.IsChecked.Value));
        if (profiles.Length == 0)
        {
            return null;
        }

        var run = new OutputBatchRun(profiles, _runHost, _editorContext.GetRequiredService<INotificationService>());
        if (!run.TryBegin())
        {
            return null;
        }

        // Published before the run starts, as it can end before RunAsync returns.
        _checkedRun.Value = run;
        _ = RunCheckedAsync(run);
        return run;
    }

    private async Task RunCheckedAsync(OutputBatchRun run)
    {
        try
        {
            await run.RunAsync();
        }
        finally
        {
            try
            {
                if (!_disposed && ReferenceEquals(_checkedRun.Value, run))
                {
                    _checkedRun.Value = null;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Clearing the ended run of the checked output profiles failed.");
            }
        }
    }

    private void OnItemAttached(OutputProfileItem item)
    {
        if (!_checkSubscriptions.ContainsKey(item))
        {
            // Skips the value replayed on subscribing, so that only a check or an uncheck counts as a change.
            _checkSubscriptions.Add(item, item.IsChecked.Skip(1).Subscribe(_ => OnCheckChanged()));
        }

        UpdateCheckedCount();
    }

    private void OnItemDetached(OutputProfileItem item)
    {
        // A profile listed twice stays tracked until its last entry is removed.
        if (!_items.Contains(item) && _checkSubscriptions.Remove(item, out IDisposable? subscription))
        {
            subscription.Dispose();
        }

        UpdateCheckedCount();
    }

    private void OnCheckChanged()
    {
        UpdateCheckedCount();
        _checksChanged.OnNext(Unit.Default);
    }

    private void UpdateCheckedCount()
    {
        _checkedCount.Value = _items.Count(item => item.IsChecked.Value);
    }

    private readonly List<(OutputProfileItem? Item, JsonNode? Unavailable)> _restoredProfileOrder = [];

    public void SaveItems() => TrySaveItems();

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
           && OutputProfileItem.TryClassifyObject(_editorContext, obj, out bool matchesCurrent)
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
            _selectedItem.Value = null;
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
            _selectedItem.Value = _items.FirstOrDefault();
            _logger.LogInformation("Restored {Count} OutputProfileItems from file: {FilePath}", _items.Count, _filePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception has occurred while restoring output profile file: {FilePath}", _filePath);
            ShowUnreadableNotice();
        }
    }

    // Saving stays stopped while the file cannot be read, so that the profiles it holds are not overwritten (#1806).
    // The user is told so, as the tab shows a default profile and every edit made in it would otherwise be lost
    // without a word. Reset moves the file aside and saves the profiles the tab shows.
    private void ShowUnreadableNotice()
    {
        if (_disposed || _editorContext.GetService<INotificationService>() is not { } notifications)
            return;

        DismissUnreadableNotice();
        var notice = new CancellationTokenSource();
        _unreadableNotice = notice;
        notifications.Show(new Beutl.Services.Notification(
            Strings.Output,
            string.Format(CultureInfo.CurrentCulture, Strings.Output_ProfilesUnreadable, _filePath),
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

    // Keeps the unreadable file next to it under a new name, then saves the profiles the tab shows in its place.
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
                string.Format(CultureInfo.CurrentCulture, Strings.Output_ProfilesResetFailed, _filePath, ex.Message));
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
                string.Format(CultureInfo.CurrentCulture, Strings.Output_ProfilesResetFailed, _filePath, ex.Message));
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
                string.Format(CultureInfo.CurrentCulture, Strings.Output_ProfilesReset, kept));
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _logger.LogInformation("Disposing OutputService.");
        _disposed = true;
        DismissUnreadableNotice();
        try
        {
            if (_isRestored)
                TrySaveItems();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Saving output profiles while disposing failed.");
        }

        _checksSaving.Dispose();

        // Asked before the profiles are disposed. The profile exporting now keeps running, as an export does when its
        // tab closes, and the run ends after it, releasing its lease then.
        _checkedRun.Value?.StopAfterCurrent();
        _checkedRun.Dispose();

        _items.Attached -= OnItemAttached;
        _items.Detached -= OnItemDetached;
        foreach (IDisposable subscription in _checkSubscriptions.Values)
        {
            subscription.Dispose();
        }

        _checkSubscriptions.Clear();

        var items = _items.ToArray();
        _items.Clear();
        _selectedItem.Value = null;
        _selectedItem.Dispose();
        foreach (OutputProfileItem item in items)
        {
            item.Dispose();
        }

        _checksChanged.Dispose();
        _checkedCount.Dispose();
        _logger.LogInformation("OutputService disposed.");
    }
}
