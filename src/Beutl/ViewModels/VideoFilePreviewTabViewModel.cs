using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using Bitmap = Beutl.Media.Bitmap;
using Size = Beutl.Graphics.Size;

namespace Beutl.ViewModels;

// A video file beside the preview of the scene, played as that is, where the part of it to use is chosen. On the UI thread.
internal sealed class VideoFilePreviewTabViewModel : IToolContext
{
    private readonly ILogger _logger = Log.CreateLogger<VideoFilePreviewTabViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly EditViewModel _editor;
    private readonly VideoFilePreviewHost _host;
    private readonly VideoFileRanges _ranges;
    private readonly ReactivePropertySlim<string> _header;
    private readonly object _gate = new();
    private VideoFileMedia? _media;
    private Task _loading = Task.CompletedTask;
    private Task _closing = Task.CompletedTask;
    // Files that are still being opened or closed.
    private readonly List<(string Path, Task Work)> _pending = [];
    private Task _adding = Task.CompletedTask;
    // The last frame that the window has not shown yet.
    private (VideoFileMedia Media, int Number, Ref<Bitmap> Picture)? _arrived;
    private VideoFileRange _range = VideoFileRange.Whole(1, IFrameRateSource.DefaultFrameRate);
    // What is played after the pass under way, for the thread that plans it.
    private volatile NextPass? _next;
    private int _loads;
    private int _runs;
    private int _position;
    private Size _room;
    private bool _isShowing;
    private bool _isOnScreen;
    private bool _isDisposed;

    public VideoFilePreviewTabViewModel(EditViewModel editor, VideoFilePreviewHost host, string path)
    {
        _editor = editor;
        _host = host;
        _ranges = editor.GetRequiredService<VideoFileRanges>();
        FilePath = path;
        _header = new ReactivePropertySlim<string>(Path.GetFileName(path)).DisposeWith(_disposables);
        IsSelected = new ReactivePropertySlim<bool>(true).DisposeWith(_disposables);
        Frame = new ReactivePropertySlim<Ref<Bitmap>?>().DisposeWith(_disposables);
        CurrentTime = new ReactivePropertySlim<MediaTime>().DisposeWith(_disposables);
        LastFrame = new ReactivePropertySlim<MediaTime>().DisposeWith(_disposables);
        FrameRate = new ReactivePropertySlim<Rational>(_range.FrameRate).DisposeWith(_disposables);
        CurrentTimeText = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        EndTimeText = new ReactivePropertySlim<string>("").DisposeWith(_disposables);
        RangeText = new ReactivePropertySlim<string?>().DisposeWith(_disposables);
        Range = new ReactivePropertySlim<PlayerSeekRange?>().DisposeWith(_disposables);
        IsPlaying = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        IsLoopEnabled = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        IsFrameOnly = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        IsLoaded = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        HasFailed = new ReactivePropertySlim<bool>().DisposeWith(_disposables);
        TimeDisplayFormat = SettingBinding.Bind(editor.GetRequiredService<GlobalConfiguration>().EditorConfig.TimeDisplayFormat, _disposables);

        PlayPause = IsLoaded.ToReactiveCommandSlim().WithSubscribe(TogglePlaying).DisposeWith(_disposables);
        Next = IsLoaded.ToReactiveCommandSlim().WithSubscribe(() => Seek(_position + 1)).DisposeWith(_disposables);
        Previous = IsLoaded.ToReactiveCommandSlim().WithSubscribe(() => Seek(_position - 1)).DisposeWith(_disposables);
        Start = IsLoaded.ToReactiveCommandSlim().WithSubscribe(() => Seek(0)).DisposeWith(_disposables);
        End = IsLoaded.ToReactiveCommandSlim().WithSubscribe(() => Seek(_range.FrameCount - 1)).DisposeWith(_disposables);
        Add = IsLoaded.CombineLatest(editor.IsEnabled, static (isLoaded, isEnabled) => isLoaded && isEnabled)
            .ToReactiveCommandSlim().WithSubscribe(() => _ = AddAsync()).DisposeWith(_disposables);

        CurrentTime.Skip(1).Where(_ => !_isShowing).Subscribe(time => Seek(ToFrame(time))).DisposeWith(_disposables);
        TimeDisplayFormat.Subscribe(_ => ShowTexts()).DisposeWith(_disposables);
        IsLoopEnabled.Skip(1).Subscribe(_ => Restart()).DisposeWith(_disposables);
        // Nobody sees it behind another tab or in another scene.
        IsSelected.Where(static isSelected => !isSelected).Subscribe(_ => Pause()).DisposeWith(_disposables);
        editor.EditorService.IsSelectedEditor(editor).Subscribe(isShown =>
        {
            _isOnScreen = isShown;
            if (!isShown) Pause();
        }).DisposeWith(_disposables);
        _ranges.Changed += OnRangesChanged;
        host.Previews.Add(this);
    }

