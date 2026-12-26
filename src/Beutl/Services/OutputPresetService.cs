using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.FFmpegIpc;
using Beutl.Helpers;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Serialization;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels.Tools;
using Microsoft.Extensions.Logging;

namespace Beutl.Services;

public sealed class OutputPresetService : IOutputPresetStore
{
    // Set once the saved presets were matched to the platform presets by name, which only those saved before PresetKey need.
    internal const string PlatformPresetNamesMatchedKey = "OutputPresetService.PlatformPresetNamesMatched";

    internal const string FileName = "output-presets.json";

    public static readonly OutputPresetService Instance = new();
    private readonly CoreList<OutputPresetItem> _items = [];

    // The entries of the file that did not load, such as a preset of an extension that is not installed here, each with
    // its place among the file's entries. They are written back as they are: a save here must not delete what another
    // PC, or this one after the extension is installed, can load.
    private readonly List<(int Index, JsonNode Entry)> _unloaded = [];

    // What a save tells this instance's edit from another instance's by (#5235); MergeIntoFile says how.
    // The baseline is memory's entries when this instance last read or wrote the file, so where memory differs from
    // it now, this instance has made an edit.
    private JsonArray _baseline = [];

    // The file's entries as this instance last read or wrote them, while memory holds all of them. Null when there
    // was no file to read, and once a save has kept another instance's entries in the file, which memory lacks.
    private JsonArray? _knownFile;

    private readonly string _filePath;
    private readonly IPreferences _preferences;

    private readonly ILogger _logger = Log.CreateLogger<OutputPresetService>();
    private bool _isRestored;
    private bool _matchesPlatformPresetNames;

