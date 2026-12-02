using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.Editor.Components.WebBrowserTab;

internal enum BrowserSearchEngine { Google, Bing }
internal sealed record BrowserBookmark(string Url, string Title)
{
    [JsonIgnore]
    public string Host => new Uri(Url).Host;

    [JsonIgnore]
    public string Initial => Host.Length > 4 && Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
        ? Host.Substring(4, 1).ToUpperInvariant()
        : Host[..1].ToUpperInvariant();
}
internal sealed record BrowserDownloadRecord(string Url, string FilePath, DateTimeOffset CompletedAt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Referrer { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public BrowserReferrerPolicy ReferrerPolicy { get; init; }

    // A page script generated the file, so Url is the site credited with it and the file cannot be downloaded again.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Generated { get; init; }

    // The method of the request the file answered when it was not a GET, such as a form's POST. Url is where it was
    // sent, and the file cannot be downloaded again without submitting the form a second time.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Method { get; init; }

    [JsonIgnore]
    public bool CanRequestAgain => !Generated && Method == null;
}

// What an edit made here changed: the bookmarks added or renamed, the addresses of those removed, and the names of
// the settings, as the profile's properties name them.
internal sealed record BrowserProfileEdit(BrowserBookmark[] Bookmarks, string[] RemovedBookmarks, string[] Settings);

internal sealed class BrowserProfile
{
    // Cap on the stored bookmarks and on the stored download history, each.
    internal const int MaxEntries = 200;

    private static readonly Lazy<BrowserProfile> s_default = new(() =>
        new BrowserProfile(Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "browser", "profile.json")));
    internal static BrowserProfile Default => s_default.Value;
    private readonly string _fileName;
    private bool _corrupt;
    private readonly Action<string>? _writeSnapshot;
    private BrowserAdBlockFilterStore? _adBlockFilters;
    internal BrowserAdBlockFilterStore AdBlockFilters => _adBlockFilters ??= new(Path.Combine(Path.GetDirectoryName(_fileName)!, "adblock-filters.json"));

    internal BrowserProfile(string fileName, Action<string>? writeSnapshot = null, BrowserAdBlockFilterStore? adBlockFilters = null)
    {
        _fileName = fileName;
        _writeSnapshot = writeSnapshot;
        _adBlockFilters = adBlockFilters;
        if (!File.Exists(fileName)) return;
        try
        {
            var data = JsonSerializer.Deserialize<ProfileData>(File.ReadAllText(fileName));
            if (data == null || data.Version != 1) throw new JsonException("Unsupported browser profile.");
            BrowserBookmark[] bookmarks = SanitizeBookmarks(data.Bookmarks);
            BrowserDownloadRecord[] downloads = SanitizeDownloads(data);
            BrowserSearchEngine engine = Enum.IsDefined(data.Engine) ? data.Engine : BrowserSearchEngine.Google;
            Engine = engine;
            SuggestionsEnabled = data.SuggestionsEnabled;
            RecordDownloads = data.RecordDownloads;
            BlockAds = data.BlockAds;
            if (data.AdBlockListUrls is { Length: > 0 })
            {
                try { AdBlockListUrls = BrowserAdBlockFilterStore.ParseUrls(string.Join('\n', data.AdBlockListUrls)); }
                catch (InvalidDataException) { }
            }
            foreach (BrowserBookmark item in bookmarks) Bookmarks.Add(item);
            foreach (BrowserDownloadRecord item in downloads) Downloads.Add(item);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Error = ex.Message;
            _corrupt = true;
        }
    }

    private static BrowserBookmark[] SanitizeBookmarks(IEnumerable<BrowserBookmark>? bookmarks)
    {
        return (bookmarks ?? []).Where(x => x != null && IsAllowedUrl(x.Url))
            .DistinctBy(x => x.Url).Take(MaxEntries).ToArray();
    }

    private static BrowserDownloadRecord[] SanitizeDownloads(ProfileData data)
    {
        return (data.Downloads ?? []).Where(x => x != null && IsAllowedUrl(x.Url)
            && !string.IsNullOrWhiteSpace(x.FilePath) && Path.IsPathFullyQualified(x.FilePath)).Take(MaxEntries)
            .Select(item =>
            {
                Uri.TryCreate(item.Referrer, UriKind.Absolute, out Uri? referrer);
                return item with { Referrer = BrowserMediaDownload.NormalizeReferrer(referrer, new Uri(item.Url))?.AbsoluteUri };
            }).ToArray();
    }

    internal ObservableCollection<BrowserBookmark> Bookmarks { get; } = [];
    internal ObservableCollection<BrowserDownloadRecord> Downloads { get; } = [];
    internal BrowserSearchEngine Engine { get; private set; }
    internal bool SuggestionsEnabled { get; private set; } = true;
    internal bool RecordDownloads { get; private set; } = true;
    internal bool BlockAds { get; private set; }
    internal string[] AdBlockListUrls { get; private set; } = [BrowserAdBlockFilterStore.EasyListUrl];
    internal string? Error { get; private set; }
    internal event Action? SettingsChanged;
    internal event Action? HistoryCleared;

    // Raised after an edit of the bookmarks or the settings made here was saved, with what it changed. Settings sync
    // (#5190) records these as this environment's edits. ReplaceBookmarks and ReplaceSettings do not raise it, and
    // neither does the download history, which is not synced.
    internal event Action<BrowserProfileEdit>? Edited;

    internal static bool IsAllowedUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
        && BrowserMediaDownload.IsHttpUri(uri);

    private ProfileData Snapshot() => new(1, Engine, SuggestionsEnabled, RecordDownloads, Bookmarks.ToArray(), Downloads.ToArray(), BlockAds, AdBlockListUrls);

    internal bool UpdateAdBlockListUrls(string[] urls)
    {
        return RaiseSettingsEdited(StoreSettings(Engine, SuggestionsEnabled, RecordDownloads, BlockAds, urls));
    }

    internal bool AddBookmark(Uri uri, string title)
    {
        if (!IsAllowedUrl(uri.AbsoluteUri)) return false;
        var item = new BrowserBookmark(uri.AbsoluteUri, string.IsNullOrWhiteSpace(title) ? uri.Host : title);
        BrowserBookmark[] previous = Bookmarks.Where(x => x.Url == uri.AbsoluteUri).ToArray();
        BrowserBookmark[] candidate = Bookmarks.Except(previous).Prepend(item).Take(MaxEntries).ToArray();
        if (!Save(Snapshot() with { Bookmarks = candidate })) return false;
        foreach (BrowserBookmark duplicate in previous) Bookmarks.Remove(duplicate);
        Bookmarks.Insert(0, item);
        // The one that falls off the end is not raised as removed: it only made room here.
        if (Bookmarks.Count > MaxEntries) Bookmarks.RemoveAt(MaxEntries);
        Edited?.Invoke(new BrowserProfileEdit([item], [], []));
        return true;
    }

    internal bool RemoveBookmark(BrowserBookmark item)
    {
        var candidate = Bookmarks.ToList();
        candidate.Remove(item);
        if (!Save(Snapshot() with { Bookmarks = candidate.ToArray() })) return false;
        if (Bookmarks.Remove(item)) Edited?.Invoke(new BrowserProfileEdit([], [item.Url], []));
        return true;
    }

    // Replaces the bookmarks with those settings sync brought from another environment: saved and shown as an edit's
    // are, but not raised as an edit, which would send them back. False, and nothing changes, when the profile could
    // not be written.
    internal bool ReplaceBookmarks(IEnumerable<BrowserBookmark> bookmarks)
    {
        BrowserBookmark[] candidate = SanitizeBookmarks(bookmarks);
        if (!Save(Snapshot() with { Bookmarks = candidate })) return false;
        // In place, so that a list showing them keeps the rows that stay.
        for (int i = Bookmarks.Count - 1; i >= 0; i--)
        {
            if (!candidate.Contains(Bookmarks[i])) Bookmarks.RemoveAt(i);
        }
        for (int i = 0; i < candidate.Length; i++)
        {
            int index = Bookmarks.IndexOf(candidate[i]);
            if (index < 0) Bookmarks.Insert(i, candidate[i]);
            else if (index != i) Bookmarks.Move(index, i);
        }
        return true;
    }

    // Replaces the settings with those settings sync brought from another environment, as ReplaceBookmarks does the
    // bookmarks.
    internal bool ReplaceSettings(BrowserSearchEngine engine, bool suggestionsEnabled, bool recordDownloads, bool blockAds, string[] adBlockListUrls)
    {
        return StoreSettings(engine, suggestionsEnabled, recordDownloads, blockAds, adBlockListUrls) != null;
    }

    internal bool RemoveDownload(BrowserDownloadRecord item)
    {
        var candidate = Downloads.ToList();
        candidate.Remove(item);
        if (!Save(Snapshot() with { Downloads = candidate.ToArray() })) return false;
        Downloads.Remove(item);
        return true;
    }

    internal bool AddDownload(Uri uri, string file, Uri? referrer = null, BrowserReferrerPolicy referrerPolicy = BrowserReferrerPolicy.Origin,
        bool generated = false, string? method = null)
    {
        if (!RecordDownloads || !IsAllowedUrl(uri.AbsoluteUri)) return true;
        var item = new BrowserDownloadRecord(uri.AbsoluteUri, Path.GetFullPath(file), DateTimeOffset.UtcNow)
        {
            Referrer = BrowserMediaDownload.NormalizeReferrer(referrer, uri)?.AbsoluteUri,
            ReferrerPolicy = referrerPolicy,
            Generated = generated,
            Method = method is null or "GET" ? null : method
        };
        if (!Save(Snapshot() with { Downloads = Downloads.Prepend(item).Take(MaxEntries).ToArray() })) return false;
        Downloads.Insert(0, item);
        if (Downloads.Count > MaxEntries) Downloads.RemoveAt(MaxEntries);
        return true;
    }

    internal bool UpdateSettings(BrowserSearchEngine engine, bool suggestionsEnabled, bool recordDownloads, bool? blockAds = null)
    {
        return RaiseSettingsEdited(StoreSettings(engine, suggestionsEnabled, recordDownloads, blockAds ?? BlockAds, AdBlockListUrls));
    }

    // Saves the settings and raises SettingsChanged. Gives the names of those that changed, or null, and nothing
    // changes, when the profile could not be written.
    private string[]? StoreSettings(BrowserSearchEngine engine, bool suggestionsEnabled, bool recordDownloads, bool blockAds, string[] adBlockListUrls)
    {
        string[] validated = BrowserAdBlockFilterStore.ParseUrls(string.Join('\n', adBlockListUrls));
        if (!Save(Snapshot() with { Engine = engine, SuggestionsEnabled = suggestionsEnabled, RecordDownloads = recordDownloads, BlockAds = blockAds, AdBlockListUrls = validated })) return null;
        var changed = new List<string>();
        if (Engine != engine) changed.Add(nameof(Engine));
        if (SuggestionsEnabled != suggestionsEnabled) changed.Add(nameof(SuggestionsEnabled));
        if (RecordDownloads != recordDownloads) changed.Add(nameof(RecordDownloads));
        if (BlockAds != blockAds) changed.Add(nameof(BlockAds));
        if (!AdBlockListUrls.SequenceEqual(validated)) changed.Add(nameof(AdBlockListUrls));
        Engine = engine;
        SuggestionsEnabled = suggestionsEnabled;
        RecordDownloads = recordDownloads;
        BlockAds = blockAds;
        AdBlockListUrls = validated;
        SettingsChanged?.Invoke();
        return changed.ToArray();
    }

    private bool RaiseSettingsEdited(string[]? changed)
    {
        if (changed is { Length: > 0 }) Edited?.Invoke(new BrowserProfileEdit([], [], changed));
        return changed != null;
    }

    internal bool ClearHistory()
    {
        if (!Save(Snapshot() with { Downloads = [] })) return false;
        Downloads.Clear();
        HistoryCleared?.Invoke();
        return true;
    }

    private bool Save(ProfileData snapshot)
    {
        string temporary = _fileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_fileName)!);
            if (_corrupt && File.Exists(_fileName))
            {
                File.Copy(_fileName, _fileName + ".recovery-" + Guid.NewGuid().ToString("N"));
                _corrupt = false;
            }
            string json = JsonSerializer.Serialize(snapshot);
            if (_writeSnapshot != null) _writeSnapshot(json);
            else
            {
                File.WriteAllText(temporary, json);
                File.Move(temporary, _fileName, overwrite: true);
            }
            _corrupt = false;
            Error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = ex.Message;
            return false;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Error ??= ex.Message; }
        }
    }

    private sealed record ProfileData(int Version, BrowserSearchEngine Engine, bool SuggestionsEnabled,
        bool RecordDownloads, BrowserBookmark[]? Bookmarks, BrowserDownloadRecord[]? Downloads, bool BlockAds = false, string[]? AdBlockListUrls = null);
}