    public ToolTabExtension Extension => VideoFilePreviewTabExtension.Instance;

    public IReactiveProperty<bool> IsSelected { get; }

    public IReadOnlyReactiveProperty<string> Header => _header;

    public string FilePath { get; private set; }

    // The last one that was drawn. Null before the first.
    public ReactivePropertySlim<Ref<Bitmap>?> Frame { get; }

    // Moving it goes to the frame there.
    public ReactivePropertySlim<MediaTime> CurrentTime { get; }

    public ReactivePropertySlim<MediaTime> LastFrame { get; }

    public ReactivePropertySlim<Rational> FrameRate { get; }

    public ReactivePropertySlim<string> CurrentTimeText { get; }

    public ReactivePropertySlim<string> EndTimeText { get; }

    // How long the chosen part is. Null while none is chosen.
    public ReactivePropertySlim<string?> RangeText { get; }

    public ReactivePropertySlim<PlayerSeekRange?> Range { get; }

    public ReactivePropertySlim<bool> IsPlaying { get; }

    public ReactivePropertySlim<bool> IsLoopEnabled { get; }

    // The frame takes the whole tab.
    public ReactivePropertySlim<bool> IsFrameOnly { get; }

    public ReactivePropertySlim<bool> IsLoaded { get; }

    public ReactivePropertySlim<bool> HasFailed { get; }

    public ReactiveProperty<TimeDisplayFormat> TimeDisplayFormat { get; }

    // Shown as the preview of the scene shows its frames.
    public ReactiveProperty<UIToneMappingOperator> ToneMappingMode => _editor.Player.ToneMappingMode;

    public ReactiveProperty<float> ToneMappingExposure => _editor.Player.ToneMappingExposure;

    public ReactiveProperty<float> DisplayPeakLuminance => _editor.Player.DisplayPeakLuminance;

    public IProperty<bool> UseHdrPreview => _editor.GetRequiredService<GlobalConfiguration>().EditorConfig.UseHdrPreview;

    public ReactiveCommandSlim PlayPause { get; }

    public ReactiveCommandSlim Next { get; }

    public ReactiveCommandSlim Previous { get; }

    public ReactiveCommandSlim Start { get; }

    public ReactiveCommandSlim End { get; }

    public ReactiveCommandSlim Add { get; }

    public int Position => _position;

    public VideoFileRange Chosen => _range;

    // The view lets the user write a time then.
    public event Action? TimeEditRequested;

    public void RequestTimeEdit()
    {
        if (_media is not null) TimeEditRequested?.Invoke();
    }

    // ---- the file

    // Shows a file in place of the one before, and plays it.
    public Task Load(string path)
    {
        _loading = LoadAsync(path, _loading);
        Track(path, _loading);
        return _loading;
    }

    // What is still opening or closing the files that are meant.
    public Task WhenReleasedAsync(Func<string, bool> isMeant)
        => Task.WhenAll(_pending.Where(pending => isMeant(pending.Path)).Select(pending => pending.Work));

    private void Track(string path, Task work)
    {
        _pending.RemoveAll(static pending => pending.Work.IsCompleted);
        if (!work.IsCompleted) _pending.Add((path, work));
    }

    private async Task LoadAsync(string path, Task before)
    {
        int load = ++_loads;
        Unload();
        FilePath = path;
        _header.Value = Path.GetFileName(path);
        HasFailed.Value = false;
        DecoderRegistry decoders = _editor.GetRequiredService<DecoderRegistry>();
        SceneRenderServices services = _editor.GetRequiredService<SceneRenderServices>();
        int sampleRate = _editor.Scene.GetSampleRate();
        var openSound = _host.Previews.OpenSound;

        VideoFileMedia? media = null;
        await before;
        if (load == _loads && !_isDisposed)
        {
            try
            {
                media = await Task.Run(() => VideoFileMedia.Open(path, decoders, services, sampleRate, openSound));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not open a video file to preview it.");
            }
        }

        if (load != _loads || _isDisposed)
        {
            if (media is not null) await media.DisposeAsync();
            return;
        }

        if (media is null)
        {
            HasFailed.Value = true;
            return;
        }

        _media = media;
        media.Drawn += (number, picture) => OnDrawn(media, number, picture);
        media.FitInto(_room);
        FrameRate.Value = media.FrameRate;
        LastFrame.Value = ToTime(media.FrameCount - 1);
        TakeRange();
        Show(_range.Start);
        IsLoaded.Value = true;
        if (IsSelected.Value && _isOnScreen) Play();
        else media.Show(_position);
    }

