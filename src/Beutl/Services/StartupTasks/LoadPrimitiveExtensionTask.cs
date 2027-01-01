using Beutl.Api.Services;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.ArrangedProperties;
using Beutl.Editor.Components.AudioVisualizerTab;
using Beutl.Editor.Components.BackgroundRemovalProperties;
using Beutl.Editor.Components.ChannelMapProperties;
using Beutl.Editor.Components.ColorGradingProperties;
using Beutl.Editor.Components.ColorGradingTab;
using Beutl.Editor.Components.ColorScopesTab;
using Beutl.Editor.Components.CompressorProperties;
using Beutl.Editor.Components.CurvesProperties;
using Beutl.Editor.Components.CurvesTab;
using Beutl.Editor.Components.CutDetectionTab;
using Beutl.Editor.Components.DelayAnimationProperties;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.ElementPropertyTab;
using Beutl.Editor.Components.EqualizerProperties;
using Beutl.Editor.Components.FileBrowserTab;
using Beutl.Editor.Components.GraphEditorTab;
using Beutl.Editor.Components.HistoryTab;
using Beutl.Editor.Components.HtmlClipProperties;
using Beutl.Editor.Components.LibraryTab;
using Beutl.Editor.Components.MissingMediaTab;
using Beutl.Editor.Components.NodeGraphTab;
using Beutl.Editor.Components.NoiseReductionProperties;
using Beutl.Editor.Components.ObjectPropertyTab;
using Beutl.Editor.Components.PathEditorTab;
using Beutl.Editor.Components.PreviewSettingsTab;
using Beutl.Editor.Components.ProxiesTab;
using Beutl.Editor.Components.Scene3DTab;
using Beutl.Editor.Components.SilenceSplitTab;
using Beutl.Editor.Components.SoundPannerProperties;
using Beutl.Editor.Components.TerminalTab;
using Beutl.Editor.Components.TranscriptTab;
using Beutl.Editor.Components.TransitionTab;
using Beutl.Editor.Components.UndisplayableDataTab;
using Beutl.Editor.Components.VersionControlTab;
using Beutl.Editor.Components.VolumeLevelsTab;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Logging;
using Beutl.Services.PrimitiveImpls;
using Beutl.Services.Tutorials;
using Microsoft.Extensions.Logging;

namespace Beutl.Services.StartupTasks;

public sealed class LoadPrimitiveExtensionTask : StartupTask
{
    private readonly ILogger<LoadPrimitiveExtensionTask> _logger = Log.CreateLogger<LoadPrimitiveExtensionTask>();
    private readonly PackageManager _manager;

    public static readonly Extension[] PrimitiveExtensions =
    [
        ExtensionsToolWindowExtension.Instance,
        SceneEditorExtension.Instance,
        SceneOutputExtension.Instance,
        TimelineTabExtension.Instance,
        ObjectPropertyTabExtension.Instance,
        ElementPropertyTabExtension.Instance,
        PropertyEditorExtension.Instance,
        NodeGraphTabExtension.Instance,
        GraphEditorTabExtension.Instance,
        PreviewSettingsTabExtension.Instance,
        MobilePreviewTabExtension.Instance,
        ProxiesTabExtension.Instance,
        WaveReaderExtension.Instance,
        PathEditorTabExtension.Instance,
        LibraryTabExtension.Instance,
        AnimatedImageReaderExtension.Instance,
        AnimatedPngReaderExtension.Instance,
        MainViewExtension.Instance,
        ColorScopesTabExtension.Instance,
        AudioVisualizerTabExtension.Instance,
        ColorGradingTabExtension.Instance,
        CurvesTabExtension.Instance,
        ColorGradingPropertiesExtension.Instance,
        CurvesPropertiesExtension.Instance,
        EqualizerPropertiesExtension.Instance,
        CompressorPropertiesExtension.Instance,
        DelayAnimationPropertiesExtension.Instance,
        BackgroundRemovalPropertiesExtension.Instance,
        NoiseReductionPropertiesExtension.Instance,
        ArrangedPropertiesExtension.Instance,
        ChannelMapPropertiesExtension.Instance,
        SoundPannerPropertiesExtension.Instance,
        HtmlClipPropertiesExtension.Instance,
        ScriptEditorExtension.Instance,
        FileBrowserTabExtension.Instance,
        Scene3DTabExtension.Instance,
        AgentTabExtension.Instance,
        HistoryTabExtension.Instance,
        TransitionTabExtension.Instance,
        SilenceSplitTabExtension.Instance,
        CutDetectionTabExtension.Instance,
        VolumeLevelsTabExtension.Instance,
        TranscriptTabExtension.Instance,
        VersionControlTabExtension.Instance,
        MissingMediaTabExtension.Instance,
        UndisplayableDataTabExtension.Instance,
        DockLayoutTabExtension.Instance,
        TerminalTabExtension.Instance,
        WebBrowserTabExtension.Instance,
        DarkBorderThemeExtension.Instance
    ];

