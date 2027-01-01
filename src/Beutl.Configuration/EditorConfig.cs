using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Beutl.Collections;
using Beutl.Language;
using Beutl.Serialization;
using SharedMediaFoldersType = Beutl.Serialization.SharedMediaFolders;

namespace Beutl.Configuration;

public enum LibraryTabDisplayMode
{
    Show,
    Hide
}

public enum FrameCacheConfigScale
{
    [Display(Name = nameof(SettingsStrings.FrameCacheScale_Original), ResourceType = typeof(SettingsStrings))]
    Original,

    [Display(Name = nameof(SettingsStrings.FrameCacheScale_FitToPreviewer), ResourceType = typeof(SettingsStrings))]
    FitToPreviewer,

    [Display(Name = nameof(SettingsStrings.FrameCacheScale_Half), ResourceType = typeof(SettingsStrings))]
    Half,

    [Display(Name = nameof(SettingsStrings.FrameCacheScale_Quarter), ResourceType = typeof(SettingsStrings))]
    Quarter,
}

public enum FrameCacheConfigColorType
{
    [Display(Name = nameof(SettingsStrings.FrameCacheColorType_Quality), ResourceType = typeof(SettingsStrings))]
    RGBA,

    [Display(Name = nameof(SettingsStrings.FrameCacheColorType_Size), ResourceType = typeof(SettingsStrings))]
    YUV
}

public enum TimelineAutoScrollMode
{
    None,

    AlwaysFollow,

    PageScroll
}

public enum TimelineLayerSize
{
    Small = 25,
    Medium = 40,
    Large = 64
}

// The numbers are what settings files hold. Auto took 0 from None, the default before Auto existed, so a preview left at
// that default follows its display.
public enum UIToneMappingOperator
{
    // FitToDisplay on a preview that shows HDR, None on any other.
    Auto = 0,
    Reinhard = 1,
    ACES = 2,
    Hable = 3,

    // Rolls off only what the display cannot show, keeping hue, instead of clipping each channel.
    FitToDisplay = 4,

    // Clips each channel at what the display shows.
    None = 5
}

public static class UIToneMappingOperatorExtensions
{
    /// <summary>
    /// The operator a preview applies for <paramref name="mode"/>: <see cref="UIToneMappingOperator.Auto"/> is
    /// <see cref="UIToneMappingOperator.FitToDisplay"/> where the preview shows HDR and
    /// <see cref="UIToneMappingOperator.None"/> where it does not, and any other mode is itself.
    /// </summary>
    public static UIToneMappingOperator Resolve(this UIToneMappingOperator mode, bool showsHdr)
    {
        if (mode != UIToneMappingOperator.Auto)
            return mode;

        return showsHdr ? UIToneMappingOperator.FitToDisplay : UIToneMappingOperator.None;
    }
}

// Settings sync keeps the tools' on/off states, the caches (sized for this machine's memory) and the preview's display
// settings per environment, so each setting here carries its own [SyncScope].
public sealed partial class EditorConfig : ConfigurationBase
{
    public const int DefaultSilencePaddingMilliseconds = 150;

    private const double MaxFrameStorageGiB = 8192;