    private void Unload()
    {
        Pause();
        if (_media is { } media)
        {
            _media = null;
            Task closing = CloseAsync(media);
            Track(media.Path, closing);
            _closing = Task.WhenAll(_closing, closing);
        }

        IsLoaded.Value = false;
        Range.Value = null;
        RangeText.Value = null;
        _range = VideoFileRange.Whole(1, FrameRate.Value);
        LastFrame.Value = MediaTime.Zero;
        Show(0);
        ShowTexts();
        TakeArrived()?.Picture.Dispose();
        Replace(null);
    }

    private async Task CloseAsync(VideoFileMedia media)
    {
        try
        {
            await media.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not close a video file that was previewed.");
        }
    }

    // ---- the frames

    // The room that the frames have on the screen, in pixels.
    public void FitInto(Size room)
    {
        _room = room;
        if (_media is { } media && media.FitInto(room) && !IsPlaying.Value) media.Show(_position);
    }

    private void OnDrawn(VideoFileMedia media, int number, Ref<Bitmap> picture)
    {
        bool isPosted;
        lock (_gate)
        {
            // Of several that come before the window gets to them, it shows the last one.
            isPosted = _arrived is not null;
            _arrived?.Picture.Dispose();
            _arrived = (media, number, picture);
        }

        if (!isPosted) Dispatcher.UIThread.Post(ShowArrived);
    }

    private (VideoFileMedia Media, int Number, Ref<Bitmap> Picture)? TakeArrived()
    {
        lock (_gate)
        {
            var arrived = _arrived;
            _arrived = null;
            return arrived;
        }
    }

    private void ShowArrived()
    {
        if (TakeArrived() is not var (media, number, picture)) return;

        if (!ReferenceEquals(media, _media))
        {
            picture.Dispose();
            return;
        }

        Replace(picture);
        if (IsPlaying.Value) Show(number);
    }

    private void Replace(Ref<Bitmap>? picture)
    {
        Ref<Bitmap>? before = Frame.Value;
        Frame.Value = picture;
        before?.Dispose();
    }

    private MediaTime ToTime(int frame) => MediaTime.FromFrames(frame, FrameRate.Value);

    private int ToFrame(MediaTime time) => (int)Math.Clamp(time.ToFrame(FrameRate.Value, MidpointRounding.AwayFromZero), 0, _range.FrameCount - 1);

    private void Show(int frame)
    {
        _position = frame;
        _isShowing = true;
        try
        {
            CurrentTime.Value = ToTime(frame);
        }
        finally
        {
            _isShowing = false;
        }

        CurrentTimeText.Value = TimeDisplayFormatter.Format(CurrentTime.Value, FrameRate.Value, TimeDisplayFormat.Value);
    }

    private void ShowTexts()
    {
        CurrentTimeText.Value = TimeDisplayFormatter.Format(CurrentTime.Value, FrameRate.Value, TimeDisplayFormat.Value);
        EndTimeText.Value = TimeDisplayFormatter.Format(ToTime(_media?.FrameCount ?? 0), FrameRate.Value, TimeDisplayFormat.Value);
        RangeText.Value = _range.IsWhole
            ? null
            : string.Format(CultureInfo.CurrentCulture, Strings.VideoFile_UsedRange,
                TimeDisplayFormatter.Format(_range.Length, FrameRate.Value, TimeDisplayFormat.Value));
    }

    // ---- playing

    public void TogglePlaying()
    {
        if (IsPlaying.Value) Pause();
        else Play();
    }

    public void Play()
    {
        if (_media is not { } media || IsPlaying.Value) return;

        _host.Previews.Started(this);
        IsPlaying.Value = true;
        Run(media);
    }

    private void Run(VideoFileMedia media)
    {
        int run = ++_runs;
        PlanNext();
        PlaybackRange first;
        if (IsLoopEnabled.Value)
        {
            first = new PlaybackRange(_range.Contains(_position) ? _position : _range.Start, _range.End);
        }
        else
        {
            // From the end it begins again.
            first = new PlaybackRange(_position >= media.FrameCount - 1 ? 0 : _position, media.FrameCount);
        }

        media.Play(first, () => _next?.Range, () => Dispatcher.UIThread.Post(() =>
        {
            if (run != _runs || _isDisposed) return;

            IsPlaying.Value = false;
            Show(media.FrameCount - 1);
            media.Show(_position);
        }));
    }

    private void PlanNext() => _next = IsLoopEnabled.Value ? new NextPass(new PlaybackRange(_range.Start, _range.End)) : null;

    private void Restart()
    {
        if (_media is { } media && IsPlaying.Value) Run(media);
    }