    internal LoadPrimitiveExtensionTask(PackageManager manager, ITutorialService tutorials)
    {
        _manager = manager;
        // DefaultTutorialExtension needs the service that runs its tutorials, so unlike the other
        // primitive extensions it is not a service-free static singleton; build the full set here.
        Extension[] allExtensions = [.. PrimitiveExtensions, new DefaultTutorialExtension(tutorials)];
        Task = Task.Run(async () =>
        {
            using (Activity? activity = Telemetry.StartActivity("LoadPrimitiveExtensionTask"))
            {
                _manager.LoadBuiltInExtensions(LocalPackage.Reserved0, allExtensions, restoreSettingsFirst: null);
                activity?.AddEvent(new("Loaded_Extensions"));

                await Task.Yield();
#if FFMPEG_BUILD_IN
#pragma warning disable CS0436
                {
                    activity?.AddEvent(new("Loading_FFmpeg"));

                    // Beutl.Extensions.FFmpeg.csproj
                    var pkg = CreateEmbeddedPackage(
                        "FFmpeg",
                        "ffmpeg",
                        "decoder",
                        "decoding",
                        "encoder",
                        "encoding",
                        "video",
                        "audio");
                    try
                    {
                        var component = new Extensions.FFmpeg.FFmpegComponentExtension();
                        var decoding = new Extensions.FFmpeg.Decoding.FFmpegDecodingExtension();
                        var encoding = new Extensions.FFmpeg.Encoding.FFmpegControlledEncodingExtension();
                        var propertyEditor = new Extensions.FFmpeg.PropertyEditors.FFmpegEncoderSpecializedPropertyExtension();
                        var proxy = new Extensions.FFmpeg.Proxy.FFmpegProxyExtension();
                        _manager.LoadBuiltInExtensions(
                            pkg.LocalId,
                            [component, decoding, encoding, propertyEditor, proxy],
                            [decoding, encoding, propertyEditor]);
                    }
                    catch (Exception ex)
                    {
                        Failures.Add((pkg, ex));
                        _logger.LogError(ex, "Failed to load FFmpeg extensions for package {Package}", pkg.Name);
                    }

                    activity?.AddEvent(new("Loaded_FFmpeg"));
                }
#pragma warning restore CS0436
#endif

#if MF_BUILD_IN
#pragma warning disable CS0436
                if (OperatingSystem.IsWindows())
                {
                    activity?.AddEvent(new("Loading_MediaFoundation"));

                    var pkg = CreateEmbeddedPackage(
                        "MediaFoundation",
                        "windows",
                        "media-foundation",
                        "decoder",
                        "decoding",
                        "encoder",
                        "encoding",
                        "video",
                        "audio");
                    try
                    {
                        var decoding = new Embedding.MediaFoundation.Decoding.MFDecodingExtension();
                        var encoding = new Embedding.MediaFoundation.Encoding.MFEncodingExtension();
                        _manager.LoadBuiltInExtensions(pkg.LocalId, [decoding, encoding], [decoding, encoding]);
                    }
                    catch (Exception ex)
                    {
                        Failures.Add((pkg, ex));
                        _logger.LogError(ex, "Failed to load MediaFoundation extensions for package {Package}", pkg.Name);
                    }

                    activity?.AddEvent(new("Loaded_MediaFoundation"));
                }
#pragma warning restore CS0436
#endif

#if AVF_BUILD_IN
#pragma warning disable CS0436
                if (OperatingSystem.IsMacOS())
                {
                    activity?.AddEvent(new("Loading_AVFoundation"));

                    var pkg = CreateEmbeddedPackage(
                        "AVFoundation",
                        "macos",
                        "avfoundation",
                        "decoder",
                        "decoding",
                        "encoder",
                        "encoding",
                        "video",
                        "audio");
                    try
                    {
                        var decoding = new Extensions.AVFoundation.Decoding.AVFDecodingExtension();
                        var encoding = new Extensions.AVFoundation.Encoding.AVFEncodingExtension();
                        _manager.LoadBuiltInExtensions(pkg.LocalId, [decoding, encoding], [decoding, encoding]);
                    }
                    catch (Exception ex)
                    {
                        Failures.Add((pkg, ex));
                        _logger.LogError(ex, "Failed to load AVFoundation extensions for package {Package}", pkg.Name);
                    }

                    activity?.AddEvent(new("Loaded_AVFoundation"));
                }
#pragma warning restore CS0436
#endif
            }
        });
    }

    // A media backend built into the app, registered under a package of its own.
    private static LocalPackage CreateEmbeddedPackage(string technology, params string[] tags)
    {
        var pkg = new LocalPackage
        {
            ShortDescription = $"{technology} for beutl",
            Name = $"Beutl.Embedding.{technology}",
            DisplayName = $"Beutl.Embedding.{technology}",
            InstalledPath = AppContext.BaseDirectory,
        };
        foreach (string tag in tags)
        {
            pkg.Tags.Add(tag);
        }

        pkg.Version = BeutlApplication.Version;
        pkg.WebSite = "https://github.com/b-editor/beutl";
        pkg.Publisher = "b-editor";
        return pkg;
    }

    public override Task Task { get; }

    public List<(LocalPackage, Exception)> Failures { get; } = [];
}
