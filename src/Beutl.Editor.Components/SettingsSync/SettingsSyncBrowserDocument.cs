using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.SettingsSync;

// The "browser" document (#5190): the bookmarks and the settings of the in-app browser's profile, each bookmark under
// its address and each setting under its name.
//
//   { "schema": 1, "entries": {
//       "bookmark/https://docs.beutl.com/": { "title": "Beutl Docs" },
//       "setting/Engine": "Google", "setting/BlockAds": false,
//       "setting/AdBlockListUrls": ["https://easylist.to/easylist/easylist.txt"] } }
//
// A bookmark missing from the cloud was removed on another environment, so it is removed here too unless the outbox has
// it. One that another environment added goes to the top of the list here; the order is otherwise this environment's
// own. Turning sync on keeps the bookmarks of both sides, whatever the choice, and the settings follow the choice. An
// entry this build cannot read stays in the document as it is and is never applied. The download history holds paths
// of this machine, and is not synced.
internal sealed class SettingsSyncBrowserDocument : SettingsSyncDocument, ISettingsSyncFileDocument
{
    public const string DocumentName = "browser";

    internal const string EntriesProperty = "entries";
    private const string BookmarkPrefix = "bookmark/";
    private const string SettingPrefix = "setting/";
    private const string TitleProperty = "title";

    // The settings, as the profile's properties name them.
    private static readonly string[] s_settings =
    [
        nameof(BrowserProfile.Engine),
        nameof(BrowserProfile.SuggestionsEnabled),
        nameof(BrowserProfile.RecordDownloads),
        nameof(BrowserProfile.BlockAds),
        nameof(BrowserProfile.AdBlockListUrls),
    ];

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncBrowserDocument>();
    private readonly BrowserProfile _profile;

    public SettingsSyncBrowserDocument(BrowserProfile profile)
    {
        _profile = profile;
        profile.Edited += OnEdited;
    }

    public override string Name => DocumentName;

    internal static string BookmarkKey(string url) => BookmarkPrefix + url;

    internal static string SettingKey(string name) => SettingPrefix + name;

    public override void Dispose() => _profile.Edited -= OnEdited;

    public override JsonObject CaptureLocal()
    {
        var entries = new JsonObject();
        // The oldest first, as the edits that added them would have written them: a bookmark that arrives goes above
        // the ones before it.
        foreach (BrowserBookmark bookmark in _profile.Bookmarks.Reverse())
            entries[BookmarkKey(bookmark.Url)] = ToValue(bookmark);

        foreach (string name in s_settings)
            entries[SettingKey(name)] = SettingValue(name);

        return entries;
    }

    public override JsonObject Merge(
        JsonObject? cloud, JsonObject local, IReadOnlyList<SettingsSyncOutboxEntry> pending,
        SettingsSyncMergeContext context)
    {
        JsonObject content = CopyOrCreate(cloud);
        JsonObject entries = GetOrAddObject(content, EntriesProperty);

        // Only turning sync on takes entries from here. In a regular cycle a bookmark the cloud lacks was removed on
        // another environment, and filling it in from here would bring it back.
        if (context.IsEnabling)
        {
            // Both choices keep both sides' bookmarks. The choice settles the name of one both have, and the settings.
            bool replace = context.EnableChoice == SettingsSyncEnableChoice.ReplaceCloud;
            foreach ((string key, JsonNode? value) in local)
            {
                if (replace || !entries.ContainsKey(key))
                    entries[key] = value?.DeepClone();
            }
        }

        foreach (SettingsSyncOutboxEntry entry in pending.OrderBy(entry => entry.Sequence))
        {
            if (entry.Slot != SettingsSyncSlot.Default || !IsKnownKey(entry.Key))
                continue;

            if (entry.Removed)
                entries.Remove(entry.Key);
            else
                entries[entry.Key] = entry.Value?.DeepClone();
        }

        return content;
    }

