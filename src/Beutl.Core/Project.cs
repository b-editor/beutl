using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.JsonConverters;
using Beutl.Serialization;

namespace Beutl;

// The variables that held the rates before 2.0.0-preview.9, which a project reads once and passes to its scenes.
internal static class ProjectVariableKeys
{
    public const string FrameRate = "framerate";
    public const string SampleRate = "samplerate";
}

internal readonly record struct LegacyProjectRates(Rational? FrameRate, int? SampleRate, SpeakerLayout? ChannelLayout);

public sealed partial class Project : Hierarchical
{
    private const string LegacyFrameRateKey = "FrameRate";
    private const string LegacySampleRateKey = "SampleRate";
    private const string LegacyChannelLayoutKey = "ChannelLayout";
    private const string SharedMediaFoldersKey = "sharedMediaFolders";

    private static readonly AsyncLocal<LegacyProjectRates?> s_legacyRates = new();
    private LegacyProjectRates? _unpersistedLegacyRates;

    internal ProjectFileGuard? FileGuard { get; set; }

    public Project()
    {
        // The dictionary is a value rather than a default, as its CoreProperty form had no default.
        Variables.Value = [];
        ScanProperties<Project>();
    }

    // Serialize and Deserialize write and read the items and variables themselves.
    [NotAutoSerialized]
    public IListProperty<ProjectItem> Items { get; } = new ListProperty<ProjectItem> { AffectsRender = false };

    [NotAutoSerialized]
    public IProperty<Dictionary<string, string>> Variables { get; } =
        Property.CreateValue<Dictionary<string, string>>(null!);

    /// <summary>
    /// Gets the version of Beutl that last saved the project file, as the file records it, or the running
    /// version for a project that has no file yet.
    /// </summary>
    public string AppVersion => RootFileVersions.GetAppVersion(this) ?? BeutlApplication.Version;

    /// <summary>
    /// Gets the oldest version of Beutl that can open the project: what its file records, raised to what the
    /// scene and element files read or written with it record, or <see cref="FileFormat.Floor"/> for a
    /// project whose files record none or that has no file yet.
    /// </summary>
    /// <remarks>
    /// A save of the project file writes the higher of this and <see cref="FileFormat.Floor"/>.
    /// </remarks>
    public string MinAppVersion => RootFileVersions.GetMinAppVersion(this) ?? FileFormat.Floor;

    /// <summary>
    /// Gets or sets where this computer keeps the shared media folders that the project's files reference.
    /// Whoever opens or creates the project sets it.
    /// </summary>
    public SharedMediaFolders SharedMediaFolders { get; set; } = Beutl.Serialization.SharedMediaFolders.Default;

    internal SharedMediaFolderUsage SharedMediaFolderUsage { get; } = new();

    internal IReadOnlyDictionary<string, string?> ListedSharedMediaFolders { get; private set; } =
        new Dictionary<string, string?>(StringComparer.Ordinal);

    internal static LegacyProjectRates? CurrentLegacyRates => s_legacyRates.Value;

    internal SharedMediaFolders.Scope UseSharedMediaFolders() =>
        Beutl.Serialization.SharedMediaFolders.Use(
            SharedMediaFolders,
            Uri is { IsFile: true } uri ? Path.GetDirectoryName(uri.LocalPath) : null,
            SharedMediaFolderUsage
        );

    // For code that applies documents written with file paths, such as an agent's edit: references resolve through the
    // project's folders, and documents written meanwhile keep their paths.
    internal SharedMediaFolders.Scope ReadWithSharedMediaFolders() =>
        Beutl.Serialization.SharedMediaFolders.UseForReading(SharedMediaFolders, SharedMediaFolderUsage);

    private static LegacyRatesScope PushLegacyRates(LegacyProjectRates? rates)
    {
        LegacyProjectRates? previous = s_legacyRates.Value;
        s_legacyRates.Value = rates;
        return new LegacyRatesScope(previous);
    }

    private readonly struct LegacyRatesScope(LegacyProjectRates? previous) : IDisposable
    {
        public void Dispose()
        {
            s_legacyRates.Value = previous;
        }
    }