    public void Pause()
    {
        if (_isDisposed || !IsPlaying.Value) return;

        _runs++;
        _media?.Pause();
        IsPlaying.Value = false;
        // A frame that was on its way may be a later one.
        _media?.Show(_position);
    }

    public void Seek(int frame)
    {
        if (_media is not { } media) return;

        Show(Math.Clamp(frame, 0, media.FrameCount - 1));
        if (IsPlaying.Value) Run(media);
        else media.Show(_position);
    }

    // A time that the user has written.
    public bool TryParseTimecode(string input, out MediaTime target, out GotoTimecodeError error)
    {
        target = MediaTime.Zero;
        Rational rate = FrameRate.Value;
        if (!GotoTimecodeParser.TryParse(input, rate, CurrentTime.Value, [], TimeDisplayFormat.Value, out MediaTime parsed, out error)) return false;

        if (parsed < MediaTime.Zero || parsed > LastFrame.Value)
        {
            error = GotoTimecodeError.OutOfRange;
            return false;
        }

        target = ToTime(ToFrame(parsed));
        return true;
    }

    // ---- the part to use

    public void MarkStart() => Choose(_range.WithStart(_position));

    public void MarkEnd() => Choose(_range.WithLast(_position));

    // Shows the frame at the end that is dragged.
    public void Drag(bool isStart, double seconds)
    {
        if (_media is null) return;

        Pause();
        int frame = ToFrame(MediaTime.FromSeconds(seconds));
        Choose(isStart ? _range.DragStart(frame) : _range.DragLast(frame));
        Seek(isStart ? _range.Start : _range.Last);
    }

    private void Choose(VideoFileRange range)
    {
        if (_media is not null) _ranges.Set(FilePath, range);
    }

    private void OnRangesChanged()
    {
        VideoFileRange before = _range;
        TakeRange();
        if (before != _range && IsLoopEnabled.Value) Restart();
    }

    private void TakeRange()
    {
        if (_media is not { } media) return;

        VideoFileRange whole = VideoFileRange.Whole(media.FrameCount, media.FrameRate);
        _range = _ranges.Find(FilePath) ?? whole;
        // The file may have been replaced since.
        if (!_range.Fits(media.FrameCount, media.FrameRate))
        {
            _range = whole;
            _ranges.Set(FilePath, whole);
        }

        Range.Value = new PlayerSeekRange(ToTime(_range.Start).ToSeconds(), ToTime(_range.Last).ToSeconds(), !_range.IsWhole);
        PlanNext();
        ShowTexts();
    }

    // Puts the chosen part at the playhead, which goes on to its end. One after another, so that each follows the one before.
    public Task AddAsync()
        => _media is null || _isDisposed ? Task.CompletedTask : _adding = AddAsync(FilePath, _adding);

    private async Task AddAsync(string path, Task before)
    {
        await before;
        if (_isDisposed || _editor.IsDisposingOrDisposed || !_editor.IsEnabled.Value) return;

        Scene scene = _editor.Scene;
        (MediaTime start, int layer) = PlayheadPlacement.Find(_editor, scene);
        try
        {
            SceneFileImportResult? result = await _editor.GetRequiredService<SceneFileImporter>()
                .AddAsync(scene, [path], start, layer, place: PlayheadPlacement.SkipLockedLayers);
            if (result is null || _editor.IsDisposingOrDisposed) return;

            if (!result.AddResult.IsSuccess)
            {
                SceneFileDrop.ReportFailure(_editor.GetRequiredService<INotificationService>(), result.AddResult.Failure);
                return;
            }

            Element added = result.AddResult.Items[0].PrimaryElement;
            _editor.FindToolTab<TimelineTabViewModel>()?.ScrollTo.Execute((added.Range, added.ZIndex.Value));
            // The next one begins on a frame, and not inside this one.
            _editor.SeekAndScroll(added.Range.End.RoundToFrame(scene.GetFrameRate(), MidpointRounding.ToPositiveInfinity));
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not add a previewed video file to the scene.");
            if (!_editor.IsDisposingOrDisposed)
                _editor.GetRequiredService<INotificationService>().ShowError(Strings.AddElement, MessageStrings.UnexpectedError);
        }
    }

    public void Close() => _editor.DockHost.CloseToolTab(this);

    public object? GetService(Type serviceType) => _editor.GetService(serviceType);

    public void ReadFromJson(JsonObject json) { }

    public void WriteToJson(JsonObject json) { }

    public void Dispose()
    {
        if (_isDisposed) return;

        _ranges.Changed -= OnRangesChanged;
        Unload();
        _isDisposed = true;
        Task closing = Task.WhenAll(_closing, _loading);
        _host.Previews.Remove(this, closing);
        _host.Closed(this, closing);
        _disposables.Dispose();
    }

    private sealed record NextPass(PlaybackRange Range);
}