    // The memory the GC may use: the physical memory, or a container's or job's limit when one is set. Half of it.
    private static readonly double s_defaultFrameCacheMaxSize = (ulong)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024d * 1024d) / 2;

    public static string DefaultFrameStoragePath => HomeLayout.GetPath(HomeLayout.RenderedFrames);

    public EditorConfig()
    {
        ScanProperties<EditorConfig>();
        LibraryTabDisplayModes.CollectionChanged += (_, _) => OnChanged();
        SharedMediaFolders.CollectionChanged += (_, _) => OnChanged();
    }

    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string?> LastMediaDirectory { get; } = Property.CreateValue<string?>(null);

    // How long the last still was that was put into the timeline.
    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<int> LastFreezeFrameSeconds { get; } = Property.CreateValue(2);

    // What stays of a silence on each side when it is split off or deleted, in the tab that splits at silences and in the
    // transcript.
    [Range(0, 3_600_000)]
    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<int> SilencePaddingMilliseconds { get; } = Property.CreateValue(DefaultSilencePaddingMilliseconds);

    // The folder that new projects and cloned repositories go to, unless another one is chosen for one of them. Null is
    // the location of the project used last. A folder path means nothing on another computer, so each keeps its own.
    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string?> DefaultProjectDirectory { get; } = Property.CreateValue<string?>(null);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> AutoAdjustSceneDuration { get; } = Property.CreateValue(true);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> EnablePointerLockInProperty { get; } = Property.CreateValue(true);

    [Display(Name = nameof(SettingsStrings.EnableFrameCache), ResourceType = typeof(SettingsStrings))]
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<bool> IsFrameCacheEnabled { get; } = Property.CreateValue(false);

    [Range(0.0, double.MaxValue)]
    [Unit(PropertyUnit.Megabytes)]
    [Display(Name = nameof(SettingsStrings.FrameCacheMaxSize), ResourceType = typeof(SettingsStrings))]
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<double> FrameCacheMaxSize { get; } = Property.CreateValue(s_defaultFrameCacheMaxSize);

    // What the rendered frames of all projects may take of the disk, in GiB. With 0 they are only in memory.
    [Range(0.0, MaxFrameStorageGiB)]
    [Unit(PropertyUnit.Gibibytes)]
    [Display(Name = nameof(SettingsStrings.FrameStorageMaxSize), ResourceType = typeof(SettingsStrings))]
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<double> FrameStorageMaxSize { get; } = Property.CreateValue(20d);

    // Each value set, also when read, is made absolute, and a blank path is the default one.
    [SyncScope(SettingSyncScope.NotSynced)]
    public IProperty<string> FrameStoragePath { get; } = new ValueOnlyProperty<string>(DefaultFrameStoragePath)
    {
        Coerce = static (_, value) => NormalizeFrameStoragePath(value)
    };

    [Display(Name = nameof(SettingsStrings.FrameCacheScale), ResourceType = typeof(SettingsStrings))]
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<FrameCacheConfigScale> FrameCacheScale { get; } = Property.CreateValue(FrameCacheConfigScale.FitToPreviewer);

    [Display(Name = nameof(SettingsStrings.FrameCacheColorType), ResourceType = typeof(SettingsStrings))]
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<FrameCacheConfigColorType> FrameCacheColorType { get; } = Property.CreateValue(FrameCacheConfigColorType.RGBA);

    [Display(Name = nameof(SettingsStrings.EnableNodeCache), ResourceType = typeof(SettingsStrings))]
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<bool> IsNodeCacheEnabled { get; } = Property.CreateValue(false);

    // The sizes that the cache takes are for the settings file, not for the settings page.
    [Range(1, int.MaxValue)]
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<int> NodeCacheMaxPixels { get; } = Property.CreateValue(1000 * 1000);

    [Range(1, int.MaxValue)]
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<int> NodeCacheMinPixels { get; } = Property.CreateValue(1);

    // Unloads a loaded project the editor does not show once nothing has run for it for IdleUnloadTimeoutMinutes,
    // after saving its edits. Selecting it again reads it from its file.
    [Display(Name = nameof(SettingsStrings.AutoUnloadIdleProject), ResourceType = typeof(SettingsStrings))]
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<bool> AutoUnloadIdleProject { get; } = Property.CreateValue(true);

    [Range(1, int.MaxValue)]
    [Display(Name = nameof(SettingsStrings.IdleUnloadTimeoutMinutes), ResourceType = typeof(SettingsStrings))]
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<int> IdleUnloadTimeoutMinutes { get; } = Property.CreateValue(10);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> SwapTimelineScrollDirection { get; } = Property.CreateValue(false);

    // The system tells of the end of an export while no window of Beutl is in front.
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> NotifiesExportEnd { get; } = Property.CreateValue(true);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> SeekOnTimelineClick { get; } = Property.CreateValue(true);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> ClampResizeToOriginalLength { get; } = Property.CreateValue(true);

    // Off leaves clips without a filmstrip or waveform unless one is turned on for that clip, which keeps
    // zooming a timeline full of media from decoding thumbnails.
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> ShowTimelineThumbnailsByDefault { get; } = Property.CreateValue(true);

    // How far over 0 dB, in decibels, a sound has to be to be marked on the timeline. Songs that are mastered loud are over it by
    // less than 1 dB many times a minute.
    [Range(0.0, 12.0)]
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<float> ClippingMarkThreshold { get; } = Property.CreateValue(1f);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<TimelineLayerSize> TimelineLayerSize { get; } = Property.CreateValue(Configuration.TimelineLayerSize.Small);

    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<bool> IsTimelineSnapEnabled { get; } = Property.CreateValue(true);

    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<bool> IsRippleEnabled { get; } = Property.CreateValue(false);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<TimelineAutoScrollMode> TimelineAutoScrollMode { get; } = Property.CreateValue(Configuration.TimelineAutoScrollMode.PageScroll);

    // A file that cannot go on the timeline is opened in its app either way.
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<FileDoubleClickAction> FileDoubleClickAction { get; } = Property.CreateValue(Configuration.FileDoubleClickAction.AddAtPlayhead);

    // How the preview and the timeline write times. Timecode tells the frame, which an editor works in.
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<TimeDisplayFormat> TimeDisplayFormat { get; } = Property.CreateValue(Configuration.TimeDisplayFormat.Timecode);

    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<UIToneMappingOperator> ToneMappingMode { get; } = Property.CreateValue(UIToneMappingOperator.Auto);

    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<float> ToneMappingExposure { get; } = Property.CreateValue(0f);

    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<bool> UseHdrPreview { get; } = Property.CreateValue(false);

    // The peak in nit that FitToDisplay rolls highlights off into on a Windows HDR display, in place of the one DXGI
    // reports, which mostly comes from the EDID and can be far from the panel's or missing. 0 uses the reported one.
    [Range(0.0, 10000.0)]
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<float> DisplayPeakLuminance { get; } = Property.CreateValue(0f);

    [Display(Name = nameof(Strings.OnionSkin), ResourceType = typeof(Strings))]
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<bool> IsOnionSkinEnabled { get; } = Property.CreateValue(false);

    [Range(0, 10)]
    [Display(Name = nameof(Strings.OnionSkinPrevCount), ResourceType = typeof(Strings))]
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<int> OnionSkinPrevCount { get; } = Property.CreateValue(1);

    [Range(0, 10)]
    [Display(Name = nameof(Strings.OnionSkinNextCount), ResourceType = typeof(Strings))]
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<int> OnionSkinNextCount { get; } = Property.CreateValue(0);

    [Range(0.0, 1.0)]
    [Display(Name = nameof(Strings.OnionSkinPrevOpacity), ResourceType = typeof(Strings))]
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<float> OnionSkinPrevOpacity { get; } = Property.CreateValue(0.35f);

    [Range(0.0, 1.0)]
    [Display(Name = nameof(Strings.OnionSkinNextOpacity), ResourceType = typeof(Strings))]
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<float> OnionSkinNextOpacity { get; } = Property.CreateValue(0.35f);

    [Display(Name = nameof(Strings.PreviewSource), ResourceType = typeof(Strings))]
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<PreviewSourceMode> PreviewSourceMode { get; } = Property.CreateValue(Configuration.PreviewSourceMode.PreferProxy);

    // Shows or hides every guide in PreviewGuideKinds at once, which is what the editor's guide toggle flips.
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<bool> IsPreviewGuideEnabled { get; } = Property.CreateValue(false);

    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<PreviewGuideKinds> PreviewGuideKinds { get; } = Property.CreateValue(
        Configuration.PreviewGuideKinds.TitleSafe | Configuration.PreviewGuideKinds.ActionSafe | Configuration.PreviewGuideKinds.CenterCross);

    // #AARRGGBB, read with Avalonia's Color.TryParse; one that does not parse draws the guides white.
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<string> PreviewGuideColor { get; } = Property.CreateValue("#FFFFFFFF");

    [Range(0.0, 1.0)]
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<float> PreviewGuideOpacity { get; } = Property.CreateValue(0.8f);

    // The most columns or rows the custom grid divides the frame into.
    public const int PreviewGuideGridMaxCells = 64;

    [Range(1, PreviewGuideGridMaxCells)]
    [Display(Name = nameof(Strings.PreviewGuide_GridColumns), ResourceType = typeof(Strings))]
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<int> PreviewGuideGridColumns { get; } = Property.CreateValue(4);

    [Range(1, PreviewGuideGridMaxCells)]
    [Display(Name = nameof(Strings.PreviewGuide_GridRows), ResourceType = typeof(Strings))]
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<int> PreviewGuideGridRows { get; } = Property.CreateValue(4);

    // A list PreviewGuideAspectRatio.TryParseList reads, such as "9:16, 1:1".
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<string> PreviewGuideAspectRatios { get; } = Property.CreateValue("9:16, 1:1, 4:5, 2.39:1");

    // Renders the parts that playback skipped frames of while the user does nothing.
    [Display(Name = nameof(Strings.RenderSkippedParts), ResourceType = typeof(Strings))]
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<bool> RenderSkippedParts { get; } = Property.CreateValue(true);

    // The bar with common actions beside what is selected in the preview.
    [Display(Name = nameof(Strings.PreviewBar), ResourceType = typeof(Strings))]
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> ShowPreviewBar { get; } = Property.CreateValue(true);

    // The way of a selected element whose position has keyframes, over the preview.
    [Display(Name = nameof(Strings.PreviewMotionPath), ResourceType = typeof(Strings))]
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<bool> ShowMotionPath { get; } = Property.CreateValue(true);

    // Shows the preview's transparent parts over a checkerboard instead of black. Only the editor's preview draws it: the
    // presentation window, exports and saved images keep what the frame holds.
    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<bool> IsPreviewCheckerboardEnabled { get; } = Property.CreateValue(false);

    [SyncScope(SettingSyncScope.PerEnvironment)]
    public IProperty<bool> IsViewport3DSnapEnabled { get; } = Property.CreateValue(false);

    [Range(0.001f, 10000f)]
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<float> Viewport3DTranslateSnapStep { get; } = Property.CreateValue(10f);

    [Range(0.1f, 180f)]
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<float> Viewport3DRotateSnapStep { get; } = Property.CreateValue(15f);

    [Range(0.001f, 100f)]
    [SyncScope(SettingSyncScope.Shared)]
    public IProperty<float> Viewport3DScaleSnapStep { get; } = Property.CreateValue(0.1f);

    private static string NormalizeFrameStoragePath(string? value)
    {
        try
        {
            return string.IsNullOrWhiteSpace(value) ? DefaultFrameStoragePath : Path.GetFullPath(value);
        }
        catch (Exception ex) when (ex is ArgumentException or System.Security.SecurityException or NotSupportedException or PathTooLongException)
        {
            return DefaultFrameStoragePath;
        }
    }

    /// <summary>Sets <see cref="PreviewSourceMode"/> from a <c>ComboBox.SelectedIndex</c>.</summary>
    /// <remarks>Out-of-range indices, such as the <c>-1</c> of a transient no-selection, are ignored.</remarks>
    public void SetPreviewSourceModeFromIndex(int index)
    {
        if (Enum.IsDefined(typeof(PreviewSourceMode), index))
            PreviewSourceMode.Value = (PreviewSourceMode)index;
    }

    [SyncScope(SettingSyncScope.Shared)]
    public CoreDictionary<string, LibraryTabDisplayMode> LibraryTabDisplayModes { get; } = new()
    {
        ["Library"] = LibraryTabDisplayMode.Show,
        ["Effects"] = LibraryTabDisplayMode.Show,
        ["Transitions"] = LibraryTabDisplayMode.Show,
        ["Audio"] = LibraryTabDisplayMode.Show,
        ["Easings"] = LibraryTabDisplayMode.Show,
        ["Nodes"] = LibraryTabDisplayMode.Hide,
    };

    // A folder path means nothing on another computer, so each machine keeps its own.
    [SyncScope(SettingSyncScope.NotSynced)]
    public CoreDictionary<string, string> SharedMediaFolders { get; } = new();

    /// <summary>
    /// Builds the shared media folders of this machine from the saved name and folder path entries.
    /// </summary>
    public SharedMediaFoldersType CreateSharedMediaFolders()
        => new(SharedMediaFolders, SharedMediaFoldersType.Default.DefaultRoot);

    protected override void OnPropertyChanged(PropertyChangedEventArgs args)
    {
        base.OnPropertyChanged(args);
        if (args.PropertyName is not (nameof(Id) or nameof(Name)))
        {
            OnChanged();
        }
    }

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);

        context.SetValue(nameof(LibraryTabDisplayModes), LibraryTabDisplayModes);
        context.SetValue(nameof(SharedMediaFolders), SharedMediaFolders);
    }

    public override void Deserialize(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        if (TryReadValue(context, nameof(LibraryTabDisplayModes), out Dictionary<string, LibraryTabDisplayMode>? items)
            && items != null)
        {
            // A tab introduced after this config was written has no saved entry, and the
            // view binds per tab id — without the default carried over it resolves nothing.
            var defaults = new Dictionary<string, LibraryTabDisplayMode>(LibraryTabDisplayModes);

            LibraryTabDisplayModes.Clear();
            foreach (KeyValuePair<string, LibraryTabDisplayMode> item in items)
            {
                LibraryTabDisplayModes.TryAdd(item.Key, item.Value);
            }

            foreach (KeyValuePair<string, LibraryTabDisplayMode> item in defaults)
            {
                LibraryTabDisplayModes.TryAdd(item.Key, item.Value);
            }
        }

        if (TryReadValue(context, nameof(SharedMediaFolders), out Dictionary<string, string>? folders)
            && folders != null)
        {
            SharedMediaFolders.Clear();
            foreach ((string name, string location) in folders)
            {
                if (SharedMediaFoldersType.IsValidName(name) && Path.IsPathFullyQualified(location))
                    SharedMediaFolders[name] = location;
            }
        }
    }
}