    public override void Deserialize(ICoreSerializationContext context)
    {
        using Activity? activity = BeutlApplication.ActivitySource.StartActivity("Project.Deserialize");
        base.Deserialize(context);

        if (context.GetValue<Dictionary<string, string>>("variables") is { } vars)
        {
            Variables.Value.Clear();
            foreach (KeyValuePair<string, string> item in vars)
            {
                Variables.Value.Add(item.Key, item.Value);
            }
        }

        ListedSharedMediaFolders = ReadListedSharedMediaFolders(context);

        // Earlier versions kept audio/video settings on the project (as variables before 2.0.0-preview.9,
        // then as project members through 2.0.0-preview.16). Read them once and pass them to the scenes
        // restored below so scenes that do not record their own settings inherit them.
        bool hasFrameRateMember = ReadLegacyMember(context, LegacyFrameRateKey, out Rational? legacyFrameRate);
        bool hasSampleRateMember = ReadLegacyMember(context, LegacySampleRateKey, out int? legacySampleRate);
        ReadLegacyMember(context, LegacyChannelLayoutKey, out SpeakerLayout? legacyChannelLayout);

        if (
            Variables.Value.Remove(ProjectVariableKeys.FrameRate, out string? frameRate)
            && !hasFrameRateMember
            && Rational.TryParse(frameRate, CultureInfo.InvariantCulture, out Rational rate)
        )
        {
            legacyFrameRate = rate;
        }

        if (
            Variables.Value.Remove(ProjectVariableKeys.SampleRate, out string? sampleRate)
            && !hasSampleRateMember
            && int.TryParse(sampleRate, NumberStyles.Integer, CultureInfo.InvariantCulture, out int samples)
        )
        {
            legacySampleRate = samples;
        }

        LegacyProjectRates? legacyRates =
            legacyFrameRate.HasValue || legacySampleRate.HasValue || legacyChannelLayout.HasValue
                ? new LegacyProjectRates(legacyFrameRate, legacySampleRate, legacyChannelLayout)
                : null;

        using (PushLegacyRates(legacyRates))
        using (
            MediaTimeJsonConverter.ReadOnFrameGrid(
                IFrameRateSource.Normalize(legacyFrameRate ?? IFrameRateSource.DefaultFrameRate)
            )
        )
        {
            if (context.GetValue<ProjectItem[]>("items") is { } items)
            {
                Items.Replace(items);
            }
        }

        _unpersistedLegacyRates =
            legacyRates.HasValue && Items.Any(static item => item.HasUnpersistedLegacyRates) ? legacyRates : null;

        activity?.SetTag("appVersion", AppVersion);
        activity?.SetTag("minAppVersion", MinAppVersion);
        activity?.SetTag("itemsCount", Items.Count);
    }

    // Whether the project has the member, and its value when it holds one.
    private static bool ReadLegacyMember<T>(ICoreSerializationContext context, string key, out T? value)
        where T : struct
    {
        value = null;
        if (!context.Contains(key))
            return false;

        Optional<T> read = context.GetValue<Optional<T>>(key);
        if (read.HasValue)
            value = read.Value;
        return true;
    }

    private static IReadOnlyDictionary<string, string?> ReadListedSharedMediaFolders(ICoreSerializationContext context)
    {
        var listed = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (
            context is IJsonSerializationContext jsonContext
            && jsonContext.GetNode(SharedMediaFoldersKey) is JsonObject folders
        )
        {
            foreach (KeyValuePair<string, JsonNode?> pair in folders)
            {
                if (!Beutl.Serialization.SharedMediaFolders.IsValidName(pair.Key))
                {
                    continue;
                }

                listed[pair.Key] =
                    pair.Value is JsonValue value && value.TryGetValue(out string? remote) ? remote : null;
            }
        }

        return listed;
    }

    // This computer's folder wins over the remote the project file lists.
    private string? ResolveSharedMediaFolderRemote(string name, string? listedRemote) =>
        SharedMediaFolders.GetRemote(name) ?? listedRemote;

    private JsonObject? SerializeListedSharedMediaFolders()
    {
        var names = new SortedSet<string>(SharedMediaFolderUsage.Names, StringComparer.Ordinal);
        foreach (string name in ListedSharedMediaFolders.Keys)
        {
            names.Add(name);
        }

        if (names.Count == 0)
        {
            return null;
        }

        var folders = new JsonObject();
        foreach (string name in names)
        {
            string? listedRemote = ListedSharedMediaFolders.TryGetValue(name, out string? value) ? value : null;
            folders[name] = ResolveSharedMediaFolderRemote(name, listedRemote);
        }

        return folders;
    }

    // The project file's appVersion and minAppVersion are not members: the save that writes the file
    // writes them (see FileFormat).
    public override void Serialize(ICoreSerializationContext context)
    {
        using Activity? activity = BeutlApplication.ActivitySource.StartActivity("Project.Serialize");
        activity?.SetTag("itemsCount", Items.Count);

        base.Serialize(context);

        // When saving only the project file (such as an auto-save after editing one scene), retain
        // legacy project-level rates while any migrated scene still has unpersisted legacy rates.
        if (
            _unpersistedLegacyRates is { } legacy
            && !context.Mode.HasFlag(CoreSerializationMode.SaveReferencedObjects)
            && !context.Mode.HasFlag(CoreSerializationMode.EmbedReferencedObjects)
            && Items.Any(static item => item.HasUnpersistedLegacyRates)
        )
        {
            if (legacy.FrameRate is { } frameRate)
                context.SetValue(LegacyFrameRateKey, frameRate);
            if (legacy.SampleRate is { } sampleRate)
                context.SetValue(LegacySampleRateKey, sampleRate);
            if (legacy.ChannelLayout is { } channelLayout)
                context.SetValue(LegacyChannelLayoutKey, channelLayout);
        }

        context.SetValue("items", Items);

        context.SetValue("variables", Variables.Value);

        if (SerializeListedSharedMediaFolders() is { } sharedMediaFolders)
        {
            context.SetValue(SharedMediaFoldersKey, sharedMediaFolders);
        }
    }
}
