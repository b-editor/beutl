using System.Reactive.Linq;
using Avalonia.Threading;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.BackgroundRemovalProperties.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.MediaAnalysis;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Graphics;
using Beutl.Logging;
using Beutl.Matting;
using Beutl.Matting.Interpolation;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// What a slow video shows between its frames: the choice, which is there only while it has anything to do, and how the analysis that the
// optical flow needs is doing.
internal sealed class FrameInterpolationEditorViewModel : EnumEditorViewModel<FrameInterpolation>
{
    private static readonly ILogger s_logger = Log.CreateLogger<FrameInterpolationEditorViewModel>();
    private readonly SourceVideo? _video;
    private readonly ReactivePropertySlim<bool> _hasEffect = new(true);
    private readonly ReactivePropertySlim<EffectStatus?> _status = new();
    private FrameInterpolationSession? _session;
    private Scene? _scene;
    private DecoderRegistry? _decoders;
    private IDisposable? _changes;
    // The frame rate of the file, and what it was read of. Null until it is known.
    private (string Path, VideoDeinterlaceOptions Deinterlace, Rational? Rate)? _file;

    public FrameInterpolationEditorViewModel(IPropertyAdapter<FrameInterpolation> property)
        : base(property)
    {
        _video = property.GetEngineProperty()?.GetOwnerObject() as SourceVideo;
        Disposables.Add(_hasEffect);
        Disposables.Add(_status);
        Disposables.Add(Disposable.Create(() =>
        {
            _changes?.Dispose();
            _session?.Changed -= OnSessionChanged;
        }));
    }

    // Whether the video has anything between its frames to show.
    public IReadOnlyReactiveProperty<bool> HasEffect => _hasEffect;

    // Null while there is nothing to tell, as when everything is analyzed.
    public IReadOnlyReactiveProperty<EffectStatus?> Status => _status;

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (visitor is EnumEditor editor && !IsDisposed && _session is { IsAvailable: false })
        {
            // It cannot be chosen, but one that was chosen elsewhere is shown.
            editor.Items = [.. GetItems().Select(static item => item.Value is FrameInterpolation.OpticalFlow
                ? new EnumItem(item.DisplayName, item.Description, item.Value) { IsEnabled = false }
                : item)];
        }