    private OutputPresetService()
        : this(Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), FileName), Preferences.Default)
    {
        try
        {
            // From here on settings sync goes through the presets in memory rather than the file.
            OutputPresetSyncStore.App.Attach(this);
        }
        catch (Exception ex)
        {
            // The presets must load whatever becomes of their sync.
            _logger.LogError(ex, "Could not attach the output presets to settings sync.");
        }
    }

    // Tests restore presets and preferences of their own.
    internal OutputPresetService(string filePath, IPreferences preferences)
    {
        _filePath = filePath;
        _preferences = preferences;
        RestoreItems();
    }

    public ICoreList<OutputPresetItem> Items => _items;

    // Raised after SaveItems wrote the presets, which every edit of the user's ends with: the view changes Items and
    // then saves. Settings sync (#5191) finds the edit from it; ReplaceEntries does not raise it.
    internal event Action? Saved;

    public void AddItem(IOutputContext context, string name)
    {
        if (context is not ISupportOutputPreset outputPreset)
            return;
        var item = OutputPresetItem.CreateFromContext(outputPreset, name);
        Items.Add(item);
        _logger.LogInformation("Added new OutputPresetItem. Context: {Context}", context);
    }

    public void SaveItems()
    {
        if (WriteItems())
        {
            Saved?.Invoke();
        }
    }

    // False when the file was not read, and is therefore not written.
    private bool WriteItems()
    {
        if (!_isRestored)
            return false;

        JsonArray memory = ToEntries();

        // Another Beutl instance on this home saves the same file (#5235). Held from the read of the file to its
        // replacement, so that the other's save cannot fall between the two and be lost.
        using FileStream? fileLock = ConfigurationFileLock.TryAcquire(_filePath);

        JsonArray? merged = MergeIntoFile(memory);
        (merged ?? memory).JsonSave(_filePath);

        // Only a write that succeeded leaves the file holding this, for the next save to compare with.
        _baseline = memory;
        // After a merge the file has presets that memory does not, so no later save may take the file for memory's
        // own and write memory over it.
        _knownFile = merged is null ? memory : null;
        _logger.LogInformation("Saved {Count} OutputPresetItem to file: {FilePath}", _items.Count, _filePath);
        return true;
    }

    // What a save writes in place of the whole memory when another instance has written the file since this one last
    // read or wrote it: the file's entries with this instance's edit. An instance holds the presets it loaded and
    // never takes in the other's, so writing its memory would undo what the other added, changed or removed.
    //
    // Null to write the whole memory, as every save did before: when the file still is what this instance read or
    // wrote, so nobody else wrote it, and when there is no file to find another instance's presets in, or none that
    // can be read.
    private JsonArray? MergeIntoFile(JsonArray memory)
    {
        try
        {
            if (!File.Exists(_filePath))
                return null;

            JsonArray? file;
            using (var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                file = JsonNode.Parse(stream) as JsonArray;
            }

            if (file is null || (_knownFile is { } known && SettingsSyncJson.DeepEquals(file, known)))
            {
                return null;
            }

            return OutputPresetFileMerge.Apply(file, _baseline, memory);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // A JSON object reads its members on first use, which throws an ArgumentException for a repeated key.
            // What another writer left in the file must not fail a save.
            _logger.LogWarning(
                ex,
                "Could not read the output preset file to keep what another instance saved: {FilePath}",
                _filePath
            );
            return null;
        }
    }

    // The file's entries: the presets, and among them the entries that did not load, each where the file had it.
    private JsonArray ToEntries()
    {
        var entries = new List<JsonNode?>(_items.Count + _unloaded.Count);
        foreach (OutputPresetItem item in _items)
        {
            entries.Add(OutputPresetItem.ToJson(item));
        }

        foreach ((int index, JsonNode entry) in _unloaded)
        {
            entries.Insert(Math.Min(index, entries.Count), entry.DeepClone());
        }

        return new JsonArray([.. entries]);
    }

    // The file's entries as this process has them, or null when the file could not be read.
    internal JsonArray? ReadEntries()
    {
        return _isRestored ? ToEntries() : null;
    }

    // Replaces the file's entries with those settings sync made of them: saved and shown as an edit's are, but not
    // raised as one, which would send them back. A preset whose entry did not change stays the same object, so a list
    // showing it keeps its selection. False, and nothing changes, when the file could not be written.
    internal bool ReplaceEntries(JsonArray entries)
    {
        if (!_isRestored)
            return false;

        OutputPresetItem[] previousItems = [.. _items];
        (int Index, JsonNode Entry)[] previousUnloaded = [.. _unloaded];
        var reusable = previousItems.Select(item => (Item: item, Json: OutputPresetItem.ToJson(item))).ToList();
        var items = new List<OutputPresetItem>(entries.Count);
        var unloaded = new List<(int Index, JsonNode Entry)>();
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i] is not { } entry)
                continue;

            int index = reusable.FindIndex(pair => SettingsSyncJson.DeepEquals(pair.Json, entry));
            OutputPresetItem? item = null;
            // An entry that did not load when the file was read is not tried again, which would only log it again.
            if (index < 0 && !previousUnloaded.Any(pair => SettingsSyncJson.DeepEquals(pair.Entry, entry)))
            {
                item = OutputPresetItem.FromJson(entry.DeepClone(), _logger);
            }

            if (item != null)
            {
                // An entry may differ from a preset here only in how it is written, such as by a type's former name.
                JsonNode loaded = OutputPresetItem.ToJson(item);
                index = reusable.FindIndex(pair => SettingsSyncJson.DeepEquals(pair.Json, loaded));
            }

            if (index >= 0)
            {
                items.Add(reusable[index].Item);
                reusable.RemoveAt(index);
            }
            else if (item != null)
            {
                items.Add(item);
            }
            else
            {
                unloaded.Add((i, entry.DeepClone()));
            }
        }

        if (
            items.SequenceEqual(previousItems)
            && unloaded.Count == previousUnloaded.Length
            && unloaded
                .Zip(previousUnloaded)
                .All(pair =>
                    pair.First.Index == pair.Second.Index
                    && SettingsSyncJson.DeepEquals(pair.First.Entry, pair.Second.Entry)
                )
        )
        {
            return true;
        }

        SetEntries(items, unloaded);
        try
        {
            if (WriteItems())
                return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception has occurred while saving the synced output presets.");
        }

        SetEntries(previousItems, previousUnloaded);
        return false;
    }

    private void SetEntries(IReadOnlyList<OutputPresetItem> items, IReadOnlyList<(int Index, JsonNode Entry)> unloaded)
    {
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (!items.Contains(_items[i]))
            {
                _items.RemoveAt(i);
            }
        }

        for (int i = 0; i < items.Count; i++)
        {
            if (i < _items.Count && ReferenceEquals(_items[i], items[i]))
                continue;

            int index = _items.IndexOf(items[i]);
            if (index >= 0)
            {
                _items.Move(index, i);
            }
            else
            {
                _items.Insert(i, items[i]);
            }
        }

        _unloaded.Clear();
        _unloaded.AddRange(unloaded);
    }

    public void RestoreItems()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                _logger.LogWarning("Output preset file not found: {FilePath}", _filePath);
                _isRestored = true;
                return;
            }

            // Share delete too: another instance's save replaces the file with File.Move(overwrite: true), which
            // Windows refuses while a read-only handle without delete sharing is open.
            using FileStream stream = new FileStream(
                _filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete
            );
            var jsonNode = JsonNode.Parse(stream);
            if (jsonNode is not JsonArray jsonArray)
            {
                _logger.LogWarning("Invalid JSON format in output preset file: {FilePath}", _filePath);
                return;
            }

            // A copy, since a preset that loads keeps the JSON it is read from, and may change it.
            var fileAsRead = (JsonArray)jsonArray.DeepClone();

            _items.Clear();
            _unloaded.Clear();

            _items.EnsureCapacity(jsonArray.Count);

            for (int i = 0; i < jsonArray.Count; i++)
            {
                JsonNode? jsonItem = jsonArray[i];
                if (jsonItem == null)
                    continue;

                var item = OutputPresetItem.FromJson(jsonItem, _logger);
                if (item != null)
                {
                    _items.Add(item);
                }
                else
                {
                    _unloaded.Add((i, jsonItem.DeepClone()));
                }
            }

            // 既存ファイルの読み込みに成功した場合のみ書き込みを許可する。
            // try 冒頭で true にすると、IO 失敗や JSON 破損時に finally の
            // CreateDefaultPresets/AddPlatformPresets 経由で SaveItems が走り、
            // ユーザーの保存済みプリセットがデフォルトで上書きされてしまう。
            _isRestored = true;
            // Taken before the platform presets are added and updated below, which is this instance's first edit.
            _baseline = ToEntries();
            _knownFile = fileAsRead;
            _logger.LogInformation("Restored {Count} OutputPresetItem from file: {FilePath}", _items.Count, _filePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception has occurred while restoring output preset file.");
        }
        finally
        {
            if (_items.Count == 0)
            {
                CreateDefaultPresets();
            }
            else
            {
                AddPlatformPresets();
            }
        }
    }

    private void CreateDefaultPresets()
    {
        var vid = new FFmpegVideoEncoderSettings();
        vid.Format.Value = FFPixelFormat.YUV420P;
        vid.Bitrate.Value = 15000000;
        vid.KeyframeRate.Value = 12;
        vid.Codec.Value = FindVideoCodec("libx264");
        vid.Options.Value.Clear();
        vid.Options.Value.AddRange([
            new AdditionalOption("preset", "veryslow"),
            new AdditionalOption("crf", "18"),
            new AdditionalOption("profile", "high"),
        ]);
        var aud = new FFmpegAudioEncoderSettings();
        aud.Bitrate.Value = 320000;
        aud.Codec.Value = FindAudioCodec("aac");

        _items.Add(CreateFFmpegPreset(vid, aud, "High Quality"));

        ObjectRegenerator.Regenerate<FFmpegVideoEncoderSettings>(vid, out vid);
        ObjectRegenerator.Regenerate<FFmpegAudioEncoderSettings>(aud, out aud);

        vid.Bitrate.Value = 8000000;
        vid.KeyframeRate.Value = 30;
        vid.Options.Value.First(i => i.Name.Value == "preset").Value.Value = "medium";
        vid.Options.Value.First(i => i.Name.Value == "crf").Value.Value = "23";
        aud.Bitrate.Value = 128000;

        _items.Add(CreateFFmpegPreset(vid, aud, "Medium Quality"));

        ObjectRegenerator.Regenerate<FFmpegVideoEncoderSettings>(vid, out vid);
        ObjectRegenerator.Regenerate<FFmpegAudioEncoderSettings>(aud, out aud);

        vid.Bitrate.Value = 3000000;
        vid.KeyframeRate.Value = 60;
        vid.Options.Value.First(i => i.Name.Value == "preset").Value.Value = "ultrafast";
        vid.Options.Value.First(i => i.Name.Value == "crf").Value.Value = "28";
        aud.Bitrate.Value = 128000;

        _items.Add(CreateFFmpegPreset(vid, aud, "Low Quality"));

        // HDR10 (PQ)
        ObjectRegenerator.Regenerate<FFmpegVideoEncoderSettings>(vid, out vid);
        ObjectRegenerator.Regenerate<FFmpegAudioEncoderSettings>(aud, out aud);

        ConfigureHdr(
            vid,
            aud,
            FFColorTransfer.SMPTE2084,
            "colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:range=limited"
                + ":master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(10000000,1):max-cll=1000,400:repeat-headers=1"
        );

        _items.Add(CreateFFmpegPreset(vid, aud, "HDR10 (PQ)"));

        // HLG
        ObjectRegenerator.Regenerate<FFmpegVideoEncoderSettings>(vid, out vid);
        ObjectRegenerator.Regenerate<FFmpegAudioEncoderSettings>(aud, out aud);

        ConfigureHdr(vid, aud, FFColorTransfer.ARIB_STD_B67, "repeat-headers=1");

        _items.Add(CreateFFmpegPreset(vid, aud, "HLG"));

        // Another instance that starts on this home at the same time creates these presets as well, with other ids in
        // their settings. So they are no edit of this instance: its save does not add them to a file the other
        // instance has written by then, which has the other's (#5235).
        _baseline = ToEntries();

        AddPlatformPresets();
    }

    // The HDR presets differ only in the transfer curve and what x265 is told about it.
    private static void ConfigureHdr(
        FFmpegVideoEncoderSettings vid,
        FFmpegAudioEncoderSettings aud,
        FFColorTransfer transfer,
        string x265Params
    )
    {
        vid.Format.Value = FFPixelFormat.YUV420P10LE;
        vid.Bitrate.Value = 20000000;
        vid.KeyframeRate.Value = 24;
        vid.Codec.Value = FindVideoCodec("libx265");
        vid.ColorPrimaries.Value = FFColorPrimaries.BT2020;
        vid.ColorTrc.Value = transfer;
        vid.ColorSpace.Value = FFColorSpace.BT2020_NCL;
        vid.ColorRange.Value = FFColorRange.MPEG;
        vid.Options.Value.Clear();
        vid.Options.Value.AddRange([
            new AdditionalOption("preset", "medium"),
            new AdditionalOption("crf", "20"),
            new AdditionalOption("profile", "main10"),
            new AdditionalOption("x265-params", x265Params),
        ]);
        aud.Bitrate.Value = 192000;
        aud.Codec.Value = FindAudioCodec("aac");
    }

    private void AddPlatformPresets()
    {
        _matchesPlatformPresetNames = !_preferences.Get(PlatformPresetNamesMatchedKey, false);
        bool changed = false;

        changed |= AddH264Preset(
            presetKey: "Platform.YouTube_1080p60",
            name: Strings.Preset_YouTube_1080p60,
            destinationSize: new PixelSize(1920, 1080),
            frameRate: new Rational(60, 1),
            videoBitrate: 12_000_000,
            audioBitrate: 192_000,
            preset: "slow",
            crf: "20",
            profile: "high",
            level: "4.2"
        );

        changed |= AddH264Preset(
            presetKey: "Platform.YouTube_4K60",
            name: Strings.Preset_YouTube_4K60,
            destinationSize: new PixelSize(3840, 2160),
            frameRate: new Rational(60, 1),
            videoBitrate: 45_000_000,
            audioBitrate: 192_000,
            preset: "slow",
            crf: "20",
            profile: "high",
            level: "5.2"
        );

        changed |= AddH264Preset(
            presetKey: "Platform.Twitter_1080p",
            name: Strings.Preset_Twitter_1080p,
            destinationSize: new PixelSize(1920, 1080),
            frameRate: new Rational(30, 1),
            videoBitrate: 25_000_000,
            audioBitrate: 128_000,
            preset: "medium",
            crf: "21",
            profile: "high",
            level: "4.0"
        );

        changed |= AddH264Preset(
            presetKey: "Platform.Instagram_Reels",
            name: Strings.Preset_Instagram_Reels,
            destinationSize: new PixelSize(1080, 1920),
            frameRate: new Rational(30, 1),
            videoBitrate: 5_000_000,
            audioBitrate: 128_000,
            preset: "medium",
            crf: "23",
            profile: "high",
            level: "4.0"
        );

        changed |= AddH264Preset(
            presetKey: "Platform.Instagram_Feed",
            name: Strings.Preset_Instagram_Feed,
            destinationSize: new PixelSize(1080, 1080),
            frameRate: new Rational(30, 1),
            videoBitrate: 3_500_000,
            audioBitrate: 128_000,
            preset: "medium",
            crf: "23",
            profile: "high",
            level: "4.0"
        );

        changed |= AddH264Preset(
            presetKey: "Platform.TikTok",
            name: Strings.Preset_TikTok,
            destinationSize: new PixelSize(1080, 1920),
            frameRate: new Rational(30, 1),
            videoBitrate: 6_000_000,
            audioBitrate: 128_000,
            preset: "medium",
            crf: "23",
            profile: "high",
            level: "4.0"
        );

        changed |= AddH264Preset(
            presetKey: "Platform.Discord_8MB",
            name: Strings.Preset_Discord_8MB,
            destinationSize: new PixelSize(720, 480),
            frameRate: new Rational(30, 1),
            videoBitrate: 800_000,
            audioBitrate: 64_000,
            preset: "medium",
            crf: "30",
            profile: "main",
            level: "3.1",
            audioSampleRate: 44100
        );

        if (changed)
        {
            // バックフィル / 新規追加を即時永続化しないと、ユーザーが何も操作せず
            // 終了した後にロケールを切り替えて再起動した場合、前回のマイグレーションが
            // 失われて重複登録が再発する。
            // Written without raising Saved: this is not an edit of the user's.
            try
            {
                WriteItems();
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "An exception has occurred while saving output presets after platform preset migration."
                );
                return;
            }
        }

        if (_isRestored && _matchesPlatformPresetNames)
        {
            try
            {
                _preferences.Set(PlatformPresetNamesMatchedKey, true);
            }
            catch (Exception ex)
            {
                // Failing here only means the next start matches the names again.
                _logger.LogError(
                    ex,
                    "An exception has occurred while recording that the platform preset names were matched."
                );
            }
        }
    }

    private bool AddH264Preset(
        string presetKey,
        string name,
        PixelSize destinationSize,
        Rational frameRate,
        int videoBitrate,
        int audioBitrate,
        string preset,
        string crf,
        string profile,
        string level,
        int audioSampleRate = 48000
    )
    {
        // 既知のプラットフォームプリセットは PresetKey で照合し、ロケール変更で
        // ローカライズ名が変わっても重複追加されないようにする。PresetKey 未対応の
        // 保存データから復元したアイテムは PresetKey が null なので、最初の一度だけ
        // 名前一致で後方互換照合した上でキーをバックフィルする。
        OutputPresetItem? existing = _items.FirstOrDefault(i =>
            i.PresetKey == presetKey || (_matchesPlatformPresetNames && i.PresetKey == null && i.Name.Value == name)
        );

        if (existing != null)
        {
            return UpdateSavedPlatformPreset(existing, presetKey);
        }

        CodecRecord videoCodec = FindVideoCodec("libx264");
        CodecRecord audioCodec = FindAudioCodec("aac");

        if (videoCodec == CodecRecord.Default || audioCodec == CodecRecord.Default)
        {
            return false;
        }

        var vid = new FFmpegVideoEncoderSettings
        {
            Format = { Value = FFPixelFormat.YUV420P },
            Bitrate = { Value = videoBitrate },
            KeyframeRate =
            {
                Value = (int)Math.Round((double)frameRate.Numerator / Math.Max(1, frameRate.Denominator) * 2),
            },
            Codec = { Value = videoCodec },
            SourceSize = { Value = destinationSize },
            DestinationSize = { Value = destinationSize },
            FrameRate = { Value = frameRate },
        };
        vid.Options.Value.Clear();
        vid.Options.Value.AddRange([
            new AdditionalOption("preset", preset),
            new AdditionalOption("crf", crf),
            new AdditionalOption("profile", profile),
            new AdditionalOption("level", level),
        ]);

        var aud = new FFmpegAudioEncoderSettings
        {
            Bitrate = { Value = audioBitrate },
            SampleRate = { Value = audioSampleRate },
            Codec = { Value = audioCodec },
        };

        OutputPresetItem item = CreateFFmpegPreset(vid, aud, name, presetKey);
        MarkAsApplyingFrameSizeAndRates(item.Json);
        _items.Add(item);

        return true;
    }

    /// <summary>Brings a platform preset restored from the saved presets up to date, reporting whether it changed.</summary>
    internal static bool UpdateSavedPlatformPreset(OutputPresetItem existing, string presetKey)
    {
        bool changed = false;
        if (existing.PresetKey == null)
        {
            existing.PresetKey = presetKey;
            changed = true;
        }

        // A platform preset saved before presets could apply their frame size and rates still promises them by name,
        // so it gets the key that makes it apply them.
        changed |= MarkAsApplyingFrameSizeAndRates(existing.Json);
        return changed;
    }

    /// <summary>Makes a preset apply its frame size and rates, reporting whether it did not already.</summary>
    private static bool MarkAsApplyingFrameSizeAndRates(JsonObject preset)
    {
        if (
            preset.TryGetPropertyValueAsJsonValue(OutputViewModel.AppliesFrameSizeAndRatesKey, out bool applies)
            && applies
        )
        {
            return false;
        }

        preset[OutputViewModel.AppliesFrameSizeAndRatesKey] = true;
        return true;
    }

    private static OutputPresetItem CreateFFmpegPreset(
        FFmpegVideoEncoderSettings vid,
        FFmpegAudioEncoderSettings aud,
        string name,
        string? presetKey = null
    )
    {
        return new OutputPresetItem(
            SceneOutputExtension.Instance,
            new JsonObject
            {
                ["SelectedEncoder"] = TypeFormat.ToString(typeof(FFmpegControlledEncodingExtension)),
                ["VideoSettings"] = CoreSerializer.SerializeToJsonObject(vid),
                ["AudioSettings"] = CoreSerializer.SerializeToJsonObject(aud),
            },
            name,
            presetKey
        );
    }

    private static CodecRecord FindVideoCodec(string name)
    {
        return VideoCodecChoicesProvider.GetChoices().Cast<CodecRecord>().FirstOrDefault(i => i.Name == name)
            ?? CodecRecord.Default;
    }

    private static CodecRecord FindAudioCodec(string name)
    {
        return AudioCodecChoicesProvider.GetChoices().Cast<CodecRecord>().FirstOrDefault(i => i.Name == name)
            ?? CodecRecord.Default;
    }
}