    public override SettingsSyncApplyResult Apply(
        JsonObject content, SettingsSyncMergeContext context, IReadOnlySet<string> keep)
    {
        try
        {
            JsonObject entries = content[EntriesProperty] as JsonObject ?? [];
            List<string> applied = [];
            ApplyBookmarks(entries, keep, applied);
            ApplySettings(entries, keep, applied);
            return applied.Count == 0 ? SettingsSyncApplyResult.None : new SettingsSyncApplyResult(applied);
        }
        catch (Exception ex)
        {
            // Such as a tab failing on a change it shows. Nothing may escape: it would end the cycle before the
            // documents after this one.
            _logger.LogWarning(ex, "Could not apply the synced browser profile.");
            return SettingsSyncApplyResult.None;
        }
    }

    private void ApplyBookmarks(JsonObject entries, IReadOnlySet<string> keep, List<string> applied)
    {
        // The cloud's bookmarks in the document's order, and the keys of those this build cannot read, which stay as
        // they are here.
        var cloud = new List<BrowserBookmark>();
        var byUrl = new Dictionary<string, BrowserBookmark>(StringComparer.Ordinal);
        var unreadable = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string key, JsonNode? value) in entries)
        {
            if (!key.StartsWith(BookmarkPrefix, StringComparison.Ordinal))
                continue;

            if (TryReadBookmark(key, value, out BrowserBookmark? bookmark))
            {
                cloud.Add(bookmark);
                byUrl[bookmark.Url] = bookmark;
            }
            else
            {
                unreadable.Add(key);
            }
        }

        BrowserBookmark[] current = [.. _profile.Bookmarks];
        var target = new List<BrowserBookmark>();
        var here = new HashSet<string>(StringComparer.Ordinal);
        foreach (BrowserBookmark bookmark in current)
        {
            string key = BookmarkKey(bookmark.Url);
            here.Add(bookmark.Url);
            if (keep.Contains(key) || unreadable.Contains(key))
                target.Add(bookmark);
            else if (byUrl.TryGetValue(bookmark.Url, out BrowserBookmark? synced))
                target.Add(synced);
            // Otherwise it was removed on another environment.
        }

        // Kept and not here: the outbox has its removal.
        BrowserBookmark[] arrived =
            [.. cloud.Where(bookmark => !here.Contains(bookmark.Url) && !keep.Contains(BookmarkKey(bookmark.Url)))];
        // The list takes as many as it has room for, the newest of them, and the others wait in the cloud. Taking
        // them all and dropping the last ones here would bring those back on the next sync, and drop others.
        int room = Math.Max(0, BrowserProfile.MaxEntries - target.Count);
        foreach (BrowserBookmark bookmark in arrived.TakeLast(room))
            target.Insert(0, bookmark);

        if (target.SequenceEqual(current) || !_profile.ReplaceBookmarks(target))
            return;

        applied.AddRange(current.Except(target).Concat(target.Except(current))
            .Select(bookmark => BookmarkKey(bookmark.Url)).Distinct(StringComparer.Ordinal));
    }

    private void ApplySettings(JsonObject entries, IReadOnlySet<string> keep, List<string> applied)
    {
        BrowserSearchEngine engine = _profile.Engine;
        bool suggestionsEnabled = _profile.SuggestionsEnabled;
        bool recordDownloads = _profile.RecordDownloads;
        bool blockAds = _profile.BlockAds;
        string[] adBlockListUrls = _profile.AdBlockListUrls;
        List<string> changed = [];
        foreach (string name in s_settings)
        {
            string key = SettingKey(name);
            // The outbox has a newer value of this environment's, or the cloud has none.
            if (keep.Contains(key) || entries[key] is not { } value)
                continue;

            // A value this build cannot read, such as a search engine a newer build added, leaves the one here alone.
            bool differs = name switch
            {
                nameof(BrowserProfile.Engine) => TryReadEngine(value, out BrowserSearchEngine read)
                                                 && Change(ref engine, read),
                nameof(BrowserProfile.SuggestionsEnabled) => TryReadBoolean(value, out bool read)
                                                             && Change(ref suggestionsEnabled, read),
                nameof(BrowserProfile.RecordDownloads) => TryReadBoolean(value, out bool read)
                                                          && Change(ref recordDownloads, read),
                nameof(BrowserProfile.BlockAds) => TryReadBoolean(value, out bool read) && Change(ref blockAds, read),
                _ => TryReadListUrls(value, out string[]? read) && !read.SequenceEqual(adBlockListUrls)
                                                               && Change(ref adBlockListUrls, read),
            };
            if (differs)
                changed.Add(key);
        }

        if (changed.Count > 0
            && _profile.ReplaceSettings(engine, suggestionsEnabled, recordDownloads, blockAds, adBlockListUrls))
        {
            applied.AddRange(changed);
        }
    }

    // A file (#5196) keeps the bookmarks and the settings as the document does:
    //
    //   { "entries": { "bookmark/https://docs.beutl.com/": { "title": "Beutl Docs" }, "setting/Engine": "Google" } }
    public JsonObject? ExportToFile() => new() { [EntriesProperty] = CaptureLocal() };

    public bool IsFilePart(JsonObject part) => part[EntriesProperty] is JsonObject;

    // The file's bookmarks are added to those here, and one whose address is here takes the file's name. None here is
    // removed, also not to make room: of the new ones the list takes as many as it has room for. The settings take
    // the file's values. An entry this build cannot read is skipped.
    public IReadOnlyList<SettingsSyncLocalChange>? ImportFromFile(JsonObject part, SettingsSyncFileImportContext context)
    {
        JsonObject entries = part[EntriesProperty] as JsonObject ?? [];
        var changes = new List<SettingsSyncLocalChange>();

        // In the file's order, which is the oldest first, as CaptureLocal writes them.
        var imported = new List<BrowserBookmark>();
        var byUrl = new Dictionary<string, BrowserBookmark>(StringComparer.Ordinal);
        foreach ((string key, JsonNode? value) in entries)
        {
            if (key.StartsWith(BookmarkPrefix, StringComparison.Ordinal)
                && TryReadBookmark(key, value, out BrowserBookmark? bookmark) && byUrl.TryAdd(bookmark.Url, bookmark))
            {
                imported.Add(bookmark);
            }
        }

        BrowserBookmark[] current = [.. _profile.Bookmarks];
        List<BrowserBookmark> target =
            [.. current.Select(bookmark => byUrl.GetValueOrDefault(bookmark.Url, bookmark))];
        HashSet<string> here = [.. current.Select(bookmark => bookmark.Url)];
        int room = Math.Max(0, BrowserProfile.MaxEntries - target.Count);
        // Each goes above the ones before it, as a bookmark that is added does.
        foreach (BrowserBookmark bookmark in imported.Where(bookmark => !here.Contains(bookmark.Url)).TakeLast(room))
            target.Insert(0, bookmark);

        // As an apply replaces them: saved and shown, and not raised as an edit, which this returns.
        if (!target.SequenceEqual(current))
        {
            // A profile that cannot be written takes nothing.
            if (!_profile.ReplaceBookmarks(target))
                return null;

            changes.AddRange(target.Except(current)
                .Select(bookmark => new SettingsSyncLocalChange(BookmarkKey(bookmark.Url), ToValue(bookmark))));
        }

        List<string> settings = [];
        ApplySettings(entries, new HashSet<string>(), settings);
        changes.AddRange(settings.Select(key => new SettingsSyncLocalChange(key, SettingValue(key[SettingPrefix.Length..]))));
        return changes;
    }

    private static bool Change<T>(ref T current, T value)
    {
        if (EqualityComparer<T>.Default.Equals(current, value))
            return false;

        current = value;
        return true;
    }

    // An edit made here. An apply replaces the bookmarks and the settings without raising this.
    private void OnEdited(BrowserProfileEdit edit)
    {
        try
        {
            OnLocalChanged(
            [
                .. edit.Bookmarks.Select(bookmark => new SettingsSyncLocalChange(BookmarkKey(bookmark.Url), ToValue(bookmark))),
                .. edit.RemovedBookmarks.Select(url => new SettingsSyncLocalChange(BookmarkKey(url), null, Removed: true)),
                .. edit.Settings.Where(name => Array.IndexOf(s_settings, name) >= 0)
                    .Select(name => new SettingsSyncLocalChange(SettingKey(name), SettingValue(name))),
            ]);
        }
        catch (Exception ex)
        {
            // Raised inside the edit, which has saved the profile and must not fail now.
            _logger.LogError(ex, "Could not record a browser profile change for settings sync.");
        }
    }

    private static JsonObject ToValue(BrowserBookmark bookmark) => new() { [TitleProperty] = bookmark.Title };

    // A setting as the document writes it. The search engine goes by its name: the number profile.json keeps may mean
    // another engine in another build.
    private JsonNode SettingValue(string name)
        => name switch
        {
            nameof(BrowserProfile.Engine) => _profile.Engine.ToString(),
            nameof(BrowserProfile.SuggestionsEnabled) => _profile.SuggestionsEnabled,
            nameof(BrowserProfile.RecordDownloads) => _profile.RecordDownloads,
            nameof(BrowserProfile.BlockAds) => _profile.BlockAds,
            _ => new JsonArray([.. _profile.AdBlockListUrls.Select(url => (JsonNode)url)]),
        };

    // A key as this build writes it. Any other, such as a kind a newer build added, stays in the document as it is.
    private static bool IsKnownKey(string key)
        => key.StartsWith(BookmarkPrefix, StringComparison.Ordinal)
            ? key.Length > BookmarkPrefix.Length
            : key.StartsWith(SettingPrefix, StringComparison.Ordinal)
              && Array.IndexOf(s_settings, key[SettingPrefix.Length..]) >= 0;

    // A bookmark the browser can keep: an http(s) address, and a name that is text or missing.
    private static bool TryReadBookmark(string key, JsonNode? value, [NotNullWhen(true)] out BrowserBookmark? bookmark)
    {
        bookmark = null;
        string url = key[BookmarkPrefix.Length..];
        if (value is not JsonObject entry || !BrowserProfile.IsAllowedUrl(url))
            return false;

        string? title = null;
        if (entry[TitleProperty] is { } node && !(node is JsonValue text && text.TryGetValue(out title)))
            return false;

        // As a bookmark added without a name is named.
        bookmark = new BrowserBookmark(url, string.IsNullOrWhiteSpace(title) ? new Uri(url).Host : title);
        return true;
    }

    // By its name only: a number would be read as whatever engine has that number in this build.
    private static bool TryReadEngine(JsonNode value, out BrowserSearchEngine engine)
    {
        engine = default;
        return value is JsonValue text && text.TryGetValue(out string? name)
               && Array.IndexOf(Enum.GetNames<BrowserSearchEngine>(), name) >= 0
               && Enum.TryParse(name, out engine);
    }

    private static bool TryReadBoolean(JsonNode value, out bool result)
    {
        result = false;
        return value is JsonValue boolean && boolean.TryGetValue(out result);
    }

    // The lists as the profile takes them, or none when the profile would refuse them.
    private static bool TryReadListUrls(JsonNode value, [NotNullWhen(true)] out string[]? urls)
    {
        urls = null;
        if (value is not JsonArray list)
            return false;

        var texts = new List<string>();
        foreach (JsonNode? item in list)
        {
            if (item is not JsonValue text || !text.TryGetValue(out string? url))
                return false;

            texts.Add(url);
        }

        try
        {
            urls = BrowserAdBlockFilterStore.ParseUrls(string.Join('\n', texts));
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
}