        if (visitor is IServiceProvider && !IsDisposed && _changes is null && _video is not null)
            Observe();
    }

    // What the button of the row does.
    public void Act()
    {
        if (_video is null || _session is null)
            return;

        if (_session.GetStatus(_video)?.State.IsActive() == true)
            _session.Stop(_video);
        else
            _session.Resume(_video);
    }

    private void Observe()
    {
        _session = this.GetService<FrameInterpolationSession>();
        _scene = this.GetService<Scene>();
        _decoders = this.GetService<DecoderRegistry>();
        _session?.Changed += OnSessionChanged;
        _changes = new CompositeDisposable(
            Observable.FromEventPattern(handler => _video!.Edited += handler, handler => _video!.Edited -= handler)
                .Subscribe(_ => Refresh()),
            _scene?.FrameRate.GetObservable().Skip(1).Subscribe(_ => Refresh()) ?? Disposable.Empty);
        Refresh();
    }

    private void OnSessionChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Refresh);
            return;
        }

        if (IsDisposed || _video is null)
            return;

        Rational sceneRate = _scene?.GetFrameRate() ?? new Rational(30, 1);
        // Until the rate of the file is known, it is taken for that of the scene, which most are near.
        _hasEffect.Value = _video.CanInterpolate(FindFileRate() ?? sceneRate, sceneRate);
        _status.Value = _hasEffect.Value && _video.IsEnabled.Value && _video.FrameInterpolation.Value == FrameInterpolation.OpticalFlow
            && _session is { } session
                ? Describe(session, _video)
                : null;
    }

    private Rational? FindFileRate()
    {
        if (_video?.Source.Value is not { HasUri: true, Uri: { IsFile: true } uri } || _decoders is not { } decoders)
            return null;

        (string path, VideoDeinterlaceOptions deinterlace) = (uri.LocalPath, _video.GetDeinterlaceOptions());
        if (_file is { } known && known.Path == path && known.Deinterlace == deinterlace)
            return known.Rate;

        _file = (path, deinterlace, null);
        _ = ReadAsync();
        return null;

        async Task ReadAsync()
        {
            Rational? rate = await Task.Run(() =>
            {
                try
                {
                    using MediaReader? reader = decoders.OpenMediaFile(
                        path, new MediaOptions(MediaMode.Video) { IsBackground = true, Deinterlace = deinterlace });
                    return reader is { HasVideo: true } ? reader.VideoInfo.FrameRate : (Rational?)null;
                }
                catch (Exception ex)
                {
                    s_logger.LogWarning(ex, "Could not read the frame rate of a video");
                    return null;
                }
            });
            if (IsDisposed || rate is null || _file is not { } asked || asked.Path != path || asked.Deinterlace != deinterlace)
                return;

            _file = (path, deinterlace, rate);
            Refresh();
        }
    }

    internal static EffectStatus? Describe(FrameInterpolationSession session, SourceVideo video)
    {
        if (!session.IsAvailable)
            return new EffectStatus(GraphicsStrings.FrameInterpolation_Unavailable, Mark: EffectStatusMark.Warning);
        if (session.GetStatus(video) is not { } status)
            return null;

        double ratio = status.Wanted > 0 ? (double)status.Made / status.Wanted : 0;
        int percent = (int)Math.Floor(ratio * 100);
        return status.State switch
        {
            // macOS gets ready for frames of a new size.
            MediaAnalysisState.Running when session.IsLive => new EffectStatus(GraphicsStrings.FrameInterpolation_Preparing, IsIndeterminate: true),
            MediaAnalysisState.Running => new EffectStatus(
                Format(GraphicsStrings.BackgroundRemoval_AnalyzingPercent, percent),
                status.Remaining is { } remaining ? BackgroundRemovalPropertiesViewModel.DescribeRemaining(remaining) : null,
                StopTip: GraphicsStrings.BackgroundRemoval_StopAnalysis,
                Progress: ratio),
            MediaAnalysisState.Installing => new EffectStatus(
                GraphicsStrings.BackgroundRemoval_Downloading,
                status.DownloadSize is { } size ? RuntimeComponentText.FormatAmount(status.DownloadedBytes, size) : null,
                StopTip: AudioStrings.NoiseReduction_StopDownload,
                Progress: status.DownloadSize is > 0 and var total ? Math.Clamp((double)status.DownloadedBytes / total, 0, 1) : null,
                IsIndeterminate: status.DownloadSize is null or 0),
            MediaAnalysisState.Waiting => new EffectStatus(GraphicsStrings.BackgroundRemoval_Waiting, Mark: EffectStatusMark.Waiting),
            MediaAnalysisState.Stopped => new EffectStatus(
                GraphicsStrings.BackgroundRemoval_Stopped, $"{percent}%", EffectStatusMark.Stopped, Link: GraphicsStrings.BackgroundRemoval_Resume),
            MediaAnalysisState.Failed when status.Failure?.Download is { } download => new EffectStatus(
                GraphicsStrings.BackgroundRemoval_DownloadFailed, Mark: EffectStatusMark.Failed, Link: ComponentStrings.Retry,
                ToolTip: RuntimeComponentText.DescribeFailure(download)),
            MediaAnalysisState.Failed => new EffectStatus(
                GraphicsStrings.BackgroundRemoval_Failed, Mark: EffectStatusMark.Failed, Link: ComponentStrings.Retry,
                ToolTip: GraphicsStrings.BackgroundRemoval_FailedDetail),
            _ => null,
        };
    }

    private static string Format(string format, params object[] arguments)
        => string.Format(CultureInfo.CurrentCulture, format, arguments);
}
